using System.Collections.Generic;
using System.Threading;

using ACE.Server.HealthFeed;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// DreamWeave health feed (Docs/WebClient/health-feed-v1.md): the per-session tracker. Null unless this session sent
    /// HealthSubscribe (0x44570018), which the retail client never does, so a desktop player pays one null check at each
    /// hook site and is never sent a 0x4457 health message.
    /// </summary>
    partial class Player
    {
        private HealthFeedTracker healthFeed;

        public HealthFeedTracker HealthFeed
        {
            get => Volatile.Read(ref healthFeed);
            internal set => Volatile.Write(ref healthFeed, value);
        }

        /// <summary>
        /// Handles an accepted HealthSubscribe. The first one creates the tracker (its first flush sends a Snapshot, or
        /// Disabled when the feed is switched off); a later one forces a resync Snapshot.
        /// </summary>
        public void SubscribeHealthFeed(uint version)
        {
            var existing = HealthFeed;

            if (existing != null)
            {
                existing.RequestResync(version);
                return;
            }

            var session = Session;

            var tracker = new HealthFeedTracker(
                HealthFeedSeed,
                body => session?.Network.EnqueueSend(new GameMessageHealthUpdate(body)),
                () => PropertyManager.GetBool("health_feed_enabled").Item,
                version);

            if (Interlocked.CompareExchange(ref healthFeed, tracker, null) != null)
                HealthFeed.RequestResync(version);
        }

        /// <summary>The creatures this session holds a CreateObject for; coverage is decided when each one is read.</summary>
        private IEnumerable<IHealthFeedSource> HealthFeedSeed()
            => FeedSeedCreatures(GetKnownObjects(), Adminvision, HideSkyDecor);
    }
}
