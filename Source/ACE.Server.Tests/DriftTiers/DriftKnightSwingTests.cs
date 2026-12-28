using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.DatLoader;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.DriftTiers;
using ACE.Server.Entity;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The knight's VISIBLE strike (owner ruling 2026-12-04: Defense Captain Tulmada takes up a sword and shield, holds his post, and each
    /// strike turns him to the target and plays a melee swing; reach 5 m). Pins what the runtime receives: the weenie's wield rows, the
    /// 5 m range read from the shipped content, the motion a strike broadcasts (command, stance, facing, no movement), and the runner's
    /// wiring (melee stance at placement, turn then swing then blow). The strike's damage numbers are DriftKnightStrikeTests.
    /// </summary>
    [TestClass]
    public class DriftKnightSwingTests
    {
        private static uint nextGuid = 0x7F6E0000;
        private static uint nextWcid = 996800;

        [ClassInitialize]
        public static void Init(TestContext _) => TestGameTables.EnsureInitialized();

        // ---- the weenie: sword and shield, never dropped ---------------------------------------------------------------

        private const uint BroadSword = 350;
        private const uint CovenantShield = 21158;

        private static string WeenieText()
            => File.ReadAllText(PooledLootSourceText.ReadPath("Content/sql/weenies/1008758 Defense Captain Tulmada.sql")).Replace("\r\n", "\n");

        private static List<(uint Destination, uint Wcid)> CreateList(string sql)
        {
            var block = Regex.Match(sql, @"INSERT INTO `weenie_properties_create_list`.*?VALUES(.*?);", RegexOptions.Singleline);
            Assert.IsTrue(block.Success, "the create_list insert");

            return Regex.Matches(block.Groups[1].Value, @"\(\s*1008758\s*,\s*(\d+)\s*,\s*(\d+)\s*,")
                .Select(m => (uint.Parse(m.Groups[1].Value), uint.Parse(m.Groups[2].Value))).ToList();
        }

        [TestMethod]
        public void Weenie_WieldsABroadSwordAndTheCovenantShield_AlongsideHisArmour()
        {
            var list = CreateList(WeenieText());

            CollectionAssert.IsSubsetOf(new[] { (2u, BroadSword), (2u, CovenantShield) }, list, "a Wield row for the sword and one for the shield");

            // His armour is untouched: the retail Tulmada set and his clothes (positive control that the parse sees the old rows).
            CollectionAssert.IsSubsetOf(new[] { (2u, 21150u), (2u, 21152u), (2u, 21159u), (2u, 127u), (2u, 130u) }, list, "the existing wield rows are still there");
        }

        [TestMethod]
        public void Weenie_EveryCreateRowIsAWieldRow_AndHeLeavesNoCorpse_SoNothingHeCarriesCanDropOrBeLooted()
        {
            var sql = WeenieText();
            var list = CreateList(sql);

            Assert.IsTrue(list.Count >= 12, "parse sanity: the armour, clothes, sword and shield");
            Assert.IsTrue(list.All(r => r.Destination == 2), "destination 2 = Wield for every row: no Contain, Treasure or Shop row that a corpse could hold");
            Assert.IsFalse(Regex.IsMatch(sql, @"weenie_properties_create_list`[^;]*\b(8|9|10)\s*,\s*350\b"), "the sword is never a Treasure row");
            StringAssert.Contains(sql, "(1008758,  29, True ) /* NoCorpse */", "he leaves no corpse");
        }

        // The two items as ace_world (ace_ro, 2026-12-04) defines them: 350 'Broad Sword' = WeenieType MeleeWeapon, ValidLocations 1048576
        // (MeleeWeapon), CombatUse 1 (Melee), DefaultCombatStyle 46 = 2 (OneHanded); 21158 'Covenant Shield' = WeenieType 1 (Generic),
        // ValidLocations 2097152 (Shield), CombatUse 4 (Shield).
        private static WorldObject Sword()
            => new MeleeWeapon(new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.MeleeWeapon,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ValidLocations] = (int)EquipMask.MeleeWeapon,
                    [PropertyInt.CombatUse] = (int)CombatUse.Melee,
                    [PropertyInt.DefaultCombatStyle] = (int)CombatStyle.OneHanded,
                },
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Broad Sword" } },
            }, new ObjectGuid(nextGuid++));

        private static WorldObject Shield()
            => new GenericObject(new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Generic,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ValidLocations] = (int)EquipMask.Shield,
                    [PropertyInt.CombatUse] = (int)CombatUse.Shield,
                },
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Covenant Shield" } },
            }, new ObjectGuid(nextGuid++));

        /// <summary>The knight as his weenie makes him: an NPC (Attackable false), room in the pack, the sword and the shield in it.</summary>
        private static Creature KnightWithArmsInPack()
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Captain Tulmada" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.Attackable] = false },
                PropertiesInt = new Dictionary<PropertyInt, int> { [PropertyInt.ItemsCapacity] = 10 },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000 } },
            };

            var knight = new Creature(weenie, new ObjectGuid(nextGuid++));

            Assert.IsTrue(knight.IsNPC, "premise: not Attackable and no targeting tactic is an NPC");
            Assert.IsTrue(knight.TryAddToInventory(Sword()));
            Assert.IsTrue(knight.TryAddToInventory(Shield()));
            return knight;
        }

        [TestMethod]
        public void StockWieldPass_ForAnNpc_KeepsOnlyOneOfTheSwordAndShield_ButWieldInventoryArmsWieldsBothEveryTime()
        {
            // The DIAGNOSIS control: the stock pass (what his create_list goes through) leaves the sword in the pack whenever it picks the
            // shield as the NPC's "weapon" (Monster_Inventory.GetMonsterInventory offers an NPC's shield as one), so he would show a shield
            // alone some of the time. 60 runs: it is all but certain to happen at least once, and it never leaves him without a shield.
            var stockSwordless = 0;

            for (var i = 0; i < 60; i++)
            {
                var stock = KnightWithArmsInPack();
                stock.EquipInventoryItems();

                if (stock.GetEquippedMeleeWeapon(forceMainHand: true) == null)
                    stockSwordless++;

                Assert.IsNotNull(stock.GetEquippedShield(), "the shield is wielded whichever the pass picks");
            }

            Assert.IsTrue(stockSwordless > 0, "positive control: the stock pass really does drop the sword for an NPC sometimes");

            for (var i = 0; i < 60; i++)
            {
                var knight = KnightWithArmsInPack();

                Assert.AreEqual(2, knight.WieldInventoryArms(), "both pieces wielded");
                Assert.IsNotNull(knight.GetEquippedMeleeWeapon(forceMainHand: true), "the sword");
                Assert.IsNotNull(knight.GetEquippedShield(), "the shield");
                Assert.AreEqual(MotionStance.SwordShieldCombat, knight.GetCombatStance(), "a sword and a shield is the Sword+Shield stance");
                Assert.AreEqual(0, knight.Inventory.Count, "nothing is left in the pack");
                Assert.AreEqual(0, knight.WieldInventoryArms(), "idempotent");
            }
        }

        [TestMethod]
        public void WieldInventoryArms_LeavesAnythingElseInThePackAlone()
        {
            var knight = KnightWithArmsInPack();
            var other = Shield();
            other.ValidLocations = EquipMask.HeadWear;
            Assert.IsTrue(knight.TryAddToInventory(other));

            Assert.AreEqual(2, knight.WieldInventoryArms());
            CollectionAssert.AreEqual(new[] { other.Guid }, knight.Inventory.Keys.ToArray(), "only melee weapons and shields are touched");
        }

        [TestMethod]
        public void PlaceKnight_WieldsHisArms_BeforeHeEntersTheWorld()
        {
            Has(Body("private void PlaceKnight(DriftDefenseSession s)"), @"c\.WieldInventoryArms\(\).*ThreadDefenseHold\.PreparePillar\(.*c\.EnterWorld\(\)",
                "the sword and shield are in his hands when he is first seen");
        }

        // ---- the 5 m reach and the 6 m/s balls, from the shipped content -----------------------------------------------

        private static DriftTierDef Shipped(string id)
        {
            var dir = Path.GetDirectoryName(PooledLootSourceText.ReadPath("Content/drift-tiers/summoning.json"));
            var tier = DriftTierStore.ParseFile(id + ".json", File.ReadAllText(Path.Combine(dir, id + ".json")), out var refusal);

            Assert.IsNotNull(tier, refusal);
            return tier;
        }

        [TestMethod]
        public void ShippedSummoning_KnightReachIs5Metres_AndEverythingElseOfTheStrikeIsUnchanged()
        {
            var k = Shipped("summoning").DefenseDef.KnightStrike;

            Assert.IsNotNull(k);
            Assert.AreEqual(5.0, k.Range, "his sword's reach");
            Assert.AreEqual((3.0, 0.05, 0.01), (k.IntervalSeconds, k.DamageFraction, k.BossDamageFraction), "the numbers are the owner's 2026-12-03 ones");
            Assert.AreEqual(5.0, DriftKnightStrikeDef.DefaultRange, "the schema default is the same reach");
        }

        [TestMethod]
        public void PlanStrike_InTheRealArenaCell_StrikesWhatStandsWithin5Metres_AndNothingBeyond()
        {
            // DIAGNOSIS evidence: the strike was never broken, only unseen. At the real arena cell (0x72C9001D, Patriarch's Valley, outdoors) the
            // runner's own PlanStrike picks a creature 3 m away with the shipped reach, sizes the fixed hit from its health, and leaves
            // one 6 m away alone.
            var def = Shipped("summoning").DefenseDef.KnightStrike;
            var knight = NewKnight(0);
            var near = NewTarget();                       // 3 m east
            var far = NewTarget();
            far.Location = new Position(0x72C9001D, 101.9f, 98.9f, 79.75f, 0f, 0f, 0f, 1f, 0);   // 6 m east

            Assert.IsFalse(knight.Location.Indoors, "the arena cell is outdoors, so the distance is real, not NaN");

            var order = DriftDefenseRunner.PlanStrike(def, knight, new List<DriftSpawnedCreature> { new DriftSpawnedCreature(near, DriftSpawnKind.Trash, true), new DriftSpawnedCreature(far, DriftSpawnKind.Trash, false) });

            Assert.AreSame(near, order?.Target);
            Assert.AreEqual(DriftKnightStrike.DamageFor(def, DriftSpawnKind.Trash, near.Health.MaxValue), order.Damage);
            Assert.IsNull(DriftDefenseRunner.PlanStrike(def, knight, new List<DriftSpawnedCreature> { new DriftSpawnedCreature(far, DriftSpawnKind.Trash, false) }), "6 m is past his 5 m reach");
        }

        // ---- the swing the strike plays --------------------------------------------------------------------------------

        private static Creature NewKnight(uint motionTable)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Captain Tulmada" } },
                PropertiesDID = new Dictionary<PropertyDataId, uint> { { PropertyDataId.MotionTable, motionTable } },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000 },
                },
            };

            var c = new Creature(weenie, new ObjectGuid(nextGuid++));
            c.Location = new Position(0x72C9001D, 95.9f, 98.9f, 79.75f, 0f, 0f, 0f, 1f, 0);
            return c;
        }

        private static Creature NewTarget()
        {
            var t = NewKnight(0);
            t.Location = new Position(0x72C9001D, 98.9f, 98.9f, 79.75f, 0f, 0f, 0f, 1f, 0);
            return t;
        }

        private static readonly MotionCommand[] SwordShieldSwings =
            { MotionCommand.SlashHigh, MotionCommand.SlashMed, MotionCommand.SlashLow, MotionCommand.BackhandMed, MotionCommand.ThrustMed, MotionCommand.ThrustHigh };

        [TestMethod]
        public void SwingMotion_IsTheCommandInHisStance_FacingTheTarget_WithNoMovement()
        {
            var knight = NewKnight(0x09FFFFF2);
            var target = NewTarget();
            knight.CurrentMotionState = new Motion(MotionStance.SwordShieldCombat, MotionCommand.Ready);

            var motion = Creature.BuildDriftKnightSwingMotion(knight, MotionCommand.SlashMed, target);

            Assert.AreEqual(MotionStance.SwordShieldCombat, motion.Stance, "played in his sword-and-shield stance");
            Assert.AreEqual(MotionCommand.SlashMed, motion.MotionState.ForwardCommand);
            Assert.AreEqual(target.Guid, motion.TargetGuid, "the swing faces the target it is aimed at");
            Assert.AreEqual(Creature.DriftKnightSwingTurnSpeed, motion.MotionState.TurnSpeed);
            Assert.AreEqual(MovementType.Invalid, motion.MovementType, "an action motion, not a MoveTo or TurnTo");
            Assert.IsFalse(motion.MotionFlags.HasFlag(MotionFlags.StickToObject), "he never sticks to or follows the target");
            Assert.IsNull(motion.Position, "no destination: he does not step anywhere");
        }

        [TestMethod]
        public void PlayDriftKnightSwing_PicksASwordAndShieldSwing_ByTheRoll_AndTimesTheBlowInsideTheAnimation()
        {
            // A table id no dat has: the candidate list's first entry is the fallback, so the pick is the stance's best swing.
            var knight = NewKnight(0x09FFFFF3);
            var target = NewTarget();
            knight.CurrentMotionState = new Motion(MotionStance.SwordShieldCombat, MotionCommand.Ready);

            var swing = knight.PlayDriftKnightSwing(target, 0);

            Assert.AreEqual(MotionStance.SwordShieldCombat, swing.Stance);
            CollectionAssert.Contains(SwordShieldSwings, swing.Command, "a slash, backhand or thrust: a sword's, not a fist's");
            Assert.IsTrue(swing.AnimSeconds > 0, "the animation has a length");
            Assert.IsTrue(swing.HitSeconds > 0 && swing.HitSeconds <= swing.AnimSeconds, "the blow connects inside the swing");
            Assert.IsNull(swing.Motion, "no landblock here, so nothing is broadcast");

            // A negative roll still lands on a valid index.
            Assert.IsTrue(SwordShieldSwings.Contains(knight.PlayDriftKnightSwing(target, int.MinValue).Command));

            // He did not move or turn on his own: the swing alone changes no position (the turn is Creature.Rotate's, before it).
            Assert.AreEqual((95.9f, 98.9f, 79.75f), (knight.Location.PositionX, knight.Location.PositionY, knight.Location.PositionZ));
        }

        [TestMethod]
        public void SwingCandidates_ForTheSwordAndShieldStance_AreTheSwordSwings_AndAStaffOrFistStanceHasItsOwn()
        {
            CollectionAssert.AreEqual(SwordShieldSwings, WorldEventHoldRules.DefendSwingCandidates(MotionStance.SwordShieldCombat).ToArray());
            Assert.IsFalse(WorldEventHoldRules.DefendSwingCandidates(MotionStance.HandCombat).Contains(MotionCommand.SlashHigh), "control: the fist stance is not a sword's");
        }

        [TestMethod]
        public void EndDriftKnightSwing_ReturnsHimToReady_OnlyWhileTheSwingIsStillHisMotion()
        {
            var knight = NewKnight(0x09FFFFF4);
            knight.CurrentMotionState = new Motion(MotionStance.SwordShieldCombat, MotionCommand.Ready);
            var swing = Creature.BuildDriftKnightSwingMotion(knight, MotionCommand.SlashHigh, NewTarget());

            knight.CurrentMotionState = swing;
            knight.EndDriftKnightSwing(swing);
            Assert.AreEqual((MotionStance.SwordShieldCombat, MotionCommand.Ready), (knight.CurrentMotionState.Stance, knight.CurrentMotionState.MotionState.ForwardCommand), "back to Ready, same stance");

            var next = Creature.BuildDriftKnightSwingMotion(knight, MotionCommand.ThrustMed, NewTarget());
            knight.CurrentMotionState = next;
            knight.EndDriftKnightSwing(swing);
            Assert.AreSame(next, knight.CurrentMotionState, "a newer swing is not cut short by the older one's end");
        }

        // ---- the runner's wiring (source pins, like the rest of the strike) -----------------------------------------------

        private const string Runner = "Source/ACE.Server/DriftTiers/DriftDefenseRunner.cs";

        private static string Body(string signature) => PooledLootSourceText.MethodBody(PooledLootSourceText.Read(Runner), signature);

        private static void Has(string body, string pattern, string what) => Assert.IsTrue(Regex.IsMatch(body, pattern, RegexOptions.Singleline), what);

        [TestMethod]
        public void Strike_TurnsToTheTarget_ThenSwings_ThenLandsTheBlowWhenTheSwingConnects()
        {
            var body = Body("private static void Strike(DriftDefenseSession s, DriftKnightStrikeOrder order)");

            Has(body, @"new\s+ActionChain\(\s*knight\s*,.*knight\.Rotate\(\s*target\s*\).*AddDelaySeconds\(\s*turn\s*\).*knight\.PlayDriftKnightSwing\(\s*target\s*,.*LandStrike\(\s*s\s*,\s*order\s*,\s*played\.HitSeconds\s*\)",
                "on his own queue: turn (rotation only), wait the turn, swing at the target, land the blow at the swing's attack frame");
            Has(body, @"AddAction\(\s*knight\s*,.*if\s*\(\s*IsStopped\(\s*s\s*\)\s*\|\|\s*!IsStanding\(\s*knight\s*\)\s*\|\|\s*!IsStanding\(\s*target\s*\)\s*\)\s*return\s*;.*knight\.PlayDriftKnightSwing\(",
                "a stopped run never plays a cosmetic swing: the swing's own guard checks the run, the knight and the target");
            Has(body, @"knight\.EndDriftKnightSwing\(\s*played\.Motion\s*\)", "the swing ends back at Ready");
            Assert.IsFalse(Regex.IsMatch(body, @"MoveTo|MoveToObject|TurnTo\(|stick_to_object|StickToObject|AttackTarget\s*=|WakeUp|\.Attack\("), "he never chases, paths, sticks or takes a target of his own");
        }

        [TestMethod]
        public void LandStrike_RunsTheDeterministicDamageOnTheTargetsQueue_WithTheKnightAsTheSource()
        {
            var body = Body("private static void LandStrike(DriftDefenseSession s, DriftKnightStrikeOrder order, float delaySeconds)");

            Has(body, @"AddDelaySeconds\(\s*delaySeconds\s*\).*AddAction\(\s*target\s*,.*IsStanding\(\s*target\s*\).*IsStopped\(\s*s\s*\).*IsStanding\(\s*knight\s*\).*target\.TakeDamage\(\s*knight\s*,\s*KnightStrikeDamageType\s*,\s*order\.Damage\s*\)",
                "the hit runs on the target's own queue after the swing's delay, through TakeDamage, with the knight as the source and the planned (fixed) damage");
        }

        [TestMethod]
        public void PlaceKnight_PutsHimInMeleeStance_AfterHeEntersTheWorld()
        {
            var body = Body("private void PlaceKnight(DriftDefenseSession s)");

            Has(body, @"c\.EnterWorld\(\).*c\.SetCombatMode\(\s*CombatMode\.Melee\s*\).*knight\s*=\s*c\s*;", "melee stance (Sword+Shield with his wielded pair) once he is in the world, before he is published");
        }

        // ---- the real motion table (needs the client dat) ------------------------------------------------------------------

        private const uint HumanMotionTable = 0x09000001;

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void HumanMotionTable_HasSwordAndShieldSwings_AndTheKnightPicksOnlyAmongThem()
        {
            RequirePortalDat();

            var knight = NewKnight(HumanMotionTable);
            var target = NewTarget();
            knight.CurrentMotionState = new Motion(MotionStance.SwordShieldCombat, MotionCommand.Ready);

            var swings = knight.DriftKnightSwingMotions(MotionStance.SwordShieldCombat);

            Assert.IsTrue(swings.Length >= 3, $"the human table animates several sword+shield swings (found {string.Join(", ", swings)})");
            Assert.IsTrue(swings.All(c => SwordShieldSwings.Contains(c)), "only candidates");
            Assert.IsTrue(swings.Any(c => c == MotionCommand.SlashHigh || c == MotionCommand.SlashMed || c == MotionCommand.SlashLow), "at least one slash");

            for (var roll = 0; roll < 12; roll++)
            {
                var swing = knight.PlayDriftKnightSwing(target, roll);

                CollectionAssert.Contains(swings, swing.Command, $"roll {roll}");
                Assert.IsTrue(swing.AnimSeconds > 0.2f && swing.AnimSeconds < 5f, $"{swing.Command}: a real animation length ({swing.AnimSeconds} s)");
                Assert.IsTrue(swing.HitSeconds > 0 && swing.HitSeconds < swing.AnimSeconds, $"{swing.Command}: the blow lands inside the swing ({swing.HitSeconds} s of {swing.AnimSeconds} s)");
            }

            Assert.AreEqual(swings.Length, Enumerable.Range(0, swings.Length * 3).Select(r => knight.PlayDriftKnightSwing(target, r).Command).Distinct().Count(), "the roll reaches every swing");
        }

        private static readonly object initLock = new object();
        private static bool initialized;
        private static string skipReason;

        private static void RequirePortalDat()
        {
            lock (initLock)
            {
                if (!initialized)
                {
                    initialized = true;
                    skipReason = Initialize();
                }
            }

            if (skipReason != null)
                Assert.Inconclusive(skipReason);
        }

        private static string Initialize()
        {
            if (DatManager.PortalDat != null)
                return null;

            var candidates = new List<string>();
            var fromEnv = Environment.GetEnvironmentVariable("ACE_DAT_PATH");

            if (!string.IsNullOrWhiteSpace(fromEnv))
                candidates.Add(fromEnv);

            candidates.Add(@"C:\ACE\Dats\");
            candidates.Add(@"C:\Turbine\Asheron's Call\");

            var datDir = candidates.FirstOrDefault(c => File.Exists(Path.Combine(c, "client_portal.dat")));

            if (datDir == null)
                return $"Skipped: client_portal.dat not found in any of [{string.Join(", ", candidates)}]. Set ACE_DAT_PATH.";

            try
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                DatManager.Initialize(datDir, true, false);
            }
            catch (Exception ex)
            {
                return $"Skipped: DatManager.Initialize({datDir}) failed: {ex.Message}";
            }

            return DatManager.PortalDat == null ? $"Skipped: DatManager.Initialize({datDir}) did not produce a PortalDat." : null;
        }
    }
}
