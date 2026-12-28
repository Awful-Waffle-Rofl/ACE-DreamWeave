using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.WorldEvents.Defs;

namespace ACE.Server.WorldEvents.Battle
{
    /// <summary>
    /// World Events Battle: which named world-event boss (Content/events/axes/bosses.json) each army sends as its warlord (pure).
    /// Side A is the first composed family, side B the second; the result is one boss per side, in that order, and the two are
    /// always different bosses.
    ///
    /// The rules, in order:
    ///  1. A side whose kin has a boss of its own (the boss's familyId has that kin: an olthoi army and Vhaleth) takes one of
    ///     those. Sides with such a boss are resolved first, side A before side B.
    ///  2. Any other side takes a random boss whose kin is not the OTHER army's kin (so an army never sends its enemy's
    ///     kinsman) and not already picked; when every such boss is gone, any boss not already picked.
    ///
    /// Randomness comes only from <c>rng</c>, drawing over the bosses in the order given, so a seeded rng reproduces the picks.
    /// </summary>
    public static class WorldEventBattleWarlords
    {
        /// <summary>The refusal when the store holds fewer than two named bosses. ASCII.</summary>
        public static string NeedsTwoBossesError(string goalId)
            => $"goal '{goalId}' sends a named boss from each army as its warlord and needs at least two named bosses; the axis store has fewer";

        /// <summary>
        /// One boss per side (index 0 = side A), or null when fewer than two distinct named bosses were given.
        /// <paramref name="kinOf"/> maps a family id to its kin; a boss with no familyId has no kin and binds to no side.
        /// </summary>
        public static IReadOnlyList<BossDef> Pick(IReadOnlyList<BossDef> named, string kinA, string kinB, Func<string, string> kinOf, Random rng)
        {
            var pool = (named ?? new List<BossDef>())
                .Where(b => b != null && b.Kind == BossKind.Named && b.NamedWcid != 0 && !b.ManualOnly)
                .GroupBy(b => b.Id, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToList();

            if (pool.Count < 2)
                return null;

            rng ??= new Random();
            kinOf ??= (id => id);

            var kins = new[] { kinA, kinB };
            var picks = new BossDef[2];
            var taken = new HashSet<BossDef>();

            string BossKin(BossDef b) => string.IsNullOrWhiteSpace(b.FamilyId) ? null : kinOf(b.FamilyId);

            BossDef Draw(List<BossDef> candidates) => candidates.Count == 0 ? null : candidates[rng.Next(candidates.Count)];

            // 1. Bound sides first: a boss of the side's own kin.
            for (var side = 0; side < 2; side++)
            {
                var kin = kins[side];

                if (string.IsNullOrWhiteSpace(kin))
                    continue;

                var own = pool.Where(b => !taken.Contains(b) && string.Equals(BossKin(b), kin, StringComparison.Ordinal)).ToList();
                var pick = Draw(own);

                if (pick != null)
                {
                    picks[side] = pick;
                    taken.Add(pick);
                }
            }

            // 2. Every other side: not the other army's kin, else anything left.
            for (var side = 0; side < 2; side++)
            {
                if (picks[side] != null)
                    continue;

                var otherKin = kins[1 - side];

                var open = pool.Where(b => !taken.Contains(b)).ToList();
                var preferred = open.Where(b => string.IsNullOrWhiteSpace(otherKin) || !string.Equals(BossKin(b), otherKin, StringComparison.Ordinal)).ToList();
                var pick = Draw(preferred.Count > 0 ? preferred : open);

                picks[side] = pick;
                taken.Add(pick);
            }

            return picks;
        }

        /// <summary>
        /// The boss whose "I won" lines a failed Battle plays (pure): a random one of the warlords still standing, or of both when
        /// neither (or both) stands - a warlord that never came out is no reason to say nothing. Null with no warlords.
        /// </summary>
        public static BossDef PickFailBoss(IReadOnlyList<BossDef> warlords, bool aStands, bool bStands, Random rng)
        {
            if (warlords == null || warlords.Count != 2)
                return null;

            var candidates = new List<BossDef>();

            if (aStands && warlords[0] != null)
                candidates.Add(warlords[0]);

            if (bStands && warlords[1] != null)
                candidates.Add(warlords[1]);

            if (candidates.Count == 0)
                candidates.AddRange(warlords.Where(w => w != null));

            if (candidates.Count == 0)
                return null;

            rng ??= new Random();

            return candidates[rng.Next(candidates.Count)];
        }
    }
}
