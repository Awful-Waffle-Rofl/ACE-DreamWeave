using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

using ACE.Entity;
using ACE.Entity.Models;

namespace ACE.Server.WebCharacterSelect
{
    /// <summary>One held item as the encoder takes it: where it is held plus the item's own ObjDesc.</summary>
    public sealed class WebHeldSource
    {
        public uint Loc { get; init; }
        public uint Placement { get; init; }
        public uint SetupId { get; init; }

        /// <summary>The item's ObjScale; null, non-finite or non-positive is stored as 1.</summary>
        public float? Scale { get; init; }

        /// <summary>The item's guid. Not encoded; it only breaks ordering ties deterministically.</summary>
        public uint Guid { get; init; }

        public ObjDesc ObjDesc { get; init; }
    }

    /// <summary>One decoded held item, in the shape of a <c>look.held</c> entry of the summaries contract.</summary>
    public sealed class WebHeldItem
    {
        public uint Loc { get; init; }
        public uint Placement { get; init; }
        public uint SetupId { get; init; }
        public float Scale { get; init; } = 1f;
        public uint PaletteId { get; init; }
        public IReadOnlyList<(uint Id, byte Offset, byte Length)> SubPalettes { get; init; } = Array.Empty<(uint, byte, byte)>();
        public IReadOnlyList<(byte Part, uint Old, uint New)> TextureChanges { get; init; } = Array.Empty<(byte, uint, uint)>();
        public IReadOnlyList<(byte Part, uint Model)> AnimParts { get; init; } = Array.Empty<(byte, uint)>();
    }

    /// <summary>
    /// Pure codec for PropertyString.WebHeldSnapshot: the items a player holds in hand (weapon, shield, off-hand,
    /// bow, caster), persisted beside <see cref="WebLookSnapshot"/> so the web character-select screen can draw them.
    /// Format (numbers uppercase hex, no 0x prefix):
    /// <code>h1|entry|entry...</code>
    /// where each entry is <c>loc/placement/setup/scale/palette/subpals/tex/parts</c>, scale is the IEEE-754 bit
    /// pattern of the float (exact round trip), and the three lists use the same encodings as the look snapshot
    /// (id:offset:length, part:old:new, part:model; comma separated; an empty list is an empty field).
    /// <para/>
    /// Bounds: at most <see cref="MaxItems"/> entries, each list at most <see cref="MaxEntriesPerList"/>, the whole
    /// string at most <see cref="MaxLength"/> characters (the worst case under the entry caps is about 12.6k, so the
    /// length cap is a backstop). <see cref="Encode"/> drops trailing items that exceed a bound (an item whose own
    /// list is over the cap is skipped, never truncated, because a partial texture list draws wrongly) and never
    /// throws; it returns "" when nothing is encodable. <see cref="TryDecode"/> rejects anything malformed or
    /// oversized instead of throwing.
    /// </summary>
    public static class WebHeldSnapshot
    {
        public const string VersionTag = "h1";

        public const int MaxItems = 4;

        public const int MaxEntriesPerList = 64;

        public const int MaxLength = 16384;

        private const int EntryFieldCount = 8;

        /// <summary>Encodes the held items in the given order. Null input yields null; otherwise a string ("" when nothing is encodable).</summary>
        public static string Encode(IReadOnlyList<WebHeldSource> items)
        {
            if (items == null)
                return null;

            var sb = new StringBuilder(VersionTag);
            var count = 0;

            foreach (var item in items)
            {
                if (count >= MaxItems)
                    break;

                var entry = EncodeEntry(item);

                if (entry == null)
                    continue;

                if (sb.Length + 1 + entry.Length > MaxLength)
                    break;

                sb.Append('|').Append(entry);
                count++;
            }

            return count == 0 ? string.Empty : sb.ToString();
        }

