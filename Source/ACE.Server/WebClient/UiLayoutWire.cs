using System;
using System.Buffers.Binary;
using System.Text;

namespace ACE.Server.WebUiLayout
{
    /// <summary>Kind of the S2C UiLayoutUpdate header: a stored layout follows, or none is stored.</summary>
    public enum UiLayoutUpdateKind : uint
    {
        Layout = 0,
        None = 1,
    }

    /// <summary>
    /// Pure byte-level codec for the web client UI-layout feed, contract v1. Little-endian, no padding.
    /// Update: u32 version, u32 kind, u32 json length, UTF-8 json. Request: u32 version. Save: u32 version, u32 length, UTF-8 json.
    /// </summary>
    public static class UiLayoutWire
    {
        public const uint Version = 1;
        public const int MaxJsonBytes = 8192;

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>Layout when storedJson passes WebUiLayoutRecord.TryValidate, else None (count 0). Never throws.</summary>
        public static byte[] EncodeUpdate(string storedJson)
        {
            byte[] json = Array.Empty<byte>();
            var kind = UiLayoutUpdateKind.None;
            try
            {
                if (storedJson != null && WebUiLayoutRecord.TryValidate(storedJson, out _))
                {
                    json = Encoding.UTF8.GetBytes(storedJson);
                    kind = UiLayoutUpdateKind.Layout;
                }
            }
            catch (Exception)
            {
                json = Array.Empty<byte>();
                kind = UiLayoutUpdateKind.None;
            }

            var buf = new byte[12 + json.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), Version);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)kind);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), (uint)json.Length);
            json.CopyTo(buf.AsSpan(12));
            return buf;
        }

        /// <summary>u32 version; fewer than 4 bytes or version 0 is false. Trailing bytes are ignored.</summary>
        public static bool TryParseRequest(ReadOnlySpan<byte> payload, out uint version)
        {
            version = 0;
            if (payload.Length < 4)
                return false;
            version = BinaryPrimitives.ReadUInt32LittleEndian(payload);
            return version != 0;
        }

        /// <summary>u32 version (must be 1), u32 len (1..8192, within the payload), strict UTF-8 json. Never throws.</summary>
        public static bool TryParseSave(ReadOnlySpan<byte> payload, out string json)
        {
            json = null;
            if (payload.Length < 8)
                return false;
            if (BinaryPrimitives.ReadUInt32LittleEndian(payload) != Version)
                return false;
            var len = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4));
            if (len < 1 || len > MaxJsonBytes || len > (uint)(payload.Length - 8))
                return false;
            try
            {
                json = StrictUtf8.GetString(payload.Slice(8, (int)len));
                return true;
            }
            catch (Exception)
            {
                json = null;
                return false;
            }
        }
    }
}
