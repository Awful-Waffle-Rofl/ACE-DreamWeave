using System;
using System.Collections.Generic;

namespace ACE.Server.AutoTest
{
    /// <summary>A possession as the pack selector sees it. <see cref="Tag"/> carries the live object back to the caller.</summary>
    internal sealed record AutoTestInvItem(uint Guid, uint Wcid, bool Equipped, bool SidePack, object Tag = null);

    /// <summary>
    /// Which possessions <c>reset inv</c> consumes and <c>snapshot inv</c> lists, and the removed / kept / failed accounting. Pure.
    /// Attuned, bonded and quest items in the pack ARE selected: a test character's pack is wiped on purpose, and only a keep wcid protects an item.
    /// </summary>
    internal static class AutoTestInvPlan
    {
        /// <summary>Pack items: not worn or wielded, not a side pack itself, each guid once. Keep wcids are split out and counted, never selected.</summary>
        public static (List<AutoTestInvItem> ToConsume, int Kept) Select(IEnumerable<AutoTestInvItem> possessions, IReadOnlySet<uint> keep)
        {
            var select = new List<AutoTestInvItem>();
            var seen = new HashSet<uint>();
            var kept = 0;

            foreach (var item in possessions)
            {
                if (item.Equipped || item.SidePack || !seen.Add(item.Guid))
                    continue;

                if (keep != null && keep.Contains(item.Wcid))
                    kept++;
                else
                    select.Add(item);
            }

            return (select, kept);
        }

        public static (int Removed, int Kept, int Failed) Run(IEnumerable<AutoTestInvItem> possessions, IReadOnlySet<uint> keep, Func<AutoTestInvItem, bool> consume)
        {
            var (toConsume, kept) = Select(possessions, keep);
            var removed = 0;
            var failed = 0;

            foreach (var item in toConsume)
            {
                if (consume(item))
                    removed++;
                else
                    failed++;
            }

            return (removed, kept, failed);
        }
    }
}
