using System.Collections.Generic;
using System.Linq;
using System.Threading;

using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.QuestStatus;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// DreamWeave quest-status feed (Docs/WebClient/quest-status-v1.md): the per-session tracker. Null unless this
    /// session sent QuestStatusSubscribe (0x44570003), which the retail client never does, so a desktop player pays one
    /// null check at each hook site and is never sent a 0x4457 message.
    /// </summary>
    partial class Player
    {
        private QuestStatusTracker questStatus;

        public QuestStatusTracker QuestStatus
        {
            get => Volatile.Read(ref questStatus);
            internal set => Volatile.Write(ref questStatus, value);
        }

        /// <summary>
        /// Handles an accepted QuestStatusSubscribe. The first one creates the tracker (its first flush sends a Snapshot,
        /// or Disabled when the feed is switched off); a later one forces a resync Snapshot.
        /// </summary>
        public void SubscribeQuestStatus(uint version)
        {
            var existing = QuestStatus;

            if (existing != null)
            {
                existing.RequestResync(version);
                return;
            }

            var session = Session;

            var tracker = new QuestStatusTracker(
                new PlayerQuestStatusFacts(this, WorldQuestStatusQuestCache.Instance),
                QuestStatusSeed,
                body => session?.Network.EnqueueSend(new GameMessageQuestStatusUpdate(body)),
                () => PropertyManager.GetBool("quest_status_feed_enabled").Item,
                version,
                questCache: WorldQuestStatusQuestCache.Instance);

            if (Interlocked.CompareExchange(ref questStatus, tracker, null) != null)
                QuestStatus.RequestResync(version);
        }

        /// <summary>
        /// The objects this session holds a CreateObject for, as candidates: the known objects minus the two kinds
        /// TrackObject keeps known but never sends (Visibility objects without Adminvision, and sky decor this client
        /// opted out of).
        /// </summary>
        private IEnumerable<(uint Guid, object Source)> QuestStatusSeed()
            => QuestStatusSeedFilter(GetKnownObjects(), Adminvision, HideSkyDecor);

        /// <summary>
        /// (guid, object) for every known object that can be a candidate. Allocation-free per object apart from the
        /// tuple: the tracker builds a candidate only for a guid it does not already hold.
        /// </summary>
        internal static IEnumerable<(uint Guid, object Source)> QuestStatusSeedFilter(IEnumerable<WorldObject> known, bool adminvision, bool hideSkyDecor)
            => known
                .Where(wo => !wo.Visibility || adminvision)
                .Where(wo => !wo.IsSkyDecor || ShouldSendToClient(wo, hideSkyDecor))
                .Where(QuestStatusCandidate.IsCandidate)
                .Select(wo => (wo.Guid.Full, (object)wo));
    }
}
