namespace ACE.Server.QuestStatus
{
    /// <summary>
    /// The marker one NPC shows one character in the web client. The numeric values are the wire values of the
    /// future quest-status feed (design doc section 4), so they never change. They are NOT the priority order:
    /// TurnIn outranks Available, which outranks InProgress - use <see cref="QuestMarkerRank"/> to compare.
    /// </summary>
    public enum QuestMarker : byte
    {
        /// <summary>No marker.</summary>
        None = 0,

        /// <summary>Yellow "?": a quest is available to this character.</summary>
        Available = 1,

        /// <summary>Grey "?": the character started a quest this NPC owns and something is still left to hand in.</summary>
        InProgress = 2,

        /// <summary>Green "!": the character can turn something in right now.</summary>
        TurnIn = 3,
    }

    /// <summary>
    /// Priority order of <see cref="QuestMarker"/>: TurnIn > Available > InProgress > None.
    /// </summary>
    public static class QuestMarkerRank
    {
        public static int Of(QuestMarker status)
        {
            switch (status)
            {
                case QuestMarker.TurnIn: return 3;
                case QuestMarker.Available: return 2;
                case QuestMarker.InProgress: return 1;
                default: return 0;
            }
        }

        public static QuestMarker FromRank(int rank)
        {
            switch (rank)
            {
                case 3: return QuestMarker.TurnIn;
                case 2: return QuestMarker.Available;
                case 1: return QuestMarker.InProgress;
                default: return QuestMarker.None;
            }
        }
    }
}
