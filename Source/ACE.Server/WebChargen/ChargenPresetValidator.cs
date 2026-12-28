using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Server.Factories;

namespace ACE.Server.WebChargen
{
    /// <summary>A preset the validator excluded from the catalog, and why. <see cref="Id"/> is "presets[i]" when the id itself was unreadable.</summary>
    internal sealed class ChargenPresetRejection
    {
        public string Id { get; set; }
        public string Reason { get; set; }
    }

    internal sealed class ChargenPresetLoadResult
    {
        public List<ChargenPreset> Accepted { get; } = new List<ChargenPreset>();
        public List<ChargenPresetRejection> Rejected { get; } = new List<ChargenPresetRejection>();

        /// <summary>Set when the file as a whole is unusable (malformed JSON, wrong shape); Accepted is then empty.</summary>
        public string FileError { get; set; }
    }

    /// <summary>
    /// Parses Content/json/webclient/chargen-presets.json and validates every preset against a
    /// <see cref="ChargenRules"/>. Pure: no dat, no PropertyManager and no logging, so a hand-built rules
    /// object drives every test. A preset that is malformed, names an unknown heritage / gender / template /
    /// start area / skill, names a skill the creator cannot train or specialize, or overspends attribute or
    /// skill credits for ANY heritage it allows is rejected whole (never trimmed or repaired).
    ///
    /// Attribute credits are checked by PlayerFactory.ValidateAttributeCredits itself, skill credits by
    /// <see cref="ChargenSkillCredits"/> over the rules' per-heritage resolved costs.
    /// </summary>
    internal static class ChargenPresetValidator
    {
        private static readonly Regex IdPattern = new Regex("^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.Compiled);
        private static readonly Regex ArtKeyPattern = new Regex("^[A-Za-z0-9][A-Za-z0-9_./-]{0,127}$", RegexOptions.Compiled);

        private const int MaxNameLength = 64;
        private const int MaxDescriptionLength = 600;

        private static readonly string[] TopLevelKeys = { "v", "_doc", "presets" };
        private static readonly string[] PresetKeys = { "id", "name", "description", "art_key", "order", "heritages", "genders", "template_option", "attributes", "skills", "editable", "start_area" };
        private static readonly string[] AttributeKeys = { "strength", "endurance", "coordination", "quickness", "focus", "self" };
        private static readonly string[] SkillKeys = { "specialized", "trained" };
        private static readonly string[] EditableKeys = { "attributes", "skills", "appearance" };

        public static ChargenPresetLoadResult Load(string json, ChargenRules rules)
        {
            var result = new ChargenPresetLoadResult();

            JsonDocument doc;

            try
            {
                doc = JsonDocument.Parse(json ?? "", new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            }
            catch (JsonException ex)
            {
                result.FileError = "not valid JSON: " + ex.Message;
                return result;
            }

            using (doc)
            {
                var root = doc.RootElement;

                if (root.ValueKind != JsonValueKind.Object)
                {
                    result.FileError = "the top level must be an object with a \"presets\" array";
                    return result;
                }

                foreach (var property in root.EnumerateObject())
                {
                    if (!TopLevelKeys.Contains(property.Name))
                    {
                        result.FileError = $"unknown top-level key \"{property.Name}\" (allowed: {string.Join(", ", TopLevelKeys)})";
                        return result;
                    }
                }

                if (root.TryGetProperty("v", out var v) && !(v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var version) && version == ChargenCatalog.SchemaVersion))
                {
                    result.FileError = $"\"v\" must be {ChargenCatalog.SchemaVersion}";
                    return result;
                }

                if (!root.TryGetProperty("presets", out var presets) || presets.ValueKind != JsonValueKind.Array)
                {
                    result.FileError = "\"presets\" must be an array";
                    return result;
                }

                var seen = new HashSet<string>(StringComparer.Ordinal);
                var index = 0;

                foreach (var element in presets.EnumerateArray())
                {
                    var label = $"presets[{index++}]";

                    if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String && IdPattern.IsMatch(idElement.GetString()))
                        label = idElement.GetString();

                    if (!TryValidate(element, rules, out var preset, out var reason))
                    {
                        result.Rejected.Add(new ChargenPresetRejection { Id = label, Reason = reason });
                        continue;
                    }

                    if (!seen.Add(preset.Id))
                    {
                        result.Rejected.Add(new ChargenPresetRejection { Id = label, Reason = $"duplicate preset id \"{preset.Id}\" (the first one with that id is kept)" });
                        continue;
                    }

                    result.Accepted.Add(preset);
                }

                result.Accepted.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : string.CompareOrdinal(a.Id, b.Id));
            }

