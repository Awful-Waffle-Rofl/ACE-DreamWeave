using System;
using System.Collections.Generic;
using System.Linq;

using ACE.DatLoader;
using ACE.DatLoader.Entity;
using ACE.DatLoader.Entity.AnimationHooks;
using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// The improvised melee attack of a mule form that has no attack of its own (Fighting Mules design rule 14): no offensive spell, no
    /// launcher and no combat stance its body can swing from. Such a form still fights as Melee, and it strikes with a motion taken
    /// from its OWN motion table, generically, by a fixed preference (first valid wins):
    ///   1. <see cref="PlanKind.CombatAction"/>: an Attack* or SpecialAttack* action reachable from the combat stance's default substate,
    ///      one with an attack hook first;
    ///   2. <see cref="PlanKind.PeacefulAction"/>: any action of the peaceful stance (NonCombat) reachable from its default substate,
    ///      a Twitch* first;
    ///   3. <see cref="PlanKind.RoundTrip"/>: a state it can enter and leave, default D to X and back to D in the peaceful stance (a
    ///      coffin lid that opens and closes);
    ///   4. <see cref="PlanKind.Timed"/>: a timed strike with no motion of its own.
    /// A candidate whose animation length is not finite or not above zero (a table with a zero frame rate answers Infinity) is skipped
    /// and the next one is tried. There is no special case for any one form.
    ///
    /// Pure over a motion table and two measuring seams (a motion's length, whether a motion carries an attack hook), because both
    /// measurements read animation files: tests substitute them, the live wiring is <see cref="LiveLength"/> and <see cref="LiveHasAttackHook"/>.
    /// </summary>
    internal static class MuleImprovisedAttack
    {
        internal enum PlanKind
        {
            /// <summary>An Attack* or SpecialAttack* action of the combat stance.</summary>
            CombatAction,

            /// <summary>An action of the peaceful stance (Twitch* first).</summary>
            PeacefulAction,

            /// <summary>A state D -> X -> D of the peaceful stance: X is the strike, D the way back.</summary>
            RoundTrip,

            /// <summary>No usable motion: the hit lands on a timer.</summary>
            Timed,
        }

        /// <summary>The nominal length, in seconds, of a strike with no motion of its own.</summary>
        internal const float TimedStrikeSeconds = 1.5f;

        /// <summary>How long a round trip holds its strike (the lid stays open) before the return motion starts.</summary>
        internal const float RoundTripHoldSeconds = 0.25f;

        internal sealed class Plan
        {
            public Plan(PlanKind kind, MotionStance stance, MotionCommand motion, MotionCommand? returnMotion, float length, float returnLength, bool turnsByMotion, bool canRun = false)
            {
                Kind = kind;
                Stance = stance;
                Motion = motion;
                ReturnMotion = returnMotion;
                Length = length;
                ReturnLength = returnLength;
                TurnsByMotion = turnsByMotion;
                CanRun = canRun;
            }

            public PlanKind Kind { get; }

            /// <summary>The stance the strike plays in: the combat stance for a <see cref="PlanKind.CombatAction"/>, NonCombat for every other kind.</summary>
            public MotionStance Stance { get; }

            /// <summary>The motion broadcast for the strike. For a <see cref="PlanKind.Timed"/> plan it is Ready, a harmless no-op the swing needs only so it has a command to send.</summary>
            public MotionCommand Motion { get; }

            /// <summary>The motion that takes a <see cref="PlanKind.RoundTrip"/> back to its default substate; null for every other kind.</summary>
            public MotionCommand? ReturnMotion { get; }

            /// <summary>The length of <see cref="Motion"/> at speed 1, in seconds (0 for a timed strike).</summary>
            public float Length { get; }

            /// <summary>The length of <see cref="ReturnMotion"/> at speed 1, in seconds (0 when there is none).</summary>
            public float ReturnLength { get; }

            /// <summary>True when the table has a TurnRight cycle in <see cref="Stance"/>: the form can turn by motion. False makes it face its target directly.</summary>
            public bool TurnsByMotion { get; }

            /// <summary>True when the table has a RunForward cycle in <see cref="Stance"/>: the form can chase its target. A form that can run but not turn chases with <see cref="ACE.Server.WorldObjects.FightingMule"/>'s ChasesWithoutTurning.</summary>
            public bool CanRun { get; }

            /// <summary>True when the strike lives in the peaceful stance, so the mule never leaves NonCombat.</summary>
            public bool StaysInPeace => Stance == MotionStance.NonCombat;
        }

        // ---- the measuring seams -------------------------------------------------------------------------------------------------

        /// <summary>The length, in seconds at speed 1, of a motion's animations. Live: <see cref="LiveLength"/> (reads the animation files).</summary>
        internal delegate float LengthOf(MotionData data);

        /// <summary>True when a motion's animations carry an attack hook. Live: <see cref="LiveHasAttackHook"/> (reads the animation files).</summary>
        internal delegate bool HasAttackHook(MotionData data);

        /// <summary>The sum of the animations' lengths, as MotionTable.GetAnimationLength(stance, motion, current) adds them.</summary>
        internal static LengthOf LiveLength(MotionTable table) => data => data.Anims.Sum(anim => table.GetAnimationLength(anim));

        /// <summary>True when any frame of any of the motion's animations holds an AttackHook (what MotionTable.GetAttackFrames reads).</summary>
        internal static bool LiveHasAttackHook(MotionData data)
        {
            foreach (var anim in data.Anims)
            {
                var animation = DatManager.PortalDat?.ReadFromDat<Animation>(anim.AnimId);

                if (animation == null)
                    continue;

                foreach (var frame in animation.PartFrames)
                {
                    foreach (var hook in frame.Hooks)
                    {
                        if (hook is AttackHook)
                            return true;
                    }
                }
            }

            return false;
        }

        // ---- does the form need an improvised attack at all ------------------------------------------------------------------------

        /// <summary>
        /// True when the stock melee path (Monster_Melee.GetCombatManeuver) can swing from <paramref name="stance"/>: the combat table has
        /// the stance AND the motion table links a Ready cycle for it. When this is false every swing would log an error and play nothing,
        /// so the form uses an improvised attack instead.
        /// </summary>
        internal static bool CanSwingFromCombatTable(MotionTable table, IReadOnlyCollection<MotionStance> combatTableStances, MotionStance stance) =>
            table?.Links != null && combatTableStances != null && combatTableStances.Contains(stance)
            && table.Links.ContainsKey((uint)stance << 16 | ((uint)MotionCommand.Ready & 0xFFFFFF));

        // ---- the picker --------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// The improvised attack of a form with this motion table (null table: no motion at all, so a timed strike). Never null.
        /// <paramref name="combatStance"/> is the stance the mule fights in when it has a combat stance to use (HandCombat for an unarmed mule).
        /// </summary>
        internal static Plan Pick(MotionTable table, MotionStance combatStance, LengthOf lengthOf, HasAttackHook hasAttackHook)
        {
            if (table?.Links == null)
                return TimedPlan(true);

            // 1. an attack in the combat stance
            var combat = FromDefault(table, combatStance);

            if (combat != null)
            {
                var attacks = combat.Where(c => IsAttackAction(c.Motion) && IsUsable(lengthOf(c.Data)))
                    .Select(c => (c.Motion, c.Data, Hooked: hasAttackHook(c.Data)))
                    .OrderBy(c => c.Hooked ? 0 : 1)
                    .ThenBy(c => IsSpecialAttack(c.Motion) ? 1 : 0)
                    .ThenBy(c => (uint)c.Motion)
                    .ToList();

                if (attacks.Count > 0)
                {
                    var pick = attacks[0];
                    return new Plan(PlanKind.CombatAction, combatStance, pick.Motion, null, lengthOf(pick.Data), 0f, CanTurn(table, combatStance), CanRun(table, combatStance));
                }
            }

            var turns = CanTurn(table, MotionStance.NonCombat);
            var runs = CanRun(table, MotionStance.NonCombat);
            var peaceful = FromDefault(table, MotionStance.NonCombat);

            if (peaceful != null)
            {
                // 2. any action of the peaceful stance, a Twitch first
                var actions = peaceful.Where(c => IsAction(c.Motion) && IsUsable(lengthOf(c.Data)))
                    .OrderBy(c => IsTwitch(c.Motion) ? 0 : 1)
                    .ThenBy(c => (uint)c.Motion)
                    .ToList();

                if (actions.Count > 0)
                {
                    var pick = actions[0];
                    return new Plan(PlanKind.PeacefulAction, MotionStance.NonCombat, pick.Motion, null, lengthOf(pick.Data), 0f, turns, runs);
                }

                // 3. a state it can enter and leave: D -> X -> D
                var defaultSubstate = (MotionCommand)table.StyleDefaults[(uint)MotionStance.NonCombat];

                foreach (var candidate in peaceful.Where(c => IsEnterableState(c.Motion, defaultSubstate)).OrderBy(c => (uint)c.Motion))
                {
                    var entry = lengthOf(candidate.Data);
                    var back = Resolve(table, MotionStance.NonCombat, defaultSubstate, candidate.Motion);

                    if (back == null)
                        continue;

                    var exit = lengthOf(back);

                    if (IsUsable(entry) && IsUsable(exit))
                        return new Plan(PlanKind.RoundTrip, MotionStance.NonCombat, candidate.Motion, defaultSubstate, entry, exit, turns, runs);
                }
            }

            // 4. a timed strike with no motion
            return TimedPlan(turns, runs);
        }

        /// <summary>
        /// The plan for a form, or null when the stock melee path can swing from <paramref name="combatStance"/>
        /// (<see cref="CanSwingFromCombatTable"/>): only a form that cannot gets an improvised attack.
        /// </summary>
        internal static Plan PlanFor(MotionTable table, IReadOnlyCollection<MotionStance> combatTableStances, MotionStance combatStance, LengthOf lengthOf, HasAttackHook hasAttackHook) =>
            CanSwingFromCombatTable(table, combatTableStances, combatStance) ? null : Pick(table, combatStance, lengthOf, hasAttackHook);

        private static Plan TimedPlan(bool turnsByMotion, bool canRun = false) =>
            new Plan(PlanKind.Timed, MotionStance.NonCombat, MotionCommand.Ready, null, 0f, 0f, turnsByMotion, canRun);

        // ---- the schedule ----------------------------------------------------------------------------------------------------------

        /// <summary>When things happen in one improvised swing, in seconds from the start of the swing at the swing's own speed.</summary>
        internal readonly struct Schedule
        {
            public Schedule(float hitAt, float returnAt, float total, bool hasReturn)
            {
                HitAt = hitAt;
                ReturnAt = returnAt;
                Total = total;
                HasReturn = hasReturn;
            }

            /// <summary>The moment the hit lands.</summary>
            public float HitAt { get; }

            /// <summary>The moment the return motion is broadcast (only when <see cref="HasReturn"/>).</summary>
            public float ReturnAt { get; }

            /// <summary>The whole swing: the next attack waits for it.</summary>
            public float Total { get; }

            public bool HasReturn { get; }

            /// <summary>The hit's place in the swing as a fraction, the form the attack frames take.</summary>
            public float HitFraction => Total > 0f ? HitAt / Total : 0f;
        }

        /// <summary>
        /// The timing of a swing of <paramref name="plan"/> at <paramref name="animSpeed"/> (a higher speed shortens every length). A round
        /// trip strikes at the END of its entry link, holds <see cref="RoundTripHoldSeconds"/>, then plays the return, and the whole swing
        /// is entry + hold + return. A timed strike lasts <see cref="TimedStrikeSeconds"/> with the hit at the stock one third. Any other
        /// kind has no schedule of its own (null): the stock swing timing stands.
        /// </summary>
        internal static Schedule? ScheduleFor(Plan plan, float animSpeed)
        {
            if (plan == null || !(animSpeed > 0f))
                return null;

            switch (plan.Kind)
            {
                case PlanKind.RoundTrip:
                    var entry = plan.Length / animSpeed;
                    var hold = RoundTripHoldSeconds / animSpeed;
                    var back = plan.ReturnLength / animSpeed;
                    return new Schedule(entry, entry + hold, entry + hold + back, true);

                case PlanKind.Timed:
                    var total = TimedStrikeSeconds / animSpeed;
                    return new Schedule(total / 3.0f, 0f, total, false);

                default:
                    return null;
            }
        }

        /// <summary>
        /// The mean seconds one improvised swing takes the mule, the way <see cref="MuleAttackCycle.MeanCycle"/> counts a stock one: the
        /// swing's own length at <paramref name="animSpeed"/> (a round trip's whole entry + hold + return, a timed strike's nominal length,
        /// an action motion's length) plus half the powerup pause Monster_Melee adds between swings. One strike per swing. Null when the
        /// plan has no length to count (no plan, or a zero-length motion), and the caller then uses a factor of 1.0.
        /// </summary>
        internal static double? CycleFor(Plan plan, float animSpeed, double powerupTime)
        {
            if (plan == null || !(animSpeed > 0f))
                return null;

            var swing = ScheduleFor(plan, animSpeed)?.Total ?? plan.Length / animSpeed;

            if (!(swing > 0f) || float.IsInfinity(swing) || float.IsNaN(swing))
                return null;

            return swing + Math.Max(0.0, powerupTime) / 2.0;
        }

        // ---- motion table reading -----------------------------------------------------------------------------------------------------

        /// <summary>The motions linked from <paramref name="stance"/>'s default substate, each with the data MotionTable.GetAnimData would play, or null when the stance has no default.</summary>
        private static List<(MotionCommand Motion, MotionData Data)> FromDefault(MotionTable table, MotionStance stance)
        {
            if (!table.StyleDefaults.TryGetValue((uint)stance, out var defaultSubstate))
                return null;

            var motions = new HashSet<uint>();

            if (table.Links.TryGetValue(LinkKey(stance, (MotionCommand)defaultSubstate), out var fromDefault))
                motions.UnionWith(fromDefault.Keys);

            if (table.Links.TryGetValue((uint)stance << 16, out var fromStyle))
                motions.UnionWith(fromStyle.Keys);

            var result = new List<(MotionCommand, MotionData)>();

            foreach (var motion in motions)
            {
                var data = Resolve(table, stance, (MotionCommand)motion, (MotionCommand)defaultSubstate);

                if (data != null)
                    result.Add(((MotionCommand)motion, data));
            }

            return result;
        }

        /// <summary>The same lookup as MotionTable.GetAnimData: the link from <paramref name="from"/>, else the stance-wide link.</summary>
        private static MotionData Resolve(MotionTable table, MotionStance stance, MotionCommand motion, MotionCommand from)
        {
            if (table.Links.TryGetValue(LinkKey(stance, from), out var link) && link.TryGetValue((uint)motion, out var data) && data != null)
                return data;

            if (table.Links.TryGetValue((uint)stance << 16, out var styleLink) && styleLink.TryGetValue((uint)motion, out data))
                return data;

            return null;
        }

        private static uint LinkKey(MotionStance stance, MotionCommand from) => (uint)stance << 16 | (uint)from & 0xFFFFF;

        /// <summary>
        /// The state X can be the strike of a round trip from the default substrate: it is a SubState, it is not the default itself, and it is
        /// neither locomotion, a posture, a modifier nor one of the dead or falling states. The caller checks that the motion table links X
        /// back to the default, and measures both links.
        /// </summary>
        private static bool IsEnterableState(MotionCommand motion, MotionCommand defaultSubstate)
        {
            if (motion == defaultSubstate)
                return false;

            var value = (uint)motion;

            if ((value & (uint)CommandMask.SubState) == 0)
                return false;

            // locomotion (Walk, Run, Turn, SideStep) and the postures (Ready, Crouch, Sitting, Sleeping) all carry the Mappable or Toggle bit;
            // the Modifier bit marks a turn or a jump
            const uint movement = (uint)(CommandMask.Mappable | CommandMask.Toggle | CommandMask.Modifier);

            if ((value & movement) != 0)
                return false;

            switch (motion)
            {
                case MotionCommand.Stop:
                case MotionCommand.Dead:
                case MotionCommand.Fallen:
                case MotionCommand.Falling:
                case MotionCommand.Interpolating:
                    return false;
            }

            return true;
        }

        private static bool CanTurn(MotionTable table, MotionStance stance) =>
            table.Cycles.ContainsKey((uint)stance << 16 | (uint)MotionCommand.TurnRight & 0xFFFFF);

        private static bool CanRun(MotionTable table, MotionStance stance) =>
            table.Cycles.ContainsKey((uint)stance << 16 | (uint)MotionCommand.RunForward & 0xFFFFF);

        private static bool IsUsable(float length) => float.IsFinite(length) && length > 0f;

        private static bool IsAction(MotionCommand motion) => ((uint)motion & (uint)CommandMask.Action) != 0;

        private static bool IsAttackAction(MotionCommand motion) => IsAction(motion) && (IsSpecialAttack(motion) || NameOf(motion).StartsWith("Attack", StringComparison.Ordinal));

        private static bool IsSpecialAttack(MotionCommand motion) => NameOf(motion).StartsWith("SpecialAttack", StringComparison.Ordinal);

        private static bool IsTwitch(MotionCommand motion) => NameOf(motion).StartsWith("Twitch", StringComparison.Ordinal);

        private static string NameOf(MotionCommand motion) => Enum.GetName(typeof(MotionCommand), motion) ?? string.Empty;
    }
}
