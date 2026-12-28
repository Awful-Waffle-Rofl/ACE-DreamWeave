using System;
using System.Collections.Generic;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// The new-player quest series: <see cref="QuestTrackerAcademy.GuideId"/> plus every guide reachable from it through guides' <c>next.guides</c> ids
    /// (the Academy hands on to the town Pathwarden guides, those to the Unbidden Door guides, and so on). Derived from the catalog, never listed by hand,
    /// so a guide added to the chain joins the series by being linked into it. While the tracked primary quest is a guide of the series, the feed offers
    /// no "Quest started" for any other guide: the chain already tells the new player what to do next.
    /// </summary>
    public static class QuestTrackerSeries
    {
        /// <summary>The ids (case-insensitive) of the series in <paramref name="catalog"/>; empty when the catalog has no Training Academy guide.</summary>
        public static HashSet<string> Derive(QuestGuideCatalog catalog)
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (catalog?.Get(QuestTrackerAcademy.GuideId) == null)
                return ids;

            var queue = new Queue<string>();
            ids.Add(QuestTrackerAcademy.GuideId);
            queue.Enqueue(QuestTrackerAcademy.GuideId);

            while (queue.Count > 0)
            {
                var next = catalog.Get(queue.Dequeue())?.Next;

                if (next == null)
                    continue;

                foreach (var candidate in next.Guides)
                    if (candidate?.Id != null && ids.Add(candidate.Id))
                        queue.Enqueue(candidate.Id);
            }

            return ids;
        }
    }
}
