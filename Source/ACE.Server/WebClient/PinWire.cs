using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Server.WebQuestStatus;

namespace ACE.Server.Pins
{
    /// <summary>Kind byte of the S2C PinUpdate header. 1 is unused (there are no deltas in v1).</summary>
    public enum PinUpdateKind : byte
    {
        Snapshot = 0,
        Disabled = 2,
    }

    [Flags]
    public enum PinFlags : byte
    {
        Quest = 1,
        Hidden = 2,
        Indoor = 4,
        OtherRealm = 8,
    }

    /// <summary>The op byte of a C2S PinRequest.</summary>
    public enum PinOp : byte
    {
        SetHere = 1,
        SetTarget = 2,
        SetMap = 3,
        Clear = 4,
        Hide = 5,
        Unhide = 6,
        Rename = 7,
        ClearAllPlayer = 8,
    }

    public readonly record struct PinWireEntry(byte Slot, PinFlags Flags, uint CellId, float X, float Y, float Z, ushort RealmId, string Label, string Place);

    public readonly record struct PinRequestBody(PinOp Op, byte Slot, uint TargetGuid, float NorthSouth, float EastWest, string Label);

    /// <summary>
    /// Pure byte-level encoder and parser for the DreamWeave world-pins feed, contract v1 (Docs/WebClient/pins-v1.md).
    /// Little-endian, no padding; a string is a u16 byte length then UTF-8. Nothing here touches a session or the network.
    /// </summary>
    public static class PinWire
    {
        public const uint Version = 1;
        public const int MaxEntries = 5;
        public const int MaxLabelBytes = 32;
        public const int MaxPlaceBytes = 48;
        public const int HeaderLength = 12;
        public const int RequestMinLength = 22;

        public static byte[] EncodeSnapshot(uint serverNowUnix, IReadOnlyList<PinWireEntry> entries)
        {
            entries ??= Array.Empty<PinWireEntry>();

            if (entries.Count > MaxEntries)
                throw new ArgumentException($"A pin update holds at most {MaxEntries} entries, got {entries.Count}.", nameof(entries));

            var sorted = entries.OrderBy(e => e.Slot).ToList();
            for (var i = 0; i < sorted.Count; i++)
            {
                if (sorted[i].Slot < 1 || sorted[i].Slot > MaxEntries)
                    throw new ArgumentException($"Pin slot {sorted[i].Slot} is outside 1..{MaxEntries}.", nameof(entries));
                if (i > 0 && sorted[i].Slot == sorted[i - 1].Slot)
                    throw new ArgumentException($"Duplicate pin slot {sorted[i].Slot}.", nameof(entries));
            }

            using var ms = new System.IO.MemoryStream();
            WriteHeader(ms, PinUpdateKind.Snapshot, (ushort)sorted.Count, serverNowUnix);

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

        /// <summary>The Disabled update: count 0, so the client clears its pins.</summary>
        public static byte[] EncodeDisabled(uint serverNowUnix)
        {
            using var ms = new System.IO.MemoryStream();
            WriteHeader(ms, PinUpdateKind.Disabled, 0, serverNowUnix);
            return ms.ToArray();
        }

        private static void WriteHeader(System.IO.Stream s, PinUpdateKind kind, ushort count, uint serverNowUnix)
        {
            Span<byte> buf = stackalloc byte[HeaderLength];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, Version);
            buf[4] = (byte)kind;
            buf[5] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(6), count);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(8), serverNowUnix);
            s.Write(buf);
        }

        private static byte[] EncodeEntryBody(PinWireEntry e)
        {
            var label = QuestStatusWire.TruncateUtf8(e.Label, MaxLabelBytes);
            var place = QuestStatusWire.TruncateUtf8(e.Place, MaxPlaceBytes);

            var b = new byte[1 + 1 + 4 + 12 + 2 + 2 + label.Length + 2 + place.Length];
            b[0] = e.Slot;
            b[1] = (byte)e.Flags;
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(2), e.CellId);
            BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(6), e.X);
            BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(10), e.Y);
            BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(14), e.Z);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(18), e.RealmId);
            var p = 20;
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p), (ushort)label.Length);
            Array.Copy(label, 0, b, p + 2, label.Length);
            p += 2 + label.Length;
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p), (ushort)place.Length);
            Array.Copy(place, 0, b, p + 2, place.Length);
            return b;
        }

        /// <summary>Parses the body of a PinSubscribe: u32 version. Version 0 or a payload under 4 bytes returns false; never throws.</summary>
        public static bool TryParseSubscribe(ReadOnlySpan<byte> payload, out uint version)
        {
            version = 0;
            if (payload.Length < 4)
                return false;

            version = BinaryPrimitives.ReadUInt32LittleEndian(payload);
            return version != 0;
        }

        /// <summary>
        /// Parses the body of a PinRequest. A payload under 22 bytes, a version other than 1, an unknown op, or a label
        /// length running past the end returns false; never throws. The label is cut to 32 bytes on a code point boundary.
        /// </summary>
        public static bool TryParseRequest(ReadOnlySpan<byte> payload, out PinRequestBody body)
        {
            body = default;
            if (payload.Length < RequestMinLength)
                return false;

            if (BinaryPrimitives.ReadUInt32LittleEndian(payload) != Version)
                return false;

            var op = payload[4];
            if (op < (byte)PinOp.SetHere || op > (byte)PinOp.ClearAllPlayer)
                return false;

            var labelLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(20));
            if (payload.Length < RequestMinLength + labelLen)
                return false;

            var raw = payload.Slice(22, labelLen).ToArray();
            string label;
            try
            {
                label = new UTF8Encoding(false, true).GetString(raw);
            }
            catch (ArgumentException)
            {
                return false;
            }

            label = Encoding.UTF8.GetString(QuestStatusWire.TruncateUtf8(label, MaxLabelBytes));

            body = new PinRequestBody(
                (PinOp)op,
                payload[5],
                BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8)),
                BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(12)),
                BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(16)),
                label);
            return true;
        }
    }
}
