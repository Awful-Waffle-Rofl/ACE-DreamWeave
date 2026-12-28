using System;
using System.Buffers.Binary;
using System.Collections.Generic;

using ACE.Server.WebQuestStatus;

namespace ACE.Server.QuestTracker.Portals.Nav
{
    /// <summary>Kind byte of the S2C NavRoute header.</summary>
    public enum NavRouteKind : byte
    {
        Snapshot = 0,
        Cleared = 1,
        Disabled = 2,
        Pending = 3,
    }

    /// <summary>The op byte of a C2S NavRequest.</summary>
    public enum NavOp : byte
    {
        Subscribe = 0,
        Start = 1,
        Stop = 2,
        StartGuide = 3,
    }

    /// <summary>One C2S NavRequest. <see cref="GuideId"/> is set by StartGuide only; null on the other ops.</summary>
    public readonly record struct NavRequest(NavOp Op, byte Indicator, ushort RequestId = 0, string GuideId = null);

    public sealed record NavStepView(
        NavStepKind Kind, NavStepFlags Flags, uint Cell, float X, float Y, float Z, ushort Realm, float Distance,
        uint ToCell, float ToX, float ToY, float ToZ, string Label);

    /// <summary>
    /// Pure byte-level encoder and parser for the DreamWeave Nav-to route feed, contract v1 (Docs/WebClient/nav-route-v1.md).
    /// Little-endian, no padding; a string is a u16 byte length then UTF-8. Nothing here touches a session or the network.
    /// </summary>
    public static class NavRouteWire
    {
        public const uint Version = 1;
        public const int HeaderLength = 16;
        public const int RequestLength = 8;
        public const int MaxSteps = 16;
        public const int MaxLabelBytes = 64;
        public const int MaxIndicator = 5;

        /// <summary>The indicator of a StartGuide and of its answer; no other op may name it.</summary>
        public const byte GuideIndicator = 6;

        public const int MaxGuideIdBytes = 48;

        // entry bytes after the entryLength field, before the label: kind, flags, cell, xyz, realm, distance, toCell, toXyz
        private const int EntryFixedLength = 1 + 1 + 4 + 12 + 2 + 4 + 4 + 12;

        public static byte[] EncodeSnapshot(uint serverNowUnix, byte indicator, byte current, IReadOnlyList<NavStepView> steps, ushort requestId = 0)
        {
            steps ??= Array.Empty<NavStepView>();
            if (steps.Count > MaxSteps)
                throw new ArgumentException($"A nav route holds at most {MaxSteps} steps, got {steps.Count}.", nameof(steps));

            using var ms = new System.IO.MemoryStream();
            WriteHeader(ms, NavRouteKind.Snapshot, indicator, (ushort)steps.Count, serverNowUnix, current, NavClearReason.None, requestId);

            foreach (var s in steps)
            {
                var label = QuestStatusWire.TruncateUtf8(s.Label, MaxLabelBytes);
                var b = new byte[2 + EntryFixedLength + 2 + label.Length];
                BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)(EntryFixedLength + 2 + label.Length));
                b[2] = (byte)s.Kind;
                b[3] = (byte)s.Flags;
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), s.Cell);
                BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(8), s.X);
                BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(12), s.Y);
                BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(16), s.Z);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(20), s.Realm);
                BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(22), s.Distance);
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(26), s.ToCell);
                BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(30), s.ToX);
                BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(34), s.ToY);
                BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(38), s.ToZ);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(42), (ushort)label.Length);
                Array.Copy(label, 0, b, 44, label.Length);
                ms.Write(b, 0, b.Length);
            }

            return ms.ToArray();
        }

        /// <summary>The Cleared update: count 0; the client drops the route for that indicator.</summary>
        public static byte[] EncodeCleared(uint serverNowUnix, byte indicator, NavClearReason reason, ushort requestId = 0)
        {
            using var ms = new System.IO.MemoryStream();
            WriteHeader(ms, NavRouteKind.Cleared, indicator, 0, serverNowUnix, 0, reason, requestId);
            return ms.ToArray();
        }

        /// <summary>The Pending update. The server no longer sends it; the kind stays reserved and its golden stays pinned.</summary>
        public static byte[] EncodePending(uint serverNowUnix, byte indicator)
        {
            using var ms = new System.IO.MemoryStream();
            WriteHeader(ms, NavRouteKind.Pending, indicator, 0, serverNowUnix, 0, NavClearReason.None, 0);
            return ms.ToArray();
        }

        /// <summary>The Disabled update: the feature is off; count 0.</summary>
        public static byte[] EncodeDisabled(uint serverNowUnix, ushort requestId = 0)
        {
            using var ms = new System.IO.MemoryStream();
            WriteHeader(ms, NavRouteKind.Disabled, 0, 0, serverNowUnix, 0, NavClearReason.None, requestId);
            return ms.ToArray();
        }

        private static void WriteHeader(System.IO.Stream s, NavRouteKind kind, byte indicator, ushort count, uint serverNowUnix, byte current, NavClearReason reason, ushort requestId)
        {
            Span<byte> buf = stackalloc byte[HeaderLength];
            buf.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(buf, Version);
            buf[4] = (byte)kind;
            buf[5] = indicator;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(6), count);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(8), serverNowUnix);
            buf[12] = current;
            buf[13] = (byte)reason;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(14), requestId);
            s.Write(buf);
        }

        /// <summary>
        /// Parses a NavRequest: u32 version (1), u8 op (0..3), u8 indicator, u16 requestId (0 from an older client), and for StartGuide a guideId
        /// (u16 length, then 1 to <see cref="MaxGuideIdBytes"/> bytes of UTF-8). Ops 0 to 2 take an indicator of 0 to 5, StartGuide takes
        /// <see cref="GuideIndicator"/> only. A payload under 8 bytes, a version other than 1, an unknown op, a wrong indicator or a bad guideId
        /// returns false; never throws. Trailing bytes are ignored.
        /// </summary>
        public static bool TryParseRequest(ReadOnlySpan<byte> payload, out NavRequest request)
        {
            request = default;
            if (payload.Length < RequestLength)
                return false;

            if (BinaryPrimitives.ReadUInt32LittleEndian(payload) != Version)
                return false;

            var op = payload[4];
            if (op > (byte)NavOp.StartGuide)
                return false;

            var indicator = payload[5];
            string guideId = null;

            if (op == (byte)NavOp.StartGuide)
            {
                if (indicator != GuideIndicator || !TryReadGuideId(payload.Slice(RequestLength), out guideId))
                    return false;
            }
            else if (indicator > MaxIndicator)
                return false;

            request = new NavRequest((NavOp)op, indicator, BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(6)), guideId);
            return true;
        }

        /// <summary>The string of a StartGuide. The claimed length is judged against the cap and the bytes really there before anything is made from it.</summary>
        private static bool TryReadGuideId(ReadOnlySpan<byte> rest, out string guideId)
        {
            guideId = null;

            if (rest.Length < 2)
                return false;

            var length = BinaryPrimitives.ReadUInt16LittleEndian(rest);

            if (length == 0 || length > MaxGuideIdBytes || length > rest.Length - 2)
                return false;

            var bytes = rest.Slice(2, length);

            if (!System.Text.Unicode.Utf8.IsValid(bytes))
                return false;

            guideId = System.Text.Encoding.UTF8.GetString(bytes);
            return true;
        }
    }
}
