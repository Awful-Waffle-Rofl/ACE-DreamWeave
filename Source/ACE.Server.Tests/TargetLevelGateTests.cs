using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Command.Handlers;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.MonsterEffects;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Entity;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Drift Tier WP1, the centralized min-player-target-level gate (TargetLevelGate + Creature.MinPlayerTargetLevel).
    ///
    /// Driven for real wherever the harness can run the path: the pure rule; chokepoint A (the AttackTarget setter, the
    /// MinPlayerTargetLevel setter, WakeUp, ApplyTaunt, AlertMonster and the pet/monster retaliation paths); chokepoint B
    /// (CanDamage); chokepoint C (Player.TakeDamage, CombatPet.TakeDamage for a low owner's pet, and the monster-effect
    /// reactor dispatch). Paths that need a live world (GetAttackTargets reads ObjMaint, FindNextTarget, the monster tick,
    /// the Hold picks, a spell projectile's direct vital write, PetAlertMonster) have their decision extracted and tested,
    /// plus a comment-stripped source pin on the thin wiring. Players are bare (never constructed: the constructor needs the
    /// auth database), built as in PetKillCorpseOwnerNameTests.
    /// </summary>
    [TestClass]
    public class TargetLevelGateTests
    {
        private const int Gate = 250;

        private static uint nextGuid = 0x7F6A0000;
        private static uint nextWcid = 996300;
        private static uint nextPlayerGuid = 0x50000900;

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Guid>k__BackingField")]
        private static extern ref ObjectGuid GuidField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Biota>k__BackingField")]
        private static extern ref ACE.Entity.Models.Biota BiotaField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "BiotaDatabaseLock")]
        private static extern ref ReaderWriterLockSlim BiotaLockField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "Vitals")]
        private static extern ref Dictionary<PropertyAttribute2nd, CreatureVital> VitalsField(Creature creature);

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();
            DefaultPropertyManager.LoadDefaultProperties();

            // bare Players are created below; Player's static initializer needs seeding first (see the helper's remarks)
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();
        }

        // ---------------- fixtures ----------------

        private static Player BarePlayer(int level)
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            GuidField(player) = new ObjectGuid(nextPlayerGuid++);
            BiotaField(player) = new ACE.Entity.Models.Biota
            {
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Level" + level } },
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.Level, level } },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000, CurrentLevel = 1000 },
                },
            };
            BiotaLockField(player) = new ReaderWriterLockSlim();

            // a Health vital only, so Player.TakeDamage's IsDead check can run; nothing past the level gate is reachable
            VitalsField(player) = new Dictionary<PropertyAttribute2nd, CreatureVital>
            {
                [PropertyAttribute2nd.MaxHealth] = new CreatureVital(player, PropertyAttribute2nd.MaxHealth),
            };
            return player;
        }

        private static Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> Vitals() =>
            new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000 } };

        private static CombatPet Pet(Player owner)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.CombatPet,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Test Pet" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesAttribute2nd = Vitals(),
            };

            var pet = new CombatPet(weenie, new ObjectGuid(nextGuid++));
            pet.P_PetOwner = owner;
            return pet;
        }

        /// <summary>An idle monster (the state every wake path requires), optionally gated.</summary>
        private static Creature Monster(int minLevel = 0)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Drift Monster" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesAttribute2nd = Vitals(),
            };

            var c = new Creature(weenie, new ObjectGuid(nextGuid++));
            c.Location = new Position(0x00010064, 50.0f, 50.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0);
            c.MonsterState = Creature.State.Idle;
            c.MinPlayerTargetLevel = minLevel;
            return c;
        }

        private static GenericObject Projectile(WorldObject source)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Generic,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Test Arrow" } },
            };

            return new GenericObject(weenie, new ObjectGuid(nextGuid++)) { ProjectileSource = source };
        }

        // ---------------- the pure rule ----------------

        [TestMethod]
        public void RefusesLevel_BelowRefused_EqualAndAboveAllowed_ZeroOff_NullNeverRefused()
        {
            Assert.IsTrue(TargetLevelGate.RefusesLevel(250, 249));
            Assert.IsTrue(TargetLevelGate.RefusesLevel(250, 1));
            Assert.IsFalse(TargetLevelGate.RefusesLevel(250, 250), "a player AT the gate level is eligible");
            Assert.IsFalse(TargetLevelGate.RefusesLevel(250, 275));
            Assert.IsFalse(TargetLevelGate.RefusesLevel(0, 1), "minLevel 0 is off");
            Assert.IsFalse(TargetLevelGate.RefusesLevel(-5, 1), "a negative gate is off");
            Assert.IsFalse(TargetLevelGate.RefusesLevel(250, null), "a candidate with no answerable level is never refused");
        }

        [TestMethod]
        public void Refuses_Player_ByOwnLevel()
        {
            Assert.IsTrue(TargetLevelGate.Refuses(Gate, BarePlayer(249)));
            Assert.IsFalse(TargetLevelGate.Refuses(Gate, BarePlayer(250)));
            Assert.IsFalse(TargetLevelGate.Refuses(Gate, BarePlayer(400)));
            Assert.IsFalse(TargetLevelGate.Refuses(0, BarePlayer(1)), "minLevel 0 is off");
        }

        [TestMethod]
        public void Refuses_CombatPet_ByOwnersLevel()
        {
            Assert.IsTrue(TargetLevelGate.Refuses(Gate, Pet(BarePlayer(100))), "a low owner's pet is treated as its owner");
            Assert.IsFalse(TargetLevelGate.Refuses(Gate, Pet(BarePlayer(300))), "a high owner's pet is a valid target");
            Assert.IsFalse(TargetLevelGate.Refuses(Gate, Pet(null)), "an ownerless pet is not on the players' side");
            Assert.AreEqual(100, TargetLevelGate.AnswerableLevel(Pet(BarePlayer(100))));
        }

        [TestMethod]
        public void Refuses_NonPlayerCandidates_Never()
        {
            Assert.IsFalse(TargetLevelGate.Refuses(Gate, Monster()));
            Assert.IsFalse(TargetLevelGate.Refuses(Gate, null));
            Assert.IsNull(TargetLevelGate.AnswerableLevel(Monster()));
        }

        [TestMethod]
        public void GatedSource_IsTheCreatureOrTheProjectilesLauncher_OnlyWhenGated()
        {
            var gated = Monster(Gate);
            var ungated = Monster();

            Assert.AreSame(gated, TargetLevelGate.GatedSource(gated));
            Assert.AreSame(gated, TargetLevelGate.GatedSource(Projectile(gated)), "an arrow or spell answers to its launcher");
            Assert.IsNull(TargetLevelGate.GatedSource(ungated));
            Assert.IsNull(TargetLevelGate.GatedSource(Projectile(ungated)));
            Assert.IsNull(TargetLevelGate.GatedSource(null));

            Assert.IsTrue(TargetLevelGate.RefusesHit(Projectile(gated), BarePlayer(100)));
            Assert.IsFalse(TargetLevelGate.RefusesHit(Projectile(gated), BarePlayer(300)));
            Assert.IsFalse(TargetLevelGate.RefusesHit(Projectile(ungated), BarePlayer(100)));
        }

        // ---------------- chokepoint A: the AttackTarget setter ----------------

        [TestMethod]
        public void Setter_GatedCreature_RefusedWriteWithNoTarget_IsANoOp_AndSchedulesARetarget()
        {
            var monster = Monster(Gate);
            Assert.IsNull(monster.AttackTarget, "starts with no current target");
            monster.NextFindTarget = 999999.0;

            monster.AttackTarget = BarePlayer(100);

            Assert.IsNull(monster.AttackTarget, "a player below the gate is never written");
            Assert.AreEqual(0.0, monster.NextFindTarget, "a refused write schedules an immediate retarget");

            monster.AttackTarget = Pet(BarePlayer(100));
            Assert.IsNull(monster.AttackTarget, "a low owner's pet is never written");
        }

        [TestMethod]
        public void Setter_GatedCreature_RefusedWriteKeepsTheCurrentValidTarget()
        {
            var monster = Monster(Gate);
            var eligible = BarePlayer(300);

            monster.AttackTarget = eligible;
            monster.NextFindTarget = 999999.0;
            monster.AttackTarget = BarePlayer(10);

            Assert.AreSame(eligible, monster.AttackTarget, "an awake creature with a valid target keeps it");
            Assert.AreEqual(999999.0, monster.NextFindTarget,
                "a refused write that keeps a valid target leaves the retarget throttle alone (else a TopDamager pick of an " +
                "ineligible player reruns FindNextTarget every tick)");
        }

        [TestMethod]
        public void Setter_GatedCreature_EligibleTargetsStick()
        {
            var monster = Monster(Gate);

            var player = BarePlayer(250);
            monster.AttackTarget = player;
            Assert.AreSame(player, monster.AttackTarget);

            var pet = Pet(BarePlayer(300));
            monster.AttackTarget = pet;
            Assert.AreSame(pet, monster.AttackTarget);

            var other = Monster();
            monster.AttackTarget = other;
            Assert.AreSame(other, monster.AttackTarget);

            monster.AttackTarget = null;
            Assert.IsNull(monster.AttackTarget, "clearing is always allowed");
        }

        [TestMethod]
        public void Setter_UngatedCreature_IsAPlainAssignment()
        {
            var monster = Monster();
            monster.NextFindTarget = 42.0;
            var low = BarePlayer(1);

            monster.AttackTarget = low;

            Assert.AreSame(low, monster.AttackTarget);
            Assert.AreEqual(42.0, monster.NextFindTarget, "an ungated write touches nothing else");
        }

        [TestMethod]
        public void Census_AttackTargetIsAPropertyWithASingleBackingWrite()
        {
            Assert.IsNotNull(typeof(Creature).GetProperty("AttackTarget", BindingFlags.Public | BindingFlags.Instance), "AttackTarget must be a property");
            Assert.IsNull(typeof(Creature).GetField("AttackTarget", BindingFlags.Public | BindingFlags.Instance), "a public AttackTarget field would bypass the gate");

            var serverDir = FindServerSourceDir();
            var writes = new List<string>();
            var write = new Regex(@"\blevelGatedAttackTarget\s*=(?!=)");

            foreach (var file in Directory.EnumerateFiles(serverDir, "*.cs", SearchOption.AllDirectories))
            {
                var code = PooledLootSourceText.StripComments(File.ReadAllText(file).Replace("\r\n", "\n"));

                foreach (Match m in write.Matches(code))
                    writes.Add($"{Path.GetFileName(file)}@{m.Index}");
            }

            Assert.AreEqual(1, writes.Count, "the AttackTarget setter must be the only writer of its backing field: " + string.Join(", ", writes));
            StringAssert.StartsWith(writes[0], "Creature_TargetLevelGate.cs@");
        }

        private static string FindServerSourceDir()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "Source", "ACE.Server");

                if (Directory.Exists(candidate))
                    return candidate;
            }

            Assert.Fail("Could not find Source/ACE.Server by walking up from " + AppContext.BaseDirectory);
            return null;
        }

        // ---------------- MinPlayerTargetLevel on a live creature (the debug command's path) ----------------

        [TestMethod]
        public void RaisingTheGate_DropsARefusedTauntHold_AndFlagsTheCurrentTargetForTheTick()
        {
            var monster = Monster();
            var low = BarePlayer(100);
            monster.AttackTarget = low;
            monster.TauntTarget = low;
            monster.NextFindTarget = 999999.0;

            Assert.IsFalse(monster.LevelGateDropsCurrentTarget(), "ungated: nothing to drop");

            monster.MinPlayerTargetLevel = Gate;

            Assert.IsNull(monster.TauntTarget, "a refused taunt hold is dropped at once");
            Assert.AreEqual(0.0, monster.NextFindTarget, "a retarget is scheduled");
            Assert.IsTrue(monster.LevelGateDropsCurrentTarget(), "the tick backstop now drops the refused target");

            monster.MinPlayerTargetLevel = 0;
            Assert.IsFalse(monster.LevelGateDropsCurrentTarget(), "clearing the gate turns the backstop off");
        }

        [TestMethod]
        public void MinPlayerTargetLevel_NegativeReadsAsOff()
        {
            var monster = Monster();
            monster.MinPlayerTargetLevel = -10;
            Assert.AreEqual(0, monster.MinPlayerTargetLevel);
        }

        [TestMethod]
        public void TickBackstop_IsWiredIntoTheDeadOrLostTargetRetarget()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_Tick.cs"),
                "public void Monster_Tick(double currentUnixTime)");

            StringAssert.Matches(body, new Regex(@"\|\|\s*LevelGateDropsCurrentTarget\(\)\)\)\s*\{\s*FindNextTarget\(\);"));
        }

        // ---------------- wake + retaliation paths (setter + WakeUp) ----------------

        [TestMethod]
        public void WakeUp_GatedWithNoTarget_GoesAwakeAndRetargetsNextTick_WithoutEmotesOrAlert()
        {
            var monster = Monster(Gate);
            monster.NextFindTarget = 999999.0;

            // the shape every wake site uses: Player.OnAttackMonster, PetAlertMonster, PetOnAttackMonster, AlertMonster,
            // MonsterOnAttackMonster, the appraisal aggro, AlertFriendly's copy, the Gauntlet/Thread/Pinnacle wakes
            monster.AttackTarget = BarePlayer(100);
            monster.WakeUp();

            Assert.AreEqual(Creature.State.Awake, monster.MonsterState, "it never idles while being hit");
            Assert.IsTrue(monster.IsAwake);
            Assert.IsNull(monster.AttackTarget, "and never targets the ineligible attacker");
            Assert.AreEqual(0.0, monster.NextFindTarget, "the next tick looks for an eligible player or sends it home");
        }

        [TestMethod]
        public void PetOnAttackMonster_LowOwnersPet_WakesTheMonsterWithoutTargetingThePet()
        {
            var monster = Monster(Gate);
            var pet = Pet(BarePlayer(100));

            pet.PetOnAttackMonster(monster);

            Assert.AreEqual(Creature.State.Awake, monster.MonsterState);
            Assert.IsNull(monster.AttackTarget);
            Assert.AreEqual(0.0, monster.NextFindTarget);
        }

        [TestMethod]
        public void MonsterOnAttackMonster_LowOwnersPet_WakesTheMonsterWithoutTargetingThePet()
        {
            var monster = Monster(Gate);
            var pet = Pet(BarePlayer(100));

            pet.MonsterOnAttackMonster(monster);

            Assert.AreEqual(Creature.State.Awake, monster.MonsterState);
            Assert.IsNull(monster.AttackTarget);
        }

        [TestMethod]
        public void AlertMonster_IneligibleWalker_NeverWakesAGatedCreature()
        {
            var monster = Monster(Gate);

            Assert.IsFalse(BarePlayer(100).AlertMonster(monster), "a low player walking past is ignored");
            Assert.IsFalse(Pet(BarePlayer(100)).AlertMonster(monster), "so is a low owner's pet");
            Assert.AreEqual(Creature.State.Idle, monster.MonsterState);
        }

        [TestMethod]
        public void PetAlertMonster_IsGatedBeforeItWakes()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Pet_Monster.cs"),
                "private bool PetAlertMonster(Creature monster)");

            var gate = Regex.Match(body, @"if \(monster\.RefusesTarget\(this\)\)\s*return false;");
            var write = body.IndexOf("monster.AttackTarget = this;", StringComparison.Ordinal);

            Assert.IsTrue(gate.Success, "PetAlertMonster must refuse a low owner's pet");
            Assert.IsTrue(write > gate.Index, "the refusal must come before the wake");
        }

        [TestMethod]
        public void ApplyTaunt_RefusedTaunter_TakesNoHold()
        {
            var monster = Monster(Gate);
            monster.MonsterState = Creature.State.Awake;
            monster.IsAwake = true;

            Assert.IsFalse(monster.ApplyTaunt(Pet(BarePlayer(100)), 10.0), "a low owner's pet cannot taunt it");
            Assert.IsNull(monster.TauntTarget);

            Assert.IsFalse(monster.ApplyTaunt(BarePlayer(100), 10.0), "nor can a low player");
            Assert.IsNull(monster.TauntTarget);
            Assert.IsNull(monster.AttackTarget);
        }

        [TestMethod]
        public void ApplyTaunt_EligibleTaunter_StillHolds()
        {
            var monster = Monster(Gate);
            monster.MonsterState = Creature.State.Awake;
            monster.IsAwake = true;

            var taunter = BarePlayer(300);
            monster.AttackTarget = taunter; // already on it, so no new-enemy emote (no EmoteManager in this harness)

            Assert.IsTrue(monster.ApplyTaunt(taunter, 10.0));
            Assert.AreSame(taunter, monster.TauntTarget);
        }

        // ---------------- target choice: GetAttackTargets + FindNextTarget snap ----------------

        [TestMethod]
        public void RefusesTarget_IsTheCandidateFilter()
        {
            var gated = Monster(Gate);
            var ungated = Monster();

            Assert.IsTrue(gated.RefusesTarget(BarePlayer(249)));
            Assert.IsTrue(gated.RefusesTarget(Pet(BarePlayer(10))));
            Assert.IsFalse(gated.RefusesTarget(BarePlayer(250)));
            Assert.IsFalse(gated.RefusesTarget(Monster()));
            Assert.IsFalse(ungated.RefusesTarget(BarePlayer(1)));
        }

        [TestMethod]
        public void GetAttackTargets_FiltersRefusedCandidates()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_Awareness.cs"),
                "public List<Creature> GetAttackTargets()");

            var gate = Regex.Match(body, @"if \(RefusesTarget\(creature\)\) continue;");
            var add = body.IndexOf("visibleTargets.Add(creature);", StringComparison.Ordinal);

            Assert.IsTrue(gate.Success, "every candidate must pass the level gate");
            Assert.IsTrue(add > gate.Index);
        }

        [TestMethod]
        public void LevelGateNeedsSnap_TrueWhenTheTacticLeftATargetOutsideTheFilteredList()
        {
            var monster = Monster(Gate);
            var eligible = Monster();
            var visible = new List<Creature> { eligible };

            Assert.IsTrue(monster.LevelGateNeedsSnap(visible), "no target (a refused LastDamager write was a no-op): snap");

            monster.AttackTarget = eligible;
            Assert.IsFalse(monster.LevelGateNeedsSnap(visible), "a filtered target stays");

            var lost = Monster();
            monster.AttackTarget = lost;
            Assert.IsTrue(monster.LevelGateNeedsSnap(visible), "a Focused/None leftover outside the list is replaced");

            Assert.IsFalse(monster.LevelGateNeedsSnap(new List<Creature>()), "nothing to snap to: FindNextTarget already went home");
            Assert.IsFalse(Monster().LevelGateNeedsSnap(visible), "never for an ungated creature");
        }

        [TestMethod]
        public void FindNextTarget_SnapsAGatedPickToTheNearestEligibleCandidate()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_Awareness.cs"),
                "public virtual bool FindNextTarget()");

            StringAssert.Matches(body, new Regex(@"if \(LevelGateNeedsSnap\(visibleTargets\)\)\s*AttackTarget = BuildTargetDistance\(visibleTargets\)\[0\]\.Target;"));

            // the filtered list is the one every tactic reads
            StringAssert.Matches(body, new Regex(@"var visibleTargets = FilterOutdoorPerimeterTargets\(FilterTetheredTargets\(GetAttackTargets\(\)\)\);"));
        }

        [TestMethod]
        public void HoldEngine_EveryPickIsGated()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_WorldEventHold.cs");

            var ensure = PooledLootSourceText.MethodBody(src, "private bool EnsureHoldVisibleTarget(Creature target)");
            StringAssert.Matches(ensure, new Regex(@"^\{\s*if \(RefusesTarget\(target\)\)\s*return false;"), "the refusal is the first statement");

            StringAssert.Contains(PooledLootSourceText.MethodBody(src, "private Player NearestHoldWakePlayer()"), "|| RefusesTarget(p))");
            StringAssert.Contains(PooledLootSourceText.MethodBody(src, "private bool TrySelectHoldHunterTarget(WorldEventHoldTag tag)"), "|| RefusesTarget(healer))");
        }

        [TestMethod]
        public void CheckTargets_SkipsRefusedCandidatesBeforeTheNearestPick()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_Awareness.cs"),
                "public void CheckTargets_Inner()");

            var gate = Regex.Match(body, @"if \(RefusesTarget\(creature\)\)\s*continue;");
            var pick = body.IndexOf("closestTarget = creature;", StringComparison.Ordinal);

            Assert.IsTrue(gate.Success, "an ineligible nearest player must not hide a farther eligible one");
            Assert.IsTrue(pick > gate.Index, "the skip precedes the nearest pick");
        }

        // ---------------- strikes already in flight when the gate is raised ----------------

        [TestMethod]
        public void MonsterMelee_StrikeLandsNothingOnARefusedTarget()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_Melee.cs");

            var gate = Regex.Match(src, @"if \(AttackTarget == null \|\| IsDead \|\| target\.IsDead\) return;\s*if \(RefusesTarget\(target\)\) return;");
            var calc = src.IndexOf("DamageEvent.CalculateDamage(this, target, weapon, motionCommand", StringComparison.Ordinal);

            Assert.IsTrue(gate.Success, "the strike lambda refuses right after its null/dead return");
            Assert.IsTrue(calc > gate.Index, "before the damage, riders, Dirty Fighting and item procs");
        }

        [TestMethod]
        public void MonsterMissile_RefusedTargetTakesNoBranch_AndTheProjectileIsStillRemoved()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/ProjectileCollisionHelper.cs");

            // the refused shot's own branch is EMPTY and sits directly ahead of the monster-missile branch, so it wins for a
            // refused target and nothing from the damage branch runs
            var branch = Regex.Match(src, @"else if \(sourceCreature != null && \(sourceCreature\.RefusesTarget\(targetCreature\) \|\| TargetLevelGate\.RefusesMuleHit\(sourceCreature, targetCreature\)\)\)\s*\{\s*\}\s*else if \(sourceCreature != null\)\s*\{");
            var calc = src.IndexOf("DamageEvent.CalculateDamage(sourceCreature, targetCreature, worldObject", StringComparison.Ordinal);

            Assert.IsTrue(branch.Success, "a refused shot takes an empty branch ahead of the monster-missile branch");
            Assert.IsTrue(calc > branch.Index, "the gate precedes the damage calculation and its deferred riders");

            // a refused shot leaves damageEvent null, which the item-proc block requires, and falls to the removal tail
            StringAssert.Matches(src, new Regex(@"if \(damageEvent != null && damageEvent\.HasDamage && !reflectedProjectile\)"));
            StringAssert.Matches(src, new Regex(@"worldObject\.CurrentLandblock\?\.RemoveWorldObject\(worldObject\.Guid"));
        }

        [TestMethod]
        public void EnchantmentDotTick_IsGatedPerCaster()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Managers/EnchantmentManager.cs"),
                "public void ApplyDamageTick(List<PropertiesEnchantmentRegistry> enchantments, DamageType damageType, bool aetheria = false)");

            var gate = Regex.Match(body, @"if \(TargetLevelGate\.RefusesHit\(damager, creature\)\)\s*continue;");
            var resist = body.IndexOf("creature.GetResistanceMod(damageType, damager, null)", StringComparison.Ordinal);
            var damagerResolved = body.IndexOf("var damager = WorldObject.CurrentLandblock?.GetObject(enchantment.CasterObjectId);", StringComparison.Ordinal);

            Assert.IsTrue(gate.Success, "a gated caster's DoT contributes nothing to a refused victim");
            Assert.IsTrue(damagerResolved >= 0 && damagerResolved < gate.Index && gate.Index < resist, "judged per caster, before its contribution is computed");
        }

        // ---------------- chokepoint B: CanDamage ----------------

        [TestMethod]
        public void CanDamage_GatedCreature_RefusesLowPlayersAndLowOwnersPets()
        {
            var monster = Monster(Gate);

            Assert.IsFalse(monster.CanDamage(BarePlayer(100)), "a ring/blast/volley never lands on a low player");
            Assert.IsTrue(monster.CanDamage(BarePlayer(300)));
            Assert.IsFalse(monster.CanDamage(Pet(BarePlayer(100))), "nor on a low owner's pet");
            Assert.IsTrue(monster.CanDamage(Pet(BarePlayer(300))));

            Assert.IsTrue(Monster().CanDamage(BarePlayer(100)), "ungated: unchanged");
        }

        [TestMethod]
        public void SpellProjectile_ChecksCanDamageAndBackstopsTheDirectVitalWrite()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/SpellProjectile.cs");

            StringAssert.Matches(src, new Regex(@"if \(sourceCreature != null && !sourceCreature\.CanDamage\(creatureTarget\)\)\s*return;"));

            var body = PooledLootSourceText.MethodBody(src, "public void DamageTarget(Creature target, float damage, bool critical, bool critDefended, bool overpower)");
            var gate = Regex.Match(body, @"if \(TargetLevelGate\.RefusesHit\(ProjectileSource, target\)\)\s*return;");
            var write = body.IndexOf("UpdateVitalDelta", StringComparison.Ordinal);

            Assert.IsTrue(gate.Success, "DamageTarget writes vitals directly, so it needs its own backstop");
            Assert.IsTrue(write > gate.Index, "the backstop precedes every vital write");
        }

        // ---------------- chokepoint C: the damage intakes ----------------

        [TestMethod]
        public void PlayerTakeDamage_FromAGatedCreatureOrItsProjectile_IsRefused()
        {
            var monster = Monster(Gate);
            var low = BarePlayer(100);

            // a bare Player cannot take a real hit (no vitals, no session): reaching past the gate throws, so 0 here proves
            // the gate returned before SetCurrentAttacker and the damage pipeline ran
            Assert.AreEqual(0, low.TakeDamage(monster, DamageType.Slash, 500f, BodyPart.Chest));
            Assert.AreEqual(0, low.TakeDamage(Projectile(monster), DamageType.Pierce, 500f, BodyPart.Chest));
            Assert.AreEqual(1000u, low.Health.Current, "nothing was written");
        }

        [TestMethod]
        public void PlayerTakeDamage_DamageEventOverloadForwardsToTheGatedOne()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Combat.cs"),
                "public int TakeDamage(WorldObject source, DamageEvent damageEvent)");

            StringAssert.Matches(body, new Regex(@"^\{\s*return TakeDamage\(source, damageEvent\.DamageType,"));

            var gated = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Combat.cs"),
                "public int TakeDamage(WorldObject source, DamageType damageType, float _amount, BodyPart bodyPart,");
            StringAssert.Matches(gated, new Regex(@"if \(Invincible \|\| IsDead\) return 0;\s*if \(TargetLevelGate\.RefusesHit\(source, this\)\)\s*return 0;\s*(?:if \(source is FightingMule \|\| source\?\.ProjectileSource is FightingMule\) return 0;\s*)?if \(source is Creature creatureAttacker\)"),
                "the gate follows the Echo re-entry and the dead check (HuntersEchoWiringSourceScanTests pins those first), ahead of SetCurrentAttacker (only the Fighting Mules player backstop may sit between)");
        }

        [TestMethod]
        public void CombatPetTakeDamage_GatedSourceOnALowOwnersPet_LandsNothing()
        {
            var monster = Monster(Gate);
            var pet = Pet(BarePlayer(100));
            var before = pet.Health.Current;

            Assert.AreEqual(0u, pet.TakeDamage(monster, DamageType.Slash, 200f, false, IncomingDamageOrigin.DirectHit), "melee/reflect/riposte from a gated creature");
            Assert.AreEqual(0u, pet.TakeDamage(Projectile(monster), DamageType.Pierce, 200f), "its arrow");
            Assert.AreEqual(before, pet.Health.Current);
        }

        [TestMethod]
        public void CreatureTakeDamage_GatedSourceOnAMonster_StillLands_AndTheBaseIntakeStaysUngated()
        {
            var monster = Monster(Gate);
            var victim = Monster();
            var before = victim.Health.Current;

            var taken = victim.TakeDamage(monster, DamageType.Slash, 200f);

            Assert.AreEqual(200u, taken, "the gate is about players and their pets only");
            Assert.AreEqual(before - 200, victim.Health.Current);

            // a combat pet is the only non-player the gate can refuse, so the pet override carries it and the base intake every
            // monster hit runs stays exactly as it was
            var pet = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/CombatPet.cs"),
                "public override uint TakeDamage(WorldObject source, DamageType damageType, float amount,");
            StringAssert.Matches(pet, new Regex(@"^\{\s*if \(TargetLevelGate\.RefusesHit\(source, this\)\)\s*return 0;"), "the gate is the pet intake's first statement");
        }

        // ---------------- chokepoint C: monster-effect reactors ----------------

        [TestMethod]
        public void MonsterEffectAvoidance_RefusedAttacker_GetsNoReactor()
        {
            try
            {
                Assert.IsTrue(PropertyManager.ModifyBool("monster_effects_enabled", true));
                Assert.IsTrue(PropertyManager.ModifyDouble("monster_effect_avoidance_cap", 1.0));

                var defender = Monster(Gate);
                var recorder = new AvoidRecorder { AvoidChance = 1.0 };
                defender.AttachMonsterEffectsForTest(MonsterEffectSet.BuildFromHandlers((recorder, new MonsterEffectSpec(recorder.Kind, new Dictionary<string, string>()))));

                Assert.IsTrue(defender.RollMonsterEffectAvoidance(Pet(BarePlayer(100)), CombatType.Melee), "the avoid itself still happens");
                Assert.AreEqual(0, recorder.Avoided, "no riposte / reflect on=avoid / debuff on=avoid answers a refused attacker");

                Assert.IsTrue(defender.RollMonsterEffectAvoidance(Pet(BarePlayer(300)), CombatType.Melee));
                Assert.AreEqual(1, recorder.Avoided, "an eligible attacker is answered as before");
            }
            finally
            {
                PropertyManager.ModifyBool("monster_effects_enabled",
                    DefaultPropertyManager.DefaultBooleanProperties["monster_effects_enabled"].Item);
                PropertyManager.ModifyDouble("monster_effect_avoidance_cap",
                    DefaultPropertyManager.DefaultDoubleProperties["monster_effect_avoidance_cap"].Item);
            }
        }

        private sealed class AvoidRecorder : IMonsterAvoidance
        {
            public string Kind => "testlevelgateavoid";

            public double AvoidChance;
            public int Avoided;

            public bool Validate(MonsterEffectSpec spec, out string error)
            {
                error = null;
                return true;
            }

            public double GetAvoidChance(Creature defender, Creature attacker, CombatType combatType, MonsterEffectSpec spec, ref MonsterEffectState state) => AvoidChance;

            public void OnAvoided(Creature defender, Creature attacker, MonsterEffectSpec spec, ref MonsterEffectState state) => Avoided++;
        }

        // ---------------- the debug command ----------------

        [TestMethod]
        public void Command_ParsesWholeNonNegativeLevels()
        {
            Assert.IsTrue(TargetLevelGateCommands.TryParseLevel("250", out var level));
            Assert.AreEqual(250, level);
            Assert.IsTrue(TargetLevelGateCommands.TryParseLevel("0", out level));
            Assert.AreEqual(0, level);
            Assert.IsFalse(TargetLevelGateCommands.TryParseLevel("-1", out _));
            Assert.IsFalse(TargetLevelGateCommands.TryParseLevel("abc", out _));
        }

        [TestMethod]
        public void Command_SetsTheStampItDescribes()
        {
            var monster = Monster();
            monster.MinPlayerTargetLevel = 250;
            StringAssert.Contains(TargetLevelGateCommands.Describe(monster), "below level 250");

            monster.MinPlayerTargetLevel = 0;
            StringAssert.Contains(TargetLevelGateCommands.Describe(monster), "no level gate");

            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Command/Handlers/TargetLevelGateCommands.cs"),
                "public static void HandleMinTargetLevel(Session session, params string[] parameters)");
            StringAssert.Contains(body, "creature.MinPlayerTargetLevel = level;");
        }
    }
}
