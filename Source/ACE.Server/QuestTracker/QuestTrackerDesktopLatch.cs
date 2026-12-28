using System;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// The completion latch for a player with no tracker feed (the retail client). A web player's feed evaluates on a stamp hook and
    /// latches there; a desktop player has no feed, so a QuestManager stamp hook marks work and the player tick evaluates once
    /// (<see cref="Latched"/>). Pure over the catalog and facts.
    /// </summary>
    public static class QuestTrackerDesktopLatch
    {
        /// <summary>
        /// Hook filter: the primary names a not-yet-latched guide that reads this stamp (or whose bound guides do), or a latched one for
        /// which this stamp can say a new run has begun (<see cref="QuestGuide.RepeatSignStamps"/>).
        /// </summary>
        public static bool Watches(string primaryValue, QuestGuideCatalog catalog, string stamp)
        {
            if (string.IsNullOrEmpty(primaryValue) || string.IsNullOrEmpty(stamp))
                return false;

            if (QuestTrackerPrimary.Parse(primaryValue, out var id, out var done) != PrimaryKind.Quest)
                return false;

            var guide = catalog?.Get(id);

            if (guide == null)
                return false;

            if (!done)
                return catalog.TrackedWatchesStamp(guide, stamp);

            for (var i = 0; i < guide.RepeatSignStamps.Count; i++)
                if (string.Equals(guide.RepeatSignStamps[i], stamp, StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        /// <summary>
        /// The not-done primary value to write when a latched guide's latch no longer stands (a new run has begun,
        /// <see cref="QuestTrackerEvaluator.LatchStands"/>); null when nothing should be written. Once written the value is not latched,
        /// so it is written once.
        /// </summary>
        public static string Released(string primaryValue, QuestGuideCatalog catalog, IQuestTrackerFacts facts)
        {
            if (QuestTrackerPrimary.Parse(primaryValue, out var id, out var done) != PrimaryKind.Quest || !done)
                return null;

            var guide = catalog?.Get(id);

            if (guide == null || QuestTrackerEvaluator.LatchStands(guide, true, facts))
                return null;

            return QuestTrackerPrimary.Format(guide.Id);
        }

        /// <summary>The latched primary value when the guide is complete now; null when nothing should be written.</summary>
        public static string Latched(string primaryValue, QuestGuideCatalog catalog, IQuestTrackerFacts facts)
        {
            if (QuestTrackerPrimary.Parse(primaryValue, out var id, out var done) != PrimaryKind.Quest || done)
                return null;

            var guide = catalog?.Get(id);

            if (guide == null || !QuestTrackerEvaluator.Evaluate(guide, facts, includeEarnsStamp: false).Complete)
                return null;

            return QuestTrackerPrimary.Format(guide.Id, done: true);
        }
    }
}