            return result;
        }

        public static bool TryValidate(JsonElement element, ChargenRules rules, out ChargenPreset preset, out string reason)
        {
            preset = null;

            if (!TryParse(element, out var parsed, out reason))
                return false;

            if (!CheckAgainstRules(parsed, rules, out reason))
                return false;

            preset = parsed;
            return true;
        }

        // ---- shape: every field present, typed, bounded; no unknown keys ----

        private static bool TryParse(JsonElement e, out ChargenPreset preset, out string reason)
        {
            preset = null;

            if (e.ValueKind != JsonValueKind.Object)
                return Fail("a preset must be an object", out reason);

            if (!NoUnknownKeys(e, PresetKeys, "preset", out reason))
                return false;

            var p = new ChargenPreset();

            if (!RequireString(e, "id", out var id, out reason) || !IdPattern.IsMatch(id))
                return Fail(reason ?? "\"id\" must be 1-64 characters of a-z, 0-9, '-' or '_', starting with a letter or digit", out reason);

            p.Id = id;

            if (!RequireString(e, "name", out var name, out reason) || name.Length == 0 || name.Length > MaxNameLength)
                return Fail(reason ?? $"\"name\" must be 1-{MaxNameLength} characters", out reason);

            p.Name = name;

            p.Description = "";

            if (e.TryGetProperty("description", out var description))
            {
                if (description.ValueKind != JsonValueKind.String || description.GetString().Length > MaxDescriptionLength)
                    return Fail($"\"description\" must be a string of at most {MaxDescriptionLength} characters", out reason);

                p.Description = description.GetString();
            }

            if (!RequireString(e, "art_key", out var art_key, out reason) || !ArtKeyPattern.IsMatch(art_key) || art_key.Contains(".."))
                return Fail(reason ?? "\"art_key\" must be 1-128 characters of letters, digits, '-', '_', '.' or '/', starting with a letter or digit, with no \"..\"", out reason);

            p.ArtKey = art_key;

            if (!RequireInt(e, "order", out var order, out reason))
                return false;

            p.Order = order;

            if (!RequireIntArray(e, "heritages", out var heritages, out reason) || !RequireIntArray(e, "genders", out var genders, out reason))
                return false;

            p.Heritages = heritages;
            p.Genders = genders;

            if (!RequireInt(e, "template_option", out var template, out reason))
                return false;

            p.TemplateOption = template;

            if (!RequireObject(e, "attributes", out var attributes, out reason) || !NoUnknownKeys(attributes, AttributeKeys, "attributes", out reason))
                return false;

            var values = new Dictionary<string, int>();

            foreach (var key in AttributeKeys)
            {
                if (!RequireInt(attributes, key, out var value, out reason))
                    return Fail("attributes: " + reason, out reason);

                values[key] = value;
            }

            p.Attributes = new ChargenPresetAttributes
            {
                Strength = values["strength"],
                Endurance = values["endurance"],
                Coordination = values["coordination"],
                Quickness = values["quickness"],
                Focus = values["focus"],
                Self = values["self"],
            };

            if (!RequireObject(e, "skills", out var skills, out reason) || !NoUnknownKeys(skills, SkillKeys, "skills", out reason))
                return false;

            if (!RequireIntArray(skills, "specialized", out var specialized, out reason) || !RequireIntArray(skills, "trained", out var trained, out reason))
                return Fail("skills: " + reason, out reason);

            p.Skills = new ChargenPresetSkills { Specialized = specialized, Trained = trained };

            if (!RequireObject(e, "editable", out var editable, out reason) || !NoUnknownKeys(editable, EditableKeys, "editable", out reason))
                return false;

            if (!RequireBool(editable, "attributes", out var editAttributes, out reason) || !RequireBool(editable, "appearance", out var editAppearance, out reason))
                return Fail("editable: " + reason, out reason);

            if (!RequireString(editable, "skills", out var editSkills, out reason)
                || (editSkills != ChargenPresetEditable.SkillsNone && editSkills != ChargenPresetEditable.SkillsAddTrained && editSkills != ChargenPresetEditable.SkillsFull))
                return Fail("editable: " + (reason ?? "\"skills\" must be \"none\", \"add_trained\" or \"full\""), out reason);

            p.Editable = new ChargenPresetEditable { Attributes = editAttributes, Skills = editSkills, Appearance = editAppearance };

            if (!e.TryGetProperty("start_area", out var startAreaElement))
                return Fail("\"start_area\" is missing (a start area index or \"choose\")", out reason);

            if (startAreaElement.ValueKind == JsonValueKind.Number && startAreaElement.TryGetInt32(out var areaIndex))
                p.StartArea = areaIndex;
            else if (startAreaElement.ValueKind == JsonValueKind.String && startAreaElement.GetString() == "choose")
                p.StartArea = "choose";
            else
                return Fail("\"start_area\" must be a start area index (an integer) or the string \"choose\"", out reason);

            preset = p;
            reason = null;
            return true;
        }

