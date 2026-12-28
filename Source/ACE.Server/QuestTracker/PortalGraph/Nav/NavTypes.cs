namespace ACE.Server.QuestTracker.Portals.Nav
{
    /// <summary>One step of a Nav route (Docs/WebClient/nav-route-v1.md). Values are wire bytes.</summary>
    public enum NavStepKind : byte { Walk = 0, Portal = 1, Talk = 2, Recall = 3, Gem = 4 }

    /// <summary>Per-step flags (wire bits).</summary>
    [System.Flags]
    public enum NavStepFlags : byte { None = 0, Locked = 1, Indoor = 2, NoWaypoint = 4, ToIndoor = 8 }

    /// <summary>Why a route is cleared or absent (wire byte).</summary>
    public enum NavClearReason : byte { None = 0, Stopped = 1, Arrived = 2, TargetGone = 3, NoRoute = 4, OtherRealm = 5, NotHere = 6, GraphFailed = 7, Disabled = 8, NotReady = 9, TooSoon = 10 }
}
