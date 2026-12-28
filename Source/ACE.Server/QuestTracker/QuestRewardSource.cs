namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// The seam through which a guide's reward block reaches the v2 quest block tail. <see cref="QuestRewardService"/> is the server's
    /// implementation (set on <see cref="QuestTrackerFeedEnvironment.Rewards"/>); <see cref="UnknownQuestRewardSource"/> answers
    /// every guide with rewardStatus Unknown and no lines. Called on the feed's flushing thread, so an implementation must not block:
    /// answer Pending while a summary is still being computed, and change <see cref="Epoch"/> when it finishes so the feed re-sends.
    /// </summary>
    public interface IQuestRewardSource
    {
        QuestRewardBlock Get(QuestGuide guide);

        /// <summary>Changes whenever a background computation finished (a Pending answer may now be a Derived or Unknown one).</summary>
        int Epoch { get; }
    }

    /// <summary>The default: nothing is derived, so the client shows "Reward not listed". Never a guess.</summary>
    public sealed class UnknownQuestRewardSource : IQuestRewardSource
    {
        public static readonly UnknownQuestRewardSource Instance = new();

        public QuestRewardBlock Get(QuestGuide guide) => QuestRewardBlock.Unknown;

        public int Epoch => 0;
    }
}