        private static string EncodeEntry(WebHeldSource item)
        {
            if (item?.ObjDesc == null)
                return null;

            var objDesc = item.ObjDesc;
            var subPalettes = objDesc.SubPalettes ?? new List<PropertiesPalette>();
            var textures = objDesc.TextureChanges ?? new List<PropertiesTextureMap>();
            var parts = objDesc.AnimPartChanges ?? new List<PropertiesAnimPart>();

            if (subPalettes.Count > MaxEntriesPerList || textures.Count > MaxEntriesPerList || parts.Count > MaxEntriesPerList)
                return null;

            var scale = item.Scale ?? 1f;
            if (!float.IsFinite(scale) || scale <= 0f)
                scale = 1f;

            var sb = new StringBuilder(64 + subPalettes.Count * 19 + textures.Count * 21 + parts.Count * 12);

            sb.Append(WebLookSnapshot.Hex(item.Loc)).Append('/');
            sb.Append(WebLookSnapshot.Hex(item.Placement)).Append('/');
            sb.Append(WebLookSnapshot.Hex(item.SetupId)).Append('/');
            sb.Append(WebLookSnapshot.Hex(unchecked((uint)BitConverter.SingleToInt32Bits(scale)))).Append('/');
            sb.Append(WebLookSnapshot.Hex(objDesc.PaletteID)).Append('/');

            for (var i = 0; i < subPalettes.Count; i++)
            {
                if (subPalettes[i] == null)
                    return null;

                if (i > 0) sb.Append(',');
                sb.Append(WebLookSnapshot.Hex(subPalettes[i].SubPaletteId)).Append(':').Append(WebLookSnapshot.Hex((byte)subPalettes[i].Offset)).Append(':').Append(WebLookSnapshot.Hex((byte)subPalettes[i].Length));
            }

            sb.Append('/');

            for (var i = 0; i < textures.Count; i++)
            {
                if (textures[i] == null)
                    return null;

                if (i > 0) sb.Append(',');
                sb.Append(WebLookSnapshot.Hex(textures[i].PartIndex)).Append(':').Append(WebLookSnapshot.Hex(textures[i].OldTexture)).Append(':').Append(WebLookSnapshot.Hex(textures[i].NewTexture));
            }

            sb.Append('/');

            for (var i = 0; i < parts.Count; i++)
            {
                if (parts[i] == null)
                    return null;

                if (i > 0) sb.Append(',');
                sb.Append(WebLookSnapshot.Hex(parts[i].Index)).Append(':').Append(WebLookSnapshot.Hex(parts[i].AnimationId));
            }

            return sb.ToString();
        }

        /// <summary>Decodes a snapshot. False (and a null list) for null, empty, oversized, wrong-version, over-cap or malformed input. Never throws.</summary>
        public static bool TryDecode(string text, out IReadOnlyList<WebHeldItem> items)
        {
            items = null;

            if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
                return false;

            var fields = text.Split('|');

            if (fields[0] != VersionTag || fields.Length < 2 || fields.Length - 1 > MaxItems)
                return false;

            var decoded = new List<WebHeldItem>(fields.Length - 1);

            for (var i = 1; i < fields.Length; i++)
            {
                if (!TryDecodeEntry(fields[i], out var item))
                    return false;

                decoded.Add(item);
            }

            items = decoded;
            return true;
        }

        private static bool TryDecodeEntry(string text, out WebHeldItem item)
        {
            item = null;

            var f = text.Split('/');

            if (f.Length != EntryFieldCount)
                return false;

            if (!WebLookSnapshot.TryHexU32(f[0], out var loc) || !WebLookSnapshot.TryHexU32(f[1], out var placement)
                || !WebLookSnapshot.TryHexU32(f[2], out var setup) || !WebLookSnapshot.TryHexU32(f[3], out var scaleBits)
                || !WebLookSnapshot.TryHexU32(f[4], out var palette))
                return false;

            var scale = BitConverter.Int32BitsToSingle(unchecked((int)scaleBits));
            if (!float.IsFinite(scale) || scale <= 0f)
                return false;

            var subPalettes = new List<(uint, byte, byte)>();
            if (!WebLookSnapshot.TryList(f[5], 3, subPalettes, t => WebLookSnapshot.TryHexU32(t[0], out var id) & WebLookSnapshot.TryHexU8(t[1], out var off) & WebLookSnapshot.TryHexU8(t[2], out var len) ? (true, (id, off, len)) : (false, default), MaxEntriesPerList))
                return false;

            var textures = new List<(byte, uint, uint)>();
            if (!WebLookSnapshot.TryList(f[6], 3, textures, t => WebLookSnapshot.TryHexU8(t[0], out var part) & WebLookSnapshot.TryHexU32(t[1], out var oldTex) & WebLookSnapshot.TryHexU32(t[2], out var newTex) ? (true, (part, oldTex, newTex)) : (false, default), MaxEntriesPerList))
                return false;

            var parts = new List<(byte, uint)>();
            if (!WebLookSnapshot.TryList(f[7], 2, parts, t => WebLookSnapshot.TryHexU8(t[0], out var part) & WebLookSnapshot.TryHexU32(t[1], out var model) ? (true, (part, model)) : (false, default), MaxEntriesPerList))
                return false;

            item = new WebHeldItem
            {
                Loc = loc,
                Placement = placement,
                SetupId = setup,
                Scale = scale,
                PaletteId = palette,
                SubPalettes = subPalettes,
                TextureChanges = textures,
                AnimParts = parts,
            };

            return true;
        }
    }
}
