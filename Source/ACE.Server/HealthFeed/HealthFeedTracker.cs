using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.CreatureFeed;

using log4net;

namespace ACE.Server.HealthFeed
{
    /// <summary>
    /// The health feed of ONE subscribed session (Docs/WebClient/health-feed-v1.md). Exists only after the session sent
    /// HealthSubscribe. The hooks, flush and threading rules are <see cref="CreatureFeedTracker{TSource, TPayload}"/>'s;
    /// "empty" here is full health, and a creature whose percent did not change is not resent.
    /// </summary>
    public sealed class HealthFeedTracker : CreatureFeedTracker<IHealthFeedSource, byte>
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <param name="seed">The creatures the session holds right now; read on the flushing thread.</param>
        /// <param name="send">Receives each encoded HealthUpdate body (everything after the opcode).</param>
        /// <param name="enabled">The live kill switch (health_feed_enabled).</param>
        public HealthFeedTracker(Func<IEnumerable<IHealthFeedSource>> seed, Action<byte[]> send, Func<bool> enabled, uint version, IFeedClock clock = null)
            : base("HealthFeed", log, HealthFeedWire.MaxEntriesPerMessage, HealthFeedWire.Version, seed, send, enabled, version, clock)
        {
        }

        private protected override uint GuidOf(IHealthFeedSource source) => source.HealthFeedGuid;

        private protected override int VersionOf(IHealthFeedSource source) => source.HealthFeedVersion;

        private protected override byte Read(IHealthFeedSource source) => source.ReadHealthPercent();

        private protected override bool IsEmpty(byte payload) => payload >= HealthPercent.Full;

        private protected override bool SameAsSent(byte sent, byte now) => sent == now;

        // Not 0: a dead creature is always deleted, and remembering it would grow the set with every kill.
        private protected override bool SurvivesForget(byte sent) => sent > 0 && sent < HealthPercent.Full;

        private protected override byte[] Encode(bool snapshot, IReadOnlyList<(uint Guid, byte Payload)> entries)
            => HealthFeedWire.EncodeUpdate(snapshot ? HealthFeedKind.Snapshot : HealthFeedKind.Delta,
                entries.Select(e => new HealthFeedEntry(e.Guid, e.Payload)).ToList());

        private protected override byte[] EncodeDisabled() => HealthFeedWire.EncodeDisabled();
    }
}