        // ---- meaning: every reference exists, every credit pool holds, for EVERY heritage the preset allows ----

        private static bool CheckAgainstRules(ChargenPreset p, ChargenRules rules, out string reason)
        {
            reason = null;

            if (p.Heritages.Count == 0)
                return Fail("\"heritages\" is empty", out reason);

            if (p.Heritages.Distinct().Count() != p.Heritages.Count)
                return Fail("\"heritages\" lists a heritage twice", out reason);

            if (p.Genders.Count == 0)
                return Fail("\"genders\" is empty", out reason);

            if (p.Genders.Distinct().Count() != p.Genders.Count)
                return Fail("\"genders\" lists a gender twice", out reason);

            // skills: structural checks that do not depend on the heritage
            var all = p.Skills.Trained.Concat(p.Skills.Specialized).ToList();

            if (all.Distinct().Count() != all.Count)
                return Fail("a skill is listed twice (in trained and specialized, or twice in one list); list a specialized skill only under \"specialized\"", out reason);

            foreach (var skill in all)
            {
                if (skill < 0 || skill >= rules.Skills.Count)
                    return Fail($"skill {skill} is outside the skill index space 0-{rules.Skills.Count - 1}", out reason);
            }

            foreach (var skill in p.Skills.Trained)
            {
                if (!rules.Skills[skill].Trainable)
                    return Fail($"skill {skill} ({rules.Skills[skill].Name}) cannot be trained at character creation", out reason);
            }

            foreach (var skill in p.Skills.Specialized)
            {
                if (!rules.Skills[skill].Trainable)
                    return Fail($"skill {skill} ({rules.Skills[skill].Name}) cannot be trained at character creation", out reason);

                if (!rules.Skills[skill].Specializable)
                    return Fail($"skill {skill} ({rules.Skills[skill].Name}) cannot be specialized at character creation", out reason);
            }

            // attributes: bounds first (the uint cast below must never see a negative)
            var attributeValues = new[] { p.Attributes.Strength, p.Attributes.Endurance, p.Attributes.Coordination, p.Attributes.Quickness, p.Attributes.Focus, p.Attributes.Self };

            foreach (var value in attributeValues)
            {
                if (value < rules.AttributeMin || value > rules.AttributeMax)
                    return Fail($"attribute value {value} is outside {rules.AttributeMin}-{rules.AttributeMax}", out reason);
            }

            if (p.StartArea is int area && (area < 0 || area >= rules.StartAreas.Count))
                return Fail($"start_area {area} is not a start area (0-{rules.StartAreas.Count - 1})", out reason);

            var info = new CharacterCreateInfo
            {
                StrengthAbility = (uint)p.Attributes.Strength,
                EnduranceAbility = (uint)p.Attributes.Endurance,
                CoordinationAbility = (uint)p.Attributes.Coordination,
                QuicknessAbility = (uint)p.Attributes.Quickness,
                FocusAbility = (uint)p.Attributes.Focus,
                SelfAbility = (uint)p.Attributes.Self,
            };

            foreach (var heritageId in p.Heritages)
            {
                var heritage = rules.Heritages.FirstOrDefault(h => h.Id == heritageId);

                if (heritage == null)
                    return Fail($"unknown heritage {heritageId}", out reason);

                foreach (var gender in p.Genders)
                {
                    if (!heritage.Genders.Any(g => g.Id == gender))
                        return Fail($"heritage {heritageId} ({heritage.Name}) has no gender {gender}", out reason);
                }

                if (p.TemplateOption < 0 || p.TemplateOption >= heritage.Templates.Count)
                    return Fail($"template_option {p.TemplateOption} is not a template of heritage {heritageId} ({heritage.Name}), which has {heritage.Templates.Count}", out reason);

                if (p.StartArea is int offeredArea && !heritage.PrimaryStartAreas.Contains(offeredArea) && !heritage.SecondaryStartAreas.Contains(offeredArea))
                    return Fail($"start_area {offeredArea} is not offered to heritage {heritageId} ({heritage.Name}) (its areas: {string.Join(", ", heritage.PrimaryStartAreas.Concat(heritage.SecondaryStartAreas))}); every allowed heritage must offer it, or use \"choose\"", out reason);

                var attributeResult = PlayerFactory.ValidateAttributeCredits(info, (uint)heritage.AttributeCredits);

                if (attributeResult != PlayerFactory.CreateResult.Success)
                    return Fail($"attributes total {p.Attributes.Total} against {heritage.AttributeCredits} credits for heritage {heritageId} ({heritage.Name}): PlayerFactory answers {attributeResult}", out reason);

                if (!ChargenSkillCredits.TryTotal(rules, heritage, p.Skills.Trained, p.Skills.Specialized, out var cost, out var error))
                    return Fail($"heritage {heritageId} ({heritage.Name}): {error}", out reason);

                if (cost > heritage.SkillCredits)
                    return Fail($"skills cost {cost} credits against {heritage.SkillCredits} for heritage {heritageId} ({heritage.Name})", out reason);
            }

            return true;
        }

