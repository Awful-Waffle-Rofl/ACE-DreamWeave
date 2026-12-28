using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.DebuffFeed
{
    /// <summary>
    /// Pure byte-level encoder and parser for the DreamWeave debuff feed, contract v1
    /// (Docs/WebClient/debuff-feed-v1.md). Little-endian, no padding. Nothing here touches a session or the network.
    /// </summary>
    public static class DebuffFeedWire
    {
        public const uint Version = 1;
        public const int HeaderLength = 12;
        public const int MaxEntriesPerMessage = 256;

        /// <summary>
        /// Encodes the body of a DebuffUpdate (everything after the opcode). Entries are written sorted by guid as
        /// unsigned 32-bit numbers. A duplicate guid, more than <see cref="MaxEntriesPerMessage"/> entries, a Disabled
        /// update with entries, an entry with more than 65535 spells or an undefined kind is rejected.
        /// </summary>
        public static byte[] EncodeUpdate(DebuffFeedKind kind, IReadOnlyCollection<DebuffFeedEntry> entries)
        {
            entries ??= Array.Empty<DebuffFeedEntry>();

            if (!Enum.IsDefined(typeof(DebuffFeedKind), kind))
                throw new ArgumentException($"Undefined debuff feed kind {(byte)kind}.", nameof(kind));
            if (entries.Count > MaxEntriesPerMessage)
                throw new ArgumentException($"A debuff update holds at most {MaxEntriesPerMessage} entries, got {entries.Count}.", nameof(entries));
            if (kind == DebuffFeedKind.Disabled && entries.Count != 0)
                throw new ArgumentException("A Disabled debuff update carries no entries.", nameof(entries));

            var sorted = entries.OrderBy(e => e.Guid).ToList();
            for (var i = 1; i < sorted.Count; i++)
                if (sorted[i].Guid == sorted[i - 1].Guid)
                    throw new ArgumentException($"Guid 0x{sorted[i].Guid:X8} appears twice in one debuff update.", nameof(entries));

            // Snapshot each spell list once, so a list another thread grows between the passes cannot overrun the buffer.
            var lists = new IReadOnlyList<DebuffSpell>[sorted.Count];
            var length = HeaderLength;
            for (var k = 0; k < sorted.Count; k++)
            {
                var e = sorted[k];
                var spells = e.Spells ?? Array.Empty<DebuffSpell>();
                var n = spells.Count;
                if (n > ushort.MaxValue)
                    throw new ArgumentException($"Entry 0x{e.Guid:X8} has {n} spells; the limit is {ushort.MaxValue}.", nameof(entries));
                lists[k] = spells.ToArray();
                length += 6 + lists[k].Count * 8;
            }

            var buf = new byte[length];
            var span = buf.AsSpan();
            BinaryPrimitives.WriteUInt32LittleEndian(span, Version);
            buf[4] = (byte)kind;
            // bytes 5..7 reserved, zero
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8), (uint)sorted.Count);

            var pos = HeaderLength;
            for (var k = 0; k < sorted.Count; k++)
            {
                var e = sorted[k];
                var spells = lists[k];
                var n = spells.Count;
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos), e.Guid);
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(pos + 4), (ushort)n);
                pos += 6;
                for (var i = 0; i < n; i++)
                {
                    var s = spells[i];
                    BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(pos), s.SpellId);
                    BinaryPrimitives.WriteSingleLittleEndian(span.Slice(pos + 4), s.RemainingSeconds);
                    pos += 8;
                }
            }

            return buf;
        }

        public static byte[] EncodeDisabled() => EncodeUpdate(DebuffFeedKind.Disabled, Array.Empty<DebuffFeedEntry>());

        /// <summary>Reads a C2S DebuffSubscribe body (u32 version, u32 flags). A short payload is false; trailing bytes are ignored. Never throws.</summary>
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
