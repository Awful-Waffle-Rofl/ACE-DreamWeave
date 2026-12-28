using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.TestYourMight
{
    /// <summary>One awarded place. Place is 1 or 2.</summary>
    public readonly record struct TymPlace(uint Guid, int Place);

    /// <summary>Power result: total damage, the time that total was reached, and arrival order for the last tie-break.</summary>
    public readonly record struct PowerScore(uint Guid, double Total, double ReachedAt, int AdmitOrder);

    /// <summary>Speed result: circles passed, when the last one was passed, and arrival order.</summary>
    public readonly record struct SpeedScore(uint Guid, int Passed, double LastPassAt, int AdmitOrder);

    /// <summary>
    /// The highest pad one contestant stood on in a Jump round: its index in the course (0 = the lowest), when they first stood
    /// that high, and arrival order for the last tie-break. Never made for a contestant who stood on no pad.
    /// </summary>
    public readonly record struct JumpClimb(uint Guid, int Pad, double ReachedAt, int AdmitOrder);

    /// <summary>One Jump round (1..N): the guids that reached the top, in the order they reached it, and how high the others got.</summary>
    public readonly record struct JumpRound(int Round, IReadOnlyList<uint> FinishOrder, IReadOnlyList<JumpClimb> Climbs = null);

    /// <summary>
    /// One Defense elimination. TickSeq is the order the state machine processed it (higher = later). Contract:
    /// outs are ordered by At first, then TickSeq, so every out recorded in the same tick MUST carry that tick's
    /// shared timestamp in At; only then does TickSeq decide a same-tick tie.
    /// </summary>
    public readonly record struct DefenseOut(uint Guid, double At, int TickSeq);

    /// <summary>
    /// World-free ranking rules for the four contests. Each returns at most two places. A place has to be earned
    /// (the "earned" filter runs before the online filter), and a placed player who is offline passes the place
    /// down to the next eligible player.
    /// </summary>
    public static class TymRanking
    {
        public static IReadOnlyList<TymPlace> RankPower(IEnumerable<PowerScore> scores, Func<uint, bool> online)
        {
            var ordered = scores.Where(s => s.Total > 0)
                .OrderByDescending(s => s.Total).ThenBy(s => s.ReachedAt).ThenBy(s => s.AdmitOrder)
                .Select(s => s.Guid);
            return Place(ordered, online);
        }

        public static IReadOnlyList<TymPlace> RankSpeed(IEnumerable<SpeedScore> scores, Func<uint, bool> online)
        {
            var ordered = scores.Where(s => s.Passed >= 1)
                .OrderByDescending(s => s.Passed).ThenBy(s => s.LastPassAt).ThenBy(s => s.AdmitOrder)
                .Select(s => s.Guid);
            return Place(ordered, online);
        }

        /// <summary>
        /// Jump (owner ruling 2026-12-27: height counts). Best first: further in rounds; inside a round, those who reached its
        /// summit, in finish order; then the highest pad stood on in it, ties to whoever got there first. A contestant of round
        /// N+1 who got nowhere in it still ranks over everyone who went out in round N, because they are in round N's finish
        /// order. A contestant who never stood on any pad is in neither list and places nowhere.
        /// </summary>
        public static IReadOnlyList<TymPlace> RankJump(IReadOnlyList<JumpRound> rounds, Func<uint, bool> online)
        {
            var ordered = rounds.OrderByDescending(r => r.Round).SelectMany(r =>
                (r.FinishOrder ?? Array.Empty<uint>()).Concat((r.Climbs ?? Array.Empty<JumpClimb>())
                    .OrderByDescending(c => c.Pad).ThenBy(c => c.ReachedAt).ThenBy(c => c.AdmitOrder)
                    .Select(c => c.Guid)));

            return Place(ordered.Distinct(), online);
        }

        public static IReadOnlyList<TymPlace> RankDefense(IReadOnlyList<uint> standing, IReadOnlyList<DefenseOut> outs,
            IReadOnlyDictionary<uint, double> damageTaken, Func<uint, bool> online)
        {
            var standingIndex = standing.Select((g, i) => (g, i)).ToList();
            var survivors = standingIndex
                .OrderBy(x => damageTaken != null && damageTaken.TryGetValue(x.g, out var d) ? d : 0.0)
                .ThenBy(x => x.i)
                .Select(x => x.g);
            var eliminated = outs.OrderByDescending(o => o.At).ThenByDescending(o => o.TickSeq).Select(o => o.Guid);
            return Place(survivors.Concat(eliminated).Distinct(), online);
        }

        private static IReadOnlyList<TymPlace> Place(IEnumerable<uint> ordered, Func<uint, bool> online)
        {
            var result = new List<TymPlace>(2);
            foreach (var guid in ordered)
            {
                if (online != null && !online(guid))
                    continue;
                result.Add(new TymPlace(guid, result.Count + 1));
                if (result.Count == 2)
                    break;
            }
            return result;
        }
    }
}
