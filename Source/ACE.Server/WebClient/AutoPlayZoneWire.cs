using System;
using System.Buffers.Binary;

namespace ACE.Server.WebAutoPlayZone
{
    /// <summary>
    /// Pure byte-level encoder and parser for the DreamWeave autoplay-zone feed, contract v1
    /// (Docs/WebClient/autoplay-zone-v1.md). Little-endian, no padding. Nothing here touches a session or the network.
    /// </summary>
    public static class AutoPlayZoneWire
    {
        public const uint Version = 1;

        /// <summary>The S2C opcode, 0x44570006, as the first four bytes of <see cref="BuildUpdate"/>.</summary>
        public const uint UpdateOpcode = 0x44570006u;

        public const uint FlagInThread = 0x01;

        /// <summary>The body of an AutoPlayZoneUpdate (everything after the opcode): u32 version, u32 flags.</summary>
        public static byte[] BuildBody(bool inThread)
        {
            var b = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(b, Version);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), inThread ? FlagInThread : 0u);
            return b;
        }

        /// <summary>The whole AutoPlayZoneUpdate message as it goes on the wire: opcode, then <see cref="BuildBody"/>.</summary>
        public static byte[] BuildUpdate(bool inThread)
        {
            var b = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(b, UpdateOpcode);
            BuildBody(inThread).CopyTo(b, 4);
            return b;
        }

        /// <summary>
        /// Parses the body of an AutoPlayZoneSubscribe (everything after the opcode): u32 version, u32 flags. Extra
        /// trailing bytes are ignored. A short payload or version 0 returns false; this never throws.
        /// </summary>
        public static bool TryParseSubscribe(ReadOnlySpan<byte> payload, out uint version, out uint flags)
        {
            version = 0;
            flags = 0;

            if (payload.Length < 8)
                return false;

            var v = BinaryPrimitives.ReadUInt32LittleEndian(payload);
            if (v == 0)
                return false;

            version = v;
            flags = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4));
            return true;
        }
    }

    /// <summary>The zone rules behind the feed.</summary>
    internal static class AutoPlayZoneRules
    {
        /// <summary>
        /// Whether a position's instance is a Thread run copy. Instance 0 is the public world and never a Thread.
        /// <paramref name="isRunInstance"/> is injected so the rule is testable without the run registry.
        /// </summary>
        internal static bool InThread(uint instance, Func<uint, bool> isRunInstance)
            => instance != 0 && isRunInstance(instance);
    }
}
