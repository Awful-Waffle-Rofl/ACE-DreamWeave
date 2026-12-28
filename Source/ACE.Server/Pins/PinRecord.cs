using System;
using System.Globalization;
using System.Text;

using ACE.Server.WebQuestStatus;

namespace ACE.Server.Pins
{
    public enum PinSource : byte
    {
        Player = 0,
        Quest = 1,
    }

    /// <summary>One occupied pin slot. Persisted as a single pipe-delimited string (see <see cref="Encode"/>).</summary>
    public sealed record PinRecord(
        PinSource Source,
        string SourceKey,
        uint CellId,
        float X,
        float Y,
        float Z,
        ushort RealmId,
        string Label,
        string Place,
        long CreatedUnix,
        bool Hidden,
        float AutoClearRadius)
    {
        private const string Prefix = "p1";
        private const int FieldCount = 13;

        /// <summary>A copy whose Label and Place fit the wire limits, cut on a character boundary.</summary>
        internal PinRecord Clamped() => this with
        {
            SourceKey = SourceKey ?? "",
            Label = Truncate(Label, PinWire.MaxLabelBytes),
            Place = Truncate(Place, PinWire.MaxPlaceBytes),
        };

        internal static string Truncate(string s, int maxBytes) =>
            Encoding.UTF8.GetString(QuestStatusWire.TruncateUtf8(s ?? "", maxBytes));

        public string Encode()
        {
            var inv = CultureInfo.InvariantCulture;
            return string.Join("|",
                Prefix,
                ((byte)Source).ToString(inv),
                Escape(SourceKey),
                CellId.ToString(inv),
                X.ToString("R", inv),
                Y.ToString("R", inv),
                Z.ToString("R", inv),
                RealmId.ToString(inv),
                Escape(Label),
                Escape(Place),
                CreatedUnix.ToString(inv),
                Hidden ? "1" : "0",
                AutoClearRadius.ToString("R", inv));
        }

        public static bool TryDecode(string s, out PinRecord r)
        {
            r = null;
            if (string.IsNullOrEmpty(s))
                return false;

            var f = s.Split('|');
            if (f.Length != FieldCount || f[0] != Prefix)
                return false;

            var inv = CultureInfo.InvariantCulture;
            var ns = NumberStyles.Float;
            try
            {
                if (!byte.TryParse(f[1], NumberStyles.None, inv, out var src) || src > (byte)PinSource.Quest) return false;
                if (!uint.TryParse(f[3], NumberStyles.None, inv, out var cell)) return false;
                if (!float.TryParse(f[4], ns, inv, out var x) || !float.TryParse(f[5], ns, inv, out var y) || !float.TryParse(f[6], ns, inv, out var z)) return false;
                if (!ushort.TryParse(f[7], NumberStyles.None, inv, out var realm)) return false;
                if (!long.TryParse(f[10], NumberStyles.Integer, inv, out var created)) return false;
                if (f[11] != "0" && f[11] != "1") return false;
                if (!float.TryParse(f[12], ns, inv, out var radius)) return false;
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !float.IsFinite(radius)) return false;

                r = new PinRecord((PinSource)src, Unescape(f[2]), cell, x, y, z, realm, Unescape(f[8]), Unescape(f[9]), created, f[11] == "1", radius);
                return true;
            }
            catch (FormatException)
            {
                r = null;
                return false;
            }
        }

        private static string Escape(string s) =>
            (s ?? "").Replace("%", "%25").Replace("|", "%7C");

        private static string Unescape(string s)
        {
            if (s.IndexOf('%') < 0)
                return s;
            var sb = new StringBuilder(s.Length);
            for (var i = 0; i < s.Length; i++)
            {
                if (s[i] == '%' && i + 3 <= s.Length)
                {
                    if (string.CompareOrdinal(s, i, "%7C", 0, 3) == 0) { sb.Append('|'); i += 2; continue; }
                    if (string.CompareOrdinal(s, i, "%25", 0, 3) == 0) { sb.Append('%'); i += 2; continue; }
                }
                sb.Append(s[i]);
            }
            return sb.ToString();
        }
    }
}
