using System;
using System.Text;

namespace ACE.Server.QuestStatus
{
    public enum QuestIndicatorMode
    {
        /// <summary>The evaluator decides the marker from the NPC's emote tree (the default).</summary>
        Auto = 0,

        /// <summary>Suppresses the marker for this NPC, whatever its emote tree says.</summary>
        Off = 1,
    }

    /// <summary>
    /// The authored overlay carried on an NPC weenie as <c>PropertyString.QuestIndicator</c> (9036):
    /// <c>v1|mode=auto|title=...|hint=...</c>.
    ///
    /// Parsing never throws. Absent input, or input that does not start with the <c>v1</c> version tag, is
    /// <see cref="Default"/> (auto, no text). Within a v1 string each <c>key=value</c> field is read on its own:
    /// unknown keys, fields without <c>=</c>, an unknown mode value, and a title or hint over its UTF-8 byte cap
    /// are each ignored, without discarding the valid fields beside them. A repeated key keeps its last value.
    /// Over-cap text is dropped rather than truncated, so a client never shows a string cut mid-character.
    /// </summary>
    public sealed class QuestIndicatorSpec
    {
        public const string VersionTag = "v1";

        /// <summary>Title cap in UTF-8 bytes (the wire contract's limit).</summary>
        public const int MaxTitleBytes = 64;

        /// <summary>Hint cap in UTF-8 bytes (the wire contract's limit).</summary>
        public const int MaxHintBytes = 160;

        public static readonly QuestIndicatorSpec Default = new QuestIndicatorSpec(QuestIndicatorMode.Auto, null, null);

        public QuestIndicatorMode Mode { get; }

        /// <summary>Optional authored title, at most <see cref="MaxTitleBytes"/> UTF-8 bytes; null when absent.</summary>
        public string Title { get; }

        /// <summary>Optional authored hint, at most <see cref="MaxHintBytes"/> UTF-8 bytes; null when absent.</summary>
        public string Hint { get; }

        public QuestIndicatorSpec(QuestIndicatorMode mode, string title, string hint)
        {
            Mode = mode;
            Title = title;
            Hint = hint;
        }

        public static QuestIndicatorSpec Parse(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return Default;

            var fields = raw.Split('|');

            if (!string.Equals(fields[0], VersionTag, StringComparison.Ordinal))
                return Default;

            var mode = QuestIndicatorMode.Auto;
            string title = null;
            string hint = null;

            for (var i = 1; i < fields.Length; i++)
            {
                var field = fields[i];
                var eq = field.IndexOf('=');

                if (eq <= 0)
                    continue;

                var key = field.Substring(0, eq);
                var value = field.Substring(eq + 1);

                switch (key)
                {
                    case "mode":
                        if (string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase))
                            mode = QuestIndicatorMode.Auto;
                        else if (string.Equals(value, "off", StringComparison.OrdinalIgnoreCase))
                            mode = QuestIndicatorMode.Off;
                        break;

                    case "title":
                        title = Capped(value, MaxTitleBytes);
                        break;

                    case "hint":
                        hint = Capped(value, MaxHintBytes);
                        break;
                }
            }

            return new QuestIndicatorSpec(mode, title, hint);
        }

        private static string Capped(string value, int maxBytes)
        {
            if (string.IsNullOrEmpty(value))
                return null;

            return Encoding.UTF8.GetByteCount(value) <= maxBytes ? value : null;
        }
    }
}
