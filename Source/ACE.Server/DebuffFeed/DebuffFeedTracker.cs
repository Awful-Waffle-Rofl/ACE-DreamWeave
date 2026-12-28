using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.CreatureFeed;

using log4net;

namespace ACE.Server.DebuffFeed
{
    /// <summary>Millisecond clock of the debuff feed tracker; a test moves it by hand.</summary>
    public interface IDebuffFeedClock : IFeedClock
    {
    }

    /// <summary>
    /// The debuff feed of ONE subscribed session (Docs/WebClient/debuff-feed-v1.md). Exists only after the session sent
    /// DebuffSubscribe. The hooks, flush and threading rules are <see cref="CreatureFeedTracker{TSource, TPayload}"/>'s;
    /// "empty" here is a creature with no debuffs.
    /// </summary>
    public sealed class DebuffFeedTracker : CreatureFeedTracker<IDebuffFeedSource, DebuffSpell[]>
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <param name="seed">
        /// The creatures the session holds right now. Read on the flushing thread on the first flush, a resync, a
        /// re-enable, queue overflow and every 5 s sweep (to reconcile against creatures forgotten on a path no hook covers).
        /// </param>
        /// <param name="send">Receives each encoded DebuffUpdate body (everything after the opcode).</param>
        /// <param name="enabled">The live kill switch (debuff_feed_enabled).</param>
        public DebuffFeedTracker(Func<IEnumerable<IDebuffFeedSource>> seed, Action<byte[]> send, Func<bool> enabled, uint version, IDebuffFeedClock clock = null)
            : base("DebuffFeed", log, DebuffFeedWire.MaxEntriesPerMessage, DebuffFeedWire.Version, seed, send, enabled, version, clock)
        {
        }

        private protected override uint GuidOf(IDebuffFeedSource source) => source.DebuffFeedGuid;

        private protected override int VersionOf(IDebuffFeedSource source) => source.DebuffFeedVersion;

        private protected override DebuffSpell[] Read(IDebuffFeedSource source)
            => source.ReadDebuffs()?.ToArray() ?? Array.Empty<DebuffSpell>();

        private protected override bool IsEmpty(DebuffSpell[] payload) => payload.Length == 0;

        // A culled creature's debuffs can go before it is seen again (a dispel, or one that never expires and so is not
        // counted down by the client), and the client would keep drawing them.
        private protected override bool SurvivesForget(DebuffSpell[] sent) => true;

        private protected override byte[] Encode(bool snapshot, IReadOnlyList<(uint Guid, DebuffSpell[] Payload)> entries)
            => DebuffFeedWire.EncodeUpdate(snapshot ? DebuffFeedKind.Snapshot : DebuffFeedKind.Delta,
                entries.Select(e => new DebuffFeedEntry { Guid = e.Guid, Spells = e.Payload }).ToList());

        private protected override byte[] EncodeDisabled() => DebuffFeedWire.EncodeDisabled();
    }
}
