using System;

using ACE.Server.QuestTracker;

namespace ACE.Server.AutoTest
{
    /// <summary>The reply codes and comparisons behind <c>/test track</c> and <c>/test assert tracked</c>. Pure.</summary>
    internal static class AutoTestTrackPlan
    {
        /// <summary>The ERR reason for a Track refusal (<see cref="QuestTrackerCommandService.CheckTrackable"/>), or null when tracking is allowed.</summary>
        public static string ReasonOf(TrackRefusalKind kind) => kind switch
        {
            TrackRefusalKind.Locked => "locked",
            TrackRefusalKind.OutOfSeason => "outofseason",
            TrackRefusalKind.NotInArea => "notinarea",
            _ => null,
        };

        /// <summary>The guide id a PropertyString QuestTrackerPrimary value names (latched or not), or "none" when it names none.</summary>
        public static string TrackedId(string primary)
            => QuestTrackerPrimary.Parse(primary, out var id, out _) == PrimaryKind.Quest ? id : "none";

        /// <summary>assert tracked: the wanted guide (or "none") against the persisted primary value, ignoring case.</summary>
        public static bool IsTracked(string primary, string wantedGuideIdOrNone)
            => string.Equals(TrackedId(primary), wantedGuideIdOrNone, StringComparison.OrdinalIgnoreCase);
    }
}
