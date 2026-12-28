using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A minimal reader for this repo's weenie emote INSERT statements, shared by the content pin tests
    /// (lifted out of RewardClaimContentPinTests). Not a general SQL parser.
    /// </summary>
    internal static class EmoteSqlParser
    {
        // ---- minimal SQL parsing -------------------------------------------------------
        //
        // Not a general SQL parser - just enough to read this repo's weenie emote INSERT statements:
        // strip comments, split the file into top-level (outside string literals / parens) ';'
        // statements, and for weenie_properties_emote(_action) statements read the column list from
        // the INSERT header so field positions are looked up BY NAME rather than assumed.

        internal sealed class EmoteAction
        {
            public int Type;
            public string Message;
            public uint? WeenieClassId;
            public int? Min;
            public int? Max;
            public int? Order;
            public int? Amount;
        }

        internal sealed class EmoteSet
        {
            public int Category;
            public string Quest;
            public uint? WeenieClassId;
            public float Probability = 1f;
            public List<EmoteAction> Actions = new List<EmoteAction>();
        }

        internal static List<EmoteSet> ParseEmoteSets(string filePath) => ParseEmoteSetsFromText(File.ReadAllText(filePath));

        internal static List<EmoteSet> ParseEmoteSetsFromText(string rawText)
        {
            // Strip comments first so neither a semicolon nor a stray quote inside a header prose
            // comment can throw off statement splitting below.
            var text = Regex.Replace(rawText, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
            text = Regex.Replace(text, @"--[^\n]*", string.Empty);

            var sets = new List<EmoteSet>();
            EmoteSet currentSet = null;

            foreach (var rawStatement in SplitTopLevel(text, ';'))
            {
                var statement = rawStatement.Trim();

                var header = Regex.Match(statement, @"^INSERT\s+INTO\s+`(?<table>[a-zA-Z_]+)`\s*\(", RegexOptions.IgnoreCase);

                if (!header.Success)
                    continue;

                var table = header.Groups["table"].Value;

                if (table != "weenie_properties_emote" && table != "weenie_properties_emote_action")
                    continue;

                var openIndex = header.Index + header.Length - 1;
                var columnsText = ReadParenGroup(statement, openIndex, out var afterColumns);
                var columns = SplitTopLevel(columnsText, ',').Select(c => c.Trim().Trim('`')).ToList();
                var colIndex = new Dictionary<string, int>(StringComparer.Ordinal);

                for (var i = 0; i < columns.Count; i++)
                    colIndex[columns[i]] = i;

                var valuesIndex = statement.IndexOf("VALUES", afterColumns, StringComparison.OrdinalIgnoreCase);

                if (valuesIndex < 0)
                    continue;

                var pos = valuesIndex + "VALUES".Length;

                while (true)
                {
                    var openTuple = statement.IndexOf('(', pos);

                    if (openTuple < 0)
                        break;

                    var tupleText = ReadParenGroup(statement, openTuple, out var afterTuple);
                    var fields = SplitTopLevel(tupleText, ',').Select(f => f.Trim()).ToList();

                    if (table == "weenie_properties_emote")
                    {
                        // Not every emote insert in this repo carries a 'quest' column - short archetypes
                        // (e.g. bare Use/Vendor sets) omit it entirely, which is not NULL, it is absent.
                        currentSet = new EmoteSet
                        {
                            Category = ParseIntNonNull(fields[colIndex["category"]]),
                            Quest = colIndex.TryGetValue("quest", out var questIdx) ? ParseStringLiteral(fields[questIdx]) : null,
                            WeenieClassId = colIndex.TryGetValue("weenie_Class_Id", out var setWcidIdx) ? ParseNullableUInt(fields[setWcidIdx]) : null,
                            // An absent column keeps the 1f default; the DB column default is 1 too.
                            Probability = colIndex.TryGetValue("probability", out var probIdx) ? ParseProbability(fields[probIdx]) : 1f,
                        };

                        sets.Add(currentSet);
                    }
                    else
                    {
                        // Same reasoning: 'message' and 'weenie_Class_Id' are both absent (not NULL) from
                        // several shorter emote_action column lists used elsewhere in the content tree.
                        var action = new EmoteAction
                        {
                            Type = ParseIntNonNull(fields[colIndex["type"]]),
                            Message = colIndex.TryGetValue("message", out var messageIdx) ? ParseStringLiteral(fields[messageIdx]) : null,
                            WeenieClassId = colIndex.TryGetValue("weenie_Class_Id", out var wcidIdx) ? ParseNullableUInt(fields[wcidIdx]) : null,
                            Min = colIndex.TryGetValue("min", out var minIdx) ? ParseNullableInt(fields[minIdx]) : null,
                            Max = colIndex.TryGetValue("max", out var maxIdx) ? ParseNullableInt(fields[maxIdx]) : null,
                            Order = colIndex.TryGetValue("order", out var orderIdx) ? ParseNullableInt(fields[orderIdx]) : null,
                            Amount = colIndex.TryGetValue("amount", out var amountIdx) ? ParseNullableInt(fields[amountIdx]) : null,
                        };

                        currentSet?.Actions.Add(action);
                    }

                    pos = afterTuple;
                }
            }

            return sets;
        }

        /// <summary>
        /// Reads the balanced-paren group starting at text[openIndex] (must be '('), respecting single-quoted
        /// string literals (with '' as an escaped quote) so a literal parenthesis or comma inside a message
        /// never breaks the split. Returns the inner content (parens stripped) and the index just past the
        /// closing paren.
        /// </summary>
        internal static string ReadParenGroup(string text, int openIndex, out int endIndex)
        {
            var depth = 0;
            var inQuotes = false;

            for (var i = openIndex; i < text.Length; i++)
            {
                var c = text[i];

                if (inQuotes)
                {
                    if (c == '\'')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '\'')
                        {
                            i++;
                            continue;
                        }

                        inQuotes = false;
                    }

                    continue;
                }

                if (c == '\'')
                {
                    inQuotes = true;
                    continue;
                }

                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;

                    if (depth == 0)
                    {
                        endIndex = i + 1;
                        return text.Substring(openIndex + 1, i - openIndex - 1);
                    }
                }
            }

            throw new FormatException($"Unbalanced parens starting at index {openIndex}.");
        }

        /// <summary>
        /// Splits on delimiter at depth 0, outside single-quoted string literals ('' escapes a quote).
        /// Used both to split a statement into top-level ';'-terminated pieces and to split a paren
        /// group's contents into fields/columns on ','.
        /// </summary>
        internal static List<string> SplitTopLevel(string content, char delimiter)
        {
            var parts = new List<string>();
            var depth = 0;
            var inQuotes = false;
            var start = 0;

            for (var i = 0; i < content.Length; i++)
            {
                var c = content[i];

                if (inQuotes)
                {
                    if (c == '\'')
                    {
                        if (i + 1 < content.Length && content[i + 1] == '\'')
                        {
                            i++;
                            continue;
                        }

                        inQuotes = false;
                    }

                    continue;
                }

                if (c == '\'')
                {
                    inQuotes = true;
                }
                else if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                }
                else if (c == delimiter && depth == 0)
                {
                    parts.Add(content.Substring(start, i - start));
                    start = i + 1;
                }
            }

            parts.Add(content.Substring(start));

            return parts;
        }

        internal static int ParseIntNonNull(string field)
        {
            var trimmed = field.Trim();

            if (!int.TryParse(trimmed, out var value))
                throw new FormatException($"Expected an integer, got: '{field}'.");

            return value;
        }

        internal static int? ParseNullableInt(string field)
        {
            var trimmed = field.Trim();

            if (trimmed == "NULL")
                return null;

            if (!int.TryParse(trimmed, out var value))
                throw new FormatException($"Expected an int or NULL, got: '{field}'.");

            return value;
        }

        internal static uint? ParseNullableUInt(string field)
        {
            var trimmed = field.Trim();

            if (trimmed == "NULL")
                return null;

            if (!uint.TryParse(trimmed, out var value))
                throw new FormatException($"Expected a uint or NULL, got: '{field}'.");

            return value;
        }

        internal static float ParseProbability(string field)
        {
            var trimmed = field.Trim();

            if (trimmed == "NULL")
                return 1f;

            if (!float.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value))
                throw new FormatException($"Expected a probability or NULL, got: '{field}'.");

            return value;
        }

        internal static string ParseStringLiteral(string field)
        {
            var trimmed = field.Trim();

            if (trimmed == "NULL")
                return null;

            if (trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[trimmed.Length - 1] == '\'')
                return trimmed.Substring(1, trimmed.Length - 2).Replace("''", "'");

            throw new FormatException($"Expected a string literal or NULL, got: '{field}'.");
        }

        /// <summary>
        /// Reads one integer column (max_Solves or min_Delta) for one quest name out of a Content/sql/quests file. The column is looked up BY
        /// NAME from the INSERT header, like the emote parse above, so a column reorder cannot turn this
        /// into a silent pass. Null when the file holds no row for that name.
        /// </summary>
        internal static int? ReadQuestMaxSolves(string questFile, string questName) => ReadQuestColumn(questFile, questName, "max_Solves");

        /// <summary>Reads min_Delta (the cooldown in seconds) for one quest name; same lookup as <see cref="ReadQuestMaxSolves"/>.</summary>
        internal static int? ReadQuestMinDelta(string questFile, string questName) => ReadQuestColumn(questFile, questName, "min_Delta");

        private static int? ReadQuestColumn(string questFile, string questName, string columnName)
        {
            var text = Regex.Replace(File.ReadAllText(questFile), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
            text = Regex.Replace(text, @"--[^\n]*", string.Empty);

            foreach (var rawStatement in SplitTopLevel(text, ';'))
            {
                var statement = rawStatement.Trim();
                var header = Regex.Match(statement, @"^INSERT\s+INTO\s+`quest`\s*\(", RegexOptions.IgnoreCase);

                if (!header.Success)
                    continue;

                var openIndex = header.Index + header.Length - 1;
                var columnsText = ReadParenGroup(statement, openIndex, out var afterColumns);
                var columns = SplitTopLevel(columnsText, ',').Select(c => c.Trim().Trim('`')).ToList();
                var nameIndex = columns.IndexOf("name");
                var valueIndex = columns.IndexOf(columnName);

                if (nameIndex < 0 || valueIndex < 0)
                    continue;

                var valuesIndex = statement.IndexOf("VALUES", afterColumns, StringComparison.OrdinalIgnoreCase);

                if (valuesIndex < 0)
                    continue;

                var pos = valuesIndex + "VALUES".Length;

                while (true)
                {
                    var openTuple = statement.IndexOf('(', pos);

                    if (openTuple < 0)
                        break;

                    var tupleText = ReadParenGroup(statement, openTuple, out var afterTuple);
                    var fields = SplitTopLevel(tupleText, ',').Select(f => f.Trim()).ToList();

                    if (valueIndex < fields.Count && string.Equals(ParseStringLiteral(fields[nameIndex]), questName, StringComparison.Ordinal))
                        return ParseIntNonNull(fields[valueIndex]);

                    pos = afterTuple;
                }
            }

            return null;
        }
    }
}
