using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

using ACE.Entity;
using ACE.Entity.Models;

namespace ACE.Server.WebCharacterSelect
{
    /// <summary>
    /// The decoded form of a <see cref="WebLookSnapshot"/>: everything the DreamWeave web client needs to draw a
    /// character on its character-select screen, in the same shape the retail ObjectCreate model data carries it
    /// (WorldObject.SerializeModelData). Sub-palette Offset and Length are the one-byte values that serializer writes
    /// (ACE's stored ushort truncated to 8 bits); the client multiplies them by 8.
    /// </summary>
    public sealed class WebLook
    {
        public uint SetupId { get; init; }
        public uint MotionTableId { get; init; }
        public uint PaletteId { get; init; }
        public IReadOnlyList<(uint Id, byte Offset, byte Length)> SubPalettes { get; init; } = Array.Empty<(uint, byte, byte)>();
        public IReadOnlyList<(byte Part, uint Old, uint New)> TextureChanges { get; init; } = Array.Empty<(byte, uint, uint)>();
        public IReadOnlyList<(byte Part, uint Model)> AnimParts { get; init; } = Array.Empty<(byte, uint)>();
    }

    /// <summary>
    /// Pure codec for PropertyString.WebLookSnapshot (9035): a compact text form of a player's ObjDesc, persisted on
    /// the character so the web character-select screen can show what the character looks like without loading it
    /// into the world. Format (all numbers uppercase hex, no 0x prefix):
    /// <code>v1|setup|motion|palette|subpals|tex|parts</code>
    /// where subpals is a comma list of id:offset:length (offset and length one byte each, as on the wire), tex of part:old:new, and parts of part:model; an empty
    /// list is an empty field. Example: <c>v1|2000001|9000001|400007E|4001234:0:18|0:5000123:5000456|10:1000ABC</c>.
    /// <para/>
    /// Bounds: each list is capped at <see cref="MaxEntriesPerList"/> because the retail wire format carries each
    /// count in one byte, and the whole string at <see cref="MaxLength"/> characters (the worst case under the
    /// entry cap is about 12.3k). <see cref="Encode"/> returns null for an ObjDesc outside the bounds, and
    /// <see cref="TryDecode"/> rejects anything malformed or oversized instead of throwing.
    /// </summary>
    public static class WebLookSnapshot
    {
        public const string VersionTag = "v1";

        public const int MaxEntriesPerList = 255;

        public const int MaxLength = 16384;

        private const int FieldCount = 7;

        /// <summary>Encodes a look, or returns null when the ObjDesc is null or exceeds the bounds.</summary>
        public static string Encode(uint setupId, uint motionTableId, ObjDesc objDesc)
        {
            if (objDesc == null)
                return null;

            var subPalettes = objDesc.SubPalettes ?? new List<PropertiesPalette>();
            var textures = objDesc.TextureChanges ?? new List<PropertiesTextureMap>();
            var parts = objDesc.AnimPartChanges ?? new List<PropertiesAnimPart>();

            if (subPalettes.Count > MaxEntriesPerList || textures.Count > MaxEntriesPerList || parts.Count > MaxEntriesPerList)
                return null;

            var sb = new StringBuilder(64 + subPalettes.Count * 19 + textures.Count * 21 + parts.Count * 12);

            sb.Append(VersionTag).Append('|');
            sb.Append(Hex(setupId)).Append('|');
            sb.Append(Hex(motionTableId)).Append('|');
            sb.Append(Hex(objDesc.PaletteID)).Append('|');

            for (var i = 0; i < subPalettes.Count; i++)
            {
                if (subPalettes[i] == null)
                    return null;

                if (i > 0) sb.Append(',');
                // One byte each, exactly as SerializeModelData puts them on the retail wire ((byte)palette.Offset / (byte)palette.Length).
                sb.Append(Hex(subPalettes[i].SubPaletteId)).Append(':').Append(Hex((byte)subPalettes[i].Offset)).Append(':').Append(Hex((byte)subPalettes[i].Length));
            }

            sb.Append('|');

            for (var i = 0; i < textures.Count; i++)
            {
                if (textures[i] == null)
                    return null;

                if (i > 0) sb.Append(',');
                sb.Append(Hex(textures[i].PartIndex)).Append(':').Append(Hex(textures[i].OldTexture)).Append(':').Append(Hex(textures[i].NewTexture));
            }

            sb.Append('|');

            for (var i = 0; i < parts.Count; i++)
            {
                if (parts[i] == null)
                    return null;

                if (i > 0) sb.Append(',');
                sb.Append(Hex(parts[i].Index)).Append(':').Append(Hex(parts[i].AnimationId));
            }

            return sb.Length > MaxLength ? null : sb.ToString();
        }

        /// <summary>Decodes a snapshot. False (and a null look) for null, oversized, wrong-version or malformed input. Never throws.</summary>
        public static bool TryDecode(string text, out WebLook look)
        {
            look = null;

            if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
                return false;

            var fields = text.Split('|');

            if (fields.Length != FieldCount || fields[0] != VersionTag)
                return false;

            if (!TryHexU32(fields[1], out var setup) || !TryHexU32(fields[2], out var motion) || !TryHexU32(fields[3], out var palette))
                return false;

            var subPalettes = new List<(uint, byte, byte)>();
            if (!TryList(fields[4], 3, subPalettes, t => TryHexU32(t[0], out var id) & TryHexU8(t[1], out var off) & TryHexU8(t[2], out var len) ? (true, (id, off, len)) : (false, default)))
                return false;

            var textures = new List<(byte, uint, uint)>();
            if (!TryList(fields[5], 3, textures, t => TryHexU8(t[0], out var part) & TryHexU32(t[1], out var oldTex) & TryHexU32(t[2], out var newTex) ? (true, (part, oldTex, newTex)) : (false, default)))
                return false;

            var parts = new List<(byte, uint)>();
            if (!TryList(fields[6], 2, parts, t => TryHexU8(t[0], out var part) & TryHexU32(t[1], out var model) ? (true, (part, model)) : (false, default)))
                return false;

            look = new WebLook
            {
                SetupId = setup,
                MotionTableId = motion,
                PaletteId = palette,
                SubPalettes = subPalettes,
                TextureChanges = textures,
                AnimParts = parts,
            };

            return true;
        }

        internal static bool TryList<T>(string field, int arity, List<T> into, Func<string[], (bool Ok, T Value)> parse, int maxEntries = MaxEntriesPerList)
        {
            if (field.Length == 0)
                return true;

            var entries = field.Split(',');

            if (entries.Length > maxEntries)
                return false;

            foreach (var entry in entries)
            {
                var tokens = entry.Split(':');

                if (tokens.Length != arity)
                    return false;

                var (ok, value) = parse(tokens);

                if (!ok)
                    return false;

                into.Add(value);
            }

            return true;
        }

        internal static string Hex(uint value) => value.ToString("X", CultureInfo.InvariantCulture);

        // Strict hex: 1-8 digits [0-9A-Fa-f] only. NumberStyles.HexNumber alone would also accept surrounding whitespace.
        private static bool IsHexToken(string s, int maxDigits)
        {
            if (string.IsNullOrEmpty(s) || s.Length > maxDigits)
                return false;

            foreach (var c in s)
            {
                if (!Uri.IsHexDigit(c))
                    return false;
            }

            return true;
        }

        internal static bool TryHexU32(string s, out uint value)
        {
            value = 0;
            return IsHexToken(s, 8) && uint.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        }

        internal static bool TryHexU8(string s, out byte value)
        {
            value = 0;
            return IsHexToken(s, 2) && byte.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        }
    }
}
