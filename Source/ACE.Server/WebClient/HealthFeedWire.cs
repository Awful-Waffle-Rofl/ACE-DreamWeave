using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.HealthFeed
{
    /// <summary>
    /// Pure byte-level encoder and parser for the DreamWeave health feed, contract v1
    /// (Docs/WebClient/health-feed-v1.md). Little-endian, no padding. Nothing here touches a session or the network.
    /// </summary>
    public static class HealthFeedWire
    {
        public const uint Version = 1;
        public const int HeaderLength = 12;
        public const int EntryLength = 5;
        public const int MaxEntriesPerMessage = 256;

        /// <summary>
        /// Encodes the body of a HealthUpdate (everything after the opcode). Entries are written sorted by guid as
        /// unsigned 32-bit numbers. A duplicate guid, more than <see cref="MaxEntriesPerMessage"/> entries, a Disabled
        /// update with entries, a percent over 100 or an undefined kind is rejected.
        /// </summary>
        public static byte[] EncodeUpdate(HealthFeedKind kind, IReadOnlyCollection<HealthFeedEntry> entries)
        {
            entries ??= Array.Empty<HealthFeedEntry>();

            if (!Enum.IsDefined(typeof(HealthFeedKind), kind))
                throw new ArgumentException($"Undefined health feed kind {(byte)kind}.", nameof(kind));
            if (entries.Count > MaxEntriesPerMessage)
                throw new ArgumentException($"A health update holds at most {MaxEntriesPerMessage} entries, got {entries.Count}.", nameof(entries));
            if (kind == HealthFeedKind.Disabled && entries.Count != 0)
                throw new ArgumentException("A Disabled health update carries no entries.", nameof(entries));

            var sorted = entries.OrderBy(e => e.Guid).ToList();
            for (var i = 0; i < sorted.Count; i++)
            {
                if (i > 0 && sorted[i].Guid == sorted[i - 1].Guid)
                    throw new ArgumentException($"Guid 0x{sorted[i].Guid:X8} appears twice in one health update.", nameof(entries));
                if (sorted[i].Percent > HealthPercent.Full)
                    throw new ArgumentException($"Entry 0x{sorted[i].Guid:X8} has percent {sorted[i].Percent}.", nameof(entries));
            }

            var buf = new byte[HeaderLength + sorted.Count * EntryLength];
            var span = buf.AsSpan();
            BinaryPrimitives.WriteUInt32LittleEndian(span, Version);
            buf[4] = (byte)kind;
            // bytes 5..7 reserved, zero
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8), (uint)sorted.Count);

            var pos = HeaderLength;
            foreach (var e in sorted)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos), e.Guid);
                buf[pos + 4] = e.Percent;
                pos += EntryLength;
            }

            return buf;
        }

        public static byte[] EncodeDisabled() => EncodeUpdate(HealthFeedKind.Disabled, Array.Empty<HealthFeedEntry>());

        /// <summary>Reads a C2S HealthSubscribe body (u32 version, u32 flags). A short payload is false; trailing bytes are ignored. Never throws.</summary>
        public static bool TryParseSubscribe(ReadOnlySpan<byte> payload, out uint version, out uint flags)
        {
            version = 0;
            flags = 0;

            if (payload.Length < 8)
                return false;

            version = BinaryPrimitives.ReadUInt32LittleEndian(payload);
            flags = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4));
            return true;
        }
    }
}
