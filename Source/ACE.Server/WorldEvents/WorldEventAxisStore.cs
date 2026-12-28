using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

using ACE.Common;
using ACE.Server.Managers;
using ACE.Server.WorldEvents.Defs;

using log4net;

namespace ACE.Server.WorldEvents
{
    /// <summary>
    /// Immutable, once-built store of the six World Events composition axes (TECH-DESIGN 2.3, 2.12, 5.4).
    /// Never throws on bad content - a malformed file, a bad id, or a dangling reference produces a
    /// human-readable diagnostic and the offending entry is dropped; loading continues.
    /// </summary>
    public sealed class WorldEventAxisStore
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        private static readonly Regex IdPattern = new Regex("^[a-z0-9_]+$", RegexOptions.Compiled);

        public IReadOnlyDictionary<string, SourceThemeDef> Sources { get; }

        /// <summary>sources.json randomGroups: valid random-roll bucket weights, keyed by group name.</summary>
        public IReadOnlyDictionary<string, double> RandomGroups { get; }
        public IReadOnlyDictionary<string, FamilyDef> Families { get; }
        public IReadOnlyDictionary<string, BossDef> Bosses { get; }
        public IReadOnlyDictionary<string, GoalDef> Goals { get; }
        public IReadOnlyDictionary<string, RewardDef> Rewards { get; }
        public IReadOnlyDictionary<string, AnchorDef> Anchors { get; }

        /// <summary>Species reference tables from Content/events/axes/species/*.json, keyed by id
        /// (TECH-DESIGN C15, 2026-08-16). Each valid table also registers a matching entry in
        /// <see cref="Families"/> unless families.json already declares the same id.</summary>
        public IReadOnlyDictionary<string, SpeciesTableDef> SpeciesTables { get; }

        /// <summary>
        /// Content DEFECTS: something was dropped, ignored, or fell back to a default because the author
        /// got it wrong. Logged at WARN, because every entry is work for somebody.
        /// </summary>
        public IReadOnlyList<string> Diagnostics { get; }

        /// <summary>
        /// Working-as-intended observations: a documented rule fired and the outcome is what the author
        /// asked for. Logged at DEBUG, and kept only as an audit trail for someone reading back a boot.
        ///
        /// The distinction is not stylistic. A diagnostic that fires on correct content is noise that
        /// trains readers to skim the whole channel, and this channel is the only signal that an axis file
        /// silently lost an entry. The families.json override is the standing case: giving a family a
        /// custom event name REQUIRES declaring it in both families.json and its species table, so every
        /// intentional override necessarily collided and warned. Eight shipped families did exactly that,
        /// so eight WARNs fired on every single boot with nothing to fix.
        ///
        /// Put an entry here only when no authoring change could remove it. "You declared both X and Y,
        /// X wins" stays a diagnostic: the author can, and should, delete Y.
        /// </summary>
        public IReadOnlyList<string> Notes { get; }

        /// <summary>
        /// The absolute folder this store was loaded from, or null when Parse was called directly
        /// (e.g. from a test) with no folder context.
        /// </summary>
        public string ResolvedFolder { get; }

        /// <summary>
        /// True when Sources, Goals or Rewards is empty - an event cannot be composed without all three.
        /// </summary>
        public bool IsEmpty => Sources.Count == 0 || Goals.Count == 0 || Rewards.Count == 0;

        public static readonly WorldEventAxisStore Empty = Parse(null, null, null, null, null, null, null);

        private WorldEventAxisStore(
            Dictionary<string, SourceThemeDef> sources,
            Dictionary<string, double> randomGroups,
            Dictionary<string, FamilyDef> families,
            Dictionary<string, BossDef> bosses,
            Dictionary<string, GoalDef> goals,
            Dictionary<string, RewardDef> rewards,
            Dictionary<string, AnchorDef> anchors,
            Dictionary<string, SpeciesTableDef> speciesTables,
            List<string> diagnostics,
            List<string> notes,
            string resolvedFolder)
        {
            Sources = sources;
            RandomGroups = randomGroups;
            Families = families;
            Bosses = bosses;
            Goals = goals;
            Rewards = rewards;
            Anchors = anchors;
            SpeciesTables = speciesTables;
            Diagnostics = diagnostics;
            Notes = notes;
            ResolvedFolder = resolvedFolder;
        }

        /// <summary>
        /// Pure: parse the six axis files plus species/*.json from strings. Each axis file may be null
        /// (file absent). Used by tests and by Load.
        ///
        /// <paramref name="bossesJson"/> sits BEFORE <paramref name="resolvedFolder"/> deliberately: every
        /// existing call site passes five arguments and nothing else, so an optional sixth in this slot
        /// keeps them all compiling unchanged. <paramref name="speciesFiles"/> optionally feeds
        /// species/*.json content (fileName, json) pairs into the same pure path, so species-table parsing
        /// is testable with no disk (TECH-DESIGN C15, 2026-08-16).
        /// </summary>
        public static WorldEventAxisStore Parse(string sourcesJson, string familiesJson, string goalsJson,
            string rewardsJson, string anchorsJson, string bossesJson = null, string resolvedFolder = null,
            IEnumerable<(string fileName, string json)> speciesFiles = null)
        {
            var diagnostics = new List<string>();
            var notes = new List<string>();
            return BuildStore(sourcesJson, familiesJson, goalsJson, rewardsJson, anchorsJson, bossesJson,
                resolvedFolder, diagnostics, notes, speciesFiles);
        }

        /// <summary>
        /// Reads the six axis files from an absolute folder. A missing file is a diagnostic, never an
        /// exception.
        /// </summary>
        public static WorldEventAxisStore Load(string folder)
        {
            var diagnostics = new List<string>();
            var notes = new List<string>();

            string Read(string fileName)
            {
                var path = Path.Combine(folder, fileName);

                if (!File.Exists(path))
                {
                    diagnostics.Add($"{fileName}: file not found at {path}");
                    return null;
                }

                try
                {
                    return File.ReadAllText(path);
                }
                catch (Exception ex)
                {
                    diagnostics.Add($"{fileName}: could not read - {ex.Message}");
                    return null;
                }
            }

            var sourcesJson = Read("sources.json");
            var familiesJson = Read("families.json");
            var goalsJson = Read("goals.json");
            var rewardsJson = Read("rewards.json");
            var anchorsJson = Read("anchors.json");
            var bossesJson = Read("bosses.json");
            var speciesFiles = ReadSpeciesFiles(folder, diagnostics);

            return BuildStore(sourcesJson, familiesJson, goalsJson, rewardsJson, anchorsJson, bossesJson,
                folder, diagnostics, notes, speciesFiles);
        }

        /// <summary>
        /// Reads Content/events/axes/species/*.json (TECH-DESIGN C15, 2026-08-16). A missing species folder
        /// is fine - zero tables, no diagnostic - since species tables are an additive, optional source on
        /// top of the weenie-scan catalog.
        /// </summary>
        private static List<(string fileName, string json)> ReadSpeciesFiles(string folder, List<string> diagnostics)
        {
            var result = new List<(string fileName, string json)>();
            var speciesDir = Path.Combine(folder, "species");

            if (!Directory.Exists(speciesDir))
                return result;

            foreach (var path in Directory.GetFiles(speciesDir, "*.json").OrderBy(p => p, StringComparer.Ordinal))
            {
                var fileName = Path.GetFileName(path);

                try
                {
                    result.Add((fileName, File.ReadAllText(path)));
                }
                catch (Exception ex)
                {
                    diagnostics.Add($"species/{fileName}: could not read - {ex.Message}");
                }
            }

            return result;
        }

        /// <summary>
        /// Pure path resolution in the TECH-DESIGN 2.12 order, with an injected existence probe:
        /// (1) override folder if non-empty and it exists; (2) content_folder/events/axes if it exists
        /// (a leading-dot content folder is expanded against the current directory); (3) exe-adjacent
        /// Content/events/axes if it exists. Returns null when none exists. <paramref name="reason"/>
        /// names which rule won: "world_events_axis_folder", "content_folder", "exe-adjacent", or "none".
        /// </summary>
        public static string ResolveFolder(string overrideFolder, string contentFolder, string exeFolder,
            Func<string, bool> dirExists, out string reason)
        {
            var folder = ResolveFolder(overrideFolder, contentFolder, exeFolder, new[] { "events", "axes" }, dirExists, out reason);

            // keep the historical reason token for the World Events override rule
            if (reason == "override")
                reason = "world_events_axis_folder";

            return folder;
        }

        /// <summary>
        /// Generalised form: <paramref name="subPath"/> is the folder chain under the content root
        /// (e.g. ["events","axes"] or ["dungeons","dynamic"]). Rules and order are unchanged:
        /// (1) overrideFolder if it exists ("override"); (2) contentFolder/subPath, leading-dot content
        /// folder expanded against the current directory ("content_folder"); (3) exeFolder/Content/subPath
        /// ("exe-adjacent"); else null ("none").
        /// </summary>
        public static string ResolveFolder(string overrideFolder, string contentFolder, string exeFolder,
            string[] subPath, Func<string, bool> dirExists, out string reason)
        {
            if (!string.IsNullOrEmpty(overrideFolder) && dirExists(overrideFolder))
            {
                reason = "override";
                return overrideFolder;
            }

            if (!string.IsNullOrEmpty(contentFolder))
            {
                var expanded = contentFolder;

                if (expanded.StartsWith("."))
                {
                    var cwd = Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar;
                    expanded = cwd + expanded;
                }

                var candidate = Path.Combine(new[] { expanded }.Concat(subPath).ToArray());

                if (dirExists(candidate))
                {
                    reason = "content_folder";
                    return candidate;
                }
            }

            if (!string.IsNullOrEmpty(exeFolder))
            {
                var candidate = Path.Combine(new[] { exeFolder, "Content" }.Concat(subPath).ToArray());

                if (dirExists(candidate))
                {
                    reason = "exe-adjacent";
                    return candidate;
                }
            }

            reason = "none";
            return null;
        }

        /// <summary>
        /// Server-side convenience: resolves the folder via <see cref="ResolveFolder"/> against
        /// PropertyManager's "world_events_axis_folder" / "content_folder" and the executing assembly's
        /// directory, logs which rule won, and returns Load(folder) - or Empty when nothing was found.
        /// </summary>
        public static WorldEventAxisStore LoadFromServerConfig()
        {
            var overrideFolder = PropertyManager.GetString("world_events_axis_folder").Item;
            var contentFolder = PropertyManager.GetString("content_folder").Item;
            var exeFolder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);

            var folder = ResolveFolder(overrideFolder, contentFolder, exeFolder, Directory.Exists, out var reason);

            if (folder == null)
            {
                log.Warn("[WORLDEVENT] no axis folder found; store is empty");
                return Empty;
            }

            log.Info($"[WORLDEVENT] axis folder resolved via {reason}: {Path.GetFullPath(folder)}");

