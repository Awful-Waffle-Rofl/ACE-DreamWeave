namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// The v2 questKind of a guide (Docs/WebClient/quest-tracker-v2.md). A guide's <c>repeat.kind</c>, when set, decides it outright.
    /// Otherwise it is read from the world quest row of the guide's cooldown stamp
    /// through the non-blocking cache. MaxSolves == 1 is Once; a RAW MinDelta of at most a day is Daily; anything else with a row is
    /// Repeatable; no stamp, no row or a cold cache is Unknown. The raw MinDelta is used on purpose: the quest_mindelta_rate-scaled
    /// value would make a guide change kind with a server setting.
    /// </summary>
    public static class QuestKindResolver
    {
        /// <summary>One day in seconds: a raw MinDelta up to and including this is Daily.</summary>
        public const long DailyMaxMinDelta = 86400;

        public static QuestKind Resolve(QuestGuide guide, IQuestTrackerFacts facts)
        {
            if (guide == null || facts == null)
                return QuestKind.Unknown;

            switch (guide.Repeat?.Kind)
            {
                case QuestGuideRepeat.Once:
                    return QuestKind.Once;
                case QuestGuideRepeat.Repeatable:
                    return QuestKind.Repeatable;
            }

            var stamp = QuestTrackerEvaluator.CooldownStamp(guide);

            if (stamp == null)
                return QuestKind.Unknown;

            var maxSolves = facts.GetMaxSolves(stamp);

            if (maxSolves == null)
                return QuestKind.Unknown;

            if (maxSolves.Value == 1)
                return QuestKind.Once;

            var minDelta = facts.GetRawMinDelta(stamp);

            if (minDelta == null)
                return QuestKind.Unknown;

            return minDelta.Value <= DailyMaxMinDelta ? QuestKind.Daily : QuestKind.Repeatable;
        }

        /// <summary>The character holds the solve limit of the guide's cooldown stamp (the v2 log flags2 MaxSolvesReached bit).</summary>
        public static bool MaxSolvesReached(QuestGuide guide, IQuestTrackerFacts facts)
        {
            var stamp = guide == null ? null : QuestTrackerEvaluator.CooldownStamp(guide);
            return stamp != null && facts.IsMaxSolves(stamp);
        }
    }
}
