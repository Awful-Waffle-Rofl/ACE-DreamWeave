using System;
using System.Buffers.Binary;

namespace ACE.Server.WebRynthPolicy
{
    /// <summary>
    /// Pure byte-level encoder and parser for the DreamWeave Rynth policy feed, contract v1
    /// (Docs/WebClient/rynth-policy-v1.md). Little-endian, no padding. Nothing here touches a session or the network.
    /// </summary>
    public static class RynthPolicyWire
    {
        public const uint Version = 1;

        /// <summary>The S2C opcode, 0x44570017, as the first four bytes of <see cref="BuildUpdate"/>.</summary>
        public const uint UpdateOpcode = 0x44570017u;

        public const uint FlagAllowed = 0x01;

        /// <summary>The body of a RynthPolicyUpdate (everything after the opcode): u32 version, u32 flags.</summary>
        public static byte[] BuildBody(bool allowed)
        {
            var b = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(b, Version);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), allowed ? FlagAllowed : 0u);
            return b;
        }

        /// <summary>The whole RynthPolicyUpdate message as it goes on the wire: opcode, then <see cref="BuildBody"/>.</summary>
        public static byte[] BuildUpdate(bool allowed)
        {
            var b = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(b, UpdateOpcode);
            BuildBody(allowed).CopyTo(b, 4);
            return b;
        }

        /// <summary>
        /// Parses the body of a RynthPolicySubscribe (everything after the opcode): u32 version, u32 flags. Extra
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
}