            return Load(folder);
        }

        private static bool IsValidId(string id)
        {
            return !string.IsNullOrEmpty(id) && IdPattern.IsMatch(id);
        }

        private static bool TryParseEnum<TEnum>(string value, out TEnum result) where TEnum : struct
        {
            result = default;
            return !string.IsNullOrEmpty(value) && Enum.TryParse(value, true, out result) && Enum.IsDefined(typeof(TEnum), result);
        }

        private static WorldEventAxisStore BuildStore(string sourcesJson, string familiesJson, string goalsJson,
            string rewardsJson, string anchorsJson, string bossesJson, string resolvedFolder,
            List<string> diagnostics, List<string> notes,
            IEnumerable<(string fileName, string json)> speciesFiles = null)
        {
            var families = ParseFamilies(familiesJson, diagnostics);
            var goals = ParseGoals(goalsJson, diagnostics);
            var rewards = ParseRewards(rewardsJson, diagnostics);
            var anchors = ParseAnchors(anchorsJson, diagnostics);
            var sources = ParseSources(sourcesJson, diagnostics, goals, out var randomGroups);
            var bosses = ParseBosses(bossesJson, diagnostics);
            var speciesTables = ParseSpeciesTables(speciesFiles, diagnostics, notes, families);

            // Last, because a boss names families (families.json plus the species tables just registered) and a reward profile.
            ValidateBossLinks(bosses, rewards, diagnostics);

            return new WorldEventAxisStore(sources, randomGroups, families, bosses, goals, rewards, anchors, speciesTables,
                diagnostics, notes, resolvedFolder);
        }

        /// <summary>
        /// bosses.json (BOSS-STANDARD.md section 5). The dictionary is always seeded with the two built-in
        /// entries first, so "none" and "family_champion" exist whether or not the file does, and a JSON
        /// entry can never shadow either of them. "auto" (WorldEventComposer.AutoBossId) is reserved too,
        /// but is never a real entry in this dictionary - WorldEventComposer resolves it to a concrete
        /// Named boss id before store.Bosses is ever looked up with it, so a reserved-id check on the
        /// incoming entries is enough to keep bosses.json from defining a boss called "auto".
        ///
        /// Two classes of defect, and they are treated differently on purpose:
        ///
        ///   * an ENTRY defect - one that makes the boss unusable at all (no id, a colliding id, no
        ///     displayName, wcid 0, a malformed familyId) - DROPS the entry;
        ///   * a DIAL defect - a bad perPlayer or cap - REPAIRS to the documented default and KEEPS the
        ///     boss, exactly as ValidateDifficulty does for the wave dials. The worst a bad dial can do is
        ///     turn health scaling off; it can never make the boss unplaceable.
        /// </summary>
        private static Dictionary<string, BossDef> ParseBosses(string json, List<string> diagnostics)
        {
            var result = new Dictionary<string, BossDef>
            {
                [BossDef.None.Id] = BossDef.None,
                [BossDef.FamilyChampion.Id] = BossDef.FamilyChampion
            };

            if (string.IsNullOrEmpty(json))
                return result;

            BossesFile file;

            try
            {
                file = JsonSerializer.Deserialize<BossesFile>(json, ConfigManager.SerializerOptions) ?? new BossesFile();
            }
            catch (Exception ex)
            {
                diagnostics.Add($"bosses.json: malformed JSON - {ex.Message}");
                return result;
            }

            foreach (var boss in file.Bosses ?? new List<BossDef>())
            {
                if (!IsValidId(boss?.Id))
                {
                    diagnostics.Add($"bosses.json: entry with invalid or missing id '{boss?.Id}' dropped");
                    continue;
                }

                if (result.ContainsKey(boss.Id))
                {
                    // Also the collision guard for the two built-in ids, which are in the dictionary
                    // before the first entry is read.
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' collides with an existing boss id, dropped");
                    continue;
                }

                if (boss.Id == WorldEventComposer.AutoBossId)
                {
                    // "auto" is reserved by WorldEventComposer as a pseudo boss id (BOSS-STANDARD.md
                    // section 5) - it is resolved dynamically and never stored here, so it cannot be
                    // caught by the ContainsKey collision check above.
                    diagnostics.Add($"bosses.json: boss id '{boss.Id}' is reserved, dropped");
                    continue;
                }

                if (string.IsNullOrEmpty(boss.DisplayName))
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' missing displayName, dropped");
                    continue;
                }

                if (boss.NamedWcid == 0)
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' has a zero wcid, dropped");
                    continue;
                }

                // Empty is the shipped state and means "any family". Only a NON-empty familyId has to be a
                // well-formed id, because that is the value the composer compares against.
                if (!string.IsNullOrEmpty(boss.FamilyId) && !IdPattern.IsMatch(boss.FamilyId))
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' has an invalid familyId '{boss.FamilyId}', dropped");
                    continue;
                }

                if (boss.FailLines == null)
                    boss.FailLines = new List<string>();

                if (!IsFinite(boss.PerPlayer) || boss.PerPlayer < 0)
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' has an invalid perPlayer, using the default");
                    boss.PerPlayer = BossDef.DefaultPerPlayer;
                }

                if (!IsFinite(boss.HealthCap) || boss.HealthCap < 1.0)
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' has a cap below 1.0, using the default");
                    boss.HealthCap = BossDef.DefaultHealthCap;
                }

                // The throughput dials (C16) repair exactly like the two above: a bad dial can only ever turn
                // throughput scaling off or hand it a default, never drop a boss.
                if (!IsFinite(boss.TargetKillSeconds) || boss.TargetKillSeconds <= 0)
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' has an invalid targetKillSeconds, using the default");
                    boss.TargetKillSeconds = BossDef.DefaultTargetKillSeconds;
                }

                if (!IsFinite(boss.ThroughputCalibration) || boss.ThroughputCalibration <= 0)
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' has an invalid throughputCalibration, using the default");
                    boss.ThroughputCalibration = BossDef.DefaultThroughputCalibration;
                }

                if (!IsFinite(boss.MinSampleSeconds) || boss.MinSampleSeconds < 0)
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' has an invalid minSampleSeconds, using the default");
                    boss.MinSampleSeconds = BossDef.DefaultMinSampleSeconds;
                }

                // The magnitude bound BossDef.BaseHealth documents, applied to the throughput ceiling: a
                // single ratchet raise is handed to Creature.UpdateVitalDelta, whose delta is an int, so a
                // ceiling above int.MaxValue describes a boss the vital write cannot express.
                // WorldEventSpawner.ClampVitalDelta is the correctness backstop; this is the diagnostic that
                // says the content is out of range rather than letting the backstop hide it.
                if (boss.ThroughputCapHealth > int.MaxValue)
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' has a throughputCapHealth above int.MaxValue, " +
                                    "clamped to int.MaxValue");
                    boss.ThroughputCapHealth = int.MaxValue;
                }

                // A cap at or below the floor would pin the boss to the floor for every crowd, which is far
                // more likely to be a typo than an intent. Repaired to the default cap; if the floor is
                // itself above that default the ratio still resolves to 1.0 in
                // WorldEventThroughput.CapRatio, so the outcome is a floored boss either way, never a
                // negative or inverted range.
                if (boss.ThroughputFloorHealth > 0 && boss.ThroughputCapHealth <= boss.ThroughputFloorHealth)
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' has a throughputCapHealth at or below its " +
                                    "throughputFloorHealth, using the default");
                    boss.ThroughputCapHealth = BossDef.DefaultThroughputCapHealth;
                }

                // The champion HP budget (WorldEventBossBudget): a bad dial turns the budget OFF for this boss
                // (perPower 0, which leaves the throughput / power-curve sizing in charge) rather than sizing
                // from a number nobody meant, and the exponent falls back to linear.
                if (!IsFinite(boss.BudgetHealthPerPower) || boss.BudgetHealthPerPower < 0)
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' has an invalid budgetHealthPerPower, the budget is off for it");
                    boss.BudgetHealthPerPower = 0;
                }

                if (!IsFinite(boss.BudgetExponent) || boss.BudgetExponent <= 0)
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' has an invalid budgetExponent, using the default");
                    boss.BudgetExponent = BossDef.DefaultBudgetExponent;
                }

                if (boss.BudgetFloorHealth > int.MaxValue)
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' has a budgetFloorHealth above int.MaxValue, " +
                                    "clamped to int.MaxValue");
                    boss.BudgetFloorHealth = int.MaxValue;
                }

                if (boss.BudgetCapHealth > int.MaxValue)
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' has a budgetCapHealth above int.MaxValue, " +
                                    "clamped to int.MaxValue");
                    boss.BudgetCapHealth = int.MaxValue;
                }

                if (boss.BudgetHealthPerPower > 0 && boss.BudgetFloorHealth > 0 && boss.BudgetCapHealth <= boss.BudgetFloorHealth)
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' has a budgetCapHealth at or below its " +
                                    "budgetFloorHealth, so the budget always gives exactly the floor");
                }

                boss.Kind = BossKind.Named;

                result[boss.Id] = boss;
            }

            return result;
        }

        /// <summary>
        /// Checks the references a named boss makes to other axes, once every axis is parsed: minionFamilyIds (0 to
        /// <see cref="WorldEventComposer.MaxComposedFamilies"/> distinct, well-formed ids; an empty or absent list is "none") and
        /// rewardId (a profile the store loaded; absent is "none"). A boss that points at a missing reward would otherwise silently pay
        /// the standard crate, so the ENTRY is dropped with a diagnostic - the loud failure is "unknown boss" at the admin command.
        /// The reward may be missing because ITS profile was dropped (a bad bonus group, say), so the diagnostic says so. Whether a minion
        /// family exists is NOT checked here: the composer accepts a family from the weenie catalog too, which the store never sees, so
        /// that test is <see cref="WorldEventComposer.FamilyKnown"/>, run at boot by WorldEventManager (a warning) and at start (a
        /// refusal). Ids are trimmed and lower-cased, the way the composer reads a request.
        /// </summary>
        private static void ValidateBossLinks(Dictionary<string, BossDef> bosses, Dictionary<string, RewardDef> rewards, List<string> diagnostics)
        {
            foreach (var boss in bosses.Values.Where(b => b.Kind == BossKind.Named).ToList())
            {
                string problem = null;

                boss.MinionFamilyIds ??= new List<string>();

                var ids = boss.MinionFamilyIds.Select(f => f?.Trim().ToLowerInvariant()).ToList();

                if (ids.Count > WorldEventComposer.MaxComposedFamilies)
                    problem = $"names {ids.Count} minionFamilyIds (at most {WorldEventComposer.MaxComposedFamilies})";
                else if (ids.Any(f => !IsValidId(f)))
                    problem = "has a blank or malformed id in minionFamilyIds";
                else if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
                    problem = "lists the same family twice in minionFamilyIds";

                if (problem == null && !string.IsNullOrWhiteSpace(boss.RewardId))
                {
                    var rewardId = boss.RewardId.Trim().ToLowerInvariant();

                    if (!rewards.ContainsKey(rewardId))
                        problem = $"has an unknown rewardId '{boss.RewardId}' (that reward profile may itself have been dropped; see the earlier rewards.json diagnostics for '{rewardId}')";
                    else
                        boss.RewardId = rewardId;
                }
                else if (problem == null)
                {
                    boss.RewardId = null;
                }

                if (problem != null)
                {
                    diagnostics.Add($"bosses.json: boss '{boss.Id}' {problem}, dropped");
                    bosses.Remove(boss.Id);
                    continue;
                }

                boss.MinionFamilyIds = ids;
            }
        }

        /// <summary>
        /// Parses species/*.json (TECH-DESIGN C15, 2026-08-16). A malformed file, an id that does not match
        /// its file stem, or a missing displayName drops the whole table with a diagnostic; a malformed
        /// individual member (wcid 0, role outside 0..2) drops just that member. Every kept table also
        /// registers a <see cref="FamilyDef"/> in <paramref name="families"/> unless families.json already
        /// declared the same id, in which case families.json metadata wins and the collision is recorded
        /// in <paramref name="notes"/> rather than <paramref name="diagnostics"/> - it is how a family gets
        /// a custom event display name, not a mistake. See <see cref="Notes"/>.
        ///
        /// This is structural validation only - it has no access to the world weenie cache, so "wcid not
        /// found", "already flagged WorldEventCreature" and eligibility checks happen later, in
        /// WorldEventCatalogBuilder, which is the only place that sees live weenies.
        /// </summary>
        private static Dictionary<string, SpeciesTableDef> ParseSpeciesTables(
            IEnumerable<(string fileName, string json)> speciesFiles, List<string> diagnostics,
            List<string> notes, Dictionary<string, FamilyDef> families)
        {
            var result = new Dictionary<string, SpeciesTableDef>();

            if (speciesFiles == null)
                return result;

            foreach (var (fileName, json) in speciesFiles)
            {
                if (string.IsNullOrEmpty(json))
                    continue;

                SpeciesTableDef table;

                try
                {
                    table = JsonSerializer.Deserialize<SpeciesTableDef>(json, ConfigManager.SerializerOptions);
                }
                catch (Exception ex)
                {
                    diagnostics.Add($"species/{fileName}: malformed JSON - {ex.Message}");
                    continue;
                }

                if (table == null)
                {
                    diagnostics.Add($"species/{fileName}: malformed JSON - empty document");
                    continue;
                }

                if (!IsValidId(table.Id))
                {
                    diagnostics.Add($"species/{fileName}: entry with invalid or missing id '{table.Id}' dropped");
                    continue;
                }

                var stem = Path.GetFileNameWithoutExtension(fileName);

                if (table.Id != stem)
                {
                    diagnostics.Add($"species/{fileName}: id '{table.Id}' does not match the file stem '{stem}', dropped");
                    continue;
                }

                if (string.IsNullOrEmpty(table.DisplayName))
                {
                    diagnostics.Add($"species/{fileName}: species table '{table.Id}' missing displayName, dropped");
                    continue;
                }

                if (table.StretchOverscale.HasValue)
                {
                    var overscale = table.StretchOverscale.Value;

                    if (double.IsNaN(overscale) || double.IsInfinity(overscale)
                        || overscale < SpeciesTableDef.MinStretchOverscale
                        || overscale > SpeciesTableDef.MaxStretchOverscale)
                    {
                        diagnostics.Add($"species/{fileName}: stretchOverscale {overscale.ToString(System.Globalization.CultureInfo.InvariantCulture)} outside [1, 4], ignored");
                        table.StretchOverscale = null;
                    }
                }

                if (table.Kin != null && !IsValidId(table.Kin))
                {
                    diagnostics.Add($"species/{fileName}: kin '{table.Kin}' is not lower-case [a-z0-9_], ignored");
                    table.Kin = null;
                }

                if (result.ContainsKey(table.Id))
                {
                    diagnostics.Add($"species/{fileName}: duplicate species id '{table.Id}', later entry dropped");
                    continue;
                }

                var keptMembers = new List<SpeciesMemberDef>();

                foreach (var member in table.Members ?? new List<SpeciesMemberDef>())
                {
                    if (member == null)
                    {
                        diagnostics.Add($"species/{fileName}: null member entry dropped");
                        continue;
                    }

                    if (member.Wcid == 0)
                    {
                        diagnostics.Add($"species/{fileName}: member with wcid 0 dropped");
                        continue;
                    }

                    if (member.Role < 0 || member.Role > 2)
                    {
                        diagnostics.Add($"species/{fileName}: wcid {member.Wcid} has role {member.Role} outside 0..2 (0 trash / 1 elite / 2 champion), dropped");
                        continue;
                    }

                    keptMembers.Add(member);
                }

                table.Members = keptMembers;

                result[table.Id] = table;

                if (!table.Drawable)
                {
                    // enabled false: kept in the table dictionary (band statistics, the authored-top pivot), but never
                    // registered as a family, so World Events cannot resolve it. No note: the file declares it itself, and
                    // the shipped-content test pins every note to the families.json-override wording.
                }
                else if (families.ContainsKey(table.Id))
                {
                    notes.Add($"species/{fileName}: family '{table.Id}' also declared in families.json; families.json metadata wins");
                }
                else
                {
                    families[table.Id] = new FamilyDef
                    {
                        Id = table.Id,
                        DisplayName = table.DisplayName,
                        HueKey = table.HueKey,
                        Kin = table.Kin,
                        BiomeTags = table.BiomeTags != null ? new List<string>(table.BiomeTags) : new List<string>()
                    };
                }
            }

            return result;
        }

        private static Dictionary<string, FamilyDef> ParseFamilies(string json, List<string> diagnostics)
        {
            var result = new Dictionary<string, FamilyDef>();

            if (string.IsNullOrEmpty(json))
                return result;

            FamiliesFile file;

            try
            {
                file = JsonSerializer.Deserialize<FamiliesFile>(json, ConfigManager.SerializerOptions) ?? new FamiliesFile();
            }
            catch (Exception ex)
            {
                diagnostics.Add($"families.json: malformed JSON - {ex.Message}");
                return result;
            }

            foreach (var family in file.Families ?? new List<FamilyDef>())
            {
                if (!IsValidId(family?.Id))
                {
                    diagnostics.Add($"families.json: entry with invalid or missing id '{family?.Id}' dropped");
                    continue;
                }

                if (result.ContainsKey(family.Id))
                {
                    diagnostics.Add($"families.json: duplicate id '{family.Id}', later entry dropped");
                    continue;
                }

                if (string.IsNullOrEmpty(family.DisplayName))
                {
                    diagnostics.Add($"families.json: family '{family.Id}' missing displayName, dropped");
                    continue;
                }

                if (family.Kin != null && !IsValidId(family.Kin))
                {
                    diagnostics.Add($"families.json: family '{family.Id}' kin '{family.Kin}' is not lower-case [a-z0-9_], ignored");
                    family.Kin = null;
                }

                result[family.Id] = family;
            }

            return result;
        }

        /// <summary>
        /// The kin group of a family (World Events Battle): the species table's kin, else the families.json entry's kin,
        /// else the family id itself, lower-cased. Two families with the same kin are variants of one kind, and a random
        /// Battle will not pit them against each other. Never null for a non-blank id.
        /// </summary>
        public string KinOf(string familyId)
        {
            if (string.IsNullOrWhiteSpace(familyId))
                return familyId;

            var id = familyId.Trim();

            string kin = null;

            if (SpeciesTables.TryGetValue(id, out var table) && table != null)
                kin = table.Kin;

            if (string.IsNullOrWhiteSpace(kin) && Families.TryGetValue(id, out var family) && family != null)
                kin = family.Kin;

            return (string.IsNullOrWhiteSpace(kin) ? id : kin).ToLowerInvariant();
        }

        /// <summary>
        /// The Hold goal's "protect" block checks (D6 - pure). Returns null when the block is usable, or the
        /// reason it is not, phrased to follow "goal 'id' " in the diagnostic.
        /// </summary>
        internal static string ValidateProtect(ProtectDef protect)
        {
            if (protect == null)
                return "is type Hold but has no protect block";

            if (protect.Wcids != null && protect.Wcids.Any(w => w == 0))
                return "has a protect.wcids list with a 0 entry";

            if (protect.WcidFor(0) == 0)
                return "has a protect block with no wcid (set wcid or wcids)";

            if (protect.Count == null || protect.Count.Base < 1 || protect.Count.Cap < protect.Count.Base
                || protect.Count.Cap > ProtectDef.MaxProtectedTargets || !IsFinite(protect.Count.PerParticipant)
                || protect.Count.PerParticipant < 0)
                return $"has an invalid protect.count (base at least 1, cap between base and {ProtectDef.MaxProtectedTargets})";

            // protect.health only matters when damage is raw (undefendedSeconds 0); with time-based damage it is
            // ignored, so it is neither required nor checked (ParseGoals notes it when a goal sets both).
            if (!IsFinite(protect.UndefendedSeconds) || protect.UndefendedSeconds < 0)
                return "has an invalid protect.undefendedSeconds (0 or more; 0 leaves monster damage unscaled)";

            if (!protect.IsTimeScaled && (protect.Health == null || protect.Health.Base < 1 || protect.Health.Cap < protect.Health.Base
                || !IsFinite(protect.Health.PerParticipant) || protect.Health.PerParticipant < 0))
                return "has an invalid protect.health (base at least 1, cap at least base; required unless undefendedSeconds is set)";

            if (!IsFinite(protect.Radius) || protect.Radius < 0)
                return "has an invalid protect.radius (0 or more)";

            if (!IsFinite(protect.SpawnRadius) || protect.SpawnRadius < 0)
                return "has an invalid protect.spawnRadius (0 or more; 0 keeps the source's radius)";

            if (!IsFinite(protect.MinDeathSeconds) || protect.MinDeathSeconds < 0)
                return "has an invalid protect.minDeathSeconds (0 or more; 0 means no cap)";

            if (!IsFinite(protect.DurabilityPerParticipant) || protect.DurabilityPerParticipant < 0 || protect.DurabilityPerParticipant > 1)
                return "has an invalid protect.durabilityPerParticipant (0 to 1; 0 means no scaling)";

            if (!IsFinite(protect.DurabilityCap) || protect.DurabilityCap < 1 || protect.DurabilityCap > 10)
                return "has an invalid protect.durabilityCap (1 to 10)";

            if (protect.Waves != null && (protect.Waves.Base < 1 || protect.Waves.Cap < protect.Waves.Base
                || !IsFinite(protect.Waves.PerParticipant) || protect.Waves.PerParticipant < 0))
                return "has an invalid protect.waves (base at least 1, cap at least base)";

            if (!IsFinite(protect.MinSeconds) || protect.MinSeconds < 0)
                return "has an invalid protect.minSeconds (0 or more)";

            if (!IsFinite(protect.HealBetweenWaves) || protect.HealBetweenWaves < 0 || protect.HealBetweenWaves > 1)
                return "has an invalid protect.healBetweenWaves (0 to 1)";

            if (!IsFinite(protect.MaxHealPerTenSeconds) || protect.MaxHealPerTenSeconds < 0 || protect.MaxHealPerTenSeconds > 1)
                return "has an invalid protect.maxHealPerTenSeconds (0 to 1)";

            if (!IsFinite(protect.SeekShare) || protect.SeekShare < 0 || protect.SeekShare > 1)
                return "has an invalid protect.seekShare (0 to 1)";

            if (protect.MinSurvivors < 1)
                return "has an invalid protect.minSurvivors (1 or more)";

            if (!IsFinite(protect.SpecialWaveChance) || protect.SpecialWaveChance < 0 || protect.SpecialWaveChance > 1)
                return "has an invalid protect.specialWaveChance (0 to 1)";

            if (protect.SpecialWaveFromWave < 1)
                return "has an invalid protect.specialWaveFromWave (1 or more)";

            if (!IsFinite(protect.HealReductionAfterHit) || protect.HealReductionAfterHit < 0 || protect.HealReductionAfterHit > 1)
                return "has an invalid protect.healReductionAfterHit (0 to 1)";

            if (!IsFinite(protect.HealReductionSeconds) || protect.HealReductionSeconds < 0 || protect.HealReductionSeconds > 60)
                return "has an invalid protect.healReductionSeconds (0 to 60)";

            if (protect.WaveSize != null && (protect.WaveSize.Base < 1 || protect.WaveSize.Cap < protect.WaveSize.Base
                || !IsFinite(protect.WaveSize.PerParticipant) || protect.WaveSize.PerParticipant < 0))
                return "has an invalid protect.waveSize (base at least 1, cap at least base)";

            if (protect.MaxAlive < 0 || protect.MaxAlive > 200)
                return "has an invalid protect.maxAlive (0 to 200; 0 keeps the source's)";

            if (!IsFinite(protect.WaveIntervalSeconds) || protect.WaveIntervalSeconds < 0 || protect.WaveIntervalSeconds > 600)
                return "has an invalid protect.waveIntervalSeconds (0 to 600; 0 keeps the source's cadence)";

            if (!IsFinite(protect.NextWaveAliveShare) || protect.NextWaveAliveShare < 0 || protect.NextWaveAliveShare > 1)
                return "has an invalid protect.nextWaveAliveShare (0 to 1)";

            if (!IsFinite(protect.MinWaveGapSeconds) || protect.MinWaveGapSeconds < 0 || protect.MinWaveGapSeconds > 60)
                return "has an invalid protect.minWaveGapSeconds (0 to 60)";

            if (protect.MinSpecialWaves < 0 || protect.MinSpecialWaves > ProtectDef.MaxHoldWaves)
                return $"has an invalid protect.minSpecialWaves (0 to {ProtectDef.MaxHoldWaves})";

            if (!IsFinite(protect.FinaleBossScale) || (protect.FinaleBossScale != 0 && (protect.FinaleBossScale < 1 || protect.FinaleBossScale > 2.5)))
                return "has an invalid protect.finaleBossScale (0 to match world event bosses, or 1 to 2.5)";

            if (!IsFinite(protect.FinaleBossHealthMult) || protect.FinaleBossHealthMult < 1 || protect.FinaleBossHealthMult > 10)
                return "has an invalid protect.finaleBossHealthMult (1 to 10)";

            if (!IsFinite(protect.BossEffectSeconds) || protect.BossEffectSeconds < 1 || protect.BossEffectSeconds > 60)
                return "has an invalid protect.bossEffectSeconds (1 to 60)";

            if (!WorldEventHoldRules.TryParseBossEffect(protect.BossEffect, out _))
                return "has an unknown protect.bossEffect (a PlayScript name such as ShieldUpRed, or none)";

            if (!WorldEventHoldRules.TryParseBossEffect(protect.BossArrivalEffect, out _))
                return "has an unknown protect.bossArrivalEffect (a PlayScript name such as LevelUp, or none)";

            if (!IsFinite(protect.FinaleBossLeadSeconds) || protect.FinaleBossLeadSeconds < 0 || protect.FinaleBossLeadSeconds > 30)
                return "has an invalid protect.finaleBossLeadSeconds (0 to 30)";

            if (!WorldEventHoldRules.IsValidBossPrefix(protect.FinaleBossPrefix))
                return "has an invalid protect.finaleBossPrefix (letters and spaces, up to 20)";

            if (protect.WaveMix != null)
            {
                var shares = protect.WaveMix.Shares;

                if (shares.Any(s => !IsFinite(s) || s < 0 || s > 1) || shares.Sum() <= 0)
                    return "has an invalid protect.waveMix (each share 0 to 1, at least one above 0)";

                if (!protect.IsWaveBased)
                    return "has protect.waveMix without protect.waves";

                var mix = protect.WaveMix;

                if (mix.MinBreach < 0 || mix.MinBreach > 10 || mix.MinRanged < 0 || mix.MinRanged > 20 || mix.MinCorrupted < 0 || mix.MinCorrupted > 5
                    || mix.MaxCorrupted < 0 || mix.MaxCorrupted > 10 || mix.MinCorrupted > mix.MaxCorrupted)
                    return "has an invalid protect.waveMix minimum (minRanged 0 to 20, minCorrupted 0 to 5, maxCorrupted 0 to 10 and not below minCorrupted)";
            }

            if (!IsFinite(protect.UndefendedSecondsPerParticipant) || protect.UndefendedSecondsPerParticipant < 0 || protect.UndefendedSecondsPerParticipant > 600
                || !IsFinite(protect.UndefendedSecondsFloor) || protect.UndefendedSecondsFloor < 0 || protect.UndefendedSecondsFloor > 3600)
                return "has an invalid protect.undefendedSecondsPerParticipant or undefendedSecondsFloor (0 to 600, 0 to 3600)";

            static bool Share(double v) => double.IsFinite(v) && v >= 0 && v <= 1;

            if (!Share(protect.CorruptedKillHeal) || !Share(protect.ShrineHeal) || !Share(protect.RescueHeal)
                || !Share(protect.RescueCapPerWave) || !Share(protect.HealBudgetPerWave))
                return "has an invalid heal share (corruptedKillHeal, shrineHeal, rescueHeal, rescueCapPerWave, healBudgetPerWave: 0 to 1)";

            if (!IsFinite(protect.ClearRegenPerSecond) || protect.ClearRegenPerSecond < 0 || protect.ClearRegenPerSecond > 0.1)
                return "has an invalid protect.clearRegenPerSecond (0 to 0.1)";

            if (!IsFinite(protect.ClearRadius) || protect.ClearRadius < 0 || protect.ClearRadius > 50)
                return "has an invalid protect.clearRadius (0 to 50)";

            if (!IsFinite(protect.ShrineCooldownSeconds) || protect.ShrineCooldownSeconds < 1 || protect.ShrineCooldownSeconds > 600)
                return "has an invalid protect.shrineCooldownSeconds (1 to 600)";

            if (!IsFinite(protect.MaxWaveIntervalSeconds) || protect.MaxWaveIntervalSeconds < 0 || protect.MaxWaveIntervalSeconds > 600)
                return "has an invalid protect.maxWaveIntervalSeconds (0 to 600)";

            if (protect.Shrine != null)
            {
                var s = protect.Shrine;

                if (s.Wcid == 0)
                    return "has protect.shrine with no wcid";

                if (string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > 30 || !s.Name.All(c => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == ' ' || c == '\''))
                    return "has an invalid protect.shrine.name (letters, spaces and apostrophes, up to 30)";

                if (!IsFinite(s.Scale) || s.Scale < 0.1 || s.Scale > 3 || !IsFinite(s.UseRadius) || s.UseRadius < 1 || s.UseRadius > 10
                    || !IsFinite(s.Dx) || !IsFinite(s.Dy) || Math.Abs(s.Dx) > 10 || Math.Abs(s.Dy) > 10)
                    return "has an invalid protect.shrine layout (scale 0.1 to 3, useRadius 1 to 10, dx and dy within 10)";

                if (!WorldEventHoldRules.TryParseBossEffect(s.ReadyEffect, out _) || !WorldEventHoldRules.TryParseBossEffect(s.UsedEffect, out _))
                    return "has an unknown protect.shrine effect (a PlayScript name, or none)";

                if (!IsFinite(s.ReadyPulseSeconds) || (s.ReadyPulseSeconds != 0 && (s.ReadyPulseSeconds < 5 || s.ReadyPulseSeconds > 120)))
                    return "has an invalid protect.shrine.readyPulseSeconds (0, or 5 to 120)";
            }

            if (protect.Ward != null)
            {
                var ward = protect.Ward;

                if (!IsFinite(ward.Reduction) || ward.Reduction < 0 || ward.Reduction > 1)
                    return "has an invalid protect.ward.reduction (0 to 1)";

                if (!IsFinite(ward.ShatterSeconds) || ward.ShatterSeconds < 1 || ward.ShatterSeconds > 120)
                    return "has an invalid protect.ward.shatterSeconds (1 to 120)";

                if (!WorldEventHoldRules.TryParseCombatKinds(ward.Reduces, out var reduces))
                    return "has an invalid protect.ward.reduces (melee, missile, magic)";

                if (!WorldEventHoldRules.TryParseCombatKinds(ward.BreakOn, out var breakOn))
                    return "has an invalid protect.ward.breakOn (melee, missile, magic)";

                if (!WorldEventHoldRules.TryParseBossEffect(ward.BreakEffect, out _) || !WorldEventHoldRules.TryParseBossEffect(ward.RestoreEffect, out _))
                    return "has an unknown protect.ward effect (a PlayScript name, or none)";

                ward.ReducesKinds = reduces;
                ward.BreakOnKinds = breakOn;
            }

            if (protect.Corrupted != null)
            {
                var c = protect.Corrupted;

                if (!WorldEventHoldRules.IsValidBossPrefix(c.Prefix))
                    return "has an invalid protect.corrupted.prefix (letters and spaces, up to 20)";

                if (!IsFinite(c.Scale) || c.Scale < 1 || c.Scale > 2 || !IsFinite(c.HealthMult) || c.HealthMult < 1 || c.HealthMult > 5)
                    return "has an invalid protect.corrupted scale or healthMult (scale 1 to 2, healthMult 1 to 5)";

                if (!IsFinite(c.EmpowerRadius) || c.EmpowerRadius < 0 || c.EmpowerRadius > 50
                    || !IsFinite(c.EmpowerMult) || c.EmpowerMult < 1 || c.EmpowerMult > 5 || !IsFinite(c.SelfMult) || c.SelfMult < 1 || c.SelfMult > 10)
                    return "has an invalid protect.corrupted aura (empowerRadius 0 to 50, empowerMult 1 to 5, selfMult 1 to 10)";

                if (c.AssaultEveryWaves < 0 || c.AssaultEveryWaves > 10 || c.AssaultFromWave < 1 || c.AssaultFromWave > 10 || c.AssaultCount < 1 || c.AssaultCount > 5)
                    return "has an invalid protect.corrupted assault (assaultEveryWaves 0 to 10, assaultFromWave 1 to 10, assaultCount 1 to 5)";

                if (!IsFinite(c.EffectSeconds) || c.EffectSeconds < 1 || c.EffectSeconds > 60 || !WorldEventHoldRules.TryParseBossEffect(c.Effect, out _)
                    || !WorldEventHoldRules.TryParseBossEffect(c.ExtraEffect, out _))
                    return "has an invalid protect.corrupted effect (a PlayScript name or none, every 1 to 60 s)";

                if (!WorldEventTint.TryParsePalette(c.TintPalette, out var tint))
                    return "has an invalid protect.corrupted.tintPalette (a client palette id 0x04000000 to 0x0400FFFF, or none)";

                c.TintPaletteId = tint;
            }

            if (!IsFinite(protect.BossMinKillSeconds) || (protect.BossMinKillSeconds != 0 && (protect.BossMinKillSeconds < 20 || protect.BossMinKillSeconds > 300)))
                return "has an invalid protect.bossMinKillSeconds (0, or 20 to 300)";

            if (!IsFinite(protect.BossSwapSeconds) || !IsFinite(protect.BossSwapMaxSeconds) || protect.BossSwapSeconds < 5
                || protect.BossSwapMaxSeconds < protect.BossSwapSeconds || protect.BossSwapMaxSeconds > 120)
                return "has an invalid protect.bossSwapSeconds or bossSwapMaxSeconds (5 to 120, max not below the min)";

            if (!IsFinite(protect.BossPullShare) || (protect.BossPullShare != 0 && (protect.BossPullShare < 0.01 || protect.BossPullShare > 0.5))
                || !IsFinite(protect.BossPullWindowSeconds) || protect.BossPullWindowSeconds < 2 || protect.BossPullWindowSeconds > 30
                || !IsFinite(protect.BossPullSeconds) || protect.BossPullSeconds < 3 || protect.BossPullSeconds > 60)
                return "has an invalid boss pull (bossPullShare 0 or 0.01 to 0.5, bossPullWindowSeconds 2 to 30, bossPullSeconds 3 to 60)";

            var poseError = WorldEventHoldDefense.Validate(protect.DefendPose);

            if (poseError != null)
                return poseError;

            if (protect.ClearArea != null)
            {
                var a = protect.ClearArea;

                if (ClearAreaDef.IsInvalid(a))
                    return "has an invalid protect.clearArea (targetClearance and portalClearance 1 to 10, pathClearance 0.5 to 5, " +
                           "maxPortalShiftDegrees 0 to 60, maxPortalShiftMetres 0 to 15, minPortals 1 to 8, searchRadius 0 to 100, ignoreRadius 0 to 2)";
            }

            if (protect.Portals != null)
            {
                var p = protect.Portals;

                if (p.Count < 1 || p.Count > 8)
                    return "has an invalid protect.portals.count (1 to 8)";

                if (!IsFinite(p.Radius) || p.Radius < 5 || p.Radius > 80 || !IsFinite(p.Scale) || p.Scale < 0.1 || p.Scale > 2
                    || !IsFinite(p.Inset) || p.Inset < 0 || p.Inset > 10 || !IsFinite(p.RotationDegrees))
                    return "has an invalid protect.portals layout (radius 5 to 80, scale 0.1 to 2, inset 0 to 10)";

                if (p.Parts == null || p.Parts.Count == 0 || p.Parts.Any(part => part == null || part.Wcid == 0))
                    return "has protect.portals with no parts (each needs a wcid)";

                if (!WorldEventHoldRules.TryParseBossEffect(p.PulseEffect, out _))
                    return "has an unknown protect.portals.pulseEffect (a PlayScript name, or none)";
            }

            return null;
        }

        /// <summary>
        /// protect.specialWaves and protect.countByParticipants, repaired in place (never a reason to drop the
        /// goal). A bad entry is dropped with a diagnostic: an unknown or repeated type, a weight that is not a
        /// positive number, settings out of range, a layout entry with a bad count or radius. Lines are
        /// repaired like protect.lines (blanks removed, dashes replaced). Special waves on a hold without
        /// protect.waves are ignored, with a diagnostic.
        /// </summary>
        internal static void RepairHoldWaveSettings(string goalId, ProtectDef protect, List<string> diagnostics)
        {
            if (protect == null)
                return;

            if (protect.WaveMix != null)
                protect.WaveMix.Announce = RepairLinePool(goalId, "waveMix.announce", protect.WaveMix.Announce, diagnostics);

            if (protect.Ward != null)
                protect.Ward.Announce = RepairLinePool(goalId, "ward.announce", protect.Ward.Announce, diagnostics);

            if (protect.Corrupted != null)
            {
                protect.Corrupted.Announce = RepairLinePool(goalId, "corrupted.announce", protect.Corrupted.Announce, diagnostics);
                protect.Corrupted.AssaultAnnounce = RepairLinePool(goalId, "corrupted.assaultAnnounce", protect.Corrupted.AssaultAnnounce, diagnostics);
            }

            protect.BossTargetAnnounce = RepairLinePool(goalId, "bossTargetAnnounce", protect.BossTargetAnnounce, diagnostics);
            protect.BossPulledAnnounce = RepairLinePool(goalId, "bossPulledAnnounce", protect.BossPulledAnnounce, diagnostics);

            if (protect.Waves != null && (protect.Waves.Cap > ProtectDef.MaxHoldWaves || protect.Waves.Base > ProtectDef.MaxHoldWaves))
                diagnostics.Add($"goals.json: goal '{goalId}' protect.waves goes above {ProtectDef.MaxHoldWaves}; " +
                                $"a hold never has more than {ProtectDef.MaxHoldWaves} waves");

            if (protect.SpecialWaves != null)
            {
                if (!protect.IsWaveBased && protect.SpecialWaves.Count > 0)
                {
                    diagnostics.Add($"goals.json: goal '{goalId}' protect.specialWaves needs protect.waves; ignored");
                    protect.SpecialWaves = null;
                }
                else
                {
                    var kept = new List<SpecialWaveDef>();

                    foreach (var wave in protect.SpecialWaves)
                    {
                        var error = SpecialWaveError(wave, kept);

                        if (error != null)
                        {
                            diagnostics.Add($"goals.json: goal '{goalId}' protect.specialWaves entry '{wave?.Type}' {error}; dropped");
                            continue;
                        }

                        wave.Announce = RepairLinePool(goalId, $"specialWaves.{wave.Type}.announce", wave.Announce, diagnostics);
                        wave.Lines = RepairLinePool(goalId, $"specialWaves.{wave.Type}.lines", wave.Lines, diagnostics);

                        kept.Add(wave);
                    }

                    protect.SpecialWaves = kept;
                }
            }

            // Waves must arrive from outside the widest ring; a tighter spawnRadius is raised at runtime
            // (WorldEvent.ResolveSpawnRadius), and said so here.
            void NoteSpawnClearance()
            {
                var needed = protect.MaxRingRadius + ProtectDef.MinSpawnClearance;

                if (protect.SpawnRadius > 0 && protect.SpawnRadius < needed)
                    diagnostics.Add($"goals.json: goal '{goalId}' protect.spawnRadius {protect.SpawnRadius:0.#} is inside the target ring " +
                                    $"plus {ProtectDef.MinSpawnClearance:0} m; waves will spawn at {needed:0.#} m");
            }

            if (protect.CountByParticipants != null)
            {
                var kept = new List<TargetLayoutDef>();

                foreach (var entry in protect.CountByParticipants)
                {
                    if (entry == null || entry.MinPlayers < 0 || entry.Count < 1 || entry.Count > ProtectDef.MaxProtectedTargets
                        || !IsFinite(entry.Radius) || entry.Radius < 0 || entry.Radius > 60
                        || kept.Exists(k => k.MinPlayers == entry.MinPlayers))
                    {
                        diagnostics.Add($"goals.json: goal '{goalId}' protect.countByParticipants entry minPlayers={entry?.MinPlayers} is invalid " +
                                        $"(count 1 to {ProtectDef.MaxProtectedTargets}, radius 0 to 60, minPlayers unique and 0 or more); dropped");
                        continue;
                    }

                    kept.Add(entry);
                }

                protect.CountByParticipants = kept;
            }

            NoteSpawnClearance();
        }

        /// <summary>Why one specialWaves entry is unusable (null when it is fine). Parses its type into TypeKind.</summary>
        internal static string SpecialWaveError(SpecialWaveDef wave, IReadOnlyList<SpecialWaveDef> kept)
        {
            if (wave == null)
                return "is empty";

            if (!WorldEventHoldRules.TryParseWaveType(wave.Type, out var type))
                return "has an unknown type (breach, runners, ranged, hunters or finale)";

            wave.TypeKind = type;

            if (type != HoldWaveType.Finale && (!IsFinite(wave.Weight) || wave.Weight <= 0))
                return "has an invalid weight (above 0)";

            if (type == HoldWaveType.Runners)
            {
                if (!IsFinite(wave.CountMult) || wave.CountMult <= 0 || wave.CountMult > 1)
                    return "has an invalid countMult (above 0, up to 1)";

                if (!IsFinite(wave.HealthMult) || wave.HealthMult < 0.1 || wave.HealthMult > 1)
                    return "has an invalid healthMult (0.1 to 1)";

                if (!IsFinite(wave.SpeedMult) || wave.SpeedMult < 1 || wave.SpeedMult > 3)
                    return "has an invalid speedMult (1 to 3)";

                if (!IsFinite(wave.AttackSpeedMult) || wave.AttackSpeedMult < 1 || wave.AttackSpeedMult > 3)
                    return "has an invalid attackSpeedMult (1 to 3)";
            }

            if (type == HoldWaveType.Ranged && (!IsFinite(wave.HoldDistance) || wave.HoldDistance < 5 || wave.HoldDistance > 40))
                return "has an invalid holdDistance (5 to 40)";

            if (type == HoldWaveType.Hunters && (wave.Hunters < 1 || wave.Hunters > 20))
                return "has an invalid hunters count (1 to 20)";

            if (kept != null && kept.Any(k => k.TypeKind == type))
                return "repeats a type";

            return null;
        }

        private static List<string> RepairLinePool(string goalId, string key, List<string> pool, List<string> diagnostics)
        {
            pool ??= new List<string>();

            var blanks = pool.RemoveAll(string.IsNullOrWhiteSpace);

            if (blanks > 0)
                diagnostics.Add($"goals.json: goal '{goalId}' protect.{key} had {blanks} blank line(s), removed");

            var dashed = 0;

            for (var i = 0; i < pool.Count; i++)
            {
                if (WorldEventHoldRules.RepairDashes(pool[i], out var repaired))
                {
                    pool[i] = repaired;
                    dashed++;
                }
            }

            if (dashed > 0)
                diagnostics.Add($"goals.json: goal '{goalId}' protect.{key} had {dashed} line(s) with an em or en dash, replaced with a hyphen");

            return pool;
        }

        /// <summary>
        /// The protect block's line pools, repaired in place (never a reason to drop the goal): blank lines
        /// are removed, and an em or en dash becomes a hyphen (DreamWeave player-text rule). Each repair is
        /// one diagnostic naming the goal and the pool. A missing "lines" block is fine and says nothing.
        /// </summary>
        internal static void RepairProtectLines(string goalId, ProtectDef protect, List<string> diagnostics)
        {
            var lines = protect?.Lines;

            if (lines == null)
                return;

            lines.Spawn ??= new List<string>();
            lines.Health ??= new List<string>();
            lines.Destroyed ??= new List<string>();
            lines.Success ??= new List<string>();
            lines.Heal ??= new List<string>();

            foreach (var (key, pool) in lines.Pools)
            {
                var blanks = pool.RemoveAll(string.IsNullOrWhiteSpace);

                if (blanks > 0)
                    diagnostics.Add($"goals.json: goal '{goalId}' protect.lines.{key} had {blanks} blank line(s), removed");

                var dashed = 0;

                for (var i = 0; i < pool.Count; i++)
                {
                    if (WorldEventHoldRules.RepairDashes(pool[i], out var repaired))
                    {
                        pool[i] = repaired;
                        dashed++;
                    }
                }

                if (dashed > 0)
                    diagnostics.Add($"goals.json: goal '{goalId}' protect.lines.{key} had {dashed} line(s) with an em or en dash, replaced with a hyphen");
            }
        }

        /// <summary>
        /// A Hold scene list (protect.decor / protect.targetDecor), checked with the same entry rules as a
        /// source's decor: a bad entry is dropped with a diagnostic, never the goal. Null stays null.
        /// </summary>
        internal static List<DecorDef> ValidateProtectDecor(string goalId, string key, List<DecorDef> decor, List<string> diagnostics)
        {
            if (decor == null)
                return null;

            var kept = new List<DecorDef>();

            for (var i = 0; i < decor.Count; i++)
            {
                var entry = decor[i];

                if (entry == null || entry.Wcid == 0 || entry.Scale <= 0 || entry.Speed <= 0 || !IsFinite(entry.Yaw)
                    || !IsFinite(entry.Dx) || !IsFinite(entry.Dy) || !IsFinite(entry.Dz) || !IsFinite(entry.Pitch))
                {
                    diagnostics.Add($"goals.json: goal '{goalId}' protect.{key} entry {i} is invalid " +
                                    $"(wcid={entry?.Wcid} scale={entry?.Scale} speed={entry?.Speed}), dropped");
                    continue;
                }

                kept.Add(entry);
            }

            return kept;
        }

        /// <summary>
        /// protect.healthWisps: a bad block is dropped (the feature goes off) with a diagnostic, never the goal. Null stays null.
        /// </summary>
        internal static HealthWispsDef ValidateHealthWisps(string goalId, HealthWispsDef def, List<string> diagnostics)
        {
            if (def == null)
                return null;

            if (def.Wcid == 0 || def.Count < 1 || def.Count > HealthWispsDef.MaxCount
                || !double.IsFinite(def.Spacing) || def.Spacing <= 0 || def.Spacing > 5
                || !double.IsFinite(def.Dz) || Math.Abs(def.Dz) > 20 || !double.IsFinite(def.Scale) || def.Scale <= 0 || def.Scale > 5)
            {
                diagnostics.Add($"goals.json: goal '{goalId}' protect.healthWisps is invalid (wcid={def.Wcid} count={def.Count} " +
                                $"spacing={def.Spacing} dz={def.Dz} scale={def.Scale}; count must be 1-{HealthWispsDef.MaxCount}), dropped");
                return null;
            }

            return def;
        }

        private static Dictionary<string, GoalDef> ParseGoals(string json, List<string> diagnostics)
        {
            var result = new Dictionary<string, GoalDef>();

            if (string.IsNullOrEmpty(json))
                return result;

            GoalsFile file;

            try
            {
                file = JsonSerializer.Deserialize<GoalsFile>(json, ConfigManager.SerializerOptions) ?? new GoalsFile();
            }
            catch (Exception ex)
            {
                diagnostics.Add($"goals.json: malformed JSON - {ex.Message}");
                return result;
            }

            foreach (var goal in file.Goals ?? new List<GoalDef>())
            {
                if (!IsValidId(goal?.Id))
                {
                    diagnostics.Add($"goals.json: entry with invalid or missing id '{goal?.Id}' dropped");
                    continue;
                }

                if (result.ContainsKey(goal.Id))
                {
                    diagnostics.Add($"goals.json: duplicate id '{goal.Id}', later entry dropped");
                    continue;
                }

                if (!TryParseEnum<GoalType>(goal.Type, out var typeKind))
                {
                    diagnostics.Add($"goals.json: goal '{goal.Id}' has unknown type '{goal.Type}', dropped");
                    continue;
                }

                if (!TryParseEnum<MvpRule>(goal.MvpRule, out var ruleKind))
                {
                    diagnostics.Add($"goals.json: goal '{goal.Id}' has unknown mvpRule '{goal.MvpRule}', dropped");
                    continue;
                }

                if (typeKind == GoalType.KillCount)
                {
                    if (goal.Count == null || goal.Count.Base < 1 || goal.Count.Cap < goal.Count.Base)
                    {
                        diagnostics.Add($"goals.json: goal '{goal.Id}' has an invalid count (base/cap), dropped");
                        continue;
                    }
                }

                if (typeKind == GoalType.Hold)
                {
                    if (goal.HoldSeconds < 1)
                    {
                        diagnostics.Add($"goals.json: goal '{goal.Id}' has an invalid holdSeconds, dropped");
                        continue;
                    }

                    var protectError = ValidateProtect(goal.Protect);

                    if (protectError != null)
                    {
                        diagnostics.Add($"goals.json: goal '{goal.Id}' {protectError}, dropped");
                        continue;
                    }

                    // A wave-based hold whose minimum time is past its safety cap could never use the minimum.
                    if (goal.Protect.IsWaveBased && goal.Protect.MinSeconds > goal.HoldSeconds)
                    {
                        diagnostics.Add($"goals.json: goal '{goal.Id}' has protect.minSeconds ({goal.Protect.MinSeconds:F0}) above holdSeconds ({goal.HoldSeconds}), dropped");
                        continue;
                    }

                    RepairProtectLines(goal.Id, goal.Protect, diagnostics);
                    RepairHoldWaveSettings(goal.Id, goal.Protect, diagnostics);

                    goal.Protect.Decor = ValidateProtectDecor(goal.Id, "decor", goal.Protect.Decor, diagnostics);
                    goal.Protect.TargetDecor = ValidateProtectDecor(goal.Id, "targetDecor", goal.Protect.TargetDecor, diagnostics);

                    goal.Protect.HealthWisps = ValidateHealthWisps(goal.Id, goal.Protect.HealthWisps, diagnostics);

                    // Flagged, not dropped: a dead setting someone might otherwise tune.
                    if (goal.Protect.IsTimeScaled && goal.Protect.Health != null)
                        diagnostics.Add($"goals.json: goal '{goal.Id}' sets protect.health, which is ignored because protect.undefendedSeconds makes damage time-based; remove it");
                }

                if (typeKind == GoalType.Battle)
                {
                    var battleError = BattleDef.Validate(goal.Battle, goal.MaxDurationSeconds);

                    if (battleError != null)
                    {
                        diagnostics.Add($"goals.json: goal '{goal.Id}' {battleError}, dropped");
                        continue;
                    }
                }

                // goals.json townReach (any goal type): a bad block drops the goal, as the contributor's loader did.
                var reachError = WorldEventTownReach.Validate(goal.TownReach);

                if (reachError != null)
                {
                    diagnostics.Add($"goals.json: goal '{goal.Id}' {reachError}, dropped");
                    continue;
                }

                if (!IsFinite(goal.RandomWeight) || goal.RandomWeight < 0)
                {
                    diagnostics.Add($"goals.json: goal '{goal.Id}' has an invalid randomWeight {goal.RandomWeight} " +
                                    "(must be a finite value of 0 or more), using 0 (never rolled)");
                    goal.RandomWeight = 0.0;
                }

                goal.TypeKind = typeKind;
                goal.RuleKind = ruleKind;

                // 2026-08-19 outcome-line templates: same blank-repair pattern as ValidateFlavourOverrides
                // below - a blank value is repaired to null (no template, fall back to the fixed shape) with
                // a diagnostic; an absent key is silent.
                if (goal.SuccessTemplate != null && string.IsNullOrWhiteSpace(goal.SuccessTemplate))
                {
                    diagnostics.Add($"goals.json: goal '{goal.Id}' has a blank successTemplate, ignored");
                    goal.SuccessTemplate = null;
                }

                if (goal.FailTemplate != null && string.IsNullOrWhiteSpace(goal.FailTemplate))
                {
                    diagnostics.Add($"goals.json: goal '{goal.Id}' has a blank failTemplate, ignored");
                    goal.FailTemplate = null;
                }

                // Optional per-goal maximum run length: a negative value is repaired to 0 (no goal-specific
                // length). A value is a floor on the run's maximum, never a ceiling - see WorldEvent.ResolveMaxDuration.
                if (goal.MaxDurationSeconds < 0)
                {
                    diagnostics.Add($"goals.json: goal '{goal.Id}' has a negative maxDurationSeconds, ignored");
                    goal.MaxDurationSeconds = 0;
                }

                result[goal.Id] = goal;
            }

            return result;
        }

        private static Dictionary<string, RewardDef> ParseRewards(string json, List<string> diagnostics)
        {
            var result = new Dictionary<string, RewardDef>();

            if (string.IsNullOrEmpty(json))
                return result;

            RewardsFile file;

            try
            {
                file = JsonSerializer.Deserialize<RewardsFile>(json, ConfigManager.SerializerOptions) ?? new RewardsFile();
            }
            catch (Exception ex)
            {
                diagnostics.Add($"rewards.json: malformed JSON - {ex.Message}");
                return result;
            }

            foreach (var reward in file.Rewards ?? new List<RewardDef>())
            {
                if (!IsValidId(reward?.Id))
                {
                    diagnostics.Add($"rewards.json: entry with invalid or missing id '{reward?.Id}' dropped");
                    continue;
                }

                if (result.ContainsKey(reward.Id))
                {
                    diagnostics.Add($"rewards.json: duplicate id '{reward.Id}', later entry dropped");
                    continue;
                }

                if (reward.SuccessCrateWcid == 0 || reward.ConsolationCrateWcid == 0 || reward.CacheWcid == 0)
                {
                    diagnostics.Add($"rewards.json: reward '{reward.Id}' has a zero wcid, dropped");
                    continue;
                }

                if (reward.ParticipantsPerCache < 1)
                {
                    diagnostics.Add($"rewards.json: reward '{reward.Id}' has an invalid participantsPerCache, dropped");
                    continue;
                }

                if (reward.ClaimWindowSeconds < 1)
                {
                    diagnostics.Add($"rewards.json: reward '{reward.Id}' has an invalid claimWindowSeconds, dropped");
                    continue;
                }

                // WP-18 item 3. 0 is legal and means "fall back to participantsPerCache", so only a negative
                // count or one past the run ceiling is a defect.
                if (reward.CacheCount < 0 || reward.CacheCount > WorldEventRewardDelivery.MaxCachesPerRun)
                {
                    diagnostics.Add($"rewards.json: reward '{reward.Id}' has an invalid cacheCount {reward.CacheCount} " +
                                    $"(must be 0 to {WorldEventRewardDelivery.MaxCachesPerRun}, where 0 means use participantsPerCache), dropped");
                    continue;
                }

                reward.CacheDecor = ValidateCacheDecor(reward, diagnostics);
                reward.CacheWcids = ValidateCacheWcids(reward, diagnostics);
                if (reward.Draws.HasValue && (reward.Draws.Value < 1 || reward.Draws.Value > 10))
                {
                    diagnostics.Add($"rewards.json: reward '{reward.Id}' has an invalid draws {reward.Draws.Value} (must be 1 to 10), dropped");
                    continue;
                }

                var hadPool = reward.Pool != null && reward.Pool.Count > 0;
                reward.Pool = ValidatePool(reward, diagnostics);

                if (hadPool && reward.Pool.Count == 0)
                {
                    diagnostics.Add($"rewards.json: reward '{reward.Id}' has no valid pool entries left, dropped");
                    continue;
                }

                if (!ValidateBundle(reward, diagnostics))
                    continue;

                if (!ValidateBonusPickGroups(reward, diagnostics))
                    continue;

                result[reward.Id] = reward;
            }

            return result;
        }

        private static Dictionary<string, AnchorDef> ParseAnchors(string json, List<string> diagnostics)
        {
            var result = new Dictionary<string, AnchorDef>();

            if (string.IsNullOrEmpty(json))
                return result;

            AnchorsFile file;

            try
            {
                file = JsonSerializer.Deserialize<AnchorsFile>(json, ConfigManager.SerializerOptions) ?? new AnchorsFile();
            }
            catch (Exception ex)
            {
                diagnostics.Add($"anchors.json: malformed JSON - {ex.Message}");
                return result;
            }

            foreach (var anchor in file.Anchors ?? new List<AnchorDef>())
            {
                if (!IsValidId(anchor?.Id))
                {
                    diagnostics.Add($"anchors.json: entry with invalid or missing id '{anchor?.Id}' dropped");
                    continue;
                }

                if (result.ContainsKey(anchor.Id))
                {
                    diagnostics.Add($"anchors.json: duplicate id '{anchor.Id}', later entry dropped");
                    continue;
                }

                if (anchor.CellId == 0)
                {
                    diagnostics.Add($"anchors.json: anchor '{anchor.Id}' has a zero cellId, dropped");
                    continue;
                }

                result[anchor.Id] = anchor;
            }

            return result;
        }

        private static Dictionary<string, SourceThemeDef> ParseSources(string json, List<string> diagnostics,
            IReadOnlyDictionary<string, GoalDef> goals, out Dictionary<string, double> randomGroups)
        {
            var result = new Dictionary<string, SourceThemeDef>();
            randomGroups = new Dictionary<string, double>();

            if (string.IsNullOrEmpty(json))
                return result;

            SourcesFile file;

            try
            {
                file = JsonSerializer.Deserialize<SourcesFile>(json, ConfigManager.SerializerOptions) ?? new SourcesFile();
            }
            catch (Exception ex)
            {
                diagnostics.Add($"sources.json: malformed JSON - {ex.Message}");
                return result;
            }

            foreach (var group in file.RandomGroups ?? new Dictionary<string, double>())
            {
                if (!IsValidId(group.Key))
                {
                    diagnostics.Add($"sources.json: randomGroups entry with invalid name '{group.Key}' dropped");
                    continue;
                }

                if (!IsFinite(group.Value) || group.Value < 0)
                {
                    // Kept at 0, NOT dropped: dropping would turn every member into its own full-weight bucket.
                    diagnostics.Add($"sources.json: randomGroups '{group.Key}' has an invalid weight {group.Value} " +
                                    "(must be a finite value of 0 or more), using 0 (its members are never rolled)");
                    randomGroups[group.Key] = 0.0;
                    continue;
                }

                randomGroups[group.Key] = group.Value;
            }

            foreach (var source in file.Sources ?? new List<SourceThemeDef>())
            {
                if (!IsValidId(source?.Id))
                {
                    diagnostics.Add($"sources.json: entry with invalid or missing id '{source?.Id}' dropped");
                    continue;
                }

                if (result.ContainsKey(source.Id))
                {
                    diagnostics.Add($"sources.json: duplicate id '{source.Id}', later entry dropped");
                    continue;
                }

                if (!TryParseEnum<SourceGeometry>(source.Geometry, out var geometryKind))
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' has an unknown geometry '{source.Geometry}', dropped");
                    continue;
                }

                if (source.GeometryPoints < 1)
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' has an invalid geometryPoints, dropped");
                    continue;
                }

                if (source.MaxAlive < 1)
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' has an invalid maxAlive, dropped");
                    continue;
                }

                if (source.WaveCount == null || source.WaveCount.Base < 1 || source.WaveCount.Cap < source.WaveCount.Base)
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' has an invalid waveCount (base/cap), dropped");
                    continue;
                }

                if (source.RewardRadius <= 0)
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' has an invalid rewardRadius, dropped");
                    continue;
                }

                // WP-17 sky-drop. Unlike decor's dz and an npc's dz - which are placement offsets a scene may
                // set to anything, including a negative - this one is a FALL, so it has a direction and a
                // ceiling: below 0 would bury the wave under the terrain, and above MaxSpawnDz the client
                // stops animating the falling object. A bad value is a whole-theme drop rather than a
                // per-entry one because it is a field of the theme itself, not of a list entry.
                if (!IsFinite(source.SpawnDz) || source.SpawnDz < 0 || source.SpawnDz > SourceThemeDef.MaxSpawnDz)
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' has an invalid spawnDz {source.SpawnDz} " +
                                    $"(must be a finite value from 0 to {SourceThemeDef.MaxSpawnDz}), dropped");
                    continue;
                }

                if (source.ClearanceRadiusOverride.HasValue
                    && (!IsFinite(source.ClearanceRadiusOverride.Value) || source.ClearanceRadiusOverride.Value < 0))
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' has an invalid clearanceRadius {source.ClearanceRadiusOverride} " +
                                    "(must be a finite value of 0 or more), dropped");
                    continue;
                }

                if (!IsFinite(source.RandomWeight) || source.RandomWeight < 0)
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' has an invalid randomWeight {source.RandomWeight} " +
                                    "(must be a finite value of 0 or more), using 0 (never rolled)");
                    source.RandomWeight = 0.0;
                }

                if (!string.IsNullOrEmpty(source.RandomGroup) && !randomGroups.ContainsKey(source.RandomGroup))
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' names randomGroup '{source.RandomGroup}' " +
                                    "which is not a valid entry of randomGroups; using weight 0 (never rolled)");
                    source.RandomGroup = null;
                    source.RandomWeight = 0.0;
                }

                source.GeometryKind = geometryKind;

                var keptGoals = new List<string>();

                foreach (var goalId in source.CompatibleGoals ?? new List<string>())
                {
                    if (goals.ContainsKey(goalId))
                    {
                        keptGoals.Add(goalId);
                    }
                    else
                    {
                        diagnostics.Add($"sources.json: source '{source.Id}' references unknown goal '{goalId}', removed");
                    }
                }

                source.CompatibleGoals = keptGoals;
                source.Decor = ValidateDecor(source, diagnostics);
                var rawDecorStyleCount = source.DecorStyles?.Count ?? 0;
                source.DecorStyles = ValidateDecorStyles(source, diagnostics);
                source.Npcs = ValidateNpcs(source, diagnostics);
                source.Objectives = ValidateObjectives(source, diagnostics);
                source.Arena = ValidateArena(source, diagnostics);
                source.Hazard = ValidateHazard(source, rawDecorStyleCount, diagnostics);

                if (source.ObjectiveWcid != 0 && source.Objectives.Count > 0)
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' declares both objectiveWcid and objectives; objectives wins");
                }

                if (source.ObjectiveHealth != null &&
                    (source.ObjectiveHealth.Base < 1 || source.ObjectiveHealth.Cap < source.ObjectiveHealth.Base))
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' has an invalid objectiveHealth (base/cap), dropped");
                    source.ObjectiveHealth = null;
                }

                ValidateDifficulty(source, diagnostics);
                ValidateFlavourOverrides(source, diagnostics);

                result[source.Id] = source;
            }

            return result;
        }

        /// <summary>
        /// Source-level flavour overrides (2026-08-19). Like the difficulty block, nothing here can make a
        /// theme unplaceable, so nothing here drops it: a blank goalDisplayName/successTemplate/failTemplate
        /// becomes null ("no override", use the goal's own wording) and a blank objective noun is repaired to
        /// the shipped default, each with a diagnostic. An ABSENT key is not a diagnostic - the property
        /// initializers already supply the defaults, so a theme that never heard of these fields validates
        /// silently. All three of goalDisplayName/successTemplate/failTemplate are applied only when the
        /// composed goal is DestroySource - see WorldEventComposition - but that scoping is a composition-time
        /// decision, not a load-time one, so it is not checked here.
        /// </summary>
        private static void ValidateFlavourOverrides(SourceThemeDef source, List<string> diagnostics)
        {
            if (source.GoalDisplayName != null && string.IsNullOrWhiteSpace(source.GoalDisplayName))
            {
                diagnostics.Add($"sources.json: source '{source.Id}' has a blank goalDisplayName, ignored");
                source.GoalDisplayName = null;
            }

            if (source.SuccessTemplate != null && string.IsNullOrWhiteSpace(source.SuccessTemplate))
            {
                diagnostics.Add($"sources.json: source '{source.Id}' has a blank successTemplate, ignored");
                source.SuccessTemplate = null;
            }

            if (source.FailTemplate != null && string.IsNullOrWhiteSpace(source.FailTemplate))
            {
                diagnostics.Add($"sources.json: source '{source.Id}' has a blank failTemplate, ignored");
                source.FailTemplate = null;
            }

            if (string.IsNullOrWhiteSpace(source.ObjectiveNoun))
            {
                if (source.ObjectiveNoun != null)
                    diagnostics.Add($"sources.json: source '{source.Id}' has a blank objectiveNoun, using '{SourceThemeDef.DefaultObjectiveNoun}'");

                source.ObjectiveNoun = SourceThemeDef.DefaultObjectiveNoun;
            }

            if (string.IsNullOrWhiteSpace(source.ObjectiveNounPlural))
            {
                if (source.ObjectiveNounPlural != null)
                    diagnostics.Add($"sources.json: source '{source.Id}' has a blank objectiveNounPlural, using '{SourceThemeDef.DefaultObjectiveNounPlural}'");

                source.ObjectiveNounPlural = SourceThemeDef.DefaultObjectiveNounPlural;
            }
        }

        /// <summary>
        /// TECH-DESIGN 2.15 difficulty-block validation. Unlike geometry or maxAlive, a bad value here can
        /// never make a theme unplaceable - the worst it can do is turn a dial off - so nothing in this
        /// method drops the theme. Out-of-range values are repaired to the documented default with a
        /// diagnostic, and an explicit JSON null becomes a default block rather than a null reference.
        /// </summary>
        private static void ValidateDifficulty(SourceThemeDef source, List<string> diagnostics)
        {
            if (source.CrowdHealth == null)
                source.CrowdHealth = new CrowdHealthDef();

            if (source.Pace == null)
                source.Pace = new PaceDef();

            if (source.OverflowPerChampion < 0)
            {
                diagnostics.Add($"sources.json: source '{source.Id}' has a negative overflowPerChampion, using 0 (overflow champions off)");
                source.OverflowPerChampion = 0;
            }

            if (source.OverflowChampionMaxAlive < 0)
            {
                diagnostics.Add($"sources.json: source '{source.Id}' has a negative overflowChampionMaxAlive, using 0");
                source.OverflowChampionMaxAlive = 0;
            }

            // WP-24: a synthetic health multiplier at or below 0 is nonsensical (it would shrink or zero the
            // creature's health rather than buff it), so it is repaired to the documented default rather
            // than dropping the theme - the same "never cost the theme" treatment every other difficulty
            // dial here gets. Absent from JSON is not this path at all: the C# default already applies.
            if (!IsFinite(source.SyntheticEliteHealthMult) || source.SyntheticEliteHealthMult <= 0)
            {
                diagnostics.Add($"sources.json: source '{source.Id}' has an invalid syntheticEliteHealthMult, using {SourceThemeDef.DefaultSyntheticEliteHealthMult}");
                source.SyntheticEliteHealthMult = SourceThemeDef.DefaultSyntheticEliteHealthMult;
            }

            if (!IsFinite(source.SyntheticChampionHealthMult) || source.SyntheticChampionHealthMult <= 0)
            {
                diagnostics.Add($"sources.json: source '{source.Id}' has an invalid syntheticChampionHealthMult, using {SourceThemeDef.DefaultSyntheticChampionHealthMult}");
                source.SyntheticChampionHealthMult = SourceThemeDef.DefaultSyntheticChampionHealthMult;
            }

            var crowd = source.CrowdHealth;

            if (crowd.StartAt < 0 || !IsFinite(crowd.PerParticipant) || crowd.PerParticipant < 0)
            {
                diagnostics.Add($"sources.json: source '{source.Id}' has an invalid crowdHealth startAt/perParticipant, using the defaults");
                crowd.StartAt = CrowdHealthDef.DefaultStartAt;
                crowd.PerParticipant = CrowdHealthDef.DefaultPerParticipant;
            }

            if (!IsFinite(crowd.Cap) || crowd.Cap < 1.0)
            {
                diagnostics.Add($"sources.json: source '{source.Id}' has a crowdHealth cap below 1.0, using 1.0 (crowd scaling off)");
                crowd.Cap = 1.0;
            }

            var pace = source.Pace;

            if (!IsFinite(pace.MinWaveSeconds) || !IsFinite(pace.MaxWaveSeconds)
                || pace.MinWaveSeconds < 0 || pace.MaxWaveSeconds <= pace.MinWaveSeconds)
            {
                diagnostics.Add($"sources.json: source '{source.Id}' has an invalid pace window " +
                                $"({pace.MinWaveSeconds}, {pace.MaxWaveSeconds}), using the defaults");
                pace.MinWaveSeconds = PaceDef.DefaultMinWaveSeconds;
                pace.MaxWaveSeconds = PaceDef.DefaultMaxWaveSeconds;
            }

            if (pace.QuantityStep < 0)
            {
                diagnostics.Add($"sources.json: source '{source.Id}' has a negative pace quantityStep, using 0");
                pace.QuantityStep = 0;
            }

            if (!IsFinite(pace.HealthStep) || pace.HealthStep < 0)
            {
                diagnostics.Add($"sources.json: source '{source.Id}' has a negative pace healthStep, using 0");
                pace.HealthStep = 0;
            }

            if (!IsFinite(pace.HealthCap) || pace.HealthCap < 1.0)
            {
                diagnostics.Add($"sources.json: source '{source.Id}' has a pace healthCap below 1.0, using 1.0 (pace health scaling off)");
                pace.HealthCap = 1.0;
            }
        }

        /// <summary>
        /// WP-14 decor validation. A decor entry is pure look, so a bad one must never cost the theme: each
        /// entry is checked on its own and dropped with a diagnostic, and the theme is always kept. A missing
        /// or null "decor" key is simply an empty list.
        ///
        /// Dz is deliberately unchecked - it is a compound of the disc height and 0.455 x Scale (see
        /// DecorDef's remarks) and any value, including a negative one, is a legitimate placement. Dx/Dy
        /// (WP-19) and Pitch (WP-21) carry no range rule either - a scene may offset or tilt a layer any way -
        /// so the only thing that can be wrong about them is not being a number.
        /// </summary>
        private static List<DecorDef> ValidateDecor(SourceThemeDef source, List<string> diagnostics)
        {
            var kept = new List<DecorDef>();

            if (source.Decor == null)
                return kept;

            for (var i = 0; i < source.Decor.Count; i++)
            {
                var entry = source.Decor[i];

                if (entry == null)
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' decor entry {i} is null, dropped");
                    continue;
                }

                if (entry.Wcid == 0 || entry.Scale <= 0 || entry.Speed <= 0 || !IsFinite(entry.Yaw)
                    || !IsFinite(entry.Dx) || !IsFinite(entry.Dy) || !IsFinite(entry.Pitch))
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' decor entry {i} is invalid " +
                                    $"(wcid={entry.Wcid} dx={entry.Dx} dy={entry.Dy} scale={entry.Scale} " +
                                    $"speed={entry.Speed} yaw={entry.Yaw} pitch={entry.Pitch}), dropped");
                    continue;
                }

                kept.Add(entry);
            }

            return kept;
        }

        /// <summary>
        /// WP-25 decor-style validation, called AFTER <see cref="ValidateDecor"/> so it validates against the
        /// theme's already-validated Decor list. A bad style is dressing that failed, so it is dropped on its
        /// own with a diagnostic and the theme is always kept. A missing or null "decorStyles" key is simply
        /// an empty list.
        ///
        /// A style is dropped when: it is null or empty; it contains a wcid of 0; or its Count does not match
        /// the number of DISTINCT wcids in source.Decor (by first appearance) - a style must supply exactly
        /// one replacement per distinct decor color it will stand in for. Duplicate wcids WITHIN a style are
        /// legal (a monochrome style is a legitimate choice) and are never rejected. If the validated Decor
        /// list is empty but DecorStyles is non-empty, every style is dropped with one diagnostic, since a
        /// style cannot apply to no decor.
        /// </summary>
        private static List<List<uint>> ValidateDecorStyles(SourceThemeDef source, List<string> diagnostics)
        {
            var kept = new List<List<uint>>();

            if (source.DecorStyles == null)
                return kept;

            if (source.DecorStyles.Count == 0)
                return kept;

            var distinctWcidCount = source.Decor
                .Where(entry => entry != null)
                .Select(entry => entry.Wcid)
                .Distinct()
                .Count();

            if (distinctWcidCount == 0)
            {
                diagnostics.Add($"sources.json: source '{source.Id}' declares decorStyles but has no decor to style, all dropped");
                return kept;
            }

            for (var i = 0; i < source.DecorStyles.Count; i++)
            {
                var style = source.DecorStyles[i];

                if (style == null || style.Count == 0)
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' decorStyles entry {i} is null or empty, dropped");
                    continue;
                }

                if (style.Any(wcid => wcid == 0))
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' decorStyles entry {i} contains a 0 wcid, dropped");
                    continue;
                }

                if (style.Count != distinctWcidCount)
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' decorStyles entry {i} has {style.Count} " +
                                    $"wcids but decor has {distinctWcidCount} distinct colors, dropped");
                    continue;
                }

                kept.Add(style);
            }

            return kept;
        }

        /// <summary>
        /// WP-19 cache-decor validation, the same shape as <see cref="ValidateDecor"/>: a bad prop is
        /// dressing that failed, so it is dropped on its own with a diagnostic and the reward profile is
        /// always kept. A missing or null "cacheDecor" key is simply an empty list.
        ///
        /// Dx/Dy/Dz carry no range rule - a scene may stand a prop anywhere around the chest - so the only
        /// thing that can be wrong about them is not being a number.
        /// </summary>
        private static List<DecorDef> ValidateCacheDecor(RewardDef reward, List<string> diagnostics)
        {
            var kept = new List<DecorDef>();

            if (reward.CacheDecor == null)
                return kept;

            for (var i = 0; i < reward.CacheDecor.Count; i++)
            {
                var entry = reward.CacheDecor[i];

                if (entry == null)
                {
                    diagnostics.Add($"rewards.json: reward '{reward.Id}' cacheDecor entry {i} is null, dropped");
                    continue;
                }

                if (entry.Wcid == 0 || entry.Scale <= 0 || entry.Speed <= 0 || !IsFinite(entry.Yaw)
                    || !IsFinite(entry.Dx) || !IsFinite(entry.Dy) || !IsFinite(entry.Dz) || !IsFinite(entry.Pitch))
                {
                    diagnostics.Add($"rewards.json: reward '{reward.Id}' cacheDecor entry {i} is invalid " +
                                    $"(wcid={entry.Wcid} dx={entry.Dx} dy={entry.Dy} dz={entry.Dz} scale={entry.Scale} " +
                                    $"speed={entry.Speed} yaw={entry.Yaw} pitch={entry.Pitch}), dropped");
                    continue;
                }

                kept.Add(entry);
            }

            return kept;
        }

        /// <summary>
        /// The cache-look pool: a 0 entry is dropped individually with a diagnostic (same shape as
        /// <see cref="ValidateCacheDecor"/>), duplicates are de-duplicated silently, and the reward itself is
        /// always kept - an empty or all-zero pool just falls back to <see cref="RewardDef.CacheWcid"/> at
        /// delivery time. This stays a pure JSON-shape check: no weenie-existence lookup here, so the store
        /// keeps its DB-free load path; existence is checked at delivery time instead (WorldEventRewardDelivery).
        /// A missing or null "cacheWcids" key is simply an empty list.
        /// </summary>
        private static List<uint> ValidateCacheWcids(RewardDef reward, List<string> diagnostics)
        {
            var kept = new List<uint>();

            if (reward.CacheWcids == null)
                return kept;

            foreach (var wcid in reward.CacheWcids)
            {
                if (wcid == 0)
                {
                    diagnostics.Add($"rewards.json: reward '{reward.Id}' cacheWcids contains 0, entry dropped");
                    continue;
                }

                if (!kept.Contains(wcid))
                    kept.Add(wcid);
            }

            return kept;
        }

        /// <summary>
        /// Presence-arena validation: a bad arena block is dropped (the theme is kept, with no arena) with
        /// a diagnostic, because presence tracking is dressing on top of a theme that already works. A
        /// missing block is simply null. Radius and halfHeight must be finite and not negative (0 means
        /// "derive it"); the ring dials must be finite and ordered (ringSpacing and probeHeight above 0,
        /// ringScale above 0, ringMin at least 1, ringMax at least ringMin).
        /// </summary>
        private static ArenaDef ValidateArena(SourceThemeDef source, List<string> diagnostics)
        {
            var arena = source.Arena;

            if (arena == null)
                return null;

            string problem = null;

            if (!IsFinite(arena.Radius) || arena.Radius < 0f)
                problem = "radius";
            else if (!IsFinite(arena.HalfHeight) || arena.HalfHeight < 0f)
                problem = "halfHeight";
            else if (!IsFinite(arena.RingSpacing) || arena.RingSpacing <= 0f)
                problem = "ringSpacing";
            else if (arena.RingMin < 1)
                problem = "ringMin";
            else if (arena.RingMax < arena.RingMin)
                problem = "ringMax";
            else if (!IsFinite(arena.RingScale) || arena.RingScale <= 0f)
                problem = "ringScale";
            else if (!IsFinite(arena.RingDz))
                problem = "ringDz";
            else if (!IsFinite(arena.ProbeHeight) || arena.ProbeHeight <= 0f)
                problem = "probeHeight";

            if (problem == null)
                return arena;

            diagnostics.Add($"sources.json: source '{source.Id}' has an invalid arena ({problem}), arena dropped");
            return null;
        }

        /// <summary>The kinds a source's hazard block may name (HazardDef.Kind), lower case.</summary>
        private static readonly string[] HazardKinds = { "wisps", "balls", "rain", "random", "none" };

        /// <summary>The largest rainHeight a source may declare, metres.</summary>
        private const float MaxRainHeight = 200f;

        /// <summary>
        /// Hazard block validation (HAZARDS-PLAN B1), the same shape as <see cref="ValidateArena"/>: a bad block is dropped
        /// (the theme is kept, with no default hazard) with a diagnostic, because a hazard is dressing on a theme that already
        /// works. kind must be one of wisps, balls, rain, random, none (case-insensitive, normalised to lower case); element,
        /// when given, one of fire, acid, frost, lightning, earth; rainHeight, when given, finite and in (0, 200].
        /// kinds, when given, is a list of wisps, balls, rain (each run picks one); an unknown entry drops the list alone.
        /// styleElements are index-aligned with decorStyles: each must be a known element and there must be exactly as many as
        /// the source DECLARED decorStyles (before any bad style was dropped, which would shift the alignment). A bad
        /// styleElements alone is dropped, not the whole block.
        /// </summary>
        private static HazardDef ValidateHazard(SourceThemeDef source, int rawDecorStyleCount, List<string> diagnostics)
        {
            var hazard = source.Hazard;

            if (hazard == null)
                return null;

            string problem = null;
            var kind = hazard.Kind?.Trim().ToLowerInvariant();

            if (kind == null || Array.IndexOf(HazardKinds, kind) < 0)
                problem = "kind";
            else if (hazard.Element != null && !WorldEventHazardElements.TryParse(hazard.Element, out _))
                problem = "element";
            else if (hazard.RainHeight.HasValue && (!IsFinite(hazard.RainHeight.Value) || hazard.RainHeight.Value <= 0f || hazard.RainHeight.Value > MaxRainHeight))
                problem = "rainHeight";

            if (problem != null)
            {
                diagnostics.Add($"sources.json: source '{source.Id}' has an invalid hazard ({problem}), hazard dropped");
                return null;
            }

            hazard.Kind = kind;

            if (hazard.Element != null)
                hazard.Element = hazard.Element.Trim().ToLowerInvariant();

            if (hazard.Kinds != null)
            {
                var known = new[] { "wisps", "balls", "rain" };
                var cleaned = hazard.Kinds.Select(k => k?.Trim().ToLowerInvariant()).ToList();

                if (cleaned.Count == 0)
                    hazard.Kinds = null;
                else if (cleaned.Any(k => k == null || Array.IndexOf(known, k) < 0))
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' hazard kinds must each be one of wisps, balls, rain; kinds dropped");
                    hazard.Kinds = null;
                }
                else
                    hazard.Kinds = cleaned.Distinct().ToList();
            }

            if (hazard.Kinds != null && kind == "none")
            {
                diagnostics.Add($"sources.json: source '{source.Id}' hazard kind is none, so its hazard kinds are ignored");
                hazard.Kinds = null;
            }

            if (hazard.StyleElements != null)
            {
                var bad = hazard.StyleElements.Any(e => !WorldEventHazardElements.TryParse(e, out _));

                if (bad || hazard.StyleElements.Count != rawDecorStyleCount || source.DecorStyles.Count != rawDecorStyleCount)
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' hazard styleElements must be {rawDecorStyleCount} known elements, one per decorStyles entry, and no decorStyles entry may have been dropped; styleElements dropped");
                    hazard.StyleElements = null;
                }
                else
                    hazard.StyleElements = hazard.StyleElements.Select(e => e.Trim().ToLowerInvariant()).ToList();
            }

            return hazard;
        }

        /// <summary>
        /// Presence-payout pool validation, the same shape as <see cref="ValidateCacheDecor"/>: a bad entry
        /// is dropped individually with a diagnostic and the reward profile is always kept. An entry needs a
        /// non-zero wcid, qty of at least 1, a finite weight above 0, a scale of stack, chance or bags
        /// (case-insensitive, normalised to lower case), and for bags a non-zero bagWcid and a bagsPerUnit
        /// of at least 1. A missing or null "pool" key is an empty list.
        /// </summary>
        private static List<RewardPoolEntryDef> ValidatePool(RewardDef reward, List<string> diagnostics)
        {
            var kept = new List<RewardPoolEntryDef>();

            if (reward.Pool == null)
                return kept;

            for (var i = 0; i < reward.Pool.Count; i++)
            {
                var entry = reward.Pool[i];
                var problem = EntryProblem(entry, bundle: false);

                if (problem != null)
                {
                    diagnostics.Add($"rewards.json: reward '{reward.Id}' pool entry {i} {problem}, dropped");
                    continue;
                }

                kept.Add(entry);
            }

            return kept;
        }

        /// <summary>
        /// The first rule an entry breaks, or null when it is valid. Shared by the pool (bundle false: a weight
        /// above 0 is required, a scale is required) and the bundle (bundle true: weight must be absent or 0,
        /// scale defaults to "stack", and chance, bags and knotItem are refused because a bundle always pays in full). Normalises
        /// entry.Scale to lower case as a side effect, as the pool always has.
        /// </summary>
        private static string EntryProblem(RewardPoolEntryDef entry, bool bundle)
        {
            string problem = null;

            if (entry == null)
                problem = "is null";
            else if (entry.Wcid == 0 && (entry.Wcids == null || entry.Wcids.Count == 0))
                problem = "has neither a wcid nor a wcids list";
            else if (entry.Wcid != 0 && entry.Wcids != null && entry.Wcids.Count > 0)
                problem = "sets both wcid and wcids";
            else if (entry.Wcids != null && entry.Wcids.Contains(0))
                problem = "has a zero inside wcids";
            else if (entry.ItemMaxLevel.HasValue && (entry.ItemMaxLevel.Value < 1 || entry.ItemMaxLevel.Value > 5))
                problem = $"has itemMaxLevel {entry.ItemMaxLevel.Value} outside 1 to 5";
            else if (entry.Qty < 1)
                problem = "has qty below 1";
            else if (bundle && entry.Weight != 0)
                problem = "has a weight (a bundle entry takes none)";
            else if (!bundle && (double.IsNaN(entry.Weight) || double.IsInfinity(entry.Weight) || entry.Weight <= 0))
                problem = "has a weight that is not above 0";
            else if (entry.KnotItem != null && entry.KnotItem != RewardPoolEntryDef.KnotPattern && entry.KnotItem != RewardPoolEntryDef.KnotFiber)
                problem = $"has an unknown knotItem '{entry.KnotItem}'";
            else if (entry.KnotItem != null && ((entry.Wcids != null && entry.Wcids.Count > 0) || entry.ItemMaxLevel.HasValue))
                problem = "combines knotItem with wcids or itemMaxLevel";
            else if (entry.KnotItem == RewardPoolEntryDef.KnotPattern && entry.Wcid != ACE.Server.Knots.KnotItems.PatternWcid)
                problem = "is knotItem pattern with a wcid that is not the Pattern wcid";
            else if (entry.KnotItem == RewardPoolEntryDef.KnotFiber && entry.Wcid != ACE.Server.Knots.KnotItems.FiberWcid)
                problem = "is knotItem fiber with a wcid that is not the Fiber wcid";
            else
            {
                var scale = entry.Scale?.Trim().ToLowerInvariant();

                if (bundle && string.IsNullOrEmpty(scale))
                    scale = RewardPoolEntryDef.ScaleStack;   // a bundle entry defaults to "stack"

                if (scale != RewardPoolEntryDef.ScaleStack && scale != RewardPoolEntryDef.ScaleChance && scale != RewardPoolEntryDef.ScaleBags)
                    problem = $"has an unknown scale '{entry.Scale}'";
                else if (bundle && scale != RewardPoolEntryDef.ScaleStack)
                    problem = $"is scale {scale} in a bundle (a bundle always pays in full, so only stack)";
                else if (bundle && entry.KnotItem != null)
                    problem = "is a knotItem in a bundle (a bundle must never underpay, and a knot row can be skipped at open)";
                else
                {
                    entry.Scale = scale;

                    if (scale == RewardPoolEntryDef.ScaleBags && entry.KnotItem != null)
                        problem = "combines knotItem with scale bags";
                    else if (scale == RewardPoolEntryDef.ScaleBags && entry.Wcids != null && entry.Wcids.Count > 0)
                        problem = "is scale bags with a wcids list";
                    else if (scale == RewardPoolEntryDef.ScaleBags && (entry.BagWcid == null || entry.BagWcid.Value == 0))
                        problem = "is scale bags with no bagWcid";
                    else if (scale == RewardPoolEntryDef.ScaleBags && entry.BagsPerUnit < 1)
                        problem = "is scale bags with bagsPerUnit below 1";
                }
            }

            return problem;
        }

        /// <summary>
        /// Bundle validation: the fixed items a stamp crate always pays. Unlike the pool, ONE bad entry fails the
        /// whole list (returns false), because a crate missing part of its fixed bundle must refuse to open
        /// rather than underpay; the caller drops the whole profile.
        /// </summary>
        private static bool ValidateBundle(RewardDef reward, List<string> diagnostics)
        {
            if (reward.Bundle == null)
            {
                reward.Bundle = new List<RewardPoolEntryDef>();
                return true;
            }

            for (var i = 0; i < reward.Bundle.Count; i++)
            {
                var entry = reward.Bundle[i];
                var problem = entry == null ? "is null" : EntryProblem(entry, bundle: true);

                if (problem != null)
                {
                    diagnostics.Add($"rewards.json: reward '{reward.Id}' bundle entry {i} {problem}, profile dropped");
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Bonus-pick-group validation: the named groups a crate draws guaranteed items from on top of its pool rolls and bundle.
        /// Each entry follows the POOL's rules (a weight above 0, a scale), but, like the bundle, ONE bad group or entry fails the list
        /// (returns false) and the caller drops the whole profile: a crate that promises a present must refuse to exist rather than
        /// open without one. A group needs a name (unique per profile, case-insensitive), a count of 1 to 10, and at least one entry.
        /// A missing or null list is empty.
        /// </summary>
        private static bool ValidateBonusPickGroups(RewardDef reward, List<string> diagnostics)
        {
            if (reward.BonusPickGroups == null)
                reward.BonusPickGroups = new List<BonusPickGroupDef>();

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var g = 0; g < reward.BonusPickGroups.Count; g++)
            {
                var group = reward.BonusPickGroups[g];
                var label = group == null ? $"bonusPickGroups entry {g}" : $"bonusPickGroups group '{group.Name}'";
                string problem = null;

                if (group == null)
                    problem = "is null";
                else if (string.IsNullOrWhiteSpace(group.Name))
                    problem = "has no name";
                else if (!names.Add(group.Name.Trim()))
                    problem = "repeats a group name";
                else if (group.Count < 1 || group.Count > 10)
                    problem = $"has an invalid count {group.Count} (must be 1 to 10)";
                else if (group.Entries == null || group.Entries.Count == 0)
                    problem = "has no entries";

                if (problem != null)
                {
                    diagnostics.Add($"rewards.json: reward '{reward.Id}' {label} {problem}, profile dropped");
                    return false;
                }

                group.Name = group.Name.Trim();

                for (var i = 0; i < group.Entries.Count; i++)
                {
                    var entry = group.Entries[i];
                    var entryProblem = entry == null ? "is null" : EntryProblem(entry, bundle: false);

                    // Like a bundle row, a bonus row must never be skippable: a knot row is skipped at open when no pinnacle is available.
                    if (entryProblem == null && entry.KnotItem != null)
                        entryProblem = "is a knotItem in a bonus group (a guaranteed item must never be skippable at open)";

                    if (entryProblem != null)
                    {
                        diagnostics.Add($"rewards.json: reward '{reward.Id}' bonusPickGroups group '{group.Name}' entry {i} {entryProblem}, profile dropped");
                        return false;
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// WP-15 npc validation, deliberately the same shape as <see cref="ValidateDecor"/>: a bad npc entry
        /// is dressing that failed, so it is dropped on its own with a diagnostic and the theme is always
        /// kept. A missing or null "npcs" key is simply an empty list.
        ///
        /// Only the wcid and the four floats are checked. Dx/Dy/Dz/Yaw carry no range rule at all - a scene
        /// may stand an npc anywhere and point it any way - so the only thing that can be wrong about them
        /// is not being a number.
        /// </summary>
        private static List<NpcDef> ValidateNpcs(SourceThemeDef source, List<string> diagnostics)
        {
            var kept = new List<NpcDef>();

            if (source.Npcs == null)
                return kept;

            for (var i = 0; i < source.Npcs.Count; i++)
            {
                var entry = source.Npcs[i];

                if (entry == null)
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' npc entry {i} is null, dropped");
                    continue;
                }

                if (entry.Wcid == 0 || !IsFinite(entry.Dx) || !IsFinite(entry.Dy) || !IsFinite(entry.Dz)
                    || !IsFinite(entry.Yaw))
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' npc entry {i} is invalid " +
                                    $"(wcid={entry.Wcid} dx={entry.Dx} dy={entry.Dy} dz={entry.Dz} yaw={entry.Yaw}), dropped");
                    continue;
                }

                kept.Add(entry);
            }

            return kept;
        }

        /// <summary>
        /// WP-21 fixed-offset objective validation, deliberately the same shape as <see cref="ValidateNpcs"/>:
        /// a bad objective entry is dropped on its own with a diagnostic and the theme is always kept. A
        /// missing or null "objectives" key is simply an empty list.
        ///
        /// Only the wcid and the four floats are checked. Dx/Dy/Dz/Yaw carry no range rule at all - a scene
        /// may stand an objective anywhere and point it any way - so the only thing that can be wrong about
        /// them is not being a number.
        /// </summary>
        private static List<ObjectiveDef> ValidateObjectives(SourceThemeDef source, List<string> diagnostics)
        {
            var kept = new List<ObjectiveDef>();

            if (source.Objectives == null)
                return kept;

            for (var i = 0; i < source.Objectives.Count; i++)
            {
                var entry = source.Objectives[i];

                if (entry == null)
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' objective entry {i} is null, dropped");
                    continue;
                }

                if (entry.Wcid == 0 || !IsFinite(entry.Dx) || !IsFinite(entry.Dy) || !IsFinite(entry.Dz)
                    || !IsFinite(entry.Yaw))
                {
                    diagnostics.Add($"sources.json: source '{source.Id}' objective entry {i} is invalid " +
                                    $"(wcid={entry.Wcid} dx={entry.Dx} dy={entry.Dy} dz={entry.Dz} yaw={entry.Yaw}), dropped");
                    continue;
                }

                kept.Add(entry);
            }

            return kept;
        }

        /// <summary>
        /// A JSON number can only arrive as NaN/Infinity through a value the serializer allows through
        /// (or an entry constructed in code by a test), but a non-finite yaw would reach
        /// Quaternion.CreateFromAxisAngle and produce a rotation the client cannot use - so it is refused
        /// here rather than at placement time.
        /// </summary>
        private static bool IsFinite(float value)
        {
            return float.IsFinite(value);
        }

        /// <summary>The double overload, for the TECH-DESIGN 2.15 difficulty blocks.</summary>
        private static bool IsFinite(double value)
        {
            return double.IsFinite(value);
        }
    }
}
