using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The knight's strikes (defense.knightStrike): the schema and lint, the pure timing, target selection and damage
    /// (DriftKnightStrike), the runner's PlanStrike over real creatures, the kill credit a NoKillCredit attacker never takes
    /// (DamageHistory.GetTopDamager), and source pins on the live strike (the tick, the queues, TakeDamage with him as the source).
    /// </summary>
    [TestClass]
    public class DriftKnightStrikeTests
    {
        private static uint nextGuid = 0x7F6D0000;
        private static uint nextWcid = 996600;

        [ClassInitialize]
        public static void Init(TestContext _) => TestGameTables.EnsureInitialized();

        // A roomy 20 m reach: these tests exercise the selection geometry. The shipped 5 m (his sword's reach, owner 2026-12-04) and the
        // schema default are pinned in DriftKnightSwingTests and DriftTierTuningTests.
        private static readonly DriftKnightStrikeDef Def = new DriftKnightStrikeDef { Range = 20 };
        private static readonly DateTime T0 = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

        private static DriftStrikeCandidate C(string name, double x, double y = 0, double z = 0, bool standing = true, DriftSpawnKind kind = DriftSpawnKind.Trash, bool member = true, uint instance = 0)
            => new DriftStrikeCandidate(name, instance, x, y, z, standing, kind, member);

        // ---- schema and lint --------------------------------------------------------------------------------------------

        private static DriftDefenseDef Parse(JsonObject strike, out string refusal)
        {
            var o = DriftTierTestData.Good();

            if (strike != null)
                o["defense"]!.AsObject()["knightStrike"] = strike;

            var tier = DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out refusal);
            return tier?.DefenseDef;
        }

        [TestMethod]
        public void KnightStrike_AbsentIsOff_EmptyTakesEveryDefault()
        {
            var off = Parse(null, out var r0);
            Assert.IsNotNull(off, r0);
            Assert.IsNull(off.KnightStrike, "absent = he never strikes");

            var d = Parse(new JsonObject(), out var r1);
            Assert.IsNotNull(d, r1);
            Assert.AreEqual((3.0, 5.0, 0.05, 0.01), (d.KnightStrike.IntervalSeconds, d.KnightStrike.Range, d.KnightStrike.DamageFraction, d.KnightStrike.BossDamageFraction));
        }

        [TestMethod]
        public void KnightStrike_LintRefusesEachFieldOutOfRange()
        {
            foreach (var (field, value) in new (string, double)[]
            {
                ("intervalSeconds", 0.5), ("intervalSeconds", 61), ("range", 0), ("range", 100.5),
                ("damageFraction", 0), ("damageFraction", 1.01), ("bossDamageFraction", 0), ("bossDamageFraction", 2),
            })
            {
                Assert.IsNull(Parse(new JsonObject { [field] = value }, out var r), $"{field} {value}");
                StringAssert.Contains(r, "knightStrike." + field);
            }

            Assert.IsNotNull(Parse(new JsonObject { ["intervalSeconds"] = 1, ["range"] = 100, ["damageFraction"] = 1, ["bossDamageFraction"] = 1 }, out var ok), ok);
        }

        // ---- Due --------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Due_OnlyWithABlock_NotLingering_KnightStanding_AndTheIntervalPassed()
        {
            Assert.IsTrue(DriftKnightStrike.Due(Def, false, true, T0, null), "first strike");
            Assert.IsTrue(DriftKnightStrike.Due(Def, false, true, T0, T0), "at the time");
            Assert.IsFalse(DriftKnightStrike.Due(Def, false, true, T0, T0.AddSeconds(1)), "before the interval");

            Assert.IsFalse(DriftKnightStrike.Due(null, false, true, T0, null), "no knightStrike block: never");
            Assert.IsFalse(DriftKnightStrike.Due(Def, true, true, T0, null), "the win's claim window (linger): never");
            Assert.IsFalse(DriftKnightStrike.Due(Def, false, false, T0, null), "the knight down: never");
        }

        // ---- SelectTarget -----------------------------------------------------------------------------------------------

        [TestMethod]
        public void SelectTarget_TheNearestStandingRunCreatureInRange()
        {
            var pick = DriftKnightStrike.SelectTarget(new[] { C("far", 15), C("near", 5), C("mid", 10) }, 0, 0, 0, 0, 20);

            Assert.AreEqual("near", pick?.Handle);
        }

        [TestMethod]
        public void SelectTarget_RangeIs3D_AndInclusive()
        {
            Assert.AreEqual("edge", DriftKnightStrike.SelectTarget(new[] { C("edge", 12, 16) }, 0, 0, 0, 0, 20)?.Handle, "exactly 20 m counts");
            Assert.IsNull(DriftKnightStrike.SelectTarget(new[] { C("high", 12, 16, 1) }, 0, 0, 0, 0, 20), "the Z puts it past 20 m");
            Assert.IsNull(DriftKnightStrike.SelectTarget(new[] { C("out", 20.01) }, 0, 0, 0, 0, 20));
        }

        [TestMethod]
        public void SelectTarget_SkipsNonMembers_TheFallen_OtherInstances_AndIndoorNaN()
        {
            var candidates = new[]
            {
                C("not this run", 1, member: false),
                C("dead", 2, standing: false),
                C("other instance", 3, instance: 7),
                C("indoors", double.NaN, double.NaN, double.NaN),
                C("ours", 9),
            };

            Assert.AreEqual("ours", DriftKnightStrike.SelectTarget(candidates, 0, 0, 0, 0, 20)?.Handle);
        }

        [TestMethod]
        public void SelectTarget_NoQualifyingCandidate_IsNoStrike()
        {
            Assert.IsNull(DriftKnightStrike.SelectTarget(Array.Empty<DriftStrikeCandidate>(), 0, 0, 0, 0, 20));
            Assert.IsNull(DriftKnightStrike.SelectTarget(null, 0, 0, 0, 0, 20));
            Assert.IsNull(DriftKnightStrike.SelectTarget(new[] { C("a", 1) }, 0, 0, 0, 0, 0), "no range");
            Assert.IsNull(DriftKnightStrike.SelectTarget(new[] { C("dead", 1, standing: false), C("away", 30) }, 0, 0, 0, 0, 20));
        }

        [TestMethod]
        public void SelectTarget_ABossIsTargetedToo_WhenNearest()
        {
            var pick = DriftKnightStrike.SelectTarget(new[] { C("trash", 8), C("boss", 4, kind: DriftSpawnKind.Boss), C("escort", 6, kind: DriftSpawnKind.Escort) }, 0, 0, 0, 0, 20);

            Assert.AreEqual(("boss", DriftSpawnKind.Boss), (pick?.Handle, pick?.Kind));
        }

        // ---- damage -----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void DamageFor_TrashAndEscorts5Percent_Bosses1Percent()
        {
            Assert.AreEqual(5000u, DriftKnightStrike.DamageFor(Def, DriftSpawnKind.Trash, 100000));
            Assert.AreEqual(5000u, DriftKnightStrike.DamageFor(Def, DriftSpawnKind.Escort, 100000));
            Assert.AreEqual(1000u, DriftKnightStrike.DamageFor(Def, DriftSpawnKind.Boss, 100000), "bossDamageFraction");
            Assert.AreEqual(13u, DriftKnightStrike.DamageFor(Def, DriftSpawnKind.Trash, 250), "12.5 rounds half away from zero");
            Assert.AreEqual(1u, DriftKnightStrike.DamageFor(Def, DriftSpawnKind.Boss, 10), "at least 1");
            Assert.AreEqual(0u, DriftKnightStrike.DamageFor(Def, DriftSpawnKind.Trash, 0), "nothing to measure");
            Assert.AreEqual(0u, DriftKnightStrike.DamageFor(null, DriftSpawnKind.Trash, 1000));

            var custom = new DriftKnightStrikeDef { DamageFraction = 0.2, BossDamageFraction = 0.03 };
            Assert.AreEqual((200u, 30u), (DriftKnightStrike.DamageFor(custom, DriftSpawnKind.Trash, 1000), DriftKnightStrike.DamageFor(custom, DriftSpawnKind.Boss, 1000)));
        }

        // ---- PlanStrike over real creatures -----------------------------------------------------------------------------

        private const uint Outdoor = 0x72C80025;

        private static Creature NewCreature(string name, float x, float y, uint maxHealth = 1000, uint cell = Outdoor)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, name } },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = maxHealth },
                },
            };

            var c = new Creature(weenie, new ObjectGuid(nextGuid++));
            c.Location = new Position(cell, x, y, 100f, 0f, 0f, 0f, 1f, 0);
            return c;
        }

        [TestMethod]
        public void PlanStrike_PicksTheNearestRunCreature_AndSizesTheHitFromItsMaxHealth()
        {
            var knight = NewCreature("Captain Tulmada", 100, 100);
            var trash = NewCreature("Cultist", 110, 100);
            var boss = NewCreature("Rift-Sovereign", 104, 100);
            var far = NewCreature("Far", 150, 100);

            var standing = new List<DriftSpawnedCreature>
            {
                new DriftSpawnedCreature(trash, DriftSpawnKind.Trash, false),
                new DriftSpawnedCreature(boss, DriftSpawnKind.Boss, false),
                new DriftSpawnedCreature(far, DriftSpawnKind.Trash, true),
            };

            var order = DriftDefenseRunner.PlanStrike(Def, knight, standing);

            Assert.IsNotNull(order);
            Assert.AreSame(boss, order.Target, "the boss is 4 m away, the trash 10 m");
            Assert.AreSame(knight, order.Knight);
            Assert.AreEqual(DriftSpawnKind.Boss, order.Kind);
            Assert.AreEqual(DriftKnightStrike.DamageFor(Def, DriftSpawnKind.Boss, boss.Health.MaxValue), order.Damage);
            Assert.IsTrue(order.Damage > 0);

            Assert.IsNull(DriftDefenseRunner.PlanStrike(Def, knight, new List<DriftSpawnedCreature> { new DriftSpawnedCreature(far, DriftSpawnKind.Trash, false) }), "50 m: out of range");
            Assert.IsNull(DriftDefenseRunner.PlanStrike(null, knight, standing), "no knightStrike block");
            Assert.IsNull(DriftDefenseRunner.PlanStrike(Def, knight, new List<DriftSpawnedCreature>()), "nobody standing");
        }

        [TestMethod]
        public void PlanStrike_SkipsADeadNearestCreature_ForAFartherStandingOne()
        {
            var knight = NewCreature("Captain Tulmada", 100, 100);
            var dead = NewCreature("Fallen Cultist", 102, 100);
            var standing = NewCreature("Cultist", 115, 100);

            dead.Health.Current = 0;
            Assert.IsTrue(dead.IsDead, "premise: a real Creature at 0 health is dead");

            var order = DriftDefenseRunner.PlanStrike(Def, knight, new List<DriftSpawnedCreature>
            {
                new DriftSpawnedCreature(dead, DriftSpawnKind.Trash, false),
                new DriftSpawnedCreature(standing, DriftSpawnKind.Trash, false),
            });

            Assert.AreSame(standing, order?.Target, "the dead one is 2 m away, the standing one 15 m: the dead one is skipped");

            // Control: alive, the nearer one is the pick.
            dead.Health.Current = dead.Health.MaxValue;
            Assert.AreSame(dead, DriftDefenseRunner.PlanStrike(Def, knight, new List<DriftSpawnedCreature>
            {
                new DriftSpawnedCreature(dead, DriftSpawnKind.Trash, false),
                new DriftSpawnedCreature(standing, DriftSpawnKind.Trash, false),
            })?.Target);
        }

        [TestMethod]
        public void PlanStrike_AcrossALandblockEdge_MeasuresInGlobalMetres()
        {
            // 0x72C8 x=190 and 0x73C8 x=2 are 4 m apart globally (192 m per landblock).
            var knight = NewCreature("Captain Tulmada", 190, 100);
            var across = NewCreature("Cultist", 2, 100, cell: 0x73C80005);

            var order = DriftDefenseRunner.PlanStrike(Def, knight, new List<DriftSpawnedCreature> { new DriftSpawnedCreature(across, DriftSpawnKind.Trash, false) });

            Assert.AreSame(across, order?.Target);
        }

        // ---- kill credit ------------------------------------------------------------------------------------------------

        [TestMethod]
        public void NoKillCredit_NeverTakesTheTopSpot_FromAnyoneElseWhoDamagedTheVictim()
        {
            var victim = NewCreature("Cultist", 0, 0, 10000);
            var knight = NewCreature("Captain Tulmada", 1, 0);
            var fighter = NewCreature("Fighter", 2, 0);
            knight.NoKillCredit = true;

            victim.DamageHistory.Add(knight, DamageType.Slash, 500);
            victim.DamageHistory.Add(fighter, DamageType.Slash, 100);

            Assert.IsTrue(victim.DamageHistory.TotalDamage.Values.Single(i => i.Guid == knight.Guid).NoKillCredit, "captured from the attacker");
            Assert.AreEqual(fighter.Guid, victim.DamageHistory.TopDamager.Guid, "the knight did more, but the fighter holds the kill credit");
            Assert.AreEqual(600f, victim.DamageHistory.TotalHealth, "his damage is still recorded, so his share pays nobody");
            Assert.AreEqual(fighter.Guid, victim.DamageHistory.LastDamager?.Guid, "the last damager is untouched by the flag");

            var alone = NewCreature("Cultist", 0, 0, 10000);
            alone.DamageHistory.Add(knight, DamageType.Slash, 500);
            Assert.AreEqual(knight.Guid, alone.DamageHistory.TopDamager.Guid, "with nobody else in the history he is still the top damager");

            // Control: without the flag the bigger hitter wins, as before.
            var plain = NewCreature("Plain", 3, 0);
            var control = NewCreature("Cultist", 0, 0, 10000);
            control.DamageHistory.Add(plain, DamageType.Slash, 500);
            control.DamageHistory.Add(fighter, DamageType.Slash, 100);
            Assert.AreEqual(plain.Guid, control.DamageHistory.TopDamager.Guid);
        }

        [TestMethod]
        public void NoKillCredit_NeverDilutesThePlayersShare()
        {
            var victim = NewCreature("Cultist", 0, 0, 10000);
            var knight = NewCreature("Captain Tulmada", 1, 0);
            var fighter = NewCreature("Fighter", 2, 0);   // stands in for the player's damage entry (a Player cannot be built here)
            knight.NoKillCredit = true;

            victim.DamageHistory.Add(knight, DamageType.Slash, 500);
            victim.DamageHistory.Add(fighter, DamageType.Slash, 100);

            Assert.AreEqual(600f, victim.DamageHistory.TotalHealth, "the knight's 500 is still recorded");
            Assert.AreEqual(100f, victim.DamageHistory.CreditedHealth, "but the reward denominator leaves it out");
            Assert.AreEqual(1.0f, Creature.KillSharePercent(100, victim.DamageHistory.CreditedHealth), "100 of 600 recorded, knight 500: full share");

            // Nobody flagged: identical to TotalHealth.
            var plain = NewCreature("Cultist", 0, 0, 10000);
            plain.DamageHistory.Add(NewCreature("A", 1, 0), DamageType.Slash, 333);
            plain.DamageHistory.Add(fighter, DamageType.Slash, 77);
            Assert.AreEqual(plain.DamageHistory.TotalHealth, plain.DamageHistory.CreditedHealth);
            Assert.AreEqual(0.5f, Creature.KillSharePercent(50, 100));

            // Everyone flagged: the full sum.
            var alone = NewCreature("Cultist", 0, 0, 10000);
            alone.DamageHistory.Add(knight, DamageType.Slash, 500);
            Assert.AreEqual(500f, alone.DamageHistory.CreditedHealth);
        }

        [TestMethod]
        public void OnDeathGrantXP_MeasuresSharesAgainstTheCreditedDamage_ForXpAndLuminance()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Death.cs"), "public void OnDeath_GrantXP()");

            Has(body, @"var\s+totalHealth\s*=\s*DamageHistory\.CreditedHealth\s*;", "the denominator is the credited damage");
            Has(body, @"var\s+damagePercent\s*=\s*KillSharePercent\(\s*kvp\.Value\s*,\s*totalHealth\s*\)\s*;.*\(XpOverride\s*\?\?\s*0\)\s*\*\s*damagePercent.*LuminanceAward\.Value\s*\*\s*damagePercent",
                "XP and luminance both take that share");
            Assert.IsFalse(Regex.IsMatch(body, @"DamageHistory\.TotalHealth\b"), "no other denominator");
        }

        [TestMethod]
        public void GetTopDamager_TiesKeepTheFirstInserted_AndIncludeSelfIsHonoured()
        {
            var victim = NewCreature("Cultist", 0, 0, 10000);
            var a = NewCreature("A", 1, 0);
            var b = NewCreature("B", 2, 0);

            victim.DamageHistory.Add(a, DamageType.Slash, 100);
            victim.DamageHistory.Add(b, DamageType.Slash, 100);
            Assert.AreEqual(a.Guid, victim.DamageHistory.TopDamager.Guid, "a tie keeps the first inserted");

            // Two flagged allies tied, alone in the history: still the first inserted.
            var k1 = NewCreature("K1", 3, 0);
            var k2 = NewCreature("K2", 4, 0);
            k1.NoKillCredit = true;
            k2.NoKillCredit = true;
            var allies = NewCreature("Cultist", 0, 0, 10000);
            allies.DamageHistory.Add(k1, DamageType.Slash, 50);
            allies.DamageHistory.Add(k2, DamageType.Slash, 50);
            Assert.AreEqual(k1.Guid, allies.DamageHistory.TopDamager.Guid);

            // A flagged ally ahead of a credited tie: the credited tie still breaks to the first inserted credited entry.
            var mixed = NewCreature("Cultist", 0, 0, 10000);
            mixed.DamageHistory.Add(k1, DamageType.Slash, 900);
            mixed.DamageHistory.Add(b, DamageType.Slash, 40);
            mixed.DamageHistory.Add(a, DamageType.Slash, 40);
            Assert.AreEqual(b.Guid, mixed.DamageHistory.TopDamager.Guid);

            // includeSelf: the victim's own entry (self damage) is the top only when included.
            var self = NewCreature("Cultist", 0, 0, 10000);
            self.DamageHistory.Add(self, DamageType.Slash, 500);
            self.DamageHistory.Add(a, DamageType.Slash, 10);
            Assert.AreEqual(self.Guid, self.DamageHistory.GetTopDamager(true).Guid);
            Assert.AreEqual(a.Guid, self.DamageHistory.GetTopDamager(false).Guid);

            var onlySelf = NewCreature("Cultist", 0, 0, 10000);
            onlySelf.DamageHistory.Add(onlySelf, DamageType.Slash, 5);
            Assert.IsNull(onlySelf.DamageHistory.GetTopDamager(false));
        }

        // ---- source pins on the live strike ----------------------------------------------------------------------------

        private const string Runner = "Source/ACE.Server/DriftTiers/DriftDefenseRunner.cs";

        private static string Body(string signature) => PooledLootSourceText.MethodBody(PooledLootSourceText.Read(Runner), signature);

        private static void Has(string body, string pattern, string what) => Assert.IsTrue(Regex.IsMatch(body, pattern, RegexOptions.Singleline), what);

        [TestMethod]
        public void Tick_DecidesTheStrikeUnderTheGate_AndStrikesAfterIt()
        {
            var body = Body("private void TickSession(DriftDefenseSession s, DateTime now)");

            Has(body, @"lock\s*\(\s*s\.Gate\s*\).*DriftKnightStrike\.Due\(\s*s\.Def\.KnightStrike\s*,\s*lingering\s*,\s*IsStanding\(\s*knight\s*\)\s*,\s*now\s*,\s*s\.NextStrikeAt\s*\).*s\.NextStrikeAt\s*=\s*now\.AddSeconds\(\s*s\.Def\.KnightStrike\.IntervalSeconds\s*\)\s*;\s*strike\s*=\s*PlanStrike\(",
                "the strike is decided in the existing tick, under the gate, with the linger and the knight's standing");
            Has(body, @"default:\s*Finish\(\s*s\s*,\s*step\s*\)\s*;\s*return\s*;.*if\s*\(\s*strike\s*!=\s*null\s*\)\s*Strike\(\s*s\s*,\s*strike\s*\)\s*;",
                "an outcome returns before any strike; the strike runs after the gate");
        }

        [TestMethod]
        public void Strike_HitsOnTheTargetsQueue_WithTheKnightAsTheSource()
        {
            var strike = Body("private static void Strike(DriftDefenseSession s, DriftKnightStrikeOrder order)");
            var land = Body("private static void LandStrike(DriftDefenseSession s, DriftKnightStrikeOrder order, float delaySeconds)");

            Has(strike, @"new\s+ActionChain\(\s*knight\s*,.*knight\.Rotate\(\s*target\s*\)", "he turns to the target on his own queue");
            Has(strike, @"LandStrike\(\s*s\s*,\s*order\s*,", "the blow is landed by LandStrike (the swing's timing is DriftKnightSwingTests)");
            Has(land, @"AddAction\(\s*target\s*,.*IsStanding\(\s*target\s*\).*IsStopped\(\s*s\s*\).*target\.TakeDamage\(\s*knight\s*,\s*KnightStrikeDamageType\s*,\s*order\.Damage\s*\)",
                "the hit runs on the target's own queue, through TakeDamage (DamageHistory, OnDeath, Die), with the knight as the source");
        }

        [TestMethod]
        public void PlaceKnight_MarksHimNoKillCredit()
            => Has(Body("private void PlaceKnight(DriftDefenseSession s)"), @"c\.NoKillCredit\s*=\s*true\s*;.*ThreadDefenseHold\.PreparePillar\(", "set before he enters the world");

        [TestMethod]
        public void CreateCorpse_TakesItsKillerFrom_TheTopDamager()
            => Has(PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Death.cs"), "public void Die()"),
                @"Die\(\s*DamageHistory\.LastDamager\s*,\s*DamageHistory\.TopDamager\s*\)", "the corpse's looting rights come from TopDamager, which a NoKillCredit attacker never takes");
    }
}
