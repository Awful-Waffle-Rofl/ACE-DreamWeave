using System;
using System.Collections.Generic;

using ACE.DatLoader;
using ACE.DatLoader.Entity.AnimationHooks;
using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Entity.Actions;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// Fighting Mules, improvised melee (design rules 14 and 14a): a melee mule whose body cannot swing from a combat stance
    /// (a coffin, a rat in a stance its table lacks, a door) still fights, with a motion picked from its own motion table
    /// (<see cref="MuleImprovisedAttack"/>), and EVERY melee mule swings from a sticky reach of <see cref="StickyMeleeRange"/>.
    ///
    /// Everything here is an override of a creature virtual whose default is the stock monster behaviour, so a mule with no improvised
    /// plan (<see cref="ImprovisedPlan"/> null) behaves exactly as before, apart from the reach.
    /// </summary>
    public sealed partial class FightingMule
    {
        /// <summary>The reach, in metres, of every mule melee attack (design rule 14a). Stock monster melee is <see cref="Creature.MaxMeleeRange"/>, 0.75 m.</summary>
        public const float StickyMeleeRange = 4.0f;

        private MuleImprovisedAttack.Plan improvisedPlan;

        /// <summary>The improvised attack this mule swings with, or null when its body swings the stock way. Set once at summon.</summary>
        internal MuleImprovisedAttack.Plan ImprovisedPlan => improvisedPlan;

        /// <summary>True when this mule's form has no attack of its own and it strikes with an improvised one.</summary>
        public bool HasImprovisedAttack => improvisedPlan != null;

        /// <summary>Test seam: the improvised plan for a mule. Production: <see cref="ReadImprovisedPlan"/> (the worn motion table).</summary>
        internal static Func<FightingMule, MuleImprovisedAttack.Plan> ImprovisedPlanReader = ReadImprovisedPlan;

        internal static void ResetImprovisedSeams() => ImprovisedPlanReader = ReadImprovisedPlan;

        /// <summary>Computes the improvised plan, once, at summon. Only a pure Melee mule has one.</summary>
        internal void PlanImprovisedAttack() => improvisedPlan = Archetype == MuleArchetype.Melee ? ImprovisedPlanReader(this) : null;

        /// <summary>Test seam: sets the plan directly.</summary>
        internal void SetImprovisedPlan(MuleImprovisedAttack.Plan plan) => improvisedPlan = plan;

        /// <summary>
        /// The plan read from the WORN motion table (a stand-in form wears the stand-in's) and the combat table the mule actually has (a
        /// stand-in has none: MuleFormBody removes the donor's), in the stance the mule fights in. Null when the stock path can swing. A mule
        /// with no motion table id gets the timed strike (<see cref="ReadPlan"/>), so the stock path never logs an error on every swing; null
        /// only when no dats are loaded (a unit test host), which leaves the stock path untouched.
        /// </summary>
        private static MuleImprovisedAttack.Plan ReadImprovisedPlan(FightingMule mule)
        {
            if (DatManager.PortalDat == null)
                return null;

            return ReadImprovisedPlan(mule, id => DatManager.PortalDat.ReadFromDat<MotionTable>(id), id => DatManager.PortalDat.ReadFromDat<CombatManeuverTable>(id));
        }

        /// <summary>The ids a mule WEARS (its own motion table and combat table, never the donor weenie's) fed to <see cref="ReadPlan"/>, with the table reads supplied.</summary>
        internal static MuleImprovisedAttack.Plan ReadImprovisedPlan(FightingMule mule, Func<uint, MotionTable> readMotion, Func<uint, CombatManeuverTable> readCombat,
            MuleImprovisedAttack.LengthOf lengthOf = null, MuleImprovisedAttack.HasAttackHook hasAttackHook = null) =>
            ReadPlan(mule.MotionTableId, mule.CombatTableDID ?? 0, mule.GetCombatStance(), readMotion, readCombat, lengthOf, hasAttackHook);

        /// <summary>
        /// The pure body of <see cref="ReadImprovisedPlan"/>: the plan for a form that wears <paramref name="motionTableId"/> and has
        /// <paramref name="combatTableId"/> (0 for none, as a stand-in has) when it fights in <paramref name="stance"/>. The ids are the
        /// WORN form's, never the donor's own. A motion table id of 0 means the form has no motion at all, and gets the timed strike.
        /// <paramref name="lengthOf"/> and <paramref name="hasAttackHook"/> default to the live animation reads.
        /// </summary>
        internal static MuleImprovisedAttack.Plan ReadPlan(uint motionTableId, uint combatTableId, MotionStance stance, Func<uint, MotionTable> readMotion,
            Func<uint, CombatManeuverTable> readCombat, MuleImprovisedAttack.LengthOf lengthOf = null, MuleImprovisedAttack.HasAttackHook hasAttackHook = null)
        {
            if (motionTableId == 0)
                return MuleImprovisedAttack.PlanFor(null, null, stance, _ => 0f, _ => false);

            var table = readMotion(motionTableId);
            var combat = combatTableId == 0 ? null : readCombat(combatTableId);

            return MuleImprovisedAttack.PlanFor(table, combat?.Stances?.Keys, stance, lengthOf ?? MuleImprovisedAttack.LiveLength(table), hasAttackHook ?? MuleImprovisedAttack.LiveHasAttackHook);
        }

        // ---- the reach (rule 14a) -----------------------------------------------------------------------------------------------

        /// <summary>The melee reach a mule of <paramref name="archetype"/> has: <see cref="StickyMeleeRange"/> for a melee fighter (never less than the stock reach), the stock reach for every other.</summary>
        internal static float StickyMeleeRangeFor(MuleArchetype? archetype, float stockRange) =>
            archetype?.FightsMelee() == true ? Math.Max(stockRange, StickyMeleeRange) : stockRange;

        public override float MeleeRange => StickyMeleeRangeFor(Archetype, base.MeleeRange);

        // ---- the improvised swing (rule 14) -------------------------------------------------------------------------------------------

        /// <summary>The plan's motion for an improvised mule. The stock maneuver (a combat table walk) is never asked: a form with no usable combat table would log an error on every swing.</summary>
        public override MotionCommand? GetCombatManeuver()
        {
            var plan = improvisedPlan;

            if (plan == null)
                return base.GetCombatManeuver();

            // the stock pick sets these; DamageEvent reads them
            AttackHeight = ACE.Entity.Enum.AttackHeight.Medium;
            AttackType = AttackType.Punch;

            return plan.Motion;
        }

        /// <summary>The stance a freshly summoned mule takes: its archetype's, except that an improvised strike which lives in the peaceful stance keeps it there (its table has no combat stance to enter).</summary>
        internal static CombatMode SummonStanceFor(MuleArchetype? archetype, MuleImprovisedAttack.Plan plan) =>
            plan?.StaysInPeace == true ? CombatMode.NonCombat : StanceFor(archetype);

        /// <summary>Test accessors for the two protected overrides.</summary>
        internal bool StaysInPeaceNow => StaysInPeace;

        internal bool TurnsByMotionNow => TurnsByMotion;

        /// <summary>A swing in the peaceful stance never pushes the mule into a combat stance it has no motions for.</summary>
        protected override bool StaysInPeace => improvisedPlan?.StaysInPeace == true;

        /// <summary>A form with no turn cycle in its fighting stance faces its target directly.</summary>
        protected override bool TurnsByMotion => improvisedPlan?.TurnsByMotion ?? true;

        /// <summary>A form that runs but has no turn cycle (the Shadowy Pillar) faces its target and still chases it; one that cannot run reaches only what comes within its sticky range.</summary>
        protected override bool ChasesWithoutTurning => improvisedPlan?.CanRun == true && !TurnsByMotion;

        internal bool ChasesWithoutTurningNow => ChasesWithoutTurning;

        /// <summary>
        /// Paces an improvised swing: see <see cref="ShapeImprovisedSwing"/>. The return motion is played by <see cref="BroadcastReturnMotion"/>
        /// once its delay has run.
        /// </summary>
        protected override void ShapeSwing(MotionCommand motionCommand, float animSpeed, ref float animLength, ref List<(float time, AttackHook attackHook)> attackFrames)
        {
            ShapeImprovisedSwing(improvisedPlan, animSpeed, ref animLength, ref attackFrames, (delay, back) =>
            {
                var chain = new ActionChain();
                chain.AddDelaySeconds(delay);
                chain.AddAction(this, () => BroadcastReturnMotion(back, animSpeed));
                chain.EnqueueChain();
            });
        }

        /// <summary>
        /// The pacing of an improvised swing (<see cref="MuleImprovisedAttack.ScheduleFor"/>): the hit lands at the end of a round trip's entry
        /// link and <paramref name="returnAfter"/> is asked to play the return motion after the hold; a timed strike waits its nominal length.
        /// The whole swing is the length the next attack waits for. A plan with no schedule of its own (an attack or action motion, or none)
        /// leaves the stock timing and attack hooks alone. True when the swing was reshaped.
        /// </summary>
        internal static bool ShapeImprovisedSwing(MuleImprovisedAttack.Plan plan, float animSpeed, ref float animLength, ref List<(float time, AttackHook attackHook)> attackFrames,
            Action<float, MotionCommand> returnAfter)
        {
            var schedule = MuleImprovisedAttack.ScheduleFor(plan, animSpeed);

            if (schedule == null)
                return false;

            var s = schedule.Value;

            animLength = s.Total;
            attackFrames = new List<(float time, AttackHook attackHook)> { (s.HitFraction, null) };

            if (s.HasReturn && plan.ReturnMotion != null)
                returnAfter(s.ReturnAt, plan.ReturnMotion.Value);

            return true;
        }

        /// <summary>Plays the way back (a closed lid) and records it as the mule's motion, so a player who arrives later sees the closed lid.</summary>
        internal void BroadcastReturnMotion(MotionCommand back, float animSpeed)
        {
            if (IsDead || IsDestroyed)
                return;

            var motion = new Motion(this, back, animSpeed);
            CurrentMotionState = motion;

            EnqueueBroadcastMotion(motion);
        }
    }
}
