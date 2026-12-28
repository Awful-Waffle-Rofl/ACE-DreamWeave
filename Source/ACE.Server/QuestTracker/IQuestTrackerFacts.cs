using ACE.Server.QuestStatus;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// What the quest tracker reads about one character: everything <see cref="IQuestStatusFacts"/> offers (stamp presence,
    /// solves, cooldown, item counts, level) plus the one extra the tracker needs. A separate interface so the existing
    /// quest-status fakes stay untouched. An implementation must not change any state when queried.
    /// </summary>
    public interface IQuestTrackerFacts : IQuestStatusFacts
    {
        /// <summary>
        /// LastTimeCompleted of the character's registry row for this quest, in unix seconds; 0 when the character does not hold
        /// the quest. Compared against a repeat run's start so that a stamp from a previous run does not count.
        /// </summary>
        long GetQuestLastSolvedUnix(string questName);

        /// <summary>
        /// The player-wide half of "would a quest stamp pay": the stamp system is on and the character is neither a mule nor a PvP template.
        /// The same for every quest name, so the evaluator asks it once per evaluation, and only when it will draw the stamp icon.
        /// </summary>
        bool QuestStampsActive { get; }

        /// <summary>
        /// The per-name half: stamping this name now would pay a quest stamp (eligible, no ledger row, no registry row yet). Meaningful
        /// only while <see cref="QuestStampsActive"/>. Drives the EarnsStamp step flag.
        /// </summary>
        bool QuestStampWouldPay(string questName);

        /// <summary>
        /// The world quest row's RAW MinDelta in seconds (not scaled by quest_mindelta_rate), from the non-blocking cache; null when the row
        /// is missing or not cached yet. Drives the v2 questKind. Deliberately not a default member: an implementer that forgot it would read
        /// every guide as Unknown without any error.
        /// </summary>
        int? GetRawMinDelta(string questName);

        /// <summary>
        /// A view of the same character for ONE batch read (the v3 status reply asks about every guide of the catalog in a row): the answers are the
        /// same, but an implementation whose single lookup is a scan may index its rows once up front. The view is used and dropped inside the
        /// batch, on the calling thread; it must not be kept. The default is the facts themselves.
        /// </summary>
        IQuestTrackerFacts BatchView() => this;

        /// <summary>
        /// True while the named world event is On (a guide's <c>season.event</c>): the guide's NPCs and monsters are spawning. An unknown event, or one
        /// held off by a Drift Tier lock, is false. A READ: the production answer is <c>EventManager.GetEventStatus</c>, never <c>IsEventStarted</c>, which
        /// can start or stop the event. Deliberately not a default member: an implementer that forgot it would read every seasonal guide as closed
        /// without any error (the precedent is <see cref="GetRawMinDelta"/>).
        /// </summary>
        bool IsEventActive(string eventName);

        /// <summary>
        /// True while the character is in a fellowship: Random offers a <c>group</c> guide only then. Deliberately not a default member: an
        /// implementer that forgot it would never be offered a group quest, without any error (the precedent is <see cref="GetRawMinDelta"/>).
        /// </summary>
        bool InFellowship { get; }

        /// <summary>
        /// The id of the part the player chose on this step of this guide (<see cref="QuestPartChoice"/>), or null. <see cref="QuestTrackerFocus"/> is its one
        /// reader. Deliberately not a default member: an implementer that forgot it would ignore every choice, without any error (the precedent is
        /// <see cref="GetRawMinDelta"/>).
        /// </summary>
        string ChosenPart(string guideId, string stepId);
    }
}
