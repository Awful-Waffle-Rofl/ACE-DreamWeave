using System;
using System.Globalization;

namespace ACE.Server.QuestTracker
{
    /// <summary>Where "now" sits against a seasonal guide's display window (<see cref="QuestSeason.Phase"/>).</summary>
    public enum SeasonPhase : byte
    {
        /// <summary>The guide has no window (none named, or the generator's values were refused).</summary>
        None = 0,

        /// <summary>The window starts later.</summary>
        Upcoming = 1,

        /// <summary>Now is inside the window.</summary>
        Open = 2,

        /// <summary>The window has ended and does not repeat.</summary>
        Ended = 3,
    }

    /// <summary>A seasonal guide's display window: the stopgap generator's PropertyInts 143 and 144, UTC unix seconds, moved to the year in force when it repeats. Display only, never the gate.</summary>
    public readonly record struct SeasonWindow(uint StartUnix, uint EndUnix);

    /// <summary>
    /// The seasonal gate (guide field <c>season</c>), pure over the guide and the facts. THE one place the rule and its phrases live: every call site (the
    /// random picker's eligibility, the chain, the chat Track and the web Track op, <c>/quest log</c>, <c>/quest next</c>, the v5 status bit) asks here, and the
    /// dw-web client reimplements only the phrase table, pinned by the golden strings in Docs/WebClient/quest-tracker-v5.md.
    ///
    /// The guide is <b>closed</b> when its event is not On (<see cref="IQuestTrackerFacts.IsEventActive"/>; an unknown event reads closed). It is
    /// <b>out of season</b> when it is closed and the player is not partway through it: <c>closed &amp;&amp; (!started || complete)</c>, the shape of the Locked
    /// rule (<see cref="QuestPrerequisites.IsLocked(bool, bool, bool)"/>), so an in-progress run is never gated. The event is read live, so the guide is
    /// open exactly while the quest's own spawns are running; the window only labels it.
    /// </summary>
    public static class QuestSeason
    {
        /// <summary>The fixed offset of every label: retail's windows are stamped at 05:01Z and 04:59Z, which are Eastern calendar-day boundaries. A fixed offset, not a time-zone id, so Windows and Linux hosts agree.</summary>
        public static readonly TimeSpan LabelOffset = TimeSpan.FromHours(-5);

        /// <summary>What <c>/quest next</c> and the tracker HUD say about a started run whose event has stopped.</summary>
        public const string InProgressNote = "Out of season: this quest's NPCs are gone until the event returns.";

        // ---- the rule ---------------------------------------------------------------------------------------------------

        /// <summary>True when the guide carries a <c>season</c> and its event is not On.</summary>
        public static bool Closed(QuestGuide g, IQuestTrackerFacts facts)
            => g?.Season != null && !facts.IsEventActive(g.Season.Event);

        /// <summary>
        /// THE rule: closed and (not started, or complete). A started, unfinished run is never gated; a complete repeatable guide can be, for its next run.
        /// Every other overload and every call site goes through this.
        /// </summary>
        public static bool OutOfSeason(bool closed, bool started, bool complete) => closed && (!started || complete);

        /// <summary>The same rule over the facts, for a caller that already evaluated the guide.</summary>
        public static bool OutOfSeason(QuestGuide g, IQuestTrackerFacts facts, bool started, bool complete)
            => OutOfSeason(Closed(g, facts), started, complete);

        /// <summary>The same rule over the facts, evaluating the guide only when it is closed (an all-year guide, or one in season, costs nothing extra).</summary>
        public static bool OutOfSeason(QuestGuide g, IQuestTrackerFacts facts, bool latchedDone = false)
        {
            if (!Closed(g, facts))
                return false;

            var ev = QuestTrackerEvaluator.Evaluate(g, facts, latchedDone, includeEarnsStamp: false);
            return OutOfSeason(true, ev.Started, ev.Complete);
        }

        // ---- the window --------------------------------------------------------------------------------------------------

        /// <summary>The display window of a guide in this catalog in force at <paramref name="nowUnix"/>, or null (no <c>windowGenerator</c>, or its values were refused).</summary>
        public static SeasonWindow? WindowOf(QuestGuideCatalog catalog, QuestGuide g, long nowUnix)
            => catalog == null || g?.Season == null ? null : QuestSeasonWindows.For(catalog).InForce(g.Id, nowUnix);

        /// <summary>Where <paramref name="nowUnix"/> sits against the window: the window's own check (<c>CheckRealTimeStatus</c>): before the start is Upcoming, after the end is Ended.</summary>
        public static SeasonPhase Phase(long nowUnix, SeasonWindow? window)
        {
            if (window is not SeasonWindow w)
                return SeasonPhase.None;

            if (nowUnix < w.StartUnix)
                return SeasonPhase.Upcoming;

            return nowUnix > w.EndUnix ? SeasonPhase.Ended : SeasonPhase.Open;
        }

        // ---- the phrase table (the only one) -----------------------------------------------------------------------------

        /// <summary><c>MMM d</c> of a UTC unix time at the fixed UTC-5 offset, InvariantCulture: "Dec 4".</summary>
        public static string DateLabel(long unix)
            => DateTimeOffset.FromUnixTimeSeconds(unix).ToOffset(LabelOffset).ToString("MMM d", CultureInfo.InvariantCulture);

