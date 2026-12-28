using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.DatLoader.Entity;
using ACE.DatLoader.Entity.AnimationHooks;
using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, improvised melee and sticky reach (design rules 14 and 14a): the mule-side wiring of an improvised plan (the stance it
    /// stays in, whether it turns by motion, the motion it swings, how the swing is paced), the 4 m reach of every melee mule, and the engine
    /// hooks those overrides plug into. The picker itself is in MuleImprovisedAttackTests.
    /// </summary>
    [TestClass]
    public class FightingMuleImprovisedMeleeTests
    {
        private const uint Account = 9731;

        private const string Monster = "Source/ACE.Server/WorldObjects/";

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            ACE.Server.Managers.DefaultPropertyManager.LoadDefaultProperties();
        }

        // ResetSeams (every cleanup) puts the real plan reader back, which answers a plan whenever an earlier class left the client dats
        // loaded (DatManager.PortalDat != null): a mule with no plan must be seeded as having none for each test, not once per class
        [TestInitialize]
        public void NoImprovisedPlanUnlessATestInstallsOne() => FightingMule.ImprovisedPlanReader = _ => null;

        [TestCleanup]
        public void Cleanup() => FightingMule.ResetSeams();

        private static MuleImprovisedAttack.Plan CoffinPlan(bool turns = false) =>
            new MuleImprovisedAttack.Plan(MuleImprovisedAttack.PlanKind.RoundTrip, MotionStance.NonCombat, MotionCommand.On, MotionCommand.Off, 1.0f, 1.0f, turns);

        private static MuleImprovisedAttack.Plan HandAttackPlan() =>
            new MuleImprovisedAttack.Plan(MuleImprovisedAttack.PlanKind.CombatAction, MotionStance.HandCombat, MotionCommand.AttackMed1, null, 0.9f, 0f, true);

        /// <summary>
        /// A mule that has been through InitAsCombatMule (which stamps the archetype and reads the improvised plan), with the placement refused
        /// so no world is needed. The plan reader is whatever the test installed first; the default leaves a unit-test mule on the stock path.
        /// </summary>
        private static FightingMule MuleOf(MuleArchetype? archetype)
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = FightingMuleTestKit.MuleOf(owner, archetype);

            FightingMule.EnterWorldSeam = _ => false;
            mule.InitAsCombatMule(owner, archetype, FightingMule.DefaultFormWcid, 5);

            return mule;
        }

        // ---- the 4 m reach (rule 14a) ------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Every_melee_mule_reaches_four_metres_and_nothing_else_does()
        {
            Assert.AreEqual(4.0f, FightingMule.StickyMeleeRange);

            Assert.AreEqual(4.0f, MuleOf(MuleArchetype.Melee).MeleeRange);
            Assert.AreEqual(4.0f, MuleOf(MuleArchetype.MeleeCaster).MeleeRange, "the melee half of a hybrid swings from the same reach");

            foreach (var archetype in new MuleArchetype?[] { MuleArchetype.Missile, MuleArchetype.Caster, MuleArchetype.MissileCaster, null })
                Assert.AreEqual(Creature.MaxMeleeRange, MuleOf(archetype).MeleeRange, $"{archetype?.ToString() ?? "no archetype"} keeps the stock reach");
        }

        [TestMethod]
        public void A_wider_reach_than_four_metres_is_kept()
        {
            Assert.AreEqual(6.5f, FightingMule.StickyMeleeRangeFor(MuleArchetype.Melee, 6.5f));
            Assert.AreEqual(4.0f, FightingMule.StickyMeleeRangeFor(MuleArchetype.Melee, Creature.MaxMeleeRange));
            Assert.AreEqual(6.5f, FightingMule.StickyMeleeRangeFor(MuleArchetype.Caster, 6.5f));
        }

        [TestMethod]
        public void A_creature_that_is_not_a_mule_keeps_the_retail_reach()
        {
            var pet = FightingMuleTestKit.PetOf(FightingMuleTestKit.BarePlayer(Account));

            Assert.AreEqual(Creature.MaxMeleeRange, pet.MeleeRange);
        }

        // ---- the plan at summon ---------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Only_a_pure_Melee_mule_reads_a_plan_and_the_reader_decides_what_it_is()
        {
            var asked = 0;
            FightingMule.ImprovisedPlanReader = _ => { asked++; return CoffinPlan(); };

            var melee = MuleOf(MuleArchetype.Melee);
            Assert.IsTrue(melee.HasImprovisedAttack, "summoning reads the plan");
            Assert.AreEqual(1, asked);

            foreach (var archetype in new MuleArchetype?[] { MuleArchetype.Missile, MuleArchetype.Caster, MuleArchetype.MeleeCaster, MuleArchetype.MissileCaster, null })
            {
                var other = MuleOf(archetype);
                Assert.IsFalse(other.HasImprovisedAttack, $"{archetype?.ToString() ?? "no archetype"} has no improvised plan");
            }

            Assert.AreEqual(1, asked, "the reader is never asked for them");
        }

        [TestMethod]
        public void A_form_with_no_motion_table_gets_the_timed_strike_and_never_the_stock_path()
        {
            // no motion table id: the stock path would log an error on every swing (nothing to read a maneuver from), so the form strikes on a timer
            var plan = FightingMule.ReadPlan(0, 0, MotionStance.HandCombat, _ => throw new AssertFailedException("no table is read for id 0"), _ => throw new AssertFailedException("no combat table is read"));

            Assert.IsNotNull(plan);
            Assert.AreEqual(MuleImprovisedAttack.PlanKind.Timed, plan.Kind);
            Assert.IsTrue(plan.StaysInPeace);
            Assert.AreEqual(MotionCommand.Ready, plan.Motion);

            // the same with a combat table id the mule happens to carry: the id is not read either
            Assert.AreEqual(MuleImprovisedAttack.PlanKind.Timed,
                FightingMule.ReadPlan(0, 0x30000001, MotionStance.HandCombat, _ => null, _ => throw new AssertFailedException("a form with no motion has nothing to cross-check")).Kind);
        }

        [TestMethod]
        public void The_live_reader_returns_the_timed_plan_for_a_mule_with_no_motion_table_and_nothing_without_dats()
        {
            // a unit-test mule has no motion table. With no dats loaded (a bare test host) the live reader leaves the stock path alone; with dats it
            // is the timed strike, whichever other class in the run loaded them
            FightingMule.ResetSeams();      // this test is about the LIVE reader: put it back over the per-test no-plan seed

            var mule = MuleOf(MuleArchetype.Melee);

            if (ACE.DatLoader.DatManager.PortalDat == null)
            {
                Assert.IsFalse(mule.HasImprovisedAttack);
                Assert.IsFalse(mule.StaysInPeaceNow);
                Assert.IsTrue(mule.TurnsByMotionNow);
            }
            else
            {
                Assert.AreEqual(MuleImprovisedAttack.PlanKind.Timed, mule.ImprovisedPlan?.Kind);
            }
        }

        [TestMethod]
        public void Summoning_reads_the_plan_before_the_level_stamps_the_hits_and_the_stance_is_the_plans()
        {
            FightingMule.ImprovisedPlanReader = _ => CoffinPlan();

            var mule = MuleOf(MuleArchetype.Melee);

            Assert.IsTrue(mule.HasImprovisedAttack, "the plan was read although the placement refused");

            var init = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(Monster + "FightingMule.cs"), "internal bool InitAsCombatMule(");
            var stamp = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(Monster + "FightingMule.cs"), "internal void StampForCombat(");
            Assert.IsTrue(Regex.IsMatch(stamp, @"PlanImprovisedAttack\(\);[\s\S]*ApplyLevel\(level\);"), "the plan is read before ApplyLevel stamps the per-hit damage");
            Assert.IsTrue(Regex.IsMatch(init, @"SetCombatMode\(SummonStanceFor\(archetype, improvisedPlan\)\);"), "the summon stance is the plan's");
        }

        [TestMethod]
        public void A_strike_in_the_peaceful_stance_keeps_the_mule_in_peace_and_a_combat_one_takes_the_stance()
        {
            Assert.AreEqual(CombatMode.NonCombat, FightingMule.SummonStanceFor(MuleArchetype.Melee, CoffinPlan()));
            Assert.AreEqual(CombatMode.Melee, FightingMule.SummonStanceFor(MuleArchetype.Melee, HandAttackPlan()));
            Assert.AreEqual(CombatMode.Melee, FightingMule.SummonStanceFor(MuleArchetype.Melee, null), "no plan: the archetype's stance, as before");
            Assert.AreEqual(CombatMode.Magic, FightingMule.SummonStanceFor(MuleArchetype.Caster, null));
            Assert.AreEqual(CombatMode.NonCombat, FightingMule.SummonStanceFor(null, null));
        }

        // ---- the overrides ---------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_coffin_plan_stays_in_peace_faces_directly_and_swings_the_plans_motion()
        {
            var mule = MuleOf(MuleArchetype.Melee);
            mule.SetImprovisedPlan(CoffinPlan(turns: false));

            Assert.IsTrue(mule.StaysInPeaceNow);
            Assert.IsFalse(mule.TurnsByMotionNow);
            Assert.AreEqual(MotionCommand.On, mule.GetCombatManeuver(), "no combat table is consulted (a coffin has none)");
            Assert.AreEqual(AttackType.Punch, mule.AttackType);
            Assert.AreEqual(AttackHeight.Medium, mule.AttackHeight);
        }

        [TestMethod]
        public void A_combat_stance_plan_leaves_the_stance_alone_and_turns_by_motion_when_the_table_does()
        {
            var mule = MuleOf(MuleArchetype.Melee);
            mule.SetImprovisedPlan(HandAttackPlan());

            Assert.IsFalse(mule.StaysInPeaceNow);
            Assert.IsTrue(mule.TurnsByMotionNow);
            Assert.AreEqual(MotionCommand.AttackMed1, mule.GetCombatManeuver());
        }

        [TestMethod]
        public void A_mule_with_no_plan_behaves_as_the_stock_creature()
        {
            var mule = MuleOf(MuleArchetype.Melee);

            Assert.IsFalse(mule.StaysInPeaceNow);
            Assert.IsTrue(mule.TurnsByMotionNow);
            Assert.IsNull(mule.GetCombatManeuver(), "the stock maneuver, with no combat table, answers nothing");
        }

        // ---- the pacing --------------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_round_trip_swing_is_reshaped_and_asks_for_the_return_motion_after_the_hit()
        {
            var plan = CoffinPlan();
            var animLength = 0.5f;
            var frames = new List<(float time, AttackHook attackHook)> { (0.33f, null) };
            var returns = new List<(float After, MotionCommand Motion)>();

            var shaped = FightingMule.ShapeImprovisedSwing(plan, 1.0f, ref animLength, ref frames, (after, motion) => returns.Add((after, motion)));

            var schedule = MuleImprovisedAttack.ScheduleFor(plan, 1.0f).Value;

            Assert.IsTrue(shaped);
            Assert.AreEqual(schedule.Total, animLength, 1e-5f, "the next attack waits for the whole round trip");
            Assert.AreEqual(1, frames.Count);
            Assert.AreEqual(schedule.HitFraction, frames[0].time, 1e-5f, "the hit lands at the end of the entry");
            Assert.AreEqual(1, returns.Count, "the way back is played once");
            Assert.AreEqual(MotionCommand.Off, returns[0].Motion);
            Assert.AreEqual(schedule.ReturnAt, returns[0].After, 1e-5f);
            Assert.IsTrue(returns[0].After > frames[0].time * animLength, "the return follows the hit");
        }

        [TestMethod]
        public void A_timed_strike_is_paced_without_a_return_and_other_plans_keep_the_stock_timing()
        {
            var timed = new MuleImprovisedAttack.Plan(MuleImprovisedAttack.PlanKind.Timed, MotionStance.NonCombat, MotionCommand.Ready, null, 0f, 0f, false);
            var animLength = 0f;
            var frames = new List<(float time, AttackHook attackHook)> { (1.0f / 3.0f, null) };
            var returns = 0;

            Assert.IsTrue(FightingMule.ShapeImprovisedSwing(timed, 1.0f, ref animLength, ref frames, (a, m) => returns++));
            Assert.AreEqual(MuleImprovisedAttack.TimedStrikeSeconds, animLength, 1e-5f);
            Assert.AreEqual(0, returns, "a timed strike plays nothing after the hit");

            foreach (var plan in new[] { HandAttackPlan(), null })
            {
                animLength = 0.9f;
                var stock = new List<(float time, AttackHook attackHook)> { (0.5f, null) };
                var before = stock;

                Assert.IsFalse(FightingMule.ShapeImprovisedSwing(plan, 1.0f, ref animLength, ref stock, (a, m) => returns++));
                Assert.AreEqual(0.9f, animLength, "the stock length stands");
                Assert.AreSame(before, stock, "and the stock attack frames");
            }

            Assert.AreEqual(0, returns);
        }

        // ---- the status line ---------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void An_improvised_form_says_so_in_the_status_and_a_normal_one_does_not()
        {
            var improvised = MuleStatusText.Lines("Sarcophagus", 4, 100, false, 0, 0, 4, 0, 0, canFight: true, blockSeconds: 0, improvised: true);

            Assert.AreEqual(4, improvised.Count);
            Assert.AreEqual("Your mule's form has no attacks of its own, so it fights with an improvised strike.", improvised[3]);

            var normal = MuleStatusText.Lines("Lugian", 4, 100, false, 0, 0, 4, 0, 0, canFight: true, blockSeconds: 0);
            Assert.AreEqual(3, normal.Count);

            var cannot = MuleStatusText.Lines("Lugian", 4, 100, false, 0, 0, 4, 0, 0, canFight: false, blockSeconds: 0, improvised: true);
            Assert.AreEqual("Your mule's form has no attacks, so it cannot fight or earn XP.", cannot[3], "the old plumbing still says what it said");
            Assert.AreEqual(4, cannot.Count);
        }

        // ---- the engine hooks (secondary source pins) -----------------------------------------------------------------------------

        [TestMethod]
        public void The_engine_virtuals_the_mule_overrides_have_stock_defaults()
        {
            var reach = PooledLootSourceText.Read(Monster + "Creature_PinnacleReach.cs");
            Assert.IsTrue(Regex.IsMatch(reach, @"public virtual float MeleeRange\s*=>\s*MeleeRangeFor\(PinnacleMeleeReach\);"), "the stock reach is unchanged");

            var melee = PooledLootSourceText.Read(Monster + "Monster_Melee.cs");
            Assert.IsTrue(melee.Contains("public virtual MotionCommand? GetCombatManeuver()"));
            Assert.IsTrue(Regex.IsMatch(melee, @"protected virtual void ShapeSwing\([^{]*\{\s*\}"), "the stock swing shape does nothing");

            var navigation = PooledLootSourceText.Read(Monster + "Monster_Navigation.cs");
            Assert.IsTrue(Regex.IsMatch(navigation, @"protected virtual bool TurnsByMotion\s*=>\s*true;"));
            Assert.IsTrue(Regex.IsMatch(navigation, @"protected virtual bool StaysInPeace\s*=>\s*false;"));
        }

        [TestMethod]
        public void The_stock_creature_paths_call_the_hooks()
        {
            var melee = PooledLootSourceText.Read(Monster + "Monster_Melee.cs");

            Assert.IsTrue(Regex.IsMatch(PooledLootSourceText.MethodBody(melee, "public float MeleeAttack()"),
                @"Stance == MotionStance\.NonCombat && !StaysInPeace\)\s*DoAttackStance\(\);"), "the swing does not force an attack stance on a mule that stays in peace");

            Assert.IsTrue(Regex.IsMatch(PooledLootSourceText.MethodBody(melee, "public void DoSwingMotion("),
                @"EnqueueBroadcastMotion\(motion\);\s*ShapeSwing\(motionCommand, animSpeed, ref animLength, ref attackFrames\);"), "the swing shape runs after the motion is broadcast");

            var tick = PooledLootSourceText.Read(Monster + "Monster_Tick.cs");
            Assert.IsTrue(Regex.IsMatch(tick, @"if \(firstUpdate\)\s*\{\s*if \(CurrentMotionState\.Stance == MotionStance\.NonCombat && !StaysInPeace\)\s*DoAttackStance\(\);\s*if \(IsAnimating\)"),
                "the first tick does not force an attack stance either");

            var navigation = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(Monster + "Monster_Navigation.cs"), "public void StartTurn()");
            Assert.IsTrue(Regex.IsMatch(navigation, @"if \(\(turnTo && !PhysicsObj\.State\.HasFlag\(PhysicsState\.Gravity\)\) \|\| !TurnsByMotion\)\s*\{[\s\S]*?FaceTargetDirectly\(AttackTarget\);\s*IsTurning = false;\s*if \(turnTo \|\| !ChasesWithoutTurning"),
                "a form that cannot turn faces its target directly, for any attack type");
        }

        [TestMethod]
        public void The_mule_swings_through_the_plan_and_broadcasts_the_way_back()
        {
            var partial = PooledLootSourceText.Read(Monster + "FightingMule_ImprovisedMelee.cs");

            Assert.IsTrue(Regex.IsMatch(PooledLootSourceText.MethodBody(partial, "protected override void ShapeSwing("),
                @"ShapeImprovisedSwing\(improvisedPlan, animSpeed, ref animLength, ref attackFrames,[\s\S]*BroadcastReturnMotion\(back, animSpeed\)"), "the delayed return plays the way back");

            var broadcast = PooledLootSourceText.MethodBody(partial, "internal void BroadcastReturnMotion(");
            Assert.IsTrue(Regex.IsMatch(broadcast, @"CurrentMotionState = motion;\s*EnqueueBroadcastMotion\(motion\);"), "the way back is the mule's motion and is sent to the clients");

            var damage = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(Monster + "FightingMule_MeleeWeapon.cs"), "internal int MeleeHitDamage(");
            Assert.IsTrue(damage.Contains("!HasImprovisedAttack && loggedNoCycle.TryAdd"), "an improvised form's missing combat table is by design, not a warning");
        }

        // ---- ReadPlan: which ids the plan is read from (review S3) ----------------------------------------------------------------------

        private const uint CoffinMotion = 0x09000024;
        private const uint DonorOwnMotion = 0x09000F01;
        private const uint DonorOwnCombat = 0x30000F01;

        private static readonly uint HandReadyKey = (uint)MotionStance.HandCombat << 16 | ((uint)MotionCommand.Ready & 0xFFFFFF);

        /// <summary>A motion table with no combat links at all (a coffin) or one with a Ready link into HandCombat (a form that fights).</summary>
        private static MotionTable TableWith(bool handCombatReady)
        {
            var table = new MotionTable();

            if (handCombatReady)
                table.Links[HandReadyKey] = new Dictionary<uint, MotionData>();

            return table;
        }

        private static CombatManeuverTable CombatWithHand()
        {
            var table = new CombatManeuverTable { Stances = new Dictionary<MotionStance, CombatManeuverTable.AttackHeights>() };
            table.Stances[MotionStance.HandCombat] = new CombatManeuverTable.AttackHeights();
            return table;
        }

        private static readonly MuleImprovisedAttack.LengthOf OneSecond = _ => 1.0f;
        private static readonly MuleImprovisedAttack.HasAttackHook NoHook = _ => false;

        [TestMethod]
        public void A_coffin_shaped_table_gets_a_plan_and_a_table_that_can_swing_gets_none()
        {
            Func<uint, CombatManeuverTable> combat = _ => CombatWithHand();

            Assert.IsNotNull(FightingMule.ReadPlan(CoffinMotion, 0, MotionStance.HandCombat, _ => TableWith(false), combat, OneSecond, NoHook),
                "no HandCombat Ready link: the stock path cannot swing");

            Assert.IsNull(FightingMule.ReadPlan(DonorOwnMotion, DonorOwnCombat, MotionStance.HandCombat, _ => TableWith(true), combat, OneSecond, NoHook),
                "a Ready link and a combat table with the stance: the stock path swings");

            Assert.IsNotNull(FightingMule.ReadPlan(DonorOwnMotion, 0, MotionStance.HandCombat, _ => TableWith(true), combat, OneSecond, NoHook),
                "a table that could fight but a mule that has no combat table (a stand-in) cannot swing the stock way");

            Assert.IsNotNull(FightingMule.ReadPlan(DonorOwnMotion, DonorOwnCombat, MotionStance.HandCombat, _ => TableWith(true), _ => new CombatManeuverTable { Stances = new Dictionary<MotionStance, CombatManeuverTable.AttackHeights>() },
                OneSecond, NoHook), "a combat table without the stance");
        }

        /// <summary>
        /// The stand-in coffin's mule, built the way production builds it: the donor body cloned onto the mule (MuleFormBody drops the donor's
        /// combat table and wears the stand-in's motion table), then shaped. The donor's OWN tables could fight; the worn ones cannot.
        /// </summary>
        private static FightingMule StandInMule()
        {
            var donor = new ACE.Entity.Models.Weenie
            {
                WeenieClassId = MuleFormStandIn.DarkSarcophagusWcid,
                ClassName = "mysterioussarcophagus",
                WeenieType = WeenieType.Creature,
                PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.Attackable] = true },
                PropertiesDID = new Dictionary<PropertyDataId, uint>
                {
                    [PropertyDataId.Setup] = 0x02000F00,
                    [PropertyDataId.MotionTable] = DonorOwnMotion,
                    [PropertyDataId.CombatTable] = DonorOwnCombat,
                },
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = "Dark Sarcophagus" },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
            };

            var clone = MuleFormBody.CloneWithDonorBody(FightingMuleTestKit.MuleBase(), donor, 1.0f, _ => 0f);
            Assert.IsNotNull(clone, "the sarcophagus has a stand-in body");

            var shaped = FightingMuleWeenie.Shape(clone, donor, MuleArchetype.Melee, null, null, Array.Empty<int>());

            return FightingMuleTestKit.MuleFrom(FightingMuleTestKit.BarePlayer(Account), shaped);
        }

        [TestMethod]
        public void A_stand_in_mule_is_read_through_the_stand_in_tables_not_the_donors_own()
        {
            var mule = StandInMule();

            Assert.AreEqual(MuleFormStandIn.TryGet(MuleFormStandIn.DarkSarcophagusWcid, out var standIn) ? standIn.MotionTable : 0u, mule.MotionTableId, "the mule wears the stand-in's motion table");
            Assert.IsNull(mule.CombatTableDID, "and has no combat table");

            // the donor's own tables are the ones that could swing; the stand-in's coffin table cannot
            Func<uint, MotionTable> motion = id => id == DonorOwnMotion ? TableWith(true) : id == mule.MotionTableId ? TableWith(false) : throw new AssertFailedException($"unexpected motion table 0x{id:X8}");
            Func<uint, CombatManeuverTable> combat = id => id == DonorOwnCombat ? CombatWithHand() : throw new AssertFailedException($"unexpected combat table 0x{id:X8}");

            var plan = FightingMule.ReadImprovisedPlan(mule, motion, combat, OneSecond, NoHook);

            Assert.IsNotNull(plan, "a coffin cannot swing, so it improvises; reading the donor's own tables would hand it the stock path (null)");
        }

        [TestMethod]
        public void The_live_reader_feeds_the_mules_worn_ids_and_never_the_donors()
        {
            var partial = PooledLootSourceText.Read(Monster + "FightingMule_ImprovisedMelee.cs");

            Assert.IsTrue(Regex.IsMatch(partial, @"ReadPlan\(mule\.MotionTableId,\s*mule\.CombatTableDID \?\? 0,\s*mule\.GetCombatStance\(\),\s*readMotion, readCombat"), "the plan is read from the worn ids");
            Assert.IsTrue(Regex.IsMatch(partial, @"ReadImprovisedPlan\(FightingMule mule\)\s*\{\s*if \(DatManager\.PortalDat == null\)\s*return null;"), "no dats, nothing to read");
        }

        // ---- the body parts of an improvised mule (review S1) ----------------------------------------------------------------------------

        /// <summary>A donor like the 12 attackable weenies of the prod world whose every part authors DVal 0 (they fight with weapons or spells in the wild).</summary>
        private static ACE.Entity.Models.Weenie ZeroDamageDonor()
        {
            var donor = new ACE.Entity.Models.Weenie
            {
                WeenieClassId = 70017,
                ClassName = "zerodamagedonor",
                WeenieType = WeenieType.Creature,
                PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.Attackable] = true },
                PropertiesDID = new Dictionary<PropertyDataId, uint> { [PropertyDataId.Setup] = 0x02000F00 },
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = "Zero Donor" },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesBodyPart = new Dictionary<CombatBodyPart, ACE.Entity.Models.PropertiesBodyPart>
                {
                    [CombatBodyPart.Head] = FightingMuleTestKit.Part(0, 300),
                    [CombatBodyPart.Hand] = FightingMuleTestKit.Part(0, 310),
                    [CombatBodyPart.Foot] = FightingMuleTestKit.Part(0, 320),
                },
            };

            return donor;
        }

        private static FightingMule ZeroDamageMule(MuleArchetype archetype)
        {
            var donor = ZeroDamageDonor();
            var clone = MuleFormBody.CloneWithDonorBody(FightingMuleTestKit.MuleBase(), donor, 1.0f, _ => 1.0f);
            Assert.IsNotNull(clone);

            var shaped = FightingMuleWeenie.Shape(clone, donor, archetype, null, null, Array.Empty<int>());
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = FightingMuleTestKit.MuleFrom(owner, shaped);

            FightingMule.EnterWorldSeam = _ => false;
            mule.InitAsCombatMule(owner, archetype, FightingMule.DefaultFormWcid, 5);

            return mule;
        }

        [TestMethod]
        public void A_melee_mule_from_a_zero_damage_donor_has_a_curve_damage_part_after_ApplyLevel_and_its_hit_lands()
        {
            var mule = ZeroDamageMule(MuleArchetype.Melee);
            var parts = mule.Biota.PropertiesBodyPart;

            var damaging = new List<KeyValuePair<CombatBodyPart, ACE.Entity.Models.PropertiesBodyPart>>();
            foreach (var kvp in parts)
            {
                if (kvp.Value.DVal > 0)
                    damaging.Add(kvp);
            }

            Assert.AreEqual(1, damaging.Count, "exactly one part carries the curve's damage");
            Assert.AreEqual(CombatBodyPart.Hand, damaging[0].Key, "the donor's own Hand part took the base mule's damage");

            var hit = mule.GetAttackPart(MotionCommand.Ready, null);
            Assert.IsNotNull(hit.Value, "an attack part is found, so GetAttackPart does not warn on a swing");
            Assert.IsTrue(hit.Value.DVal > 0);

            var damage = mule.GetBaseDamage(hit.Value);
            Assert.IsTrue(damage.MaxDamage > 0, "a hit deals damage");
        }

        [TestMethod]
        public void A_caster_or_missile_mule_from_a_zero_damage_donor_is_left_alone()
        {
            foreach (var archetype in new[] { MuleArchetype.Caster, MuleArchetype.Missile })
            {
                var donor = ZeroDamageDonor();
                var clone = MuleFormBody.CloneWithDonorBody(FightingMuleTestKit.MuleBase(), donor, 1.0f, _ => 1.0f);
                var shaped = FightingMuleWeenie.Shape(clone, donor, archetype, null, null, Array.Empty<int>());

                foreach (var part in shaped.PropertiesBodyPart.Values)
                    Assert.AreEqual(0, part.DVal, $"{archetype} fights with its launcher or spells and gets no body damage");
            }
        }

        [TestMethod]
        public void The_graft_leaves_a_donor_that_already_deals_damage_and_a_breath_only_donor_correctly()
        {
            var baseParts = FightingMuleTestKit.MuleBase().PropertiesBodyPart;

            // a donor with a damaging part keeps its own parts exactly
            var own = new Dictionary<CombatBodyPart, ACE.Entity.Models.PropertiesBodyPart> { [CombatBodyPart.Foot] = FightingMuleTestKit.Part(77, 200) };
            var kept = FightingMuleWeenie.MeleeBodyParts(MuleArchetype.Melee, own, baseParts);
            Assert.AreEqual(1, kept.Count);
            Assert.AreEqual(77, kept[CombatBodyPart.Foot].DVal);

            // a Breath part never counts as a melee part, so a breath-only donor gets the graft
            var breath = new Dictionary<CombatBodyPart, ACE.Entity.Models.PropertiesBodyPart> { [CombatBodyPart.Breath] = FightingMuleTestKit.Part(99, 100) };
            var grafted = FightingMuleWeenie.MeleeBodyParts(MuleArchetype.Melee, breath, baseParts);
            Assert.AreEqual(150, grafted[CombatBodyPart.Hand].DVal, "a key the donor lacks gets a copy of the base part");
            Assert.AreNotSame(baseParts[CombatBodyPart.Hand], grafted[CombatBodyPart.Hand], "a copy, never the cached weenie's own part");
            Assert.AreEqual(150, baseParts[CombatBodyPart.Hand].DVal);

            // the donor's own part at the base part's key keeps its armour and takes the damage
            var zero = new Dictionary<CombatBodyPart, ACE.Entity.Models.PropertiesBodyPart> { [CombatBodyPart.Hand] = FightingMuleTestKit.Part(0, 310) };
            var armoured = FightingMuleWeenie.MeleeBodyParts(MuleArchetype.Melee, zero, baseParts);
            Assert.AreEqual(150, armoured[CombatBodyPart.Hand].DVal);
            Assert.AreEqual(310, armoured[CombatBodyPart.Hand].BaseArmor, "the donor's armour stays");
        }

        [TestMethod]
        public void A_grafted_part_wears_the_donors_maximum_armour_so_the_other_parts_keep_their_share()
        {
            // the crystalline wisp shape: no part at the base part's key (Hand), armour 110-140 all round
            var baseParts = FightingMuleTestKit.MuleBase().PropertiesBodyPart;
            Assert.AreEqual(450, baseParts[CombatBodyPart.Hand].BaseArmor, "the base part's own armour is the high one");

            var donor = new Dictionary<CombatBodyPart, ACE.Entity.Models.PropertiesBodyPart>
            {
                [CombatBodyPart.Head] = FightingMuleTestKit.Part(0, 110),
                [CombatBodyPart.Foot] = FightingMuleTestKit.Part(0, 140),
            };
            donor[CombatBodyPart.Head].ArmorVsSlash = 90;
            donor[CombatBodyPart.Foot].ArmorVsFire = 120;

            int Max(IDictionary<CombatBodyPart, ACE.Entity.Models.PropertiesBodyPart> p, Func<ACE.Entity.Models.PropertiesBodyPart, int> f) => System.Linq.Enumerable.Max(p.Values, f);

            var before = (Max(donor, x => x.BaseArmor), Max(donor, x => x.ArmorVsSlash), Max(donor, x => x.ArmorVsFire), Max(donor, x => x.ArmorVsBludgeon));

            var grafted = FightingMuleWeenie.MeleeBodyParts(MuleArchetype.Melee, donor, baseParts);

            Assert.AreEqual(3, grafted.Count);
            Assert.AreEqual(150, grafted[CombatBodyPart.Hand].DVal, "the damage comes from the base part");
            Assert.AreEqual(before, (Max(grafted, x => x.BaseArmor), Max(grafted, x => x.ArmorVsSlash), Max(grafted, x => x.ArmorVsFire), Max(grafted, x => x.ArmorVsBludgeon)),
                "the maximum armour across the parts is the donor's, as before the graft");
            Assert.AreEqual(140, grafted[CombatBodyPart.Hand].BaseArmor);
        }

        [TestMethod]
        public void A_negative_damage_part_of_a_melee_donor_is_zeroed_and_never_chosen_to_swing()
        {
            var baseParts = FightingMuleTestKit.MuleBase().PropertiesBodyPart;

            // the wisp: two parts at -30, nothing positive: zeroed, then the graft gives one real part
            var wisp = new Dictionary<CombatBodyPart, ACE.Entity.Models.PropertiesBodyPart>
            {
                [CombatBodyPart.Head] = FightingMuleTestKit.Part(-30, 110),
                [CombatBodyPart.Foot] = FightingMuleTestKit.Part(-30, 140),
            };

            var grafted = FightingMuleWeenie.MeleeBodyParts(MuleArchetype.Melee, wisp, baseParts);
            Assert.AreEqual(0, grafted[CombatBodyPart.Head].DVal);
            Assert.AreEqual(0, grafted[CombatBodyPart.Foot].DVal);
            Assert.AreEqual(1, System.Linq.Enumerable.Count(grafted.Values, p => p.DVal != 0), "exactly one part can swing");

            // a negative part beside a positive one is zeroed too, and the positive one is untouched
            var mixed = new Dictionary<CombatBodyPart, ACE.Entity.Models.PropertiesBodyPart>
            {
                [CombatBodyPart.Head] = FightingMuleTestKit.Part(-30, 110),
                [CombatBodyPart.Foot] = FightingMuleTestKit.Part(60, 140),
            };

            var kept = FightingMuleWeenie.MeleeBodyParts(MuleArchetype.Melee, mixed, baseParts);
            Assert.AreEqual(0, kept[CombatBodyPart.Head].DVal);
            Assert.AreEqual(60, kept[CombatBodyPart.Foot].DVal);
            Assert.AreEqual(2, kept.Count);

            // a caster's body is not a melee mule's: left exactly as authored
            var caster = new Dictionary<CombatBodyPart, ACE.Entity.Models.PropertiesBodyPart> { [CombatBodyPart.Head] = FightingMuleTestKit.Part(-30, 110) };
            Assert.AreEqual(-30, FightingMuleWeenie.MeleeBodyParts(MuleArchetype.Caster, caster, baseParts)[CombatBodyPart.Head].DVal);
        }

        // ---- N3: the improvised cycle feeds the damage factor --------------------------------------------------------------------------------

        [TestMethod]
        public void An_improvised_forms_cycle_is_its_own_swing_length_plus_half_the_powerup()
        {
            var roundTrip = new MuleImprovisedAttack.Plan(MuleImprovisedAttack.PlanKind.RoundTrip, MotionStance.NonCombat, MotionCommand.On, MotionCommand.Off, 1.0f, 1.0f, false);

            // entry 1.0 + hold 0.25 + return 1.0 at speed 1.0 = 2.25 s, plus half of a 1.0 s powerup pause
            Assert.AreEqual(2.75, MuleImprovisedAttack.CycleFor(roundTrip, 1.0f, 1.0).Value, 1e-6);

            // twice the speed halves the swing, not the pause
            Assert.AreEqual(1.125 + 0.5, MuleImprovisedAttack.CycleFor(roundTrip, 2.0f, 1.0).Value, 1e-6);

            var timed = new MuleImprovisedAttack.Plan(MuleImprovisedAttack.PlanKind.Timed, MotionStance.NonCombat, MotionCommand.Ready, null, 0f, 0f, true);
            Assert.AreEqual(MuleImprovisedAttack.TimedStrikeSeconds + 0.5, MuleImprovisedAttack.CycleFor(timed, 1.0f, 1.0).Value, 1e-6);

            var action = new MuleImprovisedAttack.Plan(MuleImprovisedAttack.PlanKind.PeacefulAction, MotionStance.NonCombat, MotionCommand.Twitch1, null, 2.0f, 0f, false);
            Assert.AreEqual(2.0 + 0.5, MuleImprovisedAttack.CycleFor(action, 1.0f, 1.0).Value, 1e-6);

            Assert.IsNull(MuleImprovisedAttack.CycleFor(null, 1.0f, 1.0));
            Assert.IsNull(MuleImprovisedAttack.CycleFor(roundTrip, 0f, 1.0));

            var zero = new MuleImprovisedAttack.Plan(MuleImprovisedAttack.PlanKind.PeacefulAction, MotionStance.NonCombat, MotionCommand.Twitch1, null, 0f, 0f, false);
            Assert.IsNull(MuleImprovisedAttack.CycleFor(zero, 1.0f, 1.0), "a swing with no length has no cycle to count: the factor stays 1.0");
        }

        [TestMethod]
        public void A_fast_twitch_form_is_scaled_down_and_a_slow_round_trip_form_is_scaled_up_by_the_live_cycle()
        {
            // the live cycle reader feeds MuleAttackCycle.Factor through MeleeHitDamage: not the seam, the real LiveAttackCycle
            var fast = new MuleImprovisedAttack.Plan(MuleImprovisedAttack.PlanKind.PeacefulAction, MotionStance.NonCombat, MotionCommand.Twitch1, null, 0.2f, 0f, false);
            var slow = CoffinPlan();

            FightingMule.ResetSeams();

            var mule = MuleOf(MuleArchetype.Melee);
            var row = default(MuleCurveRow) with { Level = 100, DamageVal = 100, Quickness = 100 };

            mule.SetImprovisedPlan(fast);
            var fastHit = mule.MeleeHitDamage(row);

            mule.SetImprovisedPlan(slow);
            var slowHit = mule.MeleeHitDamage(row);

            Assert.IsTrue(fastHit < 100, $"a 0.2 s twitch hits below the curve's figure ({fastHit})");
            Assert.IsTrue(slowHit > fastHit, $"a slow round trip hits harder per swing than a fast twitch ({slowHit} against {fastHit})");
            Assert.IsTrue(slowHit <= 200, "the factor stays under its ceiling");

            // the fast twitch earns its true factor (about 0.48 here): the old floor of 0.5 held it above the curve's damage per second
            var cycle = MuleImprovisedAttack.CycleFor(fast, Creature.BaseAnimSpeed(100, WorldObject.defaultSpeed), mule.PowerupTime ?? MuleAttackCycle.DefaultPowerupTime).Value;
            Assert.AreEqual((int)Math.Round(100 * cycle / MuleAttackCycle.ReferenceCycle(100), MidpointRounding.AwayFromZero), fastHit, "the hit follows the cycle, unclamped");
            Assert.IsTrue(fastHit < 50, $"below the old floor ({fastHit})");
        }

        [TestMethod]
        public void The_live_attack_cycle_asks_the_plan_before_the_combat_table()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(Monster + "FightingMule_MeleeWeapon.cs"), "private double? LiveAttackCycle(uint quickness)");

            Assert.IsTrue(Regex.IsMatch(body, @"if \(improvisedPlan != null\)\s*return MuleImprovisedAttack\.CycleFor\(improvisedPlan, BaseAnimSpeed\(quickness, defaultSpeed\), PowerupTime \?\? MuleAttackCycle\.DefaultPowerupTime\);[\s\S]*if \(motionId == 0 \|\| combatId == 0\)"),
                "an improvised form's cycle is the plan's, read before the combat table gate");
        }

        // ---- S2: a form that runs but cannot turn still chases ---------------------------------------------------------------------------------

        [TestMethod]
        public void A_form_that_runs_but_cannot_turn_chases_without_turning_and_nothing_else_does()
        {
            FightingMule.ResetSeams();

            var runner = new MuleImprovisedAttack.Plan(MuleImprovisedAttack.PlanKind.Timed, MotionStance.NonCombat, MotionCommand.Ready, null, 0f, 0f, turnsByMotion: false, canRun: true);
            var coffin = CoffinPlan(turns: false);
            var turner = new MuleImprovisedAttack.Plan(MuleImprovisedAttack.PlanKind.Timed, MotionStance.NonCombat, MotionCommand.Ready, null, 0f, 0f, turnsByMotion: true, canRun: true);

            var mule = MuleOf(MuleArchetype.Melee);

            mule.SetImprovisedPlan(runner);
            Assert.IsTrue(mule.ChasesWithoutTurningNow, "runs, cannot turn: faces and chases");

            mule.SetImprovisedPlan(coffin);
            Assert.IsFalse(mule.ChasesWithoutTurningNow, "cannot run: it reaches only what comes within its sticky range");

            mule.SetImprovisedPlan(turner);
            Assert.IsFalse(mule.ChasesWithoutTurningNow, "turns by motion: the stock turn-and-move path");

            mule.SetImprovisedPlan(null);
            Assert.IsFalse(mule.ChasesWithoutTurningNow, "a stock mule");
        }

        [TestMethod]
        public void StartTurn_falls_through_to_MoveTo_only_for_a_form_that_chases_without_turning_out_of_reach()
        {
            var navigation = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(Monster + "Monster_Navigation.cs"), "public void StartTurn()");

            Assert.IsTrue(Regex.IsMatch(navigation,
                @"FaceTargetDirectly\(AttackTarget\);\s*IsTurning = false;\s*if \(turnTo \|\| !ChasesWithoutTurning \|\| targetDist <= MaxRange\)\s*return;\s*\}\s*if \(turnTo\)\s*TurnTo\(AttackTarget\);\s*else\s*MoveTo\(AttackTarget, RunRate\);"),
                "an out-of-reach chaser continues to MoveTo; a ranged, in-reach or ordinary form returns after facing");

            Assert.IsTrue(Regex.IsMatch(PooledLootSourceText.Read(Monster + "Monster_Navigation.cs"), @"protected virtual bool ChasesWithoutTurning => false;"), "the stock default is no chase");
        }
    }
}
