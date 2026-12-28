using System.Collections.Generic;
using System.Linq;
using System.Threading;

using ACE.Server.DebuffFeed;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// DreamWeave debuff feed (Docs/WebClient/debuff-feed-v1.md): the per-session tracker. Null unless this session sent
    /// DebuffSubscribe (0x44570012), which the retail client never does, so a desktop player pays one null check at each
    /// hook site and is never sent a 0x4457 debuff message.
    /// </summary>
    partial class Player
    {
        private DebuffFeedTracker debuffFeed;

        public DebuffFeedTracker DebuffFeed
        {
            get => Volatile.Read(ref debuffFeed);
            internal set => Volatile.Write(ref debuffFeed, value);
        }

        /// <summary>
        /// Handles an accepted DebuffSubscribe. The first one creates the tracker (its first flush sends a Snapshot, or
        /// Disabled when the feed is switched off); a later one forces a resync Snapshot.
        /// </summary>
        public void SubscribeDebuffFeed(uint version)
        {
            var existing = DebuffFeed;

            if (existing != null)
            {
                existing.RequestResync(version);
                return;
            }

            var session = Session;

            var tracker = new DebuffFeedTracker(
                DebuffFeedSeed,
                body => session?.Network.EnqueueSend(new GameMessageDebuffUpdate(body)),
                () => PropertyManager.GetBool("debuff_feed_enabled").Item,
                version);

            if (Interlocked.CompareExchange(ref debuffFeed, tracker, null) != null)
                DebuffFeed.RequestResync(version);
        }

        /// <summary>The creatures this session holds a CreateObject for. A player never tracks itself, so it is never in the seed.</summary>
        private IEnumerable<IDebuffFeedSource> DebuffFeedSeed()
            => DebuffFeedSeedFilter(GetKnownObjects(), Adminvision, HideSkyDecor);

        /// <summary>
        /// The known objects minus the two kinds TrackObject keeps known but never sends (Visibility objects without
        /// Adminvision, and sky decor this client opted out of), then only the creatures.
        /// </summary>
        internal static IEnumerable<IDebuffFeedSource> DebuffFeedSeedFilter(IEnumerable<WorldObject> known, bool adminvision, bool hideSkyDecor)
            => FeedSeedCreatures(known, adminvision, hideSkyDecor);

        /// <summary>The seed of both creature feeds (debuff and health).</summary>
        private static IEnumerable<Creature> FeedSeedCreatures(IEnumerable<WorldObject> known, bool adminvision, bool hideSkyDecor)
            => known
                .Where(wo => !wo.Visibility || adminvision)
                .Where(wo => !wo.IsSkyDecor || ShouldSendToClient(wo, hideSkyDecor))
                .OfType<Creature>();
    }
}