        // ---- field readers ----

        private static bool Fail(string message, out string reason)
        {
            reason = message;
            return false;
        }

        private static bool NoUnknownKeys(JsonElement e, string[] allowed, string where, out string reason)
        {
            reason = null;

            foreach (var property in e.EnumerateObject())
            {
                if (!allowed.Contains(property.Name))
                    return Fail($"unknown {where} key \"{property.Name}\" (allowed: {string.Join(", ", allowed)})", out reason);
            }

            return true;
        }

        private static bool RequireString(JsonElement e, string key, out string value, out string reason)
        {
            value = null;

            if (!e.TryGetProperty(key, out var property) || property.ValueKind != JsonValueKind.String)
                return Fail($"\"{key}\" must be a string", out reason);

            value = property.GetString();
            reason = null;
            return true;
        }

        private static bool RequireInt(JsonElement e, string key, out int value, out string reason)
        {
            value = 0;

            if (!e.TryGetProperty(key, out var property) || property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out value))
                return Fail($"\"{key}\" must be an integer", out reason);

            reason = null;
            return true;
        }

        private static bool RequireBool(JsonElement e, string key, out bool value, out string reason)
        {
            value = false;

            if (!e.TryGetProperty(key, out var property) || (property.ValueKind != JsonValueKind.True && property.ValueKind != JsonValueKind.False))
                return Fail($"\"{key}\" must be true or false", out reason);

            value = property.GetBoolean();
            reason = null;
            return true;
        }

        private static bool RequireObject(JsonElement e, string key, out JsonElement value, out string reason)
        {
            value = default;

            if (!e.TryGetProperty(key, out value) || value.ValueKind != JsonValueKind.Object)
                return Fail($"\"{key}\" must be an object", out reason);

            reason = null;
            return true;
        }

        private static bool RequireIntArray(JsonElement e, string key, out List<int> values, out string reason)
        {
            values = new List<int>();

            if (!e.TryGetProperty(key, out var property) || property.ValueKind != JsonValueKind.Array)
                return Fail($"\"{key}\" must be an array of integers", out reason);

            foreach (var item in property.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var value))
                    return Fail($"\"{key}\" must contain only integers", out reason);

                values.Add(value);
            }

            reason = null;
            return true;
        }
    }
}
