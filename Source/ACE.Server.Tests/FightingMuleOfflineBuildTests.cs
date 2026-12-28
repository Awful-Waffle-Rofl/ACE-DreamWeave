using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// mule-tourney builds every mule through FightingMule.BuildOffline, the live summon's own stamp (FightingMule.StampForCombat) on an
    /// ownerless, out-of-world mule. These pin that a mule built that way is the SAME mule the live summon (InitAsCombatMule) makes for the
    /// same plan: stats, body parts, weapon, level-curve XP and the melee per-hit speed factor, asserted on the stamped values.
    /// </summary>
    [TestClass]
    public class FightingMuleOfflineBuildTests
    {
        private static uint nextGuid = 0x7E6F0000;

        [ClassInitialize]
        public static void Init(TestContext _) => FightingMuleTestKit.EnsureReady();

        [TestCleanup]
        public void Cleanup() => FightingMule.ResetSeams();

        private static FightingMule.SummonPlan PlanOf(MuleArchetype archetype, int level)
        {
            var weapon = archetype.FightsMelee() ? (uint?)MuleWeaponKit.WeaponWcid : null;

            return new FightingMule.SummonPlan
            {
                Shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), null, archetype, null, null, Array.Empty<int>(), weapon),
                Archetype = archetype,
                FormWcid = MuleWeaponKit.FormWcid,
                Level = level,
            };
        }

        private static FightingMule Live(FightingMule.SummonPlan plan)
        {
            var owner = FightingMuleTestKit.BarePlayer(9877);
            var mule = new FightingMule(plan.Shaped, new ObjectGuid(nextGuid++)) { P_PetOwner = owner };

            FightingMule.EnterWorldSeam = _ => false;
            mule.InitAsCombatMule(owner, plan.Archetype, plan.FormWcid, plan.Level);

            return mule;
        }

        private static string Snapshot(FightingMule mule)
        {
            var lines = new List<string>
            {
                $"archetype={mule.Archetype}", $"form={mule.FormWcid}", $"level={mule.Level} muleLevel={mule.MuleLevel}",
                $"hp={mule.Health.MaxValue}/{mule.Health.Current} stam={mule.Stamina.Current} mana={mule.Mana.Current}",
                $"casterPet={mule.IsCasterPet} hybridPet={mule.IsHybridPet} brain={mule.RunsCasterBrain} neverInitiates={mule.NeverInitiatesByDesign} captured={mule.CapturedWeapon?.WeenieClassId}/{ReferenceEquals(mule.CapturedWeapon, mule.GetEquippedMeleeWeapon(true))}",
                $"xp={mule.XpOverride} noCorpse={mule.NoCorpse} rot={mule.TimeToRot} lifespan={mule.Lifespan}",
            };

            foreach (var a in mule.Attributes.OrderBy(a => a.Key))
                lines.Add($"attr {a.Key}={a.Value.StartingValue}/{a.Value.Ranks}");

            foreach (var s in mule.Biota.PropertiesSkill.OrderBy(s => s.Key))
                lines.Add($"skill {s.Key}={s.Value.InitLevel}");

            foreach (var p in mule.Biota.PropertiesBodyPart.OrderBy(p => p.Key))
                lines.Add($"part {p.Key} {p.Value.DType} dval={p.Value.DVal} dvar={p.Value.DVar} armor={p.Value.BaseArmor}");

            foreach (var w in mule.EquippedObjects.Values.OrderBy(w => w.WeenieClassId))
            {
                lines.Add($"wield {w.WeenieClassId} damage={w.GetProperty(PropertyInt.Damage)} variance={w.GetProperty(PropertyFloat.DamageVariance)} " +
                    $"type={w.GetProperty(PropertyInt.DamageType)} value={w.GetProperty(PropertyInt.Value)} bonded={w.GetProperty(PropertyInt.Bonded)} skill={w.WeaponSkill} spells={w.Biota.PropertiesSpellBook?.Count ?? 0}");
            }

            return string.Join("\n", lines);
        }

        [TestMethod]
        public void An_offline_mule_equals_the_live_summons_mule_for_every_archetype_and_level()
        {
            using (new MuleWeaponKit())
            {
                // a form 40 percent slower than the reference cycle, so the melee per-hit factor is in play and is not the neutral 1.0
                FightingMule.AttackCycleOf = (_, _) => MuleAttackCycle.ReferenceCycle(80) * 1.4;

                foreach (var archetype in Enum.GetValues<MuleArchetype>())
                {
                    foreach (var level in new[] { 1, 20, 80, 150, 300 })
                    {
                        var plan = PlanOf(archetype, level);

                        var live = Live(plan);
                        var offline = FightingMule.BuildOffline(plan, new ObjectGuid(nextGuid++));

                        Assert.IsNotNull(offline, $"{archetype} L{level}: the plan builds a mule");
                        Assert.IsFalse(offline.IsDestroyed);
                        Assert.AreEqual(Snapshot(live), Snapshot(offline), $"{archetype} at level {level}");
                    }
                }
            }
        }

        [TestMethod]
        public void The_offline_mules_melee_hit_carries_the_attack_cycle_speed_factor()
        {
            using (new MuleWeaponKit())
            {
                var reference = MuleAttackCycle.ReferenceCycle(80);
                var row = MuleLevelCurve.Row(MuleArchetype.Melee, 80);

                FightingMule.AttackCycleOf = (_, _) => reference;
                var neutral = FightingMule.BuildOffline(PlanOf(MuleArchetype.Melee, 80), new ObjectGuid(nextGuid++));

                FightingMule.AttackCycleOf = (_, _) => reference * 1.4;
                var slow = FightingMule.BuildOffline(PlanOf(MuleArchetype.Melee, 80), new ObjectGuid(nextGuid++));

                Assert.AreEqual(row.DamageVal, neutral.Biota.PropertiesBodyPart.Values.Max(p => p.DVal), "a form at the reference cycle hits the curve's damage");
                Assert.AreEqual((int)Math.Round(row.DamageVal * 1.4, MidpointRounding.AwayFromZero), slow.Biota.PropertiesBodyPart.Values.Max(p => p.DVal), "a 40 percent slower form hits 40 percent harder");

                var weapon = slow.GetEquippedMeleeWeapon(true);
                Assert.IsNotNull(weapon, "the donor weapon is wielded and stamped");
                Assert.AreEqual((int)Math.Round(row.DamageVal * 1.4, MidpointRounding.AwayFromZero), weapon.GetProperty(PropertyInt.Damage));
            }
        }

        [TestMethod]
        public void An_offline_mule_has_no_owner_is_not_in_the_world_and_is_not_registered()
        {
            using (new MuleWeaponKit())
            {
                var mule = FightingMule.BuildOffline(PlanOf(MuleArchetype.Melee, 40), new ObjectGuid(nextGuid++));

                Assert.AreEqual(0u, mule.OwnerAccountId);
                Assert.IsNull(mule.P_PetOwner);
                Assert.IsNull(mule.CurrentLandblock);
                Assert.IsFalse(FightingMuleRegistry.Snapshot().Contains(mule), "never listed as a duel target");
                Assert.AreEqual(mule.Health.MaxValue, mule.Health.Current, "full health");
            }
        }

        [TestMethod]
        public void A_plan_that_builds_no_mule_gives_null_and_a_level_override_wins()
        {
            using (new MuleWeaponKit())
            {
                Assert.IsNull(FightingMule.BuildOffline(null, new ObjectGuid(nextGuid++)));
                Assert.IsNull(FightingMule.BuildOffline(new FightingMule.SummonPlan(), new ObjectGuid(nextGuid++)));

                FightingMule.AttackCycleOf = (_, _) => null;

                var mule = FightingMule.BuildOffline(PlanOf(MuleArchetype.Melee, 10), new ObjectGuid(nextGuid++), 90);

                Assert.AreEqual(90, mule.MuleLevel);
                Assert.AreEqual(MuleLevelCurve.Row(MuleArchetype.Melee, 90).MaxHealth, (int)mule.Health.MaxValue);
            }
        }

        [TestMethod]
        public void The_live_summon_and_the_offline_build_share_one_stamp()
        {
            var file = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs");

            var spawn = PooledLootSourceText.MethodBody(file, "internal bool InitAsCombatMule(Player owner, MuleArchetype? archetype, uint formWcid, int level, IReadOnlyList<PropertiesCreateList> wornRows = null)");
            var offline = PooledLootSourceText.MethodBody(file, "internal static FightingMule BuildOffline(SummonPlan plan, ObjectGuid guid, int? level = null)");

            Assert.IsTrue(Regex.IsMatch(spawn, @"StampForCombat\(archetype, formWcid, level, owner, wornRows\);"), "the live spawn stamps through StampForCombat");
            Assert.IsTrue(Regex.IsMatch(offline, @"\.StampForCombat\(plan\.Archetype, plan\.LookWcid, level \?\? plan\.Level, null, plan\.WornRows\);"), "the offline build stamps through the same method");

            // the stamp needs no session or world, and the owner's fields it writes sit behind the owner check
            var stamp = PooledLootSourceText.MethodBody(file, "internal void StampForCombat(MuleArchetype? archetype, uint formWcid, int level, Player owner = null, IReadOnlyList<PropertiesCreateList> wornRows = null)");
            Assert.IsFalse(Regex.IsMatch(stamp, @"EnterWorld|Session|Location"), "StampForCombat touches no world or session");
            Assert.IsTrue(Regex.IsMatch(stamp, @"if \(owner != null\)\s*\{\s*OwnerAccountId = owner\.Account"), "the owner's key, name and faction are written only for a live summon");
            Assert.IsTrue(Regex.IsMatch(stamp, @"MarkCasterPet\(false\);\s*else if \(archetype\?\.IsHybrid\(\) == true\)\s*MarkHybridPet\(\);\s*if \(owner != null\)[\s\S]*NoCorpse = true;[\s\S]*if \(owner != null\)\s*Faction1Bits = owner\.Faction1Bits;\s*(//[^\n]*\s*)*RestoreSavedBuffs\(\);"),
                "the writes keep their original order: caster or hybrid mark, owner key, corpse flags, faction, then the restore");

            // the hybrid mark and the melee weapon capture are in the shared stamp, never only in the live summon
            Assert.IsTrue(Regex.IsMatch(stamp, @"Volatile\.Write\(ref muleWeapon, Archetype\?\.FightsMelee\(\) == true \? GetEquippedMeleeWeapon\(true\) : null\);"), "the weapon capture covers MeleeCaster too");
            Assert.IsFalse(spawn.Contains("MarkHybridPet") || spawn.Contains("MarkCasterPet") || spawn.Contains("muleWeapon"), "InitAsCombatMule only stamps and places: no mark or capture of its own");
        }
    }
}
