using ACE.Entity;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents.Defs;

namespace ACE.Server.WorldEvents.Battle
{
    /// <summary>
    /// Battle World Event: the battlefield boundary. Reuses the Threads outdoor perimeter (OutdoorCreaturePerimeter), centred on
    /// the anchor with the arena's radius, so both armies and both warlords stay roughly inside the run's arena while still
    /// fighting each other (the perimeter drops only PLAYER targets past the radius and keeps creature targets). Pure: no
    /// PropertyManager reads, so none of the Threads tunables apply here.
    /// </summary>
    public static class BattlePerimeter
    {
        /// <summary>
        /// OWNER-PROVISIONAL switch: true refuses damage from a player standing outside the battlefield against a creature inside it
        /// (no sniping from beyond the edge). Flip to false to let outside players hit the armies; nothing else changes.
        /// </summary>
        public const bool RefusesOutsideDamage = true;

        /// <summary>The chat line sent to a player whose strike was refused from outside the battlefield.</summary>
        public const string RefusedStrikeLine = "Your strike fades at the edge of the battlefield.";

        /// <summary>A creature past radius minus this many metres is sent home (the Threads rule, with a Battle value).</summary>
        public const double ContainmentMarginM = 3.0;

        /// <summary>
        /// Settings with a Battle containment margin and every player-side field inert (the Battle run never ticks players or
        /// drops them to a backstop; only the creature-side rules are used).
        /// </summary>
        public static OutdoorPerimeterSettings Settings() => new OutdoorPerimeterSettings(
            Band: 0.0,
            BackstopM: 0.0,
            UnravelEnabled: false,
            StartPct: 0.0,
            StepPct: 0.0,
            Lethal: false,
            GraceS: 0.0,
            BackstopEnabled: false,
            ContainmentMarginM: ContainmentMarginM,
            InteriorAwarenessM: 0.0);

        /// <summary>
        /// May a player standing at <paramref name="at"/> be handed to the army's march pass as a target? With no perimeter (an
        /// indoor anchor) every position is allowed, as before. With one, only a position the perimeter would not send a creature
        /// home from (inside radius minus the containment margin), by the perimeter's own rule, so a marching creature never
        /// walks to a player it would be sent home from on arrival.
        /// </summary>
        public static bool IsMarchCandidate(OutdoorCreaturePerimeter perimeter, Position at)
            => perimeter == null || !perimeter.ShouldReturnHome(at);

        /// <summary>
        /// The run's perimeter, or null when the goal is not Battle, there is no arena, or the arena's centre is indoors (the
        /// outdoor circle maths has no meaning inside a dungeon cell). Centre is the arena centre in global metres.
        /// </summary>
        public static OutdoorCreaturePerimeter Build(GoalType? goal, WorldEventArena arena)
        {
            if (goal != GoalType.Battle || arena == null || arena.Centre == null || arena.Centre.Indoors || !(arena.Radius > 0f))
                return null;

            var landblock = arena.Centre.LandblockId.Landblock;

            return new OutdoorCreaturePerimeter(
                OutdoorSiteGeometry.ToGlobalX(landblock, arena.Centre.PositionX),
                OutdoorSiteGeometry.ToGlobalY(landblock, arena.Centre.PositionY),
                arena.Radius,
                interior: false,
                Settings(),
                RefusedStrikeLine,
                RefusesOutsideDamage);
        }
    }
}
