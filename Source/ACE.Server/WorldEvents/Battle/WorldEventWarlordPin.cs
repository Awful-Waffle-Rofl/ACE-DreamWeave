using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.WorldEvents.Defs;

namespace ACE.Server.WorldEvents.Battle
{
    /// <summary>
    /// The "--warlords a,b" pin (pure): an admin names the named boss each army sends as its warlord, side A first, instead of the
    /// random draw (<see cref="WorldEventBattleWarlords.Pick"/>). A pinned boss may be manualOnly - that flag only keeps a boss out of
    /// the random draw. The pin is a Battle-only flag.
    /// </summary>
    public static class WorldEventWarlordPin
    {
        /// <summary>
        /// Splits the flag value into exactly two distinct lowercase ids, side A first. Refuses a blank element, a count other than two,
        /// and the same id twice. <paramref name="error"/> carries no flag prefix.
        /// </summary>
        public static bool TrySplit(string raw, out List<string> ids, out string error)
        {
            ids = null;
            error = null;

            var parts = (raw ?? string.Empty).Split(',').Select(p => p.Trim().ToLowerInvariant()).ToList();

            if (parts.Any(string.IsNullOrEmpty))
            {
                error = "warlords needs two boss ids separated by a comma (side A first), with no blank id";
                return false;
            }

            if (parts.Count != 2)
            {
                error = $"warlords needs exactly two boss ids (side A first), got {parts.Count}";
                return false;
            }

            if (string.Equals(parts[0], parts[1], StringComparison.Ordinal))
            {
                error = $"warlords needs two different bosses, got '{parts[0]}' twice";
                return false;
            }

            ids = parts;
            return true;
        }

        /// <summary>The ids a pin may name: every Named boss with a wcid, manualOnly included, sorted.</summary>
        public static IReadOnlyList<string> ValidIds(IReadOnlyDictionary<string, BossDef> bosses)
        {
            return (bosses?.Values ?? Enumerable.Empty<BossDef>())
                .Where(IsPinnable)
                .Select(b => b.Id)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();
        }

        private static bool IsPinnable(BossDef b) => b != null && b.Kind == BossKind.Named && b.NamedWcid != 0;

        /// <summary>
        /// The two bosses for <paramref name="ids"/> (side A first), or null with a refusal that lists the valid ids when an id is
        /// unknown, not a Named boss, a duplicate, or the count is not two.
        /// </summary>
        public static IReadOnlyList<BossDef> Resolve(IReadOnlyDictionary<string, BossDef> bosses, IReadOnlyList<string> ids, out string error)
        {
            error = null;

            if (ids == null || ids.Count != 2)
            {
                error = $"--warlords needs exactly two boss ids (side A first); valid ids: {JoinValid(bosses)}";
                return null;
            }

            var picks = new List<BossDef>();

            foreach (var raw in ids)
            {
                var id = raw?.Trim().ToLowerInvariant();

                if (string.IsNullOrEmpty(id) || bosses == null || !bosses.TryGetValue(id, out var boss) || !IsPinnable(boss))
                {
                    error = $"--warlords: '{raw}' is not a named boss (valid ids: {JoinValid(bosses)})";
                    return null;
                }

                picks.Add(boss);
            }

            if (ReferenceEquals(picks[0], picks[1]) || string.Equals(picks[0].Id, picks[1].Id, StringComparison.Ordinal))
            {
                error = $"--warlords needs two different bosses, got '{picks[0].Id}' twice";
                return null;
            }

            return picks;
        }

        private static string JoinValid(IReadOnlyDictionary<string, BossDef> bosses)
        {
            var valid = ValidIds(bosses);

            return valid.Count == 0 ? "none" : string.Join(", ", valid);
        }

        /// <summary>
        /// The reward a pinned Battle uses when the request named none: side A's rewardId when it has one, else side B's. The note is
        /// non-null only when both warlords carry a rewardId and the two differ (side A's wins). Null reward = neither has one, so the
        /// caller keeps its ordinary default.
        /// </summary>
        public static string FillReward(IReadOnlyList<BossDef> warlords, out string note)
        {
            note = null;

            if (warlords == null || warlords.Count != 2)
                return null;

            var a = warlords[0]?.RewardId;
            var b = warlords[1]?.RewardId;
            var hasA = !string.IsNullOrWhiteSpace(a);
            var hasB = !string.IsNullOrWhiteSpace(b);

            if (hasA && hasB && !string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase))
                note = $"warlords carry different rewards ('{a.Trim().ToLowerInvariant()}' and '{b.Trim().ToLowerInvariant()}'); side A's '{a.Trim().ToLowerInvariant()}' is used (pass --reward to choose)";

            if (hasA)
                return a.Trim().ToLowerInvariant();

            return hasB ? b.Trim().ToLowerInvariant() : null;
        }
    }
}
