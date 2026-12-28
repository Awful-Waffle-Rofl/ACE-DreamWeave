using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Server.QuestStatus;

namespace ACE.Server.WebQuestStatus
{
    /// <summary>Kind byte of the S2C update header.</summary>
    public enum QuestStatusKind : byte
    {
        Snapshot = 0,
        Delta = 1,
        Disabled = 2,
    }

    /// <summary>One entry of a QuestStatusUpdate. The TEXT flag is set when Title or Hint is non-null.</summary>
    public sealed class QuestStatusEntry
    {
        public uint Guid;
        public QuestMarker Status;

        /// <summary>When set, the FLIP flag is written: at this Unix time the marker becomes <see cref="FlipStatus"/>.</summary>
        public uint? FlipAtUnix;
        public QuestMarker FlipStatus;

        public string Title;
        public string Hint;
    }

    /// <summary>
    /// Pure byte-level encoder and parser for the DreamWeave quest-status feed, contract v1
    /// (Docs/WebClient/quest-status-v1.md). Little-endian, no padding; a string is a u16 byte length then UTF-8.
    /// Nothing here touches a session or the network.
    /// </summary>
    public static class QuestStatusWire
    {
        public const uint Version = 1;
        public const int MaxEntries = 1024;
        public const int MaxTitleBytes = 64;
        public const int MaxHintBytes = 160;
        public const int HeaderLength = 12;

        public const byte FlagFlip = 0x01;
        public const byte FlagText = 0x02;

        /// <summary>
        /// Encodes the body of a QuestStatusUpdate (everything after the opcode). Entries are written sorted by guid
        /// (stable for equal guids). More than <see cref="MaxEntries"/> entries is rejected: the caller splits.
        /// A Disabled update must have no entries.
        /// </summary>
        public static byte[] EncodeUpdate(QuestStatusKind kind, uint serverNowUnix, IReadOnlyCollection<QuestStatusEntry> entries)
        {
            entries ??= Array.Empty<QuestStatusEntry>();

            if (entries.Count > MaxEntries)
                throw new ArgumentException($"A quest status update holds at most {MaxEntries} entries, got {entries.Count}.", nameof(entries));
            if (kind == QuestStatusKind.Disabled && entries.Count != 0)
                throw new ArgumentException("A Disabled update has no entries.", nameof(entries));

            using var ms = new System.IO.MemoryStream();
            Span<byte> buf = stackalloc byte[HeaderLength];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, Version);
            buf[4] = (byte)kind;
            buf[5] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(6), (ushort)entries.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(8), serverNowUnix);
            ms.Write(buf);

            var sorted = entries.OrderBy(x => x.Guid).ToList();
            for (var i = 1; i < sorted.Count; i++)
            {
                if (sorted[i].Guid == sorted[i - 1].Guid)
                    throw new ArgumentException($"Duplicate guid 0x{sorted[i].Guid:X8} in a quest status update.", nameof(entries));
            }

            foreach (var e in sorted)
            {
                var body = EncodeEntryBody(e);
                var len = new byte[2];
                BinaryPrimitives.WriteUInt16LittleEndian(len, (ushort)body.Length);
                ms.Write(len, 0, 2);
                ms.Write(body, 0, body.Length);
            }

            return ms.ToArray();
        }

        /// <summary>The Disabled update: count 0, so the client clears its store.</summary>
        public static byte[] EncodeDisabled(uint serverNowUnix) => EncodeUpdate(QuestStatusKind.Disabled, serverNowUnix, null);

        private static byte[] EncodeEntryBody(QuestStatusEntry e)
        {
            var hasFlip = e.FlipAtUnix.HasValue;

            if (e.Status > QuestMarker.TurnIn)
                throw new ArgumentOutOfRangeException(nameof(e), e.Status, "Status is not a v1 marker status.");
            if (hasFlip && e.FlipStatus > QuestMarker.TurnIn)
                throw new ArgumentOutOfRangeException(nameof(e), e.FlipStatus, "FlipStatus is not a v1 marker status.");

            var hasText = e.Title != null || e.Hint != null;

            var title = hasText ? TruncateUtf8(e.Title ?? "", MaxTitleBytes) : null;
            var hint = hasText ? TruncateUtf8(e.Hint ?? "", MaxHintBytes) : null;

            var length = 4 + 1 + 1;
            if (hasFlip) length += 5;
            if (hasText) length += 2 + title.Length + 2 + hint.Length;

            var b = new byte[length];
            BinaryPrimitives.WriteUInt32LittleEndian(b, e.Guid);
            b[4] = (byte)e.Status;
            b[5] = (byte)((hasFlip ? FlagFlip : 0) | (hasText ? FlagText : 0));
            var p = 6;

            if (hasFlip)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p), e.FlipAtUnix.Value);
                b[p + 4] = (byte)e.FlipStatus;
                p += 5;
            }

            if (hasText)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p), (ushort)title.Length);
                Array.Copy(title, 0, b, p + 2, title.Length);
                p += 2 + title.Length;
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p), (ushort)hint.Length);
                Array.Copy(hint, 0, b, p + 2, hint.Length);
            }

            return b;
        }

        /// <summary>UTF-8 bytes of <paramref name="s"/>, cut to at most <paramref name="maxBytes"/> on a code point boundary.</summary>
        public static byte[] TruncateUtf8(string s, int maxBytes)
        {
            var bytes = Encoding.UTF8.GetBytes(s ?? "");
            if (bytes.Length <= maxBytes)
                return bytes;

            var cut = maxBytes;
            // A continuation byte is 10xxxxxx; back off until the cut lands on a lead byte (or ASCII).
            while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
                cut--;

            return bytes.AsSpan(0, cut).ToArray();
        }

        /// <summary>
        /// Parses the body of a QuestStatusSubscribe (everything after the opcode): u32 version, u32 flags. Extra
        /// trailing bytes are ignored. A short payload returns false; this never throws.
        /// </summary>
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
