using System;
using System.Collections.Generic;

namespace ACE.Server.Pins
{
    /// <summary>
    /// The per-session half of the world-pins feed (Docs/WebClient/pins-v1.md). It decides WHEN a Snapshot or Disabled update
    /// goes out; the Player supplies the bytes' content and the send. Nothing is sent to a session that never subscribed.
    /// A Snapshot goes out on the first flush after Subscribe (and after every re-Subscribe), and after any change, at most
    /// once per flush however many changes there were. When the kill switch turns off, one Disabled goes out and nothing
    /// more until it turns on again, which sends a Snapshot. Pure: delegates only, no Player or session.
    /// </summary>
    public sealed class PinFeed
    {
        private readonly Action<byte[]> send;
        private readonly Func<bool> enabled;
        private readonly Func<uint> nowUnix;
        private readonly object sync = new object();

        private bool subscribed;
        // Volatile and written without the lock: MarkDirty is called by code that holds the player's pin lock, while Flush
        // holds `sync` and then asks for that same pin lock (the snapshot). A MarkDirty that took `sync` would deadlock.
        private volatile bool dirty;
        private bool disabledSent;

        public PinFeed(Action<byte[]> send, Func<bool> enabled, Func<uint> nowUnix)
        {
            this.send = send ?? throw new ArgumentNullException(nameof(send));
            this.enabled = enabled ?? throw new ArgumentNullException(nameof(enabled));
            this.nowUnix = nowUnix ?? throw new ArgumentNullException(nameof(nowUnix));
        }

        /// <summary>The session sent PinSubscribe. The next flush sends a Snapshot (or Disabled); a repeat forces a resync.</summary>
        public void Subscribe()
        {
            lock (sync)
            {
                subscribed = true;
                dirty = true;
                disabledSent = false;
            }
        }

        /// <summary>The pins changed. Costs nothing for a session that never subscribed.</summary>
        public void MarkDirty() => dirty = true;

        /// <summary>
        /// Once per player tick. <paramref name="snapshot"/> is called only when a Snapshot is actually sent.
        /// </summary>
        public void Flush(Func<IReadOnlyList<PinWireEntry>> snapshot)
        {
            byte[] body;

            lock (sync)
            {
                if (!subscribed)
                    return;

                if (!enabled())
                {
                    dirty = false;

                    if (disabledSent)
                        return;

                    disabledSent = true;
                    body = PinWire.EncodeDisabled(nowUnix());
                }
                else
                {
                    if (disabledSent)
                    {
                        disabledSent = false;
                        dirty = true;
                    }

                    if (!dirty)
                        return;

                    dirty = false;
                    body = PinWire.EncodeSnapshot(nowUnix(), snapshot());
                }
            }

            send(body);
        }
    }
}