        /// <summary>"Dec 4 - Jan 1": both ends of the window as <see cref="DateLabel"/>, joined by a space, a hyphen and a space.</summary>
        public static string Label(SeasonWindow w) => $"{DateLabel(w.StartUnix)} - {DateLabel(w.EndUnix)}";

        /// <summary>
        /// The list-row sub text. In season (event On): "Seasonal until Jan 1" inside the window, else "Seasonal". Out of season: "Out of season - returns Dec 4"
        /// (Upcoming), "Out of season - event not running" (Open, the event is Off), "Out of season - not scheduled" (Ended, or no window).
        /// </summary>
        public static string RowText(bool inSeason, SeasonPhase phase, SeasonWindow? window)
        {
            if (inSeason)
                return phase == SeasonPhase.Open && window is SeasonWindow w ? $"Seasonal until {DateLabel(w.EndUnix)}" : "Seasonal";

            return phase switch
            {
                SeasonPhase.Upcoming when window is SeasonWindow w => $"Out of season - returns {DateLabel(w.StartUnix)}",
                SeasonPhase.Open => "Out of season - event not running",
                _ => "Out of season - not scheduled",
            };
        }

        /// <summary>The parenthesised reason of a Track refusal: "Dec 4 - Jan 1" (Upcoming), "event not running" (Open), "not scheduled this year" (Ended or none).</summary>
        private static string TrackDetail(SeasonPhase phase, SeasonWindow? window)
            => phase switch
            {
                SeasonPhase.Upcoming when window is SeasonWindow w => Label(w),
                SeasonPhase.Open => "event not running",
                _ => "not scheduled this year",
            };

        /// <summary>The Track refusal: "Holly Jolly is a seasonal quest and is out of season (Dec 4 - Jan 1)." The chat and the web Track say exactly this.</summary>
        public static string TrackRefusalText(string title, SeasonPhase phase, SeasonWindow? window)
            => $"{title} is a seasonal quest and is out of season ({TrackDetail(phase, window)}).";

        /// <summary>The <c>/quest log</c> state word: "out of season (Dec 4 - Jan 1)", "out of season (event not running)", "out of season (not scheduled)".</summary>
        public static string LogStateText(SeasonPhase phase, SeasonWindow? window)
            => phase switch
            {
                SeasonPhase.Upcoming when window is SeasonWindow w => $"out of season ({Label(w)})",
                SeasonPhase.Open => "out of season (event not running)",
                _ => "out of season (not scheduled)",
            };

        /// <summary>The <c>/quest next</c> note for a tracked, not started guide that is out of season: "Not open yet: out of season (Dec 4 - Jan 1)."</summary>
        public static string NotOpenNoteText(SeasonPhase phase, SeasonWindow? window)
            => $"Not open yet: {LogStateText(phase, window)}.";

        // ---- the call-site helpers ---------------------------------------------------------------------------------------

        /// <summary>
        /// The Track refusal line, or null when the guide may be tracked. Both Track sites (the chat command and the web op) call this and nothing else,
        /// right after the Locked check, so they say the same line in the same order. <paramref name="latchedDoneId"/> is the primary's done-latch guide
        /// id (a finished manual guide counts Complete, so re-tracking it is a new run and is gated).
        /// </summary>
        public static string TrackRefusal(QuestGuide g, QuestGuideCatalog catalog, IQuestTrackerFacts facts, string latchedDoneId = null)
        {
            if (g?.Season == null)
                return null;

            var latched = latchedDoneId != null && string.Equals(g.Id, latchedDoneId, StringComparison.OrdinalIgnoreCase);

            if (!OutOfSeason(g, facts, latched))
                return null;

            var window = WindowOf(catalog, g, facts.NowUnix);
            return QuestTrackerCommandService.Clip(TrackRefusalText(g.Title, Phase(facts.NowUnix, window), window));
        }

        /// <summary>The <c>/quest log</c> state word for an entry whose flags say started / complete, or null when the guide is not out of season.</summary>
        public static string LogState(QuestGuide g, QuestGuideCatalog catalog, IQuestTrackerFacts facts, bool started, bool complete)
        {
            if (g?.Season == null || !OutOfSeason(g, facts, started, complete))
                return null;

            var window = WindowOf(catalog, g, facts.NowUnix);
            return LogStateText(Phase(facts.NowUnix, window), window);
        }

        /// <summary>
        /// The <c>/quest next</c> note for the tracked guide, or null. A started run whose event stopped: <see cref="InProgressNote"/>. A guide that is out of
        /// season and not started: the "Not open yet" line. A complete guide, an all-year guide and a guide in season: null.
        /// </summary>
        public static string NextNote(QuestGuide g, QuestGuideCatalog catalog, IQuestTrackerFacts facts, bool started, bool complete)
        {
            if (g?.Season == null || complete || !Closed(g, facts))
                return null;

            if (started)
                return InProgressNote;

            var window = WindowOf(catalog, g, facts.NowUnix);
            return QuestTrackerCommandService.Clip(NotOpenNoteText(Phase(facts.NowUnix, window), window));
        }
    }
}
