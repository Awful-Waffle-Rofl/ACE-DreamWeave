using ACE.Server.Managers;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// The quest tracker kill switch, <c>quest_tracker_enabled</c> (bool, default on, live: no restart). While it is off a subscribed
    /// session is answered with Disabled and nothing else (see <see cref="QuestTrackerFeed"/>).
    /// </summary>
    public static class QuestTrackerReplies
    {
        public static bool IsEnabled() => PropertyManager.GetBool("quest_tracker_enabled").Item;
    }
}
