using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Server.QuestTracker;

namespace ACE.Server.AutoTest
{
    /// <summary>
    /// Which placement of an NPC a <c>navto npc W</c> with no index goes to. The stable order every index refers to does not depend on where the
    /// player stands, so entry 0 is one fixed copy: for an NPC placed in many separate dungeon copies (the Training Academy has twenty Greeters)
    /// it is usually NOT the copy the player is in, and the Nav planner has no route between dungeons, so the route ended <c>noroute</c> for a
    /// player standing in the very room of another copy. A route starts where the player is, so with no index the placement to route to is the
    /// one with the CHEAPEST ROUTE (<see cref="ACE.Server.QuestTracker.Portals.Nav.NavCheapestPick"/>), not the nearest by grid distance: the
    /// grid places separate dungeon copies side by side, so the nearest by that measure can be a copy the planner cannot route to at all, or a
    /// long way round (live run 2026-12-13: the Olthoi hive, Sentry 30990, grid-nearest copy an 8-step route the client got stuck on). The
    /// grid ranking here only picks the short list that gets priced, and breaks ties. Pure.
    /// </summary>
    internal static class AutoTestNpcPick
    {
        /// <summary>
        /// The indices of <paramref name="ordered"/> best first by the grid rank (the player's own realm first, then the smaller grid distance; ties keep the stable
        /// order), at most <paramref name="max"/> of them. The short list the Nav planner then prices (<see cref="ACE.Server.QuestTracker.Portals.Nav.NavCheapestPick"/>):
        /// grid distance between dungeon copies says nothing about a route, so it only decides WHICH copies are worth planning and who wins a tie. With no position
        /// the stable order.
        /// </summary>
        public static List<int> Ranked(IReadOnlyList<WcidPlacement> ordered, Position here, int max)
        {
            var keys = new List<(int Index, (int, float) Key)>(ordered.Count);

            for (var i = 0; i < ordered.Count; i++)
                keys.Add((i, here == null ? (0, 0f) : Rank(ordered[i], here)));

            // OrderBy is stable, so equal keys keep their stable-order position.
            var sorted = new List<int>();

            foreach (var k in System.Linq.Enumerable.OrderBy(keys, k => k.Key))
            {
                if (sorted.Count == max)
                    break;

                sorted.Add(k.Index);
            }

            return sorted;
        }

        /// <summary>
        /// The ranking for SEVERAL wcids priced as one set: <paramref name="groups"/> is each wcid's own placements in the order the wcids were listed, and the
        /// result indexes the concatenation of all groups. Each group is ranked on its own (<see cref="Ranked"/>) and the rankings are interleaved ROUND ROBIN
        /// (every group's best, then every group's second best, in listed order), so the first batch the Nav planner prices holds each wcid's nearest copies.
        /// One ranking over the pooled copies would let a wcid with many near copies fill every batch and starve one with a single farther copy (the pick only
        /// goes on to a later batch when no copy of the earlier one has a route). Within a round the better grid rank comes first (then the listed order), and a tie in route cost goes to the earlier entry. One group is exactly <see cref="Ranked"/>.
        /// </summary>
        public static List<int> RankedRoundRobin(IReadOnlyList<IReadOnlyList<WcidPlacement>> groups, Position here, int max)
        {
            // Per group: its indices (into the concatenation) best first, each with its grid key.
            var perGroup = new List<List<(int Index, (int, float) Key)>>(groups.Count);
            var offset = 0;

            foreach (var g in groups)
            {
                perGroup.Add(Ranked(g, here, g.Count).Select(i => (i + offset, here == null ? (0, 0f) : Rank(g[i], here))).ToList());
                offset += g.Count;
            }

            var result = new List<int>();

            for (var round = 0; result.Count < max; round++)
            {
                // This round's entry of each group that still has one: the better grid rank first, equal ranks in the order the wcids were listed (OrderBy is stable).
                var thisRound = perGroup.Where(r => round < r.Count).Select(r => r[round]).OrderBy(e => e.Key).ToList();

                if (thisRound.Count == 0)
                    break;

                foreach (var e in thisRound)
                {
                    if (result.Count == max)
                        break;

                    result.Add(e.Index);
                }
            }

            return result;
        }

        private static (int, float) Rank(WcidPlacement p, Position here)
        {
            var realm = p.Realm ?? 0;
            var at = new Position(p.Cell, p.X, p.Y, p.Z, 0f, 0f, 0f, 1f, Position.InstanceIDFromVars(realm, 0, false));
            return (realm == here.RealmID ? 0 : 1, here.DistanceTo(at));
        }
    }
}
