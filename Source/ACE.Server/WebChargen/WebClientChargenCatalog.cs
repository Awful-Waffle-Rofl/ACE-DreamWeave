using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

using log4net;

using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Server.Managers;
using ACE.Server.WorldEvents;

namespace ACE.Server.WebChargen
{
    /// <summary>
    /// Builds, caches and serves the web client character-creation catalog (GET /v1/webclient/chargen).
    ///
    /// The rules layer comes from DatManager.PortalDat.CharGen and does not change while the server runs, so
    /// it is built once. The presets layer is read from Content/json/webclient/chargen-presets.json at server
    /// start only (no live reload). The one thing that can change at runtime is the olthoi_play_disabled
    /// setting, which flips two heritages' <c>enabled</c>, so the serialized body is cached per value of that flag.
    ///
    /// A rejected preset or an unusable presets file is logged at Error with the reason and left out of the
    /// catalog; the server and the rest of the catalog carry on.
    /// </summary>
    public sealed class WebClientChargenCatalog
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        public const string PresetsSubFolder = "webclient";
        public const string PresetsFileName = "chargen-presets.json";

        private readonly Func<bool, ChargenRules> buildRules;
        private readonly string presetsJson;
        private readonly object sync = new object();
        private readonly string[] cache = new string[2];

        internal ChargenPresetLoadResult LoadResult { get; }

        /// <summary>The process-wide catalog, set by <see cref="Initialize"/> at server start. Null when initialization failed.</summary>
        public static WebClientChargenCatalog Instance { get; internal set; }

        /// <summary>The setting the catalog's olthoi heritages' <c>enabled</c> follows.</summary>
        public const string OlthoiPlayDisabledKey = "olthoi_play_disabled";

        /// <summary>
        /// What GET /v1/webclient/chargen serves: the process catalog's JSON with olthoi_play_disabled read from
        /// the live server settings, or null when the catalog failed to build. Program.cs wires this into the
        /// market API options.
        /// </summary>
        public static string JsonForServerSettings() => JsonForSettings(key => PropertyManager.GetBool(key).Item);

        /// <summary>The testable core of <see cref="JsonForServerSettings"/>: <paramref name="readBool"/> stands in for PropertyManager.</summary>
        internal static string JsonForSettings(Func<string, bool> readBool)
            => Instance?.GetJson(readBool(OlthoiPlayDisabledKey));

        /// <summary>
        /// <paramref name="buildRules"/> builds the rules for one olthoi_play_disabled value. It is called at most
        /// twice (once per value) over the object's life; the first call, with <c>false</c>, also validates the presets.
        /// </summary>
        internal WebClientChargenCatalog(Func<bool, ChargenRules> buildRules, string presetsJson)
        {
            this.buildRules = buildRules;
            this.presetsJson = presetsJson;

            // Validated once, against the rules as they stand with every heritage enabled: validation is about
            // what the dat allows, not about which heritages a server setting currently offers.
            var rules = buildRules(false);

            LoadResult = presetsJson == null
                ? new ChargenPresetLoadResult()
                : ChargenPresetValidator.Load(presetsJson, rules);

            cache[0] = Serialize(rules);
        }

        /// <summary>The catalog JSON for the given olthoi_play_disabled value. Identical bytes on every call.</summary>
        public string GetJson(bool olthoiPlayDisabled)
        {
            var slot = olthoiPlayDisabled ? 1 : 0;

            lock (sync)
            {
                return cache[slot] ??= Serialize(buildRules(olthoiPlayDisabled));
            }
        }

        private string Serialize(ChargenRules rules)
        {
            var catalog = new ChargenCatalog { Rules = rules };
            catalog.Presets.AddRange(LoadResult.Accepted);

            return JsonSerializer.Serialize(catalog, ChargenJson.Options);
        }

        /// <summary>Logs the outcome of the presets load: one Error per rejected preset, one for an unusable file, one Info summary.</summary>
        internal void LogLoadResult(string source)
        {
            if (LoadResult.FileError != null)
                log.Error($"[WEBCLIENT] chargen presets file {source} is unusable, the catalog carries no presets: {LoadResult.FileError}");

            foreach (var rejected in LoadResult.Rejected)
                log.Error($"[WEBCLIENT] chargen preset \"{rejected.Id}\" is excluded from the catalog: {rejected.Reason}");

            log.Info($"[WEBCLIENT] chargen catalog ready: {LoadResult.Accepted.Count} preset(s) served, {LoadResult.Rejected.Count} excluded ({source})");
        }

        /// <summary>
        /// Server start: builds the catalog from the loaded portal dat and the presets file found under the
        /// content folder (same override-free resolution chain as the other Content readers). Never throws; on
        /// failure <see cref="Instance"/> stays null and the route answers server_error.
        /// </summary>
        public static void Initialize()
        {
            try
            {
                var contentFolder = PropertyManager.GetString("content_folder").Item;
                var exeFolder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);

                var folder = WorldEventAxisStore.ResolveFolder(null, contentFolder, exeFolder, new[] { "json", PresetsSubFolder }, Directory.Exists, out _);
                var path = folder == null ? null : Path.Combine(folder, PresetsFileName);

                string json = null;

                if (path != null && File.Exists(path))
                    json = File.ReadAllText(path);
                else
                    log.Warn($"[WEBCLIENT] no chargen presets file found (looked for json/{PresetsSubFolder}/{PresetsFileName} under the content folder); the catalog carries rules only");

                Instance = Create(json);
                Instance.LogLoadResult(path ?? "no file");
            }
            catch (Exception ex)
            {
                Instance = null;
                log.Error("[WEBCLIENT] failed to build the chargen catalog; GET /v1/webclient/chargen will answer server_error", ex);
            }
        }

        /// <summary>The catalog over the loaded portal dat with the given presets file text (null for no file).</summary>
        internal static WebClientChargenCatalog Create(string presetsJson)
        {
            var portal = DatManager.PortalDat;

            return new WebClientChargenCatalog(
                olthoiDisabled => ChargenRulesBuilder.Build(portal.CharGen, portal.SkillTable, SkinShadeCount, ClothingTemplateIds, olthoiDisabled),
                presetsJson);
        }

        private static IReadOnlyList<uint> ClothingTemplateIds(uint clothingTableId) => DatManager.PortalDat.ReadFromDat<ClothingTable>(clothingTableId).ClothingSubPalEffects.Keys.ToList();

        private static int SkinShadeCount(uint paletteSetId) => DatManager.PortalDat.ReadFromDat<PaletteSet>(paletteSetId).PaletteList.Count;
    }
}
