using System.Collections.Generic;

using ACE.Entity;

namespace ACE.Server.QuestTracker.Portals.Nav
{
    /// <summary>
    /// A way to leave the player's current spot that is not a placed portal: a recall spell or a portal gem. Only ever
    /// the FIRST step of a route. <see cref="Drop"/> is where the player lands; <see cref="DropRealm"/> is the realm
    /// they land in (a recall binds to a fixed realm, so the drop's own Instance is ignored).
    /// </summary>
    /// <param name="Kind">Recall or Gem.</param>
    /// <param name="Name">Label text for the step (for example "Drift Network").</param>
    /// <param name="Drop">Where the player lands.</param>
    /// <param name="DropRealm">The realm they land in.</param>
    /// <param name="CastSeconds">Casting time; 0 for a gem. Feeds <see cref="NavCostModel.RecallCost"/>.</param>
    /// <param name="GemWcid">The gem's weenie class id; 0 for a recall.</param>
    public sealed record NavRecallOption(NavStepKind Kind, string Name, Position Drop, ushort DropRealm, float CastSeconds, uint GemWcid);

    /// <summary>Where a personal travel option comes from.</summary>
    public enum NavPersonalSource : byte { RecallSpell = 0, SendingSpell = 1, DestinationGem = 2, SpellGem = 3 }

    /// <summary>
    /// A way the player has found on the player thread: spell known / tie set / gem held, and its own item or portal gates passed.
    /// <see cref="Drop"/> is already realm-resolved; <see cref="CastSeconds"/> is the full cost time (0 for a gem).
    /// </summary>
    public sealed record NavPersonalOption(NavPersonalSource Source, string Name, Position Drop, float CastSeconds, uint GemWcid);

    /// <summary>What the planner needs to know about the player. Built on the player thread, read off-thread.</summary>
    /// <param name="Location">Where the player stands now.</param>
    /// <param name="Realm">The realm they are in now.</param>
    /// <param name="Level">Their level, for portal level gates.</param>
    /// <param name="HomeRealm">Where a portal with no PortalRealm lands them.</param>
    /// <param name="Recalls">Recalls and gems the server would accept right now.</param>
    /// <param name="PassedGates">The portal quest gates (a QuestRestriction text, ordinal) this player passes right now: HasQuest and not CanSolve, as Portal.CheckUseRequirements judges it. Null = none known.</param>
    /// <param name="PassesAllGates">The player ignores portal restrictions (Player.IgnorePortalRestrictions), so every portal gate is passed.</param>
    public sealed record NavPlayerSnapshot(Position Location, ushort Realm, int Level, ushort HomeRealm, IReadOnlyList<NavRecallOption> Recalls,
        IReadOnlySet<string> PassedGates = null, bool PassesAllGates = false);

    /// <summary>Which portal quest gates a player passes: asked on the player thread for the gate names a graph has, so the planner reads no quest state.</summary>
    /// <param name="Passed">The names, out of those asked, that the player passes; null = none.</param>
    /// <param name="All">The player ignores portal restrictions.</param>
    public readonly record struct NavGateFacts(IReadOnlySet<string> Passed, bool All)
    {
        public static NavGateFacts None => new NavGateFacts(null, false);
    }

    /// <summary>
    /// One step of a planned route. <see cref="Distance"/> is the straight-line walk from where the previous step left
    /// the player to <see cref="At"/> (0 for a Recall or Gem). <see cref="To"/> is where the step lands the player
    /// (null for a Walk). <see cref="Realm"/> is the realm the player is in when the step is taken. <see cref="Gate"/> is the quest gate a Locked step was priced for (null otherwise,
    /// and for a gate that names no quest): it is for the server log and the chat line, not the wire label, which is a shared vector.
    /// </summary>
    public sealed record NavStep(NavStepKind Kind, NavStepFlags Flags, Position At, ushort Realm, float Distance, Position To, string Name,
        string Gate = null);

    /// <summary>
    /// A planned route. <see cref="Outcome"/> is None when a route was found (the last step is always a Walk to the
    /// target); NoRoute when the graph has none; OtherRealm when the target is in another realm than the player's and no route reaches it (or strict).
    /// <see cref="Cost"/> is in metre-equivalents (see <see cref="NavCostModel"/>); 0 when there is no route.
    /// </summary>
    public sealed record NavPlan(NavClearReason Outcome, IReadOnlyList<NavStep> Steps, double Cost);

    /// <summary>Work counters of one <see cref="NavPlanner.Plan"/> call, for the performance tests. Reset at the start of each call.</summary>
    public sealed class NavPlannerStats
    {
        /// <summary>Departure candidates evaluated while walking from an outdoor arrival (the dominant cost).</summary>
        public long WalkRelaxations;

        public int StatesPopped;

        /// <summary>Departures tried from dungeon arrivals: one per (landing or drop inside a dungeon, departure of that dungeon).</summary>
        public long DungeonRelaxations;
        public int BucketsScanned;
        public int BucketsPruned;

        /// <summary>States in the search space: nodes times realms.</summary>
        public int StateCount;

        public void Reset()
        {
            WalkRelaxations = 0;
            StatesPopped = 0;
            DungeonRelaxations = 0;
            BucketsScanned = 0;
            BucketsPruned = 0;
            StateCount = 0;
        }
    }
}
