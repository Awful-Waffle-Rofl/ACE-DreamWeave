using System;
using System.Collections.Generic;
using System.Text;

namespace ACE.Server.AutoTest
{
    /// <summary>
    /// The one place a /test reply line is built. Wire form (one chat line per reply, sent as ChatMessageType.x1C):
    /// <c>@@T1 &lt;seq|-&gt; &lt;verb&gt; &lt;PASS|FAIL|OK|PEND|ERR&gt; [reason] k=v ...</c>, ASCII, at most <see cref="MaxLen"/> characters.
    /// Values are percent-encoded for space, comma, colon, equals and percent (and any other byte outside printable ASCII), so a
    /// reader splits a line on spaces, then on the first '=' of each pair. Output that does not fit one line becomes several lines
    /// that each carry <c>p=&lt;i&gt;/&lt;n&gt;</c>. Pure: no Player, no PropertyManager.
    /// </summary>
    internal static class AutoTestReply
    {
        public const string Prefix = "@@T1";
        public const int MaxLen = 250;

        public const string Pass = "PASS";
        public const string Fail = "FAIL";
        public const string Ok = "OK";
        public const string Pend = "PEND";
        public const string Err = "ERR";

        /// <summary>The seq token of a reply to a command that carried none.</summary>
        public const string NoSeq = "-";

        // Width reserved for " p=<i>/<n>" while packing (three digits each); the real label is never longer.
        private const int PageLabelReserve = 10;

        /// <summary>Percent-encodes space, ',', ':', '=', '%' and every byte outside 0x21..0x7E (non-ASCII as its UTF-8 bytes).</summary>
        public static string Encode(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "";

            var sb = new StringBuilder(value.Length + 8);

            foreach (var b in Encoding.UTF8.GetBytes(value))
            {
                if (b < 0x21 || b > 0x7E || b == (byte)',' || b == (byte)':' || b == (byte)'=' || b == (byte)'%')
                {
                    sb.Append('%');
                    sb.Append(b.ToString("X2"));
                }
                else
                    sb.Append((char)b);
            }

            return sb.ToString();
        }

        /// <summary>One <c>name:count</c> list item; the name is encoded, so the ':' and ',' in a list stay structural.</summary>
        public static string Item(string name, long count) => Encode(name) + ":" + count;

        /// <summary>
        /// One reply line. <paramref name="reason"/> (optional) is a bare code right after the status (for example <c>disabled</c> or
        /// <c>noplacement</c>); pair values are encoded here, so callers pass them raw.
        /// </summary>
        public static string Line(string seq, string verb, string status, string reason = null, params (string Key, string Value)[] pairs)
        {
            var sb = new StringBuilder(64);
            Head(sb, seq, verb, status, reason);

            if (pairs != null)
                foreach (var (key, value) in pairs)
                    sb.Append(' ').Append(key).Append('=').Append(Encode(value));

            return Cap(sb.ToString());
        }

        public static string Error(string seq, string verb, string reason, params (string Key, string Value)[] pairs)
            => Line(seq, verb, Err, reason, pairs);

        /// <summary>The reply to any /test command when the three-part gate is closed.</summary>
        public static string Disabled(string seq) => Line(seq, "gate", Err, "disabled");

        /// <summary>
        /// A list reply, packed greedily into as many lines as it takes: each line is the head, <paramref name="fixedPairs"/>, a
        /// <c>p=i/n</c> label (only when n &gt; 1), then <c>listKey=item,item,...</c>. <paramref name="items"/> are already-structured
        /// (see <see cref="Item"/>); they are joined with ',' and never re-encoded. An empty list is one line with an empty value.
        /// </summary>
        public static List<string> Paged(string seq, string verb, string status, IReadOnlyList<(string Key, string Value)> fixedPairs,
            string listKey, IReadOnlyList<string> items)
        {
            var head = new StringBuilder(64);
            Head(head, seq, verb, status, null);

            if (fixedPairs != null)
                foreach (var (key, value) in fixedPairs)
                    head.Append(' ').Append(key).Append('=').Append(Encode(value));

            var listPrefix = " " + listKey + "=";
            var budget = Math.Max(8, MaxLen - head.Length - PageLabelReserve - listPrefix.Length);

            var pages = new List<string>();
            var cur = new StringBuilder();

            foreach (var raw in items ?? Array.Empty<string>())
            {
                var item = raw.Length > budget ? FitItem(raw, budget) : raw;

                if (cur.Length > 0 && cur.Length + 1 + item.Length > budget)
                {
                    pages.Add(cur.ToString());
                    cur.Clear();
                }

                if (cur.Length > 0)
                    cur.Append(',');

                cur.Append(item);
            }

            pages.Add(cur.ToString());

            var lines = new List<string>(pages.Count);

            for (var i = 0; i < pages.Count; i++)
            {
                var sb = new StringBuilder(head.ToString());

                if (pages.Count > 1)
                    sb.Append(" p=").Append(i + 1).Append('/').Append(pages.Count);

                sb.Append(listPrefix).Append(pages[i]);
                lines.Add(Cap(sb.ToString()));
            }

            return lines;
        }

        /// <summary>
        /// An item too long for one line keeps its tail: for <c>name:count</c> the NAME is trimmed (never mid-escape) and the
        /// <c>:count</c> survives, so a reader never sees a stamp row with its count silently missing.
        /// </summary>
        internal static string FitItem(string raw, int budget)
        {
            var colon = raw.LastIndexOf(':');

            if (colon <= 0 || raw.Length - colon >= budget)
                return TrimToSafe(raw, budget);

            var tail = raw.Substring(colon);
            return TrimToSafe(raw.Substring(0, colon), budget - tail.Length) + tail;
        }

        private static void Head(StringBuilder sb, string seq, string verb, string status, string reason)
        {
            sb.Append(Prefix).Append(' ').Append(string.IsNullOrEmpty(seq) ? NoSeq : Encode(seq));
            sb.Append(' ').Append(string.IsNullOrEmpty(verb) ? "-" : Encode(verb));
            sb.Append(' ').Append(status);

            if (!string.IsNullOrEmpty(reason))
                sb.Append(' ').Append(Encode(reason));
        }

        /// <summary>The hard cap: a line over <see cref="MaxLen"/> is cut, never in the middle of a %XX escape.</summary>
        internal static string Cap(string line) => line.Length <= MaxLen ? line : TrimToSafe(line, MaxLen);

        private static string TrimToSafe(string s, int max)
        {
            if (s.Length <= max)
                return s;

            var cut = max;
            var pct = s.LastIndexOf('%', cut - 1);

            // A '%' within the last two kept characters has a truncated escape: drop it too.
            if (pct >= 0 && pct > cut - 3)
                cut = pct;

            return s.Substring(0, cut);
        }
    }
}
