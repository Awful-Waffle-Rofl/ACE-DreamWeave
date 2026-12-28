using System;
using System.Collections.Generic;

namespace ACE.Server.QuestTracker
{
    /// <summary>What PropertyString QuestTrackerPrimary (9044) holds.</summary>
    public enum PrimaryKind
    {
        /// <summary>Absent or empty: no primary quest.</summary>
        None,

        /// <summary>A well-formed v1 value naming a quest.</summary>
        Quest,

        /// <summary>Present but not a v1 value this server can read (a later version, or damage). Shown as a missing guide, never thrown on.</summary>
        Unknown,
    }

    /// <summary>The persisted primary quest: <c>v1|&lt;questId&gt;</c> in PropertyString 9044. Pure; never throws.</summary>
    public static class QuestTrackerPrimary
    {
        public const string V1Prefix = "v1|";

        public const string DoneSuffix = "|done";

        /// <summary>
        /// The value for a primary quest. <paramref name="done"/> is the completion latch: the tracker saw the guide complete, so it keeps
        /// showing Complete even if the stamps are later erased (retail hand-ins often erase them). Tracking again writes it without.
        /// </summary>
        public static string Format(string questId, bool done = false) => V1Prefix + questId + (done ? DoneSuffix : "");

        public static PrimaryKind Parse(string value, out string questId) => Parse(value, out questId, out _);

        /// <summary>Reads <c>v1|id</c> (the original form) and <c>v1|id|done</c>. Anything else with a third part is Unknown.</summary>
        public static PrimaryKind Parse(string value, out string questId, out bool done)
        {
            questId = null;
            done = false;

            if (string.IsNullOrWhiteSpace(value))
                return PrimaryKind.None;

            if (!value.StartsWith(V1Prefix, StringComparison.Ordinal))
                return PrimaryKind.Unknown;

            var id = value.Substring(V1Prefix.Length);

            if (id.EndsWith(DoneSuffix, StringComparison.Ordinal))
            {
                done = true;
                id = id.Substring(0, id.Length - DoneSuffix.Length);
            }

            if (!IsValidId(id))
            {
                done = false;
                return PrimaryKind.Unknown;
            }

            questId = id;
            return PrimaryKind.Quest;
        }

        /// <summary>[A-Za-z0-9_-]{1,48}, the guide id rule.</summary>
        public static bool IsValidId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > QuestTrackerWire.MaxQuestIdBytes)
                return false;

            foreach (var c in id)
            {
                var ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-';

                if (!ok)
                    return false;
            }

            return true;
        }
    }

    /// <summary>Finds a guide from what a player typed or the web client sent: an id, or a title or id prefix.</summary>
    public static class QuestGuideLookup
    {
        /// <summary>
        /// An exact id (OrdinalIgnoreCase) wins. Otherwise the guide whose title or id starts with the text, when exactly one
        /// does; several matches is ambiguous and returns null, as does no match.
        /// </summary>
        public static QuestGuide Find(QuestGuideCatalog catalog, string text)
        {
            if (catalog == null || string.IsNullOrWhiteSpace(text))
                return null;

            text = text.Trim();

            var exact = catalog.Get(text);

            if (exact != null)
                return exact;

            QuestGuide found = null;

            foreach (var g in catalog.Guides)
            {
                if (!g.Title.StartsWith(text, StringComparison.OrdinalIgnoreCase) && !g.Id.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (found != null)
                    return null;

                found = g;
            }

            return found;
        }

        /// <summary>Every guide a typed id or title prefix matches, ordered by title: the exact id alone when there is one.</summary>
        public static List<QuestGuide> Matches(QuestGuideCatalog catalog, string text)
        {
            var list = new List<QuestGuide>();

            if (catalog == null || string.IsNullOrWhiteSpace(text))
                return list;

            text = text.Trim();

            var exact = catalog.Get(text);

            if (exact != null)
            {
                list.Add(exact);
                return list;
            }

            foreach (var g in catalog.Guides)
                if (g.Title.StartsWith(text, StringComparison.OrdinalIgnoreCase) || g.Id.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                    list.Add(g);

            list.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
            return list;
        }
    }
}
