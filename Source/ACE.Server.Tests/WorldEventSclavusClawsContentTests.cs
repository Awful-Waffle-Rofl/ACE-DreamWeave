using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Pins the second manual-only Christmas World Event boss, Sclavus Claws (wcids 1009273 boss, 1009274 main-hand Frost Nekode,
    /// 1009275 off-hand Frost Nekode; bosses.json "sclavus_claws"). Everything reads the committed files: no database and no landblock.
    /// The wield test builds a real Creature from the boss's own SQL rows and runs the engine's weapon selection on the two claws.
    /// </summary>
    [TestClass]
    public class WorldEventSclavusClawsContentTests
    {
        private const uint Boss = 1009273, Main = 1009274, Off = 1009275;

        // The ten rotation bosses (everything that is not manualOnly), in bosses.json order.
        private static readonly string[] RotationBosses =
        {
            "vhaleth", "pale_idol", "aurex", "red_reaping", "vessaryn", "ssethaun", "ghurrak", "black_draught", "violet_wake", "blackwing_eclipse"
        };

        private static uint nextGuid = 0x7F7C0000;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();

            DefaultPropertyManager.LoadDefaultProperties();
        }

        private static string ContentDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "Content");

                if (Directory.Exists(Path.Combine(candidate, "events", "axes")) && Directory.Exists(Path.Combine(candidate, "sql", "weenies")))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Inconclusive("Could not locate Content/ by walking up from the test assembly -- skipping.");
            return null;
        }

        private static string Sql(uint wcid)
        {
            var file = Directory.GetFiles(Path.Combine(ContentDir(), "sql", "weenies"), wcid + " *.sql").SingleOrDefault();

            Assert.IsNotNull(file, $"no weenie unit for wcid {wcid}");

            return File.ReadAllText(file);
        }

        private static string CodeOnly(string sql) => Regex.Replace(sql, @"/\*.*?\*/", "", RegexOptions.Singleline);

        private static string Section(string code, string table)
        {
            var m = Regex.Match(code, @"INSERT INTO `weenie_properties_" + table + @"`.*?;", RegexOptions.Singleline);
            return m.Success ? m.Value : "";
        }

        private static Dictionary<int, string> Rows(uint wcid, string table, string valuePattern)
        {
            var rows = new Dictionary<int, string>();

            foreach (Match m in Regex.Matches(Section(CodeOnly(Sql(wcid)), table), @"\(" + wcid + @",\s+(\d+),\s+(" + valuePattern + @")\s*\)"))
                rows[int.Parse(m.Groups[1].Value)] = m.Groups[2].Value;

            return rows;
        }

        private static Dictionary<int, int> Ints(uint wcid) => Rows(wcid, "int", "-?\\d+").ToDictionary(kv => kv.Key, kv => int.Parse(kv.Value));

        private static Dictionary<int, double> Floats(uint wcid) => Rows(wcid, "float", "-?[0-9.]+").ToDictionary(kv => kv.Key, kv => double.Parse(kv.Value, CultureInfo.InvariantCulture));

        private static Dictionary<int, bool> Bools(uint wcid) => Rows(wcid, "bool", "True|False").ToDictionary(kv => kv.Key, kv => kv.Value == "True");

        private static Weenie WeenieFromSql(uint wcid)
        {
            var type = int.Parse(Regex.Match(CodeOnly(Sql(wcid)), @"VALUES \(" + wcid + @", '[^']+', (\d+),").Groups[1].Value);
            var name = Regex.Match(Section(CodeOnly(Sql(wcid)), "string"), @"\(" + wcid + @",\s+1,\s+'([^']*)'").Groups[1].Value;

            return new Weenie
            {
                WeenieClassId = wcid,
                WeenieType = (WeenieType)type,
                PropertiesInt = Ints(wcid).ToDictionary(kv => (PropertyInt)kv.Key, kv => kv.Value),
                PropertiesBool = Bools(wcid).ToDictionary(kv => (PropertyBool)kv.Key, kv => kv.Value),
                PropertiesFloat = Floats(wcid).ToDictionary(kv => (PropertyFloat)kv.Key, kv => kv.Value),
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, name } },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } },
            };
        }

        // ---- the bosses.json row ------------------------------------------------------------------------------

        private static WorldEventAxisStore ShippedStore()
        {
            var axes = Path.Combine(ContentDir(), "events", "axes");

            return WorldEventAxisStore.Parse(null, File.ReadAllText(Path.Combine(axes, "families.json")), null,
                File.ReadAllText(Path.Combine(axes, "rewards.json")), null, File.ReadAllText(Path.Combine(axes, "bosses.json")));
        }

        [TestMethod]
        public void TheBossRow_IsManualOnly_WithTheChristmasMinionsAndReward()
        {
            var store = ShippedStore();

            CollectionAssert.AreEqual(Array.Empty<string>(), store.Diagnostics.ToArray());

            var boss = store.Bosses["sclavus_claws"];

            Assert.AreEqual(Boss, boss.NamedWcid);
            Assert.AreEqual("Sclavus Claws", boss.DisplayName);
            Assert.AreEqual("sclavus", boss.FamilyId, "the species Ssethaun is bound to; an auto-pick preference only");
            Assert.IsTrue(boss.ManualOnly, "the Christmas boss must never join the rotation");
            CollectionAssert.AreEqual(new[] { "snowman_winter", "snow_tusker" }, boss.MinionFamilyIds);
            Assert.AreEqual("christmas", boss.RewardId);
            Assert.AreEqual(3, boss.FailLines.Count);
            Assert.IsTrue(boss.FailLines.All(l => l.Length > 0 && l.Length <= 255 && !l.Contains('\u2013') && !l.Contains('\u2014')));
        }

        [TestMethod]
        public void TheRotation_AndTheHoldFinaleSizeInput_AreStillTheTenOriginalBosses()
        {
            // WorldEventHoldFinaleBoss.NamedBossHeight, WorldEventComposer's auto pick and WorldEventBattleWarlords all filter on
            // !ManualOnly (the Hold finale at WorldEventHoldFinaleBoss.cs:109), so what they see is exactly this set. A manual-only
            // boss that left the filter would change the shipped finale's size.
            var named = ShippedStore().Bosses.Values.Where(b => b.Kind == BossKind.Named).ToList();

            CollectionAssert.AreEquivalent(RotationBosses, named.Where(b => !b.ManualOnly).Select(b => b.Id).ToList());
            CollectionAssert.AreEquivalent(new[] { "gladwick_glumwick", "sclavus_claws" }, named.Where(b => b.ManualOnly).Select(b => b.Id).ToList());
        }

        // ---- the boss weenie ----------------------------------------------------------------------------------

        [TestMethod]
        public void TheBossWeenie_IsAnAttackableHostileMeleeBoss_OnTheBossStandard()
        {
            var sql = Sql(Boss);
            var code = CodeOnly(sql);
            var ints = Ints(Boss);
            var bools = Bools(Boss);

            StringAssert.Contains(code, "VALUES (1009273, 'ace1009273-sclavusclaws', 10,");
            StringAssert.Contains(sql, "-- @owner: world-events-christmas");
            StringAssert.Contains(sql, "-- @owns: wcid:1009273");
            StringAssert.Contains(sql, "-- @depends-on: weenies/1009274,weenies/1009275");

            Assert.IsTrue(bools[19], "Attackable");
            Assert.IsFalse(bools.ContainsKey(52) && bools[52], "not AiImmobile");
            Assert.IsFalse(ints.ContainsKey(67) && ints[67] != 0, "Tolerance must be absent or 0");
            Assert.AreEqual(0, ints.TryGetValue(134, out var pk) ? pk & (0x01 | 0x02 | 0x10) : 0, "PlayerKillerStatus must not be Protected, NPK or RubberGlue");
            Assert.AreEqual(26, ints[2], "CreatureType Sclavus");
            Assert.AreEqual(400, ints[25], "Level 400");
            Assert.AreEqual(3, ints[9043], "WorldEventRole 3 (named boss)");
            Assert.AreEqual(2, ints[40], "CombatMode Melee");
            Assert.AreEqual(263, ints[101], "AiAllowedCombatStyle: Unarmed, OneHanded, OneHandedAndShield, DualWield");
            Assert.AreNotEqual(0, ints[101] & (int)CombatStyle.DualWield, "the DualWield bit is what lets Monster_Inventory pick the off-hand claw");
            Assert.IsTrue(bools[65] && bools[66], "hollow damage: IgnoreMagicResist and IgnoreMagicArmor");
            Assert.IsTrue(bools[9028], "WorldEventCreature");
            Assert.IsTrue(bools[9038], "ScaleWieldedToBody: the claws are drawn at the body's scale");
            StringAssert.Matches(code, new Regex(@"\(1009273,\s+9010,\s+'sclavus'\)"), "WorldEventFamily");
            StringAssert.Matches(code, new Regex(@"\(1009273,\s+44,\s+0,\s+3,\s+0,\s+1100,"), "HeavyWeapons (the claws' skill) >= 1000");
            Assert.AreEqual(0.0, Floats(Boss)[3], 1e-9, "HealthRate 0: no regeneration, no heal loop");
            Assert.IsFalse(code.Contains("weenie_properties_spell_book"), "a melee boss carries no spell book");
            Assert.IsFalse(Regex.IsMatch(code, @"\(1009273,\s+(6|50),\s+True"), "no AiUsesMana / NeverFailCasting");
            Assert.IsFalse(Regex.IsMatch(code, @"\(1009273,\s+(31|33|34),\s+0,\s+3"), "no magic skills");
            Assert.IsFalse(Regex.IsMatch(Section(code, "create_list"), @"\(1009273,\s+9,"), "no death-treasure rows: the corpse is loot-free");
        }

        [TestMethod]
        public void TheBossLook_IsTheRetailSantaSclavusAsShipped_WithNoRecolourRows()
        {
            var code = CodeOnly(Sql(Boss));
            var dids = Rows(Boss, "d_i_d", "0x[0-9A-F]+");

            Assert.AreEqual("0x02001665", dids[1], "Setup: the Santa Sclavus body");
            Assert.AreEqual("0x09000068", dids[2], "MotionTable: has DualWieldCombat and the punch motions");
            Assert.AreEqual("0x30000019", dids[4], "CombatTable");
            Assert.AreEqual("0x04000C00", dids[6], "PaletteBase");
            Assert.AreEqual("0x1000010F", dids[7], "ClothingBase");
            Assert.AreEqual(14, Ints(Boss)[3], "PaletteTemplate 14");

            foreach (var table in new[] { "palette", "texture_map", "anim_part" })
                Assert.IsFalse(code.Contains($"weenie_properties_{table}`"), $"the retail look is the ClothingBase route alone: no {table} rows, no red recolour");
        }

        [TestMethod]
        public void TheBossSize_IsTheMedianBossHeight_FromTheDeclaredSetupHeightTimesTheScale()
        {
            // The one method for every boss: Setup.Height read from client_portal.dat times DefaultScale. Santa Sclavus's setup
            // 0x02001665 declares 1.79 m (read with ACE.DatLoader 2026-12-20; Ssethaun's setup 0x02001813 declares the same 1.79 and
            // his 6.3 gives the 11.28 m of the table). The ten shipped bosses' heights have the median (9.18 + 9.75) / 2.
            const double declaredHeight = 1.79;
            var scale = Floats(Boss)[39];
            var heights = new[] { 4.22, 6.15, 8.05, 8.36, 9.18, 9.75, 10.00, 10.76, 11.28, 11.35 };
            var median = (heights[4] + heights[5]) / 2.0;

            Assert.AreEqual(5.28, scale, 1e-9, "DefaultScale");
            Assert.AreEqual(median, declaredHeight * scale, 0.02, "the boss stands at the median named-boss height");
            Assert.AreEqual(9.45, declaredHeight * scale, 0.01);
            Assert.AreEqual(11.28, declaredHeight * Floats(1002624)[39], 0.01, "control: the method reproduces Ssethaun's shipped 11.28 m");
        }

        // ---- the claws ----------------------------------------------------------------------------------------

        [TestMethod]
        public void TheClaws_AreFrostNekodes_ThatHitForTheBossStandard_AndNeverDrop()
        {
            foreach (var wcid in new[] { Main, Off })
            {
                var sql = Sql(wcid);
                var code = CodeOnly(sql);
                var ints = Ints(wcid);
                var floats = Floats(wcid);
                var dids = Rows(wcid, "d_i_d", "0x[0-9A-F]+");

                StringAssert.Contains(sql, "-- @owner: world-events-christmas");
                StringAssert.Contains(sql, $"-- @owns: wcid:{wcid}");
                StringAssert.Contains(code, $"VALUES ({wcid}, 'ace{wcid}-frostnekode");
                StringAssert.Contains(code, "', 6, '0001-01-01 00:00:00')");
                StringAssert.Contains(code, "'Frost Nekode'");

                Assert.AreEqual((int)DamageType.Cold, ints[45], $"{wcid}: DamageType Cold - the owner chose Frost nekodes");
                Assert.AreEqual(8, ints[45], $"{wcid}: Cold is 8");
                Assert.AreEqual(128, ints[18], $"{wcid}: UiEffects Frost");
                Assert.AreEqual(600, ints[44], $"{wcid}: Damage 600 x DamageMod 1.0, the boss hit");
                Assert.AreEqual(1.0, floats[63], 1e-9, $"{wcid}: DamageMod 1.0");
                Assert.AreEqual(0.2, floats[22], 1e-9, $"{wcid}: DamageVariance 0.2");
                Assert.AreEqual(-2, ints[33], $"{wcid}: Bonded Destroy, so WieldedTreasureToDrop never drops it");
                Assert.AreEqual(44, ints[48], $"{wcid}: WeaponSkill HeavyWeapons, the boss's 1100 skill");
                Assert.AreEqual(1, ints[1], $"{wcid}: ItemType MeleeWeapon");
                Assert.AreEqual(20, ints[3], $"{wcid}: the frost PaletteTemplate of donor 4198");
                Assert.AreEqual("0x02000616", dids[1], $"{wcid}: the Frost Nekode setup of donor 4198");
                Assert.AreEqual("0x10000174", dids[7], $"{wcid}: ClothingBase of donor 4198");
                Assert.AreEqual("0x04000BEF", dids[6], $"{wcid}: PaletteBase of donor 4198");
                Assert.IsFalse(ints.ContainsKey(19), $"{wcid}: no Value, so nothing makes it sellable or lootable");
            }
        }

        [TestMethod]
        public void TheTwoClaws_DifferOnlyInSlotAttackTypeAndTheOffhandFlag()
        {
            var main = Ints(Main);
            var off = Ints(Off);

            Assert.AreEqual((int)EquipMask.MeleeWeapon, main[9], "main hand: MeleeWeapon (1048576)");
            Assert.AreEqual(1048576, main[9]);
            Assert.AreEqual((int)EquipMask.Shield, off[9], "off hand: the Shield slot (2097152); a non-shield item there gives DualWieldCombat");
            Assert.AreEqual(2097152, off[9]);
            Assert.AreEqual((int)AttackType.Punch, main[47]);
            Assert.AreEqual(1, main[47], "main hand AttackType Punch");
            Assert.AreEqual((int)AttackType.OffhandPunch, off[47]);
            Assert.AreEqual(16, off[47], "off hand AttackType OffhandPunch");

            Assert.IsFalse(Bools(Main).ContainsKey(130), "the main hand has no AutowieldLeft: SelectWieldedWeapons picks the main hand among the items without it");
            Assert.IsTrue(Bools(Off)[130], "the off hand has AutowieldLeft: the only way Monster_Inventory.SelectWieldedWeapons reaches it");

            foreach (var key in main.Keys.Union(off.Keys).Where(k => k != 9 && k != 47))
                Assert.AreEqual(main[key], off[key], $"PropertyInt {key} differs between the claws");

            var mainFloats = Floats(Main);
            var offFloats = Floats(Off);

            CollectionAssert.AreEqual(mainFloats.OrderBy(kv => kv.Key).ToList(), offFloats.OrderBy(kv => kv.Key).ToList(), "float rows are identical");
        }

        [TestMethod]
        public void TheClawDamage_MatchesTheOtherWeaponWieldingBosses_AndTheModelledRateIsInsideTheirBand()
        {
            // Aurex's Dynamo Edge 1002669 and Vessaryn's Legate's Tachi 1002670 are the shipped melee bosses' weapons: 600 / 0.2 / 1.0.
            foreach (var other in new uint[] { 1002669, 1002670 })
            {
                Assert.AreEqual(Ints(other)[44], Ints(Main)[44], $"{other}: per-hit Damage");
                Assert.AreEqual(Floats(other)[22], Floats(Main)[22], 1e-9, $"{other}: DamageVariance");
                Assert.AreEqual(Floats(other)[63], Floats(Main)[63], 1e-9, $"{other}: DamageMod");
            }

            // The swing-rate model of the boss header (inputs read with ACE.DatLoader 2026-12-20, one strike a swing):
            //   cycle = animLength / (BaseAnimSpeed x dualWieldMod) + PowerupTime / 2, BaseAnimSpeed = 1 / (1 - Quickness/300 + WeaponTime/150).
            // Aurex: two-handed stance, mean maneuver 2.02 s, two strikes a swing, weapon time 0, PowerupTime 1.
            // Black Draught: unarmed, mean 1.53 s, 1.8 strikes, default weapon time 40, PowerupTime 1.
            // Vessaryn: sword and shield, mean 1.13 s, one strike, weapon time 35, PowerupTime 1.
            double Cycle(double len, double weaponTime, double dualMod, double powerup) => len / ((1.0 / (1.0 - 60.0 / 300.0 + weaponTime / 150.0)) * dualMod) + powerup / 2.0;

            var aurex = 2.0 / Cycle(2.02, 0, 1.0, 1.0);
            var blackDraught = 1.8 / Cycle(1.53, 40, 1.0, 1.0);
            var vessaryn = 1.0 / Cycle(1.13, 35, 1.0, 1.0);
            var claws = 1.0 / Cycle(0.867, Ints(Main)[49], 1.2, Floats(Boss)[34]);

            Assert.AreEqual(0.70, claws, 0.01, "modelled hits a second");
            Assert.IsTrue(claws < blackDraught && blackDraught < aurex, "control: the model orders the top bosses as the header says");
            Assert.IsTrue(claws > vessaryn, "above the weapon-wielding median");
            Assert.IsTrue(claws < blackDraught, $"the claws ({claws:F2} a second) stay below the second-fastest boss ({blackDraught:F2}), never at the top");
            Assert.AreEqual(1.5, Floats(Boss)[34], 1e-9, "PowerupTime 1.5 (as Ssethaun) is what holds the rate; 1.0 would put it at 0.85 a second");
        }

        // ---- the engine accepts the pair ------------------------------------------------------------------------

        private static Creature BossCreature()
        {
            var weenie = WeenieFromSql(Boss);

            // the create list resolves wcids through the world database, which a unit test does not have: the claws are added by hand
            return new Creature(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void TheBossWieldsBothClaws_InTheRightSlots_AndTakesTheDualWieldStance()
        {
            var boss = BossCreature();
            var main = new MeleeWeapon(WeenieFromSql(Main), new ObjectGuid(nextGuid++));
            var off = new MeleeWeapon(WeenieFromSql(Off), new ObjectGuid(nextGuid++));

            // the order the create list adds them is not the order the engine wields them in: shuffle both ways
            Assert.IsTrue(boss.TryAddToInventory(off));
            Assert.IsTrue(boss.TryAddToInventory(main));

            boss.EquipInventoryItems();

            Assert.AreEqual(Main, boss.GetEquippedMeleeWeapon(forceMainHand: true)?.WeenieClassId, "main hand");
            Assert.AreEqual(Off, boss.GetDualWieldWeapon()?.WeenieClassId, "off hand (the Shield slot)");
            Assert.AreEqual(MotionStance.DualWieldCombat, boss.GetCombatStance(), "the stance the boss swings in");
            Assert.AreEqual(0, boss.Inventory.Count, "both claws left the pack");

            Assert.AreEqual(DamageType.Cold, main.W_DamageType, "main hand deals Cold");
            Assert.AreEqual(DamageType.Cold, off.W_DamageType, "off hand deals Cold");
            Assert.AreEqual(AttackType.Punch, main.GetAttackType(MotionStance.DualWieldCombat, 0.5f, false), "the main-hand swing");
            Assert.AreEqual(AttackType.OffhandPunch, off.GetAttackType(MotionStance.DualWieldCombat, 0.5f, true), "the off-hand swing");

            foreach (var claw in new WorldObject[] { main, off })
            {
                var hit = claw.GetDamageMod(boss, claw);

                Assert.AreEqual(600f, hit.MaxDamage, 0.01f, "max hit");
                Assert.AreEqual(0.2f, hit.BaseDamage.Variance, 1e-6f, "variance");
                Assert.AreEqual(BondedStatus.Destroy, claw.Bonded, "Bonded Destroy");
            }
        }

        [TestMethod]
        public void WithoutAutowieldLeft_TheOffhandClawIsNeverWielded_SoTheFlagIsWhatMakesItDualWield()
        {
            // The control for the test above: the engine reaches the off hand only through AutowieldLeft. The retail Spectral Nekode
            // pair the recon copied has no such row.
            var boss = BossCreature();
            var mainWeenie = WeenieFromSql(Main);
            var offWeenie = WeenieFromSql(Off);

            offWeenie.PropertiesBool.Remove(PropertyBool.AutowieldLeft);

            Assert.IsTrue(boss.TryAddToInventory(new MeleeWeapon(offWeenie, new ObjectGuid(nextGuid++))));
            Assert.IsTrue(boss.TryAddToInventory(new MeleeWeapon(mainWeenie, new ObjectGuid(nextGuid++))));

            boss.EquipInventoryItems();

            var wielded = boss.EquippedObjects.Values.Count(e => e.WeenieClassId == Main || e.WeenieClassId == Off);

            Assert.AreEqual(1, wielded, "only one claw is wielded without AutowieldLeft");
        }

        [TestMethod]
        public void TheOffhandClawIsNotLeftUnarmedHeld_BecauseItsNameSaysNekode()
        {
            // Creature_Equipment.UsesLeftUnarmedHold: an unarmed off-hand weapon hangs at LeftUnarmed (a flipped hold) unless it is a
            // nekode, whose model is authored for LeftWeapon. The discriminator is the word in the name.
            var off = new MeleeWeapon(WeenieFromSql(Off), new ObjectGuid(nextGuid++));

            Assert.AreEqual(WeaponType.Unarmed, off.W_WeaponType, "an unarmed weapon, so the name is the only thing that decides");
            Assert.IsTrue(Creature.IsNekode(off), "the name carries 'nekode'");
            Assert.IsFalse(Creature.UsesLeftUnarmedHold(off), "so it is held at LeftWeapon, not the flipped LeftUnarmed hold");
        }

        // ---- the voice ----------------------------------------------------------------------------------------

        [TestMethod]
        public void TheBossVoice_IsAllWorldBroadcast_FitsTheChatLimit_AndTheDeathCarriesTheConvergentHint()
        {
            var code = Sql(Boss);   // raw: the category and action names live in the row comments

            var cats = Regex.Matches(code, @"VALUES \(1009273,\s+(\d+) /\* (\w+) \*/,\s+([0-9.]+), NULL, NULL, NULL, NULL, NULL, (\S+), (\S+)\);")
                .Select(m => (cat: m.Groups[2].Value, prob: double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                    min: m.Groups[4].Value, max: m.Groups[5].Value)).ToList();

            Assert.AreEqual(3, cats.Count(c => c.cat == "Death"));
            Assert.AreEqual(3, cats.Count(c => c.cat == "Generation"));
            Assert.AreEqual(3, cats.Count(c => c.cat == "Taunt"));
            Assert.AreEqual(3, cats.Count(c => c.cat == "KillTaunt"));
            Assert.AreEqual(7, cats.Count(c => c.cat == "WoundedTaunt"));

            Assert.AreEqual(0.03, cats.Where(c => c.cat == "Taunt").Max(c => c.prob), 1e-9, "Taunt totals about 0.03");

            foreach (var cat in new[] { "Death", "Generation", "KillTaunt" })
                Assert.AreEqual(1.0, cats.Where(c => c.cat == cat).Max(c => c.prob), 1e-9, $"{cat}: the last set is 1.0 so the category always fires once");

            foreach (var band in new[] { ("0.5", "0.75", 3), ("0.25", "0.5", 2), ("0", "0.25", 2) })
            {
                var probs = cats.Where(c => c.cat == "WoundedTaunt" && c.min == band.Item1 && c.max == band.Item2).Select(c => c.prob).ToList();

                Assert.AreEqual(band.Item3, probs.Count, $"band {band.Item1}-{band.Item2}");

                // EmoteManager.GetEmoteSet takes the lowest Probability above the roll: ascending cumulative values with the last at 1.0
                // give each set an equal slice, and a last set below 1.0 would leave that share of band crossings with no line at all.
                for (var i = 1; i < probs.Count; i++)
                    Assert.IsTrue(probs[i] > probs[i - 1], $"band {band.Item1}-{band.Item2}: probabilities must ascend ({string.Join(", ", probs)})");

                Assert.AreEqual(1.0, probs.Last(), 1e-9, $"band {band.Item1}-{band.Item2}: the last set is 1.0 so every crossing fires a line");
            }

            var actions = Regex.Matches(code, @"VALUES \(@parent_id,\s+0,\s+(\d+) /\* (\w+) \*/, 0, 0, NULL, '((?:[^']|'')*)'").ToList();

            Assert.AreEqual(cats.Count, actions.Count, "one action per emote set");

            foreach (Match a in actions)
            {
                Assert.AreEqual("WorldBroadcast", a.Groups[2].Value);

                var text = a.Groups[3].Value.Replace("''", "'").Replace("%tn", new string('X', 40));

                Assert.IsTrue(text.Length <= 255, $"{text.Length} chars: {text}");
                Assert.IsFalse(text.Contains('\u2013') || text.Contains('\u2014'), text);
            }

            Assert.IsTrue(actions.Count(a => a.Groups[3].Value.Contains("%tn")) >= 7, "most wounded and kill taunts name the player");

            // the leader-voice hint lives in the last Death set only (the plural "we" and the word "fold" are reserved for it)
            var deaths = actions.Where((a, i) => cats[i].cat == "Death").Select(a => a.Groups[3].Value).ToList();

            Assert.IsTrue(deaths[2].Contains("We will") && deaths[2].Contains("fold"), "the last Death set is the Convergent speaking through the boss");
            Assert.IsFalse(deaths.Take(2).Any(d => d.Contains("We ") || d.Contains("fold")), "the first two Death sets are the boss's own");
        }

        [TestMethod]
        public void EveryUnit_StaysInsideTheReservedChristmasBlock()
        {
            var row = File.ReadAllLines(Path.Combine(ContentDir(), "wcid-registry.d", "wcid-1009250.tsv")).Single(l => l.StartsWith("wcid\t"));
            var cols = row.Split('\t');

            Assert.AreEqual("1009250", cols[1]);
            Assert.AreEqual("1009279", cols[2]);
            StringAssert.Contains(row, "1009273-1009275");

            foreach (var wcid in new[] { Boss, Main, Off })
                Assert.IsTrue(wcid >= 1009250 && wcid <= 1009279, wcid.ToString());
        }
    }
}
