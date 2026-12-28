using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

using ACE.Entity.Enum;
using ACE.Server.Knots;
using ACE.Server.PuzzleGates;
using ACE.Server.ThreadDungeons.Defs;
using ACE.Server.Managers;
using ACE.Server.WorldEvents;

using log4net;

namespace ACE.Server.ThreadDungeons
{
    /// <summary>
    /// Immutable snapshot of Content/dungeons/dynamic/*.json. Modelled on WorldEventAxisStore: Parse is pure
    /// and testable, Load reads a folder, LoadFromServerConfig resolves the folder from PropertyManager.
    /// Every validation failure is a Diagnostics line; a STRUCTURALLY invalid dungeon (no spawn file, an
    /// off-landblock point, a duplicate id) is dropped, never half-loaded. The level-range lint at the end of
    /// that same loop is the exception and reports without dropping - see its own comment for why.
    /// </summary>
    public class ThreadDungeonStore
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        public IReadOnlyDictionary<string, DungeonEntryDef> Dungeons { get; }
        public IReadOnlyList<BossEntryDef> Bosses { get; }
        public IReadOnlyDictionary<string, ModifierDef> Modifiers => modifiers;

        /// <summary>
        /// The backing store for <see cref="Modifiers"/>. Held mutable for exactly one caller,
        /// <see cref="ValidateWorldWcids"/>, which can drop a salvage_affinity row whose base wcid does not
        /// resolve - a check Parse cannot make, because Parse is pure and the world database is not up when it
        /// runs. Nothing else may mutate it; the store is an immutable snapshot everywhere else.
        ///
        /// THAT MUTATION IS ONLY SAFE BECAUSE OF WHEN IT HAPPENS, and it is NOT once-at-world-start:
        /// ThreadDungeonManager.Reload runs it live from an admin command with runs in flight. What makes it
        /// safe is that both ThreadDungeonManager.Initialize and .Reload validate a LOCAL store and assign
        /// ThreadDungeonManager.Store only afterwards, so no other thread can hold a reference to this
        /// instance while the drop is happening. <see cref="Modifiers"/> is read unsynchronized from the world
        /// thread, from landblock action chains and from the appraisal path, and
        /// Dictionary&lt;TKey,TValue&gt; guarantees nothing under a concurrent write. Any future caller of
        /// ValidateWorldWcids must preserve that ordering, or make the drop return a new store instead.
        /// </summary>
        private readonly Dictionary<string, ModifierDef> modifiers;
        public IReadOnlyList<XpLadderRungDef> XpLadder { get; }
        public AttunementDef Attunement { get; }

        /// <summary>
        /// Measured physical clearance per dungeon, keyed by index.json dungeon id (clearance.json).
        ///
        /// A DUNGEON WITH NO ROW HERE READS AS "NO CONSTRAINT", NEVER AS "NOTHING FITS". That is the whole
        /// fail-open contract of the fit filter and it holds in four separate places: an absent row (this
        /// dictionary simply has no key), a row whose
        /// <see cref="DungeonClearanceEntryDef.MaxCollisionHeightFullAccess"/> is at or below zero, a setup
        /// with no collision spheres, and a server with no client dat loaded at all. Every one of them ends
        /// with every creature eligible, because a run that opens with no trash and no boss is a worse
        /// outcome than a creature standing somewhere it cannot path out of.
        ///
        /// Empty, never null - the store is an immutable snapshot and a missing or unreadable clearance.json
        /// is a diagnostic plus an empty dictionary, exactly as every other file here behaves.
        /// </summary>
        public IReadOnlyDictionary<string, DungeonClearanceEntryDef> Clearance { get; }

        /// <summary>
        /// Validated puzzle-gate sites per dungeon, keyed by index.json dungeon id (puzzle-gates.json). Empty,
        /// never null: a missing or unreadable file is a diagnostic plus an empty dictionary, as with
        /// <see cref="Clearance"/>. Read it through <see cref="GetPuzzleSites"/>. Loading only - nothing
        /// spawns from this yet.
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyList<PuzzleSiteDef>> PuzzleSites { get; }

        /// <summary>The validated puzzle sites of one dungeon, or an empty list when it has none (or is unknown).</summary>
        public IReadOnlyList<PuzzleSiteDef> GetPuzzleSites(string dungeonId)
            => dungeonId != null && PuzzleSites.TryGetValue(dungeonId, out var sites) ? sites : EmptyPuzzleSites;

        private static readonly IReadOnlyList<PuzzleSiteDef> EmptyPuzzleSites = new List<PuzzleSiteDef>();

        /// <summary>
        /// Every valid pinnacle from pinnacles.json (Docs/Knots/KNOTS-DESIGN.md section 8), disabled ones
        /// included. Empty, never null: a missing or unreadable file is a diagnostic plus an empty list.
        /// Consumers that pick or name a pinnacle read <see cref="EnabledPinnacles"/>, so a disabled pinnacle is
        /// absent to them.
        /// </summary>
        public IReadOnlyList<PinnacleDef> Pinnacles { get; }

        /// <summary>The pinnacles with enabled = true: the pool for random selection and Pattern drops.</summary>
        public IReadOnlyList<PinnacleDef> EnabledPinnacles => Pinnacles.Where(p => p.Enabled).ToList();

        /// <summary>One pinnacle by key (enabled or not), or null.</summary>
        public PinnacleDef GetPinnacle(string key)
            => key == null ? null : Pinnacles.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.Ordinal));

        /// <summary>
        /// Validated weak-point heights per species-table family id (weak-points.json). Empty, never null: a
        /// missing or unreadable file is a diagnostic plus an empty dictionary. A family with no row here gets
        /// no weak point (<see cref="DungeonWeakPoint"/>).
        /// </summary>
        public IReadOnlyDictionary<string, WeakPointFamilyDef> WeakPoints { get; }

        /// <summary>
        /// The run encounter types and per-dungeon switches (encounters.json, Docs/Threads/ENCOUNTERS.md). Never null:
        /// a missing or unreadable file is <see cref="ThreadEncounterStore.Empty"/>.
        /// </summary>
        public ThreadEncounterStore Encounters { get; }

        public IReadOnlyList<string> Diagnostics { get; }

        public static readonly ThreadDungeonStore Empty = new ThreadDungeonStore(
            new Dictionary<string, DungeonEntryDef>(), new List<BossEntryDef>(), new Dictionary<string, ModifierDef>(),
            new List<XpLadderRungDef>(), AttunementDef.Empty, new Dictionary<string, DungeonClearanceEntryDef>(),
            new Dictionary<string, IReadOnlyList<PuzzleSiteDef>>(), new List<PinnacleDef>(), new List<string>(),
            new Dictionary<string, WeakPointFamilyDef>(), ThreadEncounterStore.Empty);

        private ThreadDungeonStore(Dictionary<string, DungeonEntryDef> dungeons, List<BossEntryDef> bosses,
            Dictionary<string, ModifierDef> modifiers, List<XpLadderRungDef> ladder, AttunementDef attunement,
            Dictionary<string, DungeonClearanceEntryDef> clearance, Dictionary<string, IReadOnlyList<PuzzleSiteDef>> puzzleSites,
            List<PinnacleDef> pinnacles,
            List<string> diagnostics,
            Dictionary<string, WeakPointFamilyDef> weakPoints,
            ThreadEncounterStore encounters)
        {
            Encounters = encounters ?? ThreadEncounterStore.Empty;
            WeakPoints = weakPoints;
            Dungeons = dungeons;
            Bosses = bosses;
            this.modifiers = modifiers;
            XpLadder = ladder;
            Attunement = attunement;
            Clearance = clearance;
            PuzzleSites = puzzleSites;
            Pinnacles = pinnacles;
            Diagnostics = diagnostics;
        }

        public static bool TryParseLandblockHex(string hex, out ushort landblock)
        {
            landblock = 0;
            if (string.IsNullOrEmpty(hex)) return false;
            var s = hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex.Substring(2) : hex;
            return ushort.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out landblock);
        }

        /// <param name="dungeonJsonByStem">file stem ("0x0150") -> file text for every <0xLLLL>.json present</param>
        /// <param name="preDiagnostics">
        /// Diagnostics raised before Parse was reached - Load's file-read failures. Threaded in rather than
        /// merged afterwards so <see cref="Diagnostics"/> stays immutable once the store is built.
        /// </param>
        /// <param name="clearanceJson">
        /// Content/dungeons/dynamic/clearance.json. Trailing and optional, beside <paramref name="attunementJson"/>,
        /// so every call site that predates the fit filter keeps compiling - and null or empty is a legitimate
        /// input meaning "no dungeon has a measured clearance", which every consumer reads as "no constraint".
        /// </param>
        /// <param name="puzzleGatesJson">
        /// Content/dungeons/dynamic/puzzle-gates.json. Trailing and optional on the same terms as
        /// <paramref name="clearanceJson"/>: null or empty means "no puzzle sites".
        /// </param>
        /// <param name="pinnaclesJson">
        /// Content/dungeons/dynamic/pinnacles.json (Knots). Trailing and optional on the same terms: null or
        /// empty means "no pinnacles". Parsed and linted by <see cref="PinnacleRegistry"/>.
        /// </param>
        /// <param name="outdoorJsonById">
        /// outdoor/&lt;id&gt;.json file text keyed by site id (the file stem). Only index rows of kind "outdoor"
        /// read it; null or empty means no outdoor files, which drops every outdoor row with a diagnostic.
        /// </param>
        /// <param name="outdoorWarningBandM">
        /// The warning band in metres (dynamic_dungeons_outdoor_warning_band_m). A parameter, not a
        /// PropertyManager read, so Parse stays pure; <see cref="Load"/> passes the live tunable.
        /// </param>
        /// <param name="outdoorDropMinInsideM">
        /// dynamic_dungeons_outdoor_drop_min_inside_m: the entry (drop) must be at least this far inside the
        /// circle. Injected for the same reason as the band.
        /// </param>
        /// <param name="outdoorContainmentMarginM">
        /// dynamic_dungeons_outdoor_containment_margin_m: the boss anchor must be at least this far inside the
        /// circle (it is exempt from the warning band only). Injected like the band.
        /// </param>
        public static ThreadDungeonStore Parse(string indexJson, string bossesJson, string modifiersJson, IDictionary<string, string> dungeonJsonByStem,
            IEnumerable<string> preDiagnostics = null, string attunementJson = null, string clearanceJson = null, string puzzleGatesJson = null,
            string pinnaclesJson = null, IDictionary<string, string> outdoorJsonById = null,
            double outdoorWarningBandM = OutdoorSiteTunables.DefaultWarningBandM,
            double outdoorDropMinInsideM = OutdoorSiteTunables.DefaultDropMinInsideM,
            double outdoorContainmentMarginM = OutdoorSiteTunables.DefaultContainmentMarginM,
            string weakPointsJson = null,
            string encountersJson = null)
        {
            dungeonJsonByStem ??= new Dictionary<string, string>();
            outdoorJsonById ??= new Dictionary<string, string>();

            var diagnostics = preDiagnostics == null ? new List<string>() : new List<string>(preDiagnostics);
            var dungeons = new Dictionary<string, DungeonEntryDef>();
            var bosses = new List<BossEntryDef>();
            var modifiers = new Dictionary<string, ModifierDef>();
            var ladder = new List<XpLadderRungDef>();

            var index = Deserialize<DungeonIndexDef>(indexJson, "index.json", diagnostics) ?? new DungeonIndexDef();
            var bossList = Deserialize<BossListDef>(bossesJson, "bosses.json", diagnostics) ?? new BossListDef();
            var modList = Deserialize<ModifierListDef>(modifiersJson, "modifiers.json", diagnostics) ?? new ModifierListDef();

            // TECH-DESIGN S9.4: a file whose schema version this build does not know is a diagnostic and is
            // treated as EMPTY, never half-read. A future writer that changes the meaning of a field would
            // otherwise be silently misinterpreted by an older server.
            if (!VersionSupported(index.Version, "index.json", diagnostics)) index = new DungeonIndexDef();
            if (!VersionSupported(bossList.Version, "bosses.json", diagnostics)) bossList = new BossListDef();
            if (!VersionSupported(modList.Version, "modifiers.json", diagnostics)) modList = new ModifierListDef();

            // System.Text.Json overwrites a "= new List<T>()" initialiser with null when the JSON
            // explicitly says "field": null. Normalise every nullable list root right after
            // deserialization so nothing downstream ever has to null-check them.
            index.Dungeons ??= new List<DungeonEntryDef>();
            bossList.Bosses ??= new List<BossEntryDef>();
            modList.Modifiers ??= new List<ModifierDef>();
            modList.XpLadder ??= new List<XpLadderRungDef>();

            foreach (var b in bossList.Bosses)
                b.Modifiers ??= new List<string>();

            foreach (var d in index.Dungeons)
            {
                d.Families ??= new List<string>();
                d.CreatureTypes ??= new List<string>();
            }

            foreach (var m in modList.Modifiers)
            {
                if (string.IsNullOrEmpty(m.Id) || !m.Id.All(c => char.IsLower(c) || char.IsDigit(c) || c == '_'))
                { diagnostics.Add($"modifiers.json: modifier id '{m.Id}' must match [a-z0-9_]+"); continue; }
                if (modifiers.ContainsKey(m.Id))
                { diagnostics.Add($"modifiers.json: duplicate modifier id '{m.Id}'"); continue; }
                if (m.Target != "monster" && m.Target != "boss" && m.Target != "run")
                { diagnostics.Add($"modifiers.json: modifier '{m.Id}' target must be monster|boss|run"); continue; }

                // A target: "boss" row whose monsterEffectKind has no Boss* plan field and no spawner branch
                // used to reach every non-boss creature in the run (DungeonRewardMath.Effects folded it in
                // regardless of Target - the leak this fix closes) and would now reach NOBODY instead: the
                // pack computation (DungeonPopulationBuilder.cs's forBoss: false call sites) correctly excludes
                // it, but there is no forBoss: true call site to pick it up either. Refused at load time rather
                // than silently doing nothing. See DungeonRewardMath.BossEligibleMonsterEffectKinds for the set
                // and what it takes to extend it.
                if (m.Target == "boss" && !DungeonRewardMath.BossEligibleMonsterEffectKinds.Contains(m.MonsterEffectKind))
                {
                    diagnostics.Add($"modifiers.json: modifier '{m.Id}' target is boss but monsterEffectKind " +
                        $"'{m.MonsterEffectKind}' has no boss path (only health_mult, damage_rating, damage_resist_rating, none do)");
                    continue;
                }

                if (m.MinMagnitude > m.MaxMagnitude)
                { diagnostics.Add($"modifiers.json: modifier '{m.Id}' minMagnitude > maxMagnitude"); continue; }

                // A salvage_affinity row carries BOTH halves of what it drops, so nothing downstream has to
                // infer whether a material is a gem or a stone. Both are checked here; the third half - that
                // the wcid names a weenie that actually exists - needs the world database and so lives in
                // ValidateWorldWcids.
                if (m.MonsterEffectKind == DungeonRewardMath.SalvageAffinity)
                {
                    if (!IsSalvageMaterial(m.SalvageMaterial))
                    { diagnostics.Add($"modifiers.json: modifier '{m.Id}' salvageMaterial {m.SalvageMaterial} is not a defined MaterialType"); continue; }
                    if (m.SalvageBaseWcid == 0)
                    { diagnostics.Add($"modifiers.json: modifier '{m.Id}' salvageBaseWcid must be non-zero"); continue; }
                }

                // A hollow-kind row's magnitude is a FRACTION consumed by ACE.Server.Entity.HollowMath's
                // clamp-to-[0,1] contract (owner ruling 2026-09-17: hollow rolls 1-100%, not a fixed effect),
                // so a row outside that range would silently mean something other than what it is authored
                // to mean once HollowMath clamps it. Dropped rather than corrected, unlike drawWeight above:
                // there is no single sane fallback fraction the way 1.0 is the sane fallback weight.
                if (m.MonsterEffectKind == DungeonRewardMath.Hollow)
                {
                    if (!(m.MinMagnitude > 0 && m.MinMagnitude <= m.MaxMagnitude && m.MaxMagnitude <= 1))
                    { diagnostics.Add($"modifiers.json: modifier '{m.Id}' hollow magnitude range [{m.MinMagnitude.ToString(CultureInfo.InvariantCulture)}, {m.MaxMagnitude.ToString(CultureInfo.InvariantCulture)}] must satisfy 0 < min <= max <= 1"); continue; }
                }

                // Rule 24 (draw weights): a drawWeight that is negative, NaN or infinite is CORRECTED to the
                // 1.0 default with a diagnostic rather than dropping the row, in the same spirit as rule 22.
                // A tuning value is not worth losing a modifier over, and the two failure modes it prevents
                // are both silent: a negative weight would subtract from the running total inside the
                // weighted pick and could make a whole pool read as degenerate, and a NaN or an infinity
                // would poison the total for every OTHER row in the same pool. There is deliberately no
                // upper clamp - a weight above 1.0 is the legitimate way to make a modifier commoner.
                //
                // Reachability, measured 2026-09-08 against these JsonOptions: a negative reaches here as
                // written, and an overflowing literal ("1e400") reaches here as Infinity. A bare NaN token
                // does NOT - System.Text.Json rejects it without AllowNamedFloatingPointLiterals and the
                // whole modifiers.json fails to deserialize with its own diagnostic, which is louder still.
                // The NaN arm is kept as a guard on the value rather than on the token, because a weight that
                // is NaN would poison the running total for every OTHER row in the same pool.
                //
                // Formatted through InvariantCulture on purpose: the current culture renders an infinity as
                // the non-ASCII "infinity" glyph, and a diagnostic line is text this repo keeps ASCII.
                if (double.IsNaN(m.DrawWeight) || double.IsInfinity(m.DrawWeight) || m.DrawWeight < 0.0)
                {
                    diagnostics.Add($"modifiers.json: modifier '{m.Id}' drawWeight {m.DrawWeight.ToString(CultureInfo.InvariantCulture)} must be a finite number >= 0; using 1.0");
                    m.DrawWeight = 1.0;
                }

                modifiers[m.Id] = m;
            }

            // Parsed AFTER the modifier dictionary above, because lint rule 13 cross-references it.
            var attunement = ParseAttunement(attunementJson, modifiers, diagnostics);

            for (var i = 0; i < modList.XpLadder.Count; i++)
            {
                var rung = modList.XpLadder[i];
                if (rung.Level <= 0 || rung.Xp <= 0 || (i > 0 && rung.Level <= modList.XpLadder[i - 1].Level))
                { diagnostics.Add($"modifiers.json: xpLadder must be ascending in level with positive xp (rung {i})"); ladder.Clear(); break; }
                ladder.Add(rung);
            }

            foreach (var b in bossList.Bosses)
            {
                if (b.Wcid == 0) { diagnostics.Add("bosses.json: boss with wcid 0"); continue; }
                foreach (var modId in b.Modifiers)
                    if (!modifiers.ContainsKey(modId))
                        diagnostics.Add($"bosses.json: boss {b.Wcid} names unknown modifier '{modId}'");
                bosses.Add(b);
            }

            foreach (var d in index.Dungeons)
            {
                if (string.IsNullOrEmpty(d.Id)) { diagnostics.Add("index.json: dungeon with empty id"); continue; }

                // Outdoor rows take their own branch: no 0xLLLL.json, the file is outdoor/<id>.json. Everything
                // below this block is the dungeon path and is unchanged.
                if (string.IsNullOrEmpty(d.Kind)) d.Kind = DungeonEntryDef.KindDungeon;
                if (d.Kind != DungeonEntryDef.KindDungeon && d.Kind != DungeonEntryDef.KindOutdoor)
                { diagnostics.Add($"index.json: dungeon '{d.Id}' has unknown kind '{d.Kind}' (expected dungeon or outdoor)"); continue; }
                if (d.IsOutdoor)
                {
                    if (!ParseOutdoorSiteSafe(d, outdoorJsonById, outdoorWarningBandM, outdoorDropMinInsideM, outdoorContainmentMarginM, dungeons, diagnostics)) continue;
                    dungeons[d.Id] = d;
                    continue;
                }

                if (!TryParseLandblockHex(d.LandblockHex, out var lb))
                { diagnostics.Add($"index.json: dungeon '{d.Id}' has unparseable landblock '{d.LandblockHex}'"); continue; }
                d.Landblock = lb;
                var stem = $"0x{lb:X4}";
                if (!dungeonJsonByStem.TryGetValue(stem, out var fileText))
                { diagnostics.Add($"index.json: dungeon '{d.Id}' has no spawn file {stem}.json"); continue; }
                var spawnFile = Deserialize<DungeonSpawnFileDef>(fileText, stem + ".json", diagnostics);
                if (spawnFile == null) continue;
                if (!VersionSupported(spawnFile.Version, stem + ".json", diagnostics)) continue;
                spawnFile.Points ??= new List<DungeonSpawnPointDef>();
                if (spawnFile.Points.Count == 0)
                { diagnostics.Add($"{stem}.json: no points"); continue; }
                if (spawnFile.BossAnchor == null)
                { diagnostics.Add($"{stem}.json: no bossAnchor"); continue; }
                // The boss anchor is checked against the landblock alongside the points: it is placed by the
                // same spawner and an off-landblock anchor would put the boss outside the copy just as surely.
                if (spawnFile.Points.Any(p => (p.Cell >> 16) != lb) || (spawnFile.BossAnchor.Cell >> 16) != lb)
                { diagnostics.Add($"{stem}.json: a point or the boss anchor is not on landblock {stem}"); continue; }
                if (d.ExitPortalWcid == 0)
                { diagnostics.Add($"index.json: dungeon '{d.Id}' has exitPortalWcid 0"); continue; }
                if (dungeons.ContainsKey(d.Id))
                { diagnostics.Add($"index.json: duplicate dungeon id '{d.Id}'"); continue; }

                // LEVEL-RANGE LINT. Neither of these DROPS the dungeon, unlike every check above: a level
                // range is a tuning value, and taking a whole dungeon offline over one would be a worse
                // outcome than the fault being reported. Both are diagnostics only.
                //
                // Why the ceiling check exists at all: ThreadDungeonGemHandler's dungeon selection picks an "any"
                // gem's dungeon by requiring spec.Level <= MaxLevel, so a roster that caps below the ceiling
                // leaves a top gem with no candidates and the ONE player-visible symptom is the single chat line
                // "No dungeon answers this gem's call right now." Nothing else says why. Forgetting to raise
                // these alongside the ceiling was therefore silent until this check.
                //
                // Measured against the RUN ceiling (DungeonGemSpec.MaxRunLevel, 500), not the gem ceiling, since
                // the 2026-10-08 split: a 375 fragment pressed with a Mana Scarab is a 410 run, and every dungeon
                // still capped at 375 would refuse it with exactly the silent symptom above.
                //
                // Enabled entries only, because a disabled dungeon cannot strand a gem - it is out of the
                // candidate pool either way, and an author parking one at an old ceiling should not be nagged.
                if (d.Enabled && d.MaxLevel < DungeonGemSpec.MaxRunLevel)
                    diagnostics.Add($"index.json: dungeon '{d.Id}' maxLevel {d.MaxLevel} is below the run level ceiling {DungeonGemSpec.MaxRunLevel}; gems above {d.MaxLevel} can never roll it");

                // The inverted-range check is NOT gated on Enabled: an inverted range is a plain authoring
                // error rather than a deliberate cap, and it is worth naming even on a parked entry.
                if (d.MinLevel > d.MaxLevel)
                    diagnostics.Add($"index.json: dungeon '{d.Id}' minLevel {d.MinLevel} exceeds maxLevel {d.MaxLevel}; no gem level can roll it");

                d.Entry = spawnFile.Entry;
                d.Points = spawnFile.Points;
                d.BossAnchor = spawnFile.BossAnchor;
                dungeons[d.Id] = d;
            }

            // Parsed LAST, because both of its cross-checks read the dungeon dictionary the loop above built.
            var clearance = ParseClearance(clearanceJson, dungeons, diagnostics);

            var puzzleSites = ParsePuzzleSites(puzzleGatesJson, dungeons, diagnostics);

            var pinnacles = PinnacleRegistry.Parse(pinnaclesJson, diagnostics);

            var weakPoints = ParseWeakPoints(weakPointsJson, diagnostics);

            // Optional (encounters.json): null or empty is "no encounter types" and silent; cross-checks the dungeon dictionary.
            var encounters = ThreadEncounterStore.Parse(encountersJson, dungeons, diagnostics);

            return new ThreadDungeonStore(dungeons, bosses, modifiers, ladder, attunement, clearance, puzzleSites, pinnacles, diagnostics, weakPoints, encounters);
        }

        /// <summary>
        /// weak-points.json -> family id -> weak-point heights. Fail-open: every problem is a diagnostic and
        /// drops only the offending row (or the whole file, for an empty file or an unsupported version), and
        /// a family with no surviving row simply gets no weak point. Dropped here, not repaired: a row with an
        /// unknown height would otherwise be silently read as <c>random</c>.
        ///   - empty text or a missing file: "weak-points.json: empty" (the attunement.json precedent). NULL text is
        ///     "not supplied" and is silent, unlike attunement.json: <see cref="Load"/> always passes a string (empty
        ///     for a missing file), so the server still reports it, while the many Parse call sites that predate
        ///     this file keep their own diagnostic-count assertions;
        ///   - a family id that is not [a-z0-9_]+;
        ///   - a duplicate family (the first row stands);
        ///   - a height or bossHeight that is not high, medium, low or random.
        /// </summary>
        private static Dictionary<string, WeakPointFamilyDef> ParseWeakPoints(string weakPointsJson, List<string> diagnostics)
        {
            var weakPoints = new Dictionary<string, WeakPointFamilyDef>(StringComparer.Ordinal);

            if (weakPointsJson == null)
                return weakPoints;

            var file = Deserialize<WeakPointFileDef>(weakPointsJson, "weak-points.json", diagnostics);

            if (file == null)
                return weakPoints;

            if (!VersionSupported(file.Version, "weak-points.json", diagnostics))
                return weakPoints;

            file.Families ??= new List<WeakPointFamilyDef>();

            foreach (var row in file.Families)
            {
                if (row == null || string.IsNullOrEmpty(row.Family) || !row.Family.All(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_'))
                { diagnostics.Add($"weak-points.json: family id '{row?.Family}' must match [a-z0-9_]+"); continue; }

                if (weakPoints.ContainsKey(row.Family))
                { diagnostics.Add($"weak-points.json: duplicate family '{row.Family}'"); continue; }

                if (!DungeonWeakPoint.TryParseHeight(row.Height, out _))
                { diagnostics.Add($"weak-points.json: family '{row.Family}' has unknown height '{row.Height}' (expected high, medium, low or random)"); continue; }

                if (row.BossHeight != null && !DungeonWeakPoint.TryParseHeight(row.BossHeight, out _))
                { diagnostics.Add($"weak-points.json: family '{row.Family}' has unknown bossHeight '{row.BossHeight}' (expected high, medium, low or random)"); continue; }

                weakPoints[row.Family] = row;
            }

            return weakPoints;
        }

        /// <summary>
        /// clearance.json -> dungeon id -> measured clearance. EVERY failure here is NON-FATAL and ends with
        /// fewer rows, never with a run refused: a dungeon that reaches the fit filter with no row is treated
        /// as having no height constraint at all, so a missing, unreadable, unsupported-version or entirely
        /// malformed clearance.json degrades to exactly today's behaviour rather than to an empty dungeon.
        ///
        /// Two diagnostics are pure cross-checks against index.json and drop nothing:
        ///   - a clearance row whose id is not an index.json dungeon (a stale row, or a typo), and
        ///   - a row whose landblock disagrees with the index entry's (the two files describe different
        ///     geometry, so at least one of them was measured against the wrong map).
        ///
        /// A row with an empty id, or a duplicate id, IS dropped - it cannot be keyed, and a duplicate would
        /// otherwise silently pick a winner.
        /// </summary>
        private static Dictionary<string, DungeonClearanceEntryDef> ParseClearance(string clearanceJson,
            Dictionary<string, DungeonEntryDef> dungeons, List<string> diagnostics)
        {
            var clearance = new Dictionary<string, DungeonClearanceEntryDef>();

            // Missing file / empty text is NOT a diagnostic worth raising the way attunement.json's is: a
            // server with no clearance table is a supported configuration (the fit filter simply constrains
            // nothing), whereas an empty attunement table means the press has no ingredients.
            if (string.IsNullOrWhiteSpace(clearanceJson))
                return clearance;

            var file = Deserialize<DungeonClearanceFileDef>(clearanceJson, "clearance.json", diagnostics);

            if (file == null)
                return clearance;

            // Same TECH-DESIGN S9.4 rule the other four files follow: an unknown schema version is a
            // diagnostic and the file is treated as EMPTY, never half-read.
            if (!VersionSupported(file.Version, "clearance.json", diagnostics))
                return clearance;

            // System.Text.Json overwrites a "= new List<T>()" initialiser with null when the JSON explicitly
            // says "field": null, exactly as it does for index/bosses/modifiers above.
            file.Dungeons ??= new List<DungeonClearanceEntryDef>();

            foreach (var c in file.Dungeons)
            {
                if (c == null)
                    continue;

                c.Envelope ??= new List<DungeonClearanceEnvelopeDef>();

                if (string.IsNullOrEmpty(c.Id))
                { diagnostics.Add("clearance.json: clearance row with empty id"); continue; }

                if (clearance.ContainsKey(c.Id))
                { diagnostics.Add($"clearance.json: duplicate clearance row id '{c.Id}'"); continue; }

                if (dungeons.TryGetValue(c.Id, out var outdoorRow) && outdoorRow.IsOutdoor)
                { diagnostics.Add($"clearance.json: row '{c.Id}' names an outdoor site; outdoor sites carry no clearance row; skipped"); continue; }

                if (!dungeons.TryGetValue(c.Id, out var indexed))
                {
                    diagnostics.Add($"clearance.json: row '{c.Id}' names no dungeon in index.json; it constrains nothing");
                }
                else if (TryParseLandblockHex(c.LandblockHex, out var lb) && lb != indexed.Landblock)
                {
                    diagnostics.Add($"clearance.json: row '{c.Id}' landblock {c.LandblockHex} disagrees with index.json's 0x{indexed.Landblock:X4}; " +
                                    "one of the two was measured against the wrong map");
                }

                clearance[c.Id] = c;
            }

            return clearance;
        }

        /// <summary>Largest lever count a puzzle site may declare.</summary>
        internal const int PuzzleMaxN = 5;

        /// <summary>Allowed gate-model scale band (the model is a stock door or barrier, not a custom mesh).</summary>
        internal const float PuzzleScaleMin = 0.8f;
        internal const float PuzzleScaleMax = 1.25f;

        /// <summary>
        /// puzzle-gates.json -> dungeon id -> validated sites. Fail-open exactly like <see cref="ParseClearance"/>:
        /// a missing file, malformed JSON, an unsupported version or a malformed entry costs sites, never the
        /// store, and nothing here throws.
        ///
        /// Granularity: an unknown dungeon id drops all of that dungeon's sites with ONE diagnostic; any other
        /// failure drops only the offending site and names it. Both are logged to <paramref name="diagnostics"/>.
        ///
        /// Takes the dungeon dictionary so a reward site can be checked against the dungeon's bossAnchor.
        /// </summary>
        internal static Dictionary<string, IReadOnlyList<PuzzleSiteDef>> ParsePuzzleSites(string json,
            IReadOnlyDictionary<string, DungeonEntryDef> dungeons, List<string> diagnostics)
        {
            var result = new Dictionary<string, IReadOnlyList<PuzzleSiteDef>>();

            if (string.IsNullOrWhiteSpace(json))
                return result;

            var file = Deserialize<PuzzleGatesFileDef>(json, "puzzle-gates.json", diagnostics);

            if (file == null)
                return result;

            if (!VersionSupported(file.Version, "puzzle-gates.json", diagnostics))
                return result;

            if (file.Dungeons == null)
                return result;

            foreach (var kv in file.Dungeons)
            {
                var dungeonId = kv.Key;

                if (!dungeons.TryGetValue(dungeonId, out var dungeon))
                {
                    diagnostics.Add($"puzzle-gates.json: dungeon '{dungeonId}' is not in index.json; its sites are skipped");
                    continue;
                }

                if (dungeon.IsOutdoor)
                {
                    diagnostics.Add($"puzzle-gates.json: '{dungeonId}' names an outdoor site; outdoor sites carry no puzzle gates; its sites are skipped");
                    continue;
                }

                if (kv.Value.ValueKind != JsonValueKind.Object
                    || !kv.Value.TryGetProperty("sites", out var sitesElement)
                    || sitesElement.ValueKind != JsonValueKind.Array)
                {
                    diagnostics.Add($"puzzle-gates.json: dungeon '{dungeonId}' has no sites array; skipped");
                    continue;
                }

                var sites = new List<PuzzleSiteDef>();
                var seenIds = new HashSet<string>();
                var index = 0;

                foreach (var element in sitesElement.EnumerateArray())
                {
                    // A malformed site is still named by its id when the id is readable, so the author can find it.
                    var label = element.ValueKind == JsonValueKind.Object
                        && element.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                        ? $"dungeon '{dungeonId}' site '{idElement.GetString()}'"
                        : $"dungeon '{dungeonId}' site #{index}";
                    index++;

                    PuzzleSiteDef site;

                    try
                    {
                        site = element.Deserialize<PuzzleSiteDef>(JsonOptions);
                    }
                    catch (JsonException ex)
                    {
                        diagnostics.Add($"puzzle-gates.json: {label} is malformed - {ex.Message}; skipped");
                        continue;
                    }

                    if (site == null)
                    {
                        diagnostics.Add($"puzzle-gates.json: {label} is null; skipped");
                        continue;
                    }

                    if (!string.IsNullOrEmpty(site.Id))
                        label = $"dungeon '{dungeonId}' site '{site.Id}'";

                    var problem = ValidatePuzzleSite(site, dungeon);

                    if (problem == null && !seenIds.Add(site.Id))
                        problem = "duplicate site id";

                    if (problem != null)
                    {
                        diagnostics.Add($"puzzle-gates.json: {label}: {problem}; skipped");
                        continue;
                    }

                    sites.Add(site);
                }

                if (sites.Count > 0)
                    result[dungeonId] = sites;
            }

            return result;
        }

        /// <summary>
        /// One site's rules. Returns the first problem found, or null when the site is valid - in which case
        /// the parsed fields (Kind, Types, cells, GateModel.Kind, ResidentGuid) have been filled in.
        /// <para/>
        /// A REWARD site closes no doorway: its gate is the server's focal stand-in (ThreadPuzzlePass.ModelFor), so
        /// "doorway" and "gateModel" are not required for it and are IGNORED ENTIRELY when present - never
        /// validated, never logged, and cleared to null so nothing downstream can read a placeholder. They stay
        /// required for a gate site.
        /// </summary>
        internal static string ValidatePuzzleSite(PuzzleSiteDef site, DungeonEntryDef dungeon)
        {
            if (string.IsNullOrWhiteSpace(site.Id))
                return "empty id";

            switch ((site.KindName ?? "").Trim().ToLowerInvariant())
            {
                case "gate": site.Kind = PuzzleSiteKind.Gate; break;
                case "reward": site.Kind = PuzzleSiteKind.Reward; break;
                default: return $"kind '{site.KindName}' must be gate|reward";
            }

            if (site.Kind == PuzzleSiteKind.Reward && dungeon.BossAnchor == null)
                return "reward site in a dungeon with no bossAnchor";

            if (site.Anchor == null || !TryParseCellHex(site.Anchor.CellHex, out var anchorCell))
                return $"anchor cell '{site.Anchor?.CellHex}' is not a hex cell";
            site.Anchor.Cell = anchorCell;

            var isGate = site.Kind == PuzzleSiteKind.Gate;

            if (isGate && site.Doorway == null)
                return "no doorway";

            if (!isGate)
            {
                site.Doorway = null;
                site.GateModel = null;
            }

            if (site.TypeNames == null || site.TypeNames.Count == 0)
                return "types is empty";

            site.Types = new List<PuzzleGateType>();

            foreach (var name in site.TypeNames)
            {
                if (!PuzzleGateOptions.TryParseType(name, out var type))
                    return $"unknown puzzle type '{name}'";

                if (!site.Types.Contains(type))
                    site.Types.Add(type);
            }

            if (site.MaxN < 1 || site.MaxN > PuzzleMaxN)
                return $"maxN {site.MaxN} must be 1-{PuzzleMaxN}";

            var model = site.GateModel;

            if (isGate)
            {
                if (model == null)
                    return "no gateModel";

                switch ((model.KindName ?? "").Trim().ToLowerInvariant())
                {
                    case "door": model.Kind = PuzzleGateModelKind.Door; break;
                    case "barrier": model.Kind = PuzzleGateModelKind.Barrier; break;
                    case "resident": model.Kind = PuzzleGateModelKind.Resident; break;
                    default: return $"gateModel.kind '{model.KindName}' must be door|barrier|resident";
                }

                if (model.Kind == PuzzleGateModelKind.Resident)
                {
                    if (!TryParseCellHex(model.ResidentGuidHex, out var guid) || guid == 0)
                        return $"gateModel.residentGuid '{model.ResidentGuidHex}' is not a hex guid";
                    model.ResidentGuid = guid;
                }
                else
                {
                    if (model.Wcid == 0)
                        return "gateModel.wcid must be > 0";

                    if (!(model.Scale >= PuzzleScaleMin && model.Scale <= PuzzleScaleMax))
                        return $"gateModel.scale {model.Scale.ToString(CultureInfo.InvariantCulture)} must be in [{PuzzleScaleMin.ToString(CultureInfo.InvariantCulture)}, {PuzzleScaleMax.ToString(CultureInfo.InvariantCulture)}]";

                    if (model.Kind == PuzzleGateModelKind.Barrier && model.Panels < 1)
                        return "gateModel.panels must be >= 1 for a barrier";
                }
            }

            var layoutDef = site.LayoutDef;
            site.Layout = layoutDef == null
                ? PuzzleLayoutParams.Default
                : new PuzzleLayoutParams
                {
                    GateDistance = layoutDef.GateDistance ?? PuzzleGateTunables.GateDistance,
                    LightHeight = layoutDef.LightHeight ?? PuzzleGateTunables.SigilLightHeight,
                    IndicatorHeight = layoutDef.IndicatorHeight ?? PuzzleGateTunables.IndicatorHeight,
                    HubHeight = layoutDef.HubHeight ?? PuzzleGateTunables.HubHeight,
                };

            if (!site.Layout.TryValidate(out var layoutError))
            {
                site.Layout = PuzzleLayoutParams.Default;
                return layoutError;
            }

            site.ShuffleSpots ??= new List<PuzzleSitePointDef>();

            if (site.Types.Contains(PuzzleGateType.Shuffle))
            {
                if (site.ShuffleSpots.Count < 2)
                    return "shuffle listed but fewer than 2 shuffleSpots";

                foreach (var spot in site.ShuffleSpots)
                {
                    if (spot == null || !TryParseCellHex(spot.CellHex, out var spotCell))
                        return $"shuffle spot cell '{spot?.CellHex}' is not a hex cell";
                    spot.Cell = spotCell;
                }
            }

            return null;
        }

        /// <summary>Parses "0x0150018A" or "0150018A" (hex, optional 0x prefix) into a uint.</summary>
        internal static bool TryParseCellHex(string hex, out uint value)
        {
            value = 0;

            if (string.IsNullOrWhiteSpace(hex))
                return false;

            var s = hex.Trim();

            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(2);

            return uint.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        }
        /// <summary>
        /// Lint rules 1-23 and 25-27 for attunement.json (PHASE-2-IMPLEMENTATION-PLAN.md task D2). Every failure is a
        /// Diagnostics line; an invalid entry is dropped and never half-loaded, mirroring the modifier loop above.
        ///
        /// Rules 19-22 arrived with press v2 (owner ruling, 2026-09-07): 19 the band edges, 20 the op scope,
        /// 21 set_difficulty's entry count, and 22 the type's load limit against the press board's slot count.
        /// 22 is the one rule that CORRECTS rather than drops, and says why at its own site.
        ///
        /// Rule 23 arrived with powder aiming (owner ruling, 2026-09-07): only a powder may reach a salvage
        /// affinity. See its own site for why the invariant needed writing down rather than assuming.
        ///
        /// Rule 24 is NOT an attunement.json rule and is not applied here: it polices modifiers.json's
        /// drawWeight and lives in the modifier loop in <see cref="Parse"/>. The number is taken out of the
        /// same sequence anyway so no two rules ever share one, since the rule numbers are cited by test
        /// method names.
        ///
        /// Rules 25-27 arrived with Encounter Lures and police the "lure" component type, which sits off the
        /// nine-slot board: 25 a lure carries exactly one op and it is "lure", 26 no other type carries a
        /// "lure" op, 27 the lure op's kind is absent (Wayward) or lureable, and a taut lure names a kind.
        /// Each drops the ENTRY. (The Lures plan called them 24-26; 24 was already modifiers.json's.)
        ///
        /// Three rules were RETIRED with the instability mechanic (owner ruling, 2026-09-07) and their numbers
        /// are deliberately left unfilled rather than renumbering the survivors, because the rule numbers are
        /// cited in the plan doc and in AttunementStoreTests' method names: rule 9 (component instability in
        /// -100..100), rule 17 (a wild op that is forbidden or carries a modifier arg) and rule 18 (the wild
        /// list is empty after filtering). The fields those rules policed no longer exist on the def types, so
        /// a file still carrying them is simply not read.
        /// </summary>
        private static AttunementDef ParseAttunement(string attunementJson, IReadOnlyDictionary<string, ModifierDef> modifiers, List<string> diagnostics)
        {
            // Rule 2: missing file / empty text -> "attunement.json: empty" and an empty AttunementDef. Not
            // fatal - the press then refuses everything.
            if (string.IsNullOrWhiteSpace(attunementJson))
            {
                diagnostics.Add("attunement.json: empty");
                return AttunementDef.Empty;
            }

            var file = Deserialize<AttunementFileDef>(attunementJson, "attunement.json", diagnostics);
            if (file == null)
                return AttunementDef.Empty;

            // Rule 1: version != SupportedVersion -> whole file ignored.
            if (!VersionSupported(file.Version, "attunement.json", diagnostics))
                return AttunementDef.Empty;

            file.Colors ??= new List<ColorMapDef>();
            file.Components ??= new List<ComponentDef>();

            // The six press v2 slot types (owner ruling, 2026-09-07). "glyph", "ink" and "quill" retired with
            // that ruling; a file still carrying one now trips rule 5 and the component is dropped loudly.
            //
            // BoardSlotCounts, not SlotCounts: it adds the off-board "lure" type (Encounter Lures).
            var validTypes = new HashSet<string>(RawFragmentRules.BoardSlotCounts.Keys);
            var components = new Dictionary<uint, ComponentDef>();
            var typeLimits = new Dictionary<string, (int Limit, uint Wcid)>();

            foreach (var c in file.Components)
            {
                c.Ops ??= new List<OpDef>();

                // The ops AS AUTHORED, before rules 14 and 23 filter any out: rules 25-26 judge what the file
                // says, so a lure op hidden behind a zero weight is still caught.
                var authoredOps = c.Ops;

                // Rule 3.
                if (c.Wcid == 0)
                { diagnostics.Add("attunement.json: component with wcid 0"); continue; }

                // Rule 4: duplicate wcid -> drop the later entry.
                if (components.ContainsKey(c.Wcid))
                { diagnostics.Add($"attunement.json: duplicate component wcid {c.Wcid}"); continue; }

                // Rule 5.
                if (string.IsNullOrEmpty(c.Type) || !validTypes.Contains(c.Type))
                { diagnostics.Add($"attunement.json: component {c.Wcid} has unknown type '{c.Type}'"); continue; }

                // Rule 6: the Pressed: line needs it.
                if (string.IsNullOrWhiteSpace(c.Name))
                { diagnostics.Add($"attunement.json: component {c.Wcid} has no name"); continue; }

                // Rule 7.
                if (c.Dose < 1)
                { diagnostics.Add($"attunement.json: component {c.Wcid} dose must be >= 1"); continue; }

                // Rule 8. The upper bound is DungeonGemSpec.MaxDoses: a type limit above it would let
                // RawFragmentRules.Load build a load entry that Serialize writes and TryParse then refuses.
                if (c.Limit < 1)
                { diagnostics.Add($"attunement.json: component {c.Wcid} limit must be >= 1"); continue; }

                if (c.Limit > DungeonGemSpec.MaxDoses)
                { diagnostics.Add($"attunement.json: component {c.Wcid} limit must be <= {DungeonGemSpec.MaxDoses}"); continue; }

                // Rule 9 retired: see the method summary.

                // Rule 10.
                if (c.Ops.Count == 0)
                { diagnostics.Add($"attunement.json: component {c.Wcid} has no ops"); continue; }

                var validOps = new List<OpDef>();
                var dropEntry = false;

                foreach (var op in c.Ops)
                {
                    // Rule 11: an op whose "op" is not known drops the ENTRY, not just the op - a
                    // half-applied component is worse than a refused one.
                    if (string.IsNullOrEmpty(op.Op) || !AttunementOps.Known.Contains(op.Op))
                    { diagnostics.Add($"attunement.json: component {c.Wcid} has unknown op '{op.Op}'"); dropEntry = true; break; }

                    // Rule 12.
                    if (AttunementOps.RequireModifierArg.Contains(op.Op) && string.IsNullOrEmpty(op.Modifier))
                    { diagnostics.Add($"attunement.json: component {c.Wcid} op '{op.Op}' requires a modifier"); dropEntry = true; break; }

                    // Rule 13.
                    if (!string.IsNullOrEmpty(op.Modifier) && !modifiers.ContainsKey(op.Modifier))
                    { diagnostics.Add($"attunement.json: component {c.Wcid} op '{op.Op}' names unknown modifier '{op.Modifier}'"); dropEntry = true; break; }

                    // Rule 19 (press v2): a band edge outside [0, 1], or NaN, or an inverted pair. Bands are
                    // FRACTIONS of the modifier's range, so a value of "25" meaning a magnitude is the
                    // expected authoring mistake and it must be loud - the roll would otherwise clamp to the
                    // modifier's maximum and the component would silently be the strongest in the file.
                    if (double.IsNaN(op.BandMin) || double.IsNaN(op.BandMax)
                        || op.BandMin < 0.0 || op.BandMin > 1.0 || op.BandMax < 0.0 || op.BandMax > 1.0
                        || op.BandMin > op.BandMax)
                    {
                        diagnostics.Add($"attunement.json: component {c.Wcid} op '{op.Op}' band [{op.BandMin}, {op.BandMax}] must be two fractions in [0, 1] with bandMin <= bandMax");
                        dropEntry = true;
                        break;
                    }

                    // Rule 20 (press v2): an unknown scope would silently read as "any" and let a component
                    // reach modifiers its design never intended.
                    if (!string.IsNullOrEmpty(op.Scope) && !AttunementScopes.Known.Contains(op.Scope))
                    { diagnostics.Add($"attunement.json: component {c.Wcid} op '{op.Op}' has unknown scope '{op.Scope}'"); dropEntry = true; break; }

                    // Rule 21 (press v2): set_difficulty's entry count, when it carries one, has to be a
                    // count the gem can actually hold. 0 is legal and means "leave the entry count alone".
                    if (op.Entries < 0 || op.Entries > RawFragmentRules.MaxEntries)
                    { diagnostics.Add($"attunement.json: component {c.Wcid} op '{op.Op}' entries {op.Entries} must be 0..{RawFragmentRules.MaxEntries}"); dropEntry = true; break; }

                    // Rule 23 (powder aiming, owner ruling 2026-09-07): ONLY A POWDER MAY REACH A SALVAGE
                    // AFFINITY. This encodes what the slot board already means - the powder slot IS the
                    // salvage slot, with its own budget (RawFragmentRules.Budget.Salvage) - as a content rule
                    // rather than as a convention nobody checks.
                    //
                    // It exists because the naming exception and the load limit key on DIFFERENT things, and
                    // that gap was real (caught in review, 2026-09-07). CanLoad refuses a second powder by
                    // component TYPE, while DungeonModifierCategories.IsNameable keys on the modifier's
                    // effect KIND, so a taper row pointing at affinity_iron would have loaded happily beside
                    // a powder and produced two named affinities on a board with one salvage budget.
                    //
                    // BOTH routes to an affinity are covered, or the rule would not be worth having: naming
                    // one outright, and drawing one through the salvage scope. Drops the OP rather than the
                    // entry, matching rule 14's op half - the rest of the component is still coherent, and a
                    // component left with no ops is then caught by rule 14's entry half.
                    var reachesAffinity =
                        (!string.IsNullOrEmpty(op.Modifier) && modifiers.TryGetValue(op.Modifier, out var opMod)
                            && DungeonModifierCategories.IsSalvageAffinity(opMod))
                            ? $"modifier '{op.Modifier}'"
                            : op.Scope == AttunementScopes.Salvage ? "scope 'salvage'" : null;

                    if (reachesAffinity != null && c.Type != RawFragmentRules.PowderType)
                    {
                        diagnostics.Add($"attunement.json: component {c.Wcid} op '{op.Op}' reaches a salvage affinity ({reachesAffinity}) but its type is '{c.Type}', not '{RawFragmentRules.PowderType}'; the powder slot is the salvage slot");
                        continue;
                    }

                    // Rule 14 (op half): a non-positive weight drops the OP, not the entry.
                    if (op.Weight <= 0)
                    { diagnostics.Add($"attunement.json: component {c.Wcid} op '{op.Op}' has weight <= 0"); continue; }

                    validOps.Add(op);
                }

                if (dropEntry)
                    continue;

                // Rule 14 (entry half): if every op is filtered out, drop the entry.
                if (validOps.Count == 0)
                { diagnostics.Add($"attunement.json: component {c.Wcid} has no ops left after filtering"); continue; }

                // Rule 25 (Encounter Lures): a lure component carries exactly one op, and that op is "lure".
                // The press never draws a lure's op - ResolveLure copies it - so a second op would be dead
                // data, and a non-lure op would make an off-board component that does nothing.
                if (c.Type == RawFragmentRules.LureType
                    && (authoredOps.Count != 1 || authoredOps[0]?.Op != AttunementOps.Lure))
                { diagnostics.Add($"attunement.json: component {c.Wcid} is a '{RawFragmentRules.LureType}' component and must carry exactly one op, and it must be '{AttunementOps.Lure}'"); continue; }

                // Rule 26 (Encounter Lures): an op "lure" on any other type. The board would draw it like any
                // other op and Apply has no case for it, so it would silently do nothing.
                if (c.Type != RawFragmentRules.LureType && authoredOps.Any(o => o?.Op == AttunementOps.Lure))
                { diagnostics.Add($"attunement.json: component {c.Wcid} of type '{c.Type}' carries op '{AttunementOps.Lure}'; only a '{RawFragmentRules.LureType}' component may"); continue; }

                // Rule 27 (Encounter Lures): the kind is absent (a Wayward Lure) or exactly one of
                // ThreadEncounterLure.LureableKinds - so "any" (the spec spelling), "peddler", a miscased kind
                // and the empty string are all refused - and a taut lure names a kind. Checked here so
                // ResolveLure can never be handed a value LureTag's constructor would throw on.
                if (c.Type == RawFragmentRules.LureType)
                {
                    var lureOp = validOps[0];

                    if (lureOp.Kind != null && !ThreadEncounterLure.IsLureable(lureOp.Kind))
                    { diagnostics.Add($"attunement.json: component {c.Wcid} lure kind '{lureOp.Kind}' must be absent (Wayward) or one of {string.Join(", ", ThreadEncounterLure.LureableKinds)}"); continue; }

                    if (lureOp.Taut && lureOp.Kind == null)
                    { diagnostics.Add($"attunement.json: component {c.Wcid} is a taut lure with no kind; a taut lure must name one"); continue; }
                }

                c.Ops = validOps;

                // Rule 16: two entries of the same type with a different limit - diagnostic naming both
                // wcids; the FIRST entry's limit wins.
                if (typeLimits.TryGetValue(c.Type, out var seen))
                {
                    if (seen.Limit != c.Limit)
                    {
                        diagnostics.Add($"attunement.json: component {c.Wcid} limit {c.Limit} disagrees with component {seen.Wcid} limit {seen.Limit} for type '{c.Type}'; using {seen.Limit}");
                        c.Limit = seen.Limit;
                    }
                }
                else
                {
                    typeLimits[c.Type] = (c.Limit, c.Wcid);
                }

                // Rule 22 (press v2): a type's load limit IS its slot count. Diagnostic and CORRECTED rather
                // than dropped, because either direction of mismatch is a silent gameplay bug rather than an
                // unusable component: a limit above the slot count lets a player load doses that no slot
                // will ever resolve, and one below it stops them filling a slot the board offers. Ordered
                // after rule 16 on purpose, so a genuine authoring disagreement between two entries of the
                // same type is still reported on its own terms before this corrects the survivor.
                var slots = RawFragmentRules.BoardSlotCounts[c.Type];

                if (c.Limit != slots)
                {
                    diagnostics.Add($"attunement.json: component {c.Wcid} limit {c.Limit} does not match the {slots} '{c.Type}' slot(s) on the press board; using {slots}");
                    c.Limit = slots;
                }

                components[c.Wcid] = c;
            }

            var colorModifier = new Dictionary<string, string>();
            foreach (var row in file.Colors)
            {
                // Rule 15: a colour whose modifier is non-null and unknown - diagnostic, colour dropped.
                if (!string.IsNullOrEmpty(row.Modifier) && !modifiers.ContainsKey(row.Modifier))
                { diagnostics.Add($"attunement.json: colour '{row.Color}' names unknown modifier '{row.Modifier}'"); continue; }

                if (!string.IsNullOrEmpty(row.Modifier))
                    colorModifier[row.Color] = row.Modifier;
            }

            // Rules 17 and 18 retired with the wild list: see the method summary.

            return new AttunementDef(components, colorModifier);
        }

        /// <summary>The only schema version this build reads (TECH-DESIGN S9.4).</summary>
        public const int SupportedVersion = 1;

        /// <summary>
        /// True when <paramref name="value"/> names a real, usable MaterialType.
        ///
        /// Zero is rejected explicitly: MaterialType.Unknown IS a defined member, so Enum.IsDefined alone
        /// would wave an unset field straight through, and an item stamped Unknown appraises as nothing and
        /// salvages into nothing.
        ///
        /// The range check in front is not redundant. MaterialType's underlying type is UINT, and the
        /// non-generic Enum.IsDefined THROWS ArgumentException when handed a boxed value of any other type -
        /// hence the explicit (uint) cast rather than passing the int through.
        /// </summary>
        internal static bool IsSalvageMaterial(int value)
        {
            if (value <= 0 || value > (int)MaterialType.Teak)
                return false;

            return Enum.IsDefined(typeof(MaterialType), (uint)value);
        }

        /// <summary>The outdoor id rule: lowercase [a-z0-9_]+, "ow_" prefix, at most 16 characters (the analytics dungeon_id column is VARCHAR(16)).</summary>
        public const int MaxOutdoorIdLength = 16;

        /// <summary>Test seam: invoked with the site id at the start of <see cref="ParseOutdoorSite"/>, so a test can make it throw and reach the wrapper's catch path. Null in production.</summary>
        internal static Action<string> OutdoorParseHook;
        public const string OutdoorIdPrefix = "ow_";
        public const double MinExitGapM = 5.0;
        public const double MaxExitGapM = 10.0;

        /// <summary>Slack on the exit-not-further-out check, so a sideways exit hand-written at 3 decimals still loads.</summary>
        public const double ExitRadialToleranceM = 0.25;

        /// <summary>The walk-in exit portal wcid; outdoor runs place exactly one CLICK-ONLY exit (1003604), so an outdoor row may not name this.</summary>
        public const uint WalkInExitPortalWcid = 1003601;

        internal static bool IsValidOutdoorId(string id, out string problem)
        {
            problem = null;
            if (!DungeonGemSpec.IsIdent(id)) problem = "must be lowercase [a-z0-9_]+";
            else if (!id.StartsWith(OutdoorIdPrefix, StringComparison.Ordinal)) problem = $"must start with '{OutdoorIdPrefix}'";
            else if (id.Length > MaxOutdoorIdLength) problem = $"is {id.Length} characters; the limit is {MaxOutdoorIdLength}";
            return problem == null;
        }

        /// <summary>Wraps <see cref="ParseOutdoorSite"/> so a throw becomes a diagnostic and a dropped site.</summary>
        internal static bool ParseOutdoorSiteSafe(DungeonEntryDef d, IDictionary<string, string> files, double warningBandM, double dropMinInsideM,
            double containmentMarginM, Dictionary<string, DungeonEntryDef> dungeons, List<string> diagnostics)
        {
            // The loader's contract is a diagnostic and a dropped site, never a throw: a null nested object in a
            // hand-edited file must not take the whole store (and server start) down.
            try
            {
                return ParseOutdoorSite(d, files, warningBandM, dropMinInsideM, containmentMarginM, dungeons, diagnostics);
            }
            catch (Exception ex)
            {
                diagnostics.Add($"outdoor/{d.Id}.json: malformed - {ex.GetType().Name}: {ex.Message}; site dropped");
                return false;
            }
        }

        /// <summary>
        /// Open World Threads (WP3a hardening): true when every footprint landblock is reachable from the first one through
        /// 8-neighbour steps (dx and dy each at most 1) that stay inside the footprint. A footprint in two pieces would
        /// put a bare buffer or unrelated landblock between run landblocks, which the run's lifecycle never covers. An
        /// empty or single-landblock footprint is connected. Pure.
        /// </summary>
        internal static bool IsEightConnected(IReadOnlyList<ushort> footprint)
        {
            if (footprint == null || footprint.Count <= 1)
                return true;

            var all = new HashSet<ushort>(footprint);
            var seen = new HashSet<ushort> { footprint[0] };
            var queue = new Queue<ushort>();
            queue.Enqueue(footprint[0]);

            while (queue.Count > 0)
            {
                var lb = queue.Dequeue();
                int x = lb >> 8, y = lb & 0xFF;

                foreach (var other in all)
                {
                    if (seen.Contains(other))
                        continue;

                    if (Math.Abs((other >> 8) - x) <= 1 && Math.Abs((other & 0xFF) - y) <= 1)
                    {
                        seen.Add(other);
                        queue.Enqueue(other);
                    }
                }
            }

            return seen.Count == all.Count;
        }

        /// <summary>
        /// Validates one kind="outdoor" index row against outdoor/&lt;id&gt;.json and, on success, merges the file
        /// into <paramref name="d"/> (Landblock, Entry, Points, BossAnchor, Outdoor). Returns false after adding
        /// ONE diagnostic naming the first failed lint; the caller then drops the row, never half-loading it.
        /// The lints are listed in Content/dungeons/dynamic/outdoor/README.md.
        /// </summary>
        internal static bool ParseOutdoorSite(DungeonEntryDef d, IDictionary<string, string> files, double warningBandM, double dropMinInsideM,
            double containmentMarginM, Dictionary<string, DungeonEntryDef> dungeons, List<string> diagnostics)
        {
            OutdoorParseHook?.Invoke(d.Id);
            var id = d.Id;
            if (!IsValidOutdoorId(id, out var idProblem))
            { diagnostics.Add($"index.json: outdoor site id '{id}' {idProblem}"); return false; }

            var label = $"outdoor/{id}.json";
            if (!files.TryGetValue(id, out var text))
            { diagnostics.Add($"index.json: outdoor site '{id}' has no site file {label}"); return false; }

            var f = Deserialize<OutdoorSiteFileDef>(text, label, diagnostics);
            if (f == null) return false;
            if (!VersionSupported(f.Version, label, diagnostics)) return false;
            if (f.Id != id)
            { diagnostics.Add($"{label}: id '{f.Id}' does not match the index row '{id}'"); return false; }

            // ---- footprint and primary ----
            if (!TryParseLandblockHex(f.PrimaryHex, out var primary))
            { diagnostics.Add($"{label}: primary '{f.PrimaryHex}' is not a landblock"); return false; }
            f.Footprint ??= new List<string>();
            var footprint = new List<ushort>();
            foreach (var hex in f.Footprint)
            {
                if (!TryParseLandblockHex(hex, out var fl))
                { diagnostics.Add($"{label}: footprint entry '{hex}' is not a landblock"); return false; }
                if (footprint.Contains(fl))
                { diagnostics.Add($"{label}: duplicate footprint landblock 0x{fl:X4}"); return false; }
                footprint.Add(fl);
            }
            if (!footprint.Contains(primary))
            { diagnostics.Add($"{label}: primary 0x{primary:X4} is not in the footprint"); return false; }
            if (!IsEightConnected(footprint))
            { diagnostics.Add($"{label}: the footprint is not 8-connected (every landblock must touch another one, edge or corner, so the group is one piece)"); return false; }

            if (!string.IsNullOrEmpty(d.LandblockHex))
            {
                if (!TryParseLandblockHex(d.LandblockHex, out var indexLb) || indexLb != primary)
                { diagnostics.Add($"index.json: outdoor site '{id}' landblock '{d.LandblockHex}' disagrees with {label} primary 0x{primary:X4}"); return false; }
            }

            // ---- circle ----
            var circle = f.Circle;
            if (circle == null || !TryParseLandblockHex(circle.LandblockHex, out var circleLb))
            { diagnostics.Add($"{label}: circle is missing or its landblock is not a landblock"); return false; }
            circle.Landblock = circleLb;
            if (!(circle.Radius > 0) || double.IsInfinity(circle.Radius) || double.IsNaN(circle.X) || double.IsNaN(circle.Y))
            { diagnostics.Add($"{label}: circle radius must be a finite number > 0"); return false; }
            foreach (var tile in OutdoorSiteGeometry.BoundingBoxLandblocks(circle))
                if (tile < 0 || !footprint.Contains((ushort)tile))
                {
                    diagnostics.Add($"{label}: the circle's bounding box is not inside the footprint (tile {(tile < 0 ? "off the landblock grid" : "0x" + tile.ToString("X4"))} is not listed)");
                    return false;
                }

            // ---- entry, exit, boss anchor, points: positions and landblocks ----
            if (!OutdoorSiteGeometry.TryParsePositionText(f.Entry, out var entryCell, out var ex, out var ey, out _))
            { diagnostics.Add($"{label}: entry '{f.Entry}' is not '0xLLLLCCCC x y z ...'"); return false; }
            if (!OutdoorSiteGeometry.TryParsePositionText(f.Exit, out var exitCell, out var exitX, out var exitY, out _))
            { diagnostics.Add($"{label}: exit '{f.Exit}' is not '0xLLLLCCCC x y z ...'"); return false; }
            if (f.BossAnchor == null)
            { diagnostics.Add($"{label}: no bossAnchor"); return false; }
            f.Points ??= new List<DungeonSpawnPointDef>();
            if (f.Points.Count == 0)
            { diagnostics.Add($"{label}: no points"); return false; }
            if (f.Points.Any(p => p == null))
            { diagnostics.Add($"{label}: points contains a null entry"); return false; }

            if (!footprint.Contains((ushort)(entryCell >> 16)))
            { diagnostics.Add($"{label}: the entry is outside the footprint landblocks"); return false; }
            if (!footprint.Contains((ushort)(exitCell >> 16)))
            { diagnostics.Add($"{label}: the exit is outside the footprint landblocks"); return false; }
            if (!footprint.Contains((ushort)(f.BossAnchor.Cell >> 16)))
            { diagnostics.Add($"{label}: the boss anchor is outside the footprint landblocks"); return false; }
            if (f.Points.Any(p => !footprint.Contains((ushort)(p.Cell >> 16))))
            { diagnostics.Add($"{label}: a point is outside the footprint landblocks"); return false; }

            if ((ushort)(entryCell >> 16) != primary)
            { diagnostics.Add($"{label}: primary 0x{primary:X4} is not the entry's landblock 0x{entryCell >> 16:X4}"); return false; }

            // ---- warning band ----
            // ALL circle distances here are HORIZONTAL (global XY from the centre); z never enters.
            var entryPos = new OutdoorPos((ushort)(entryCell >> 16), ex, ey);
            var entryEdge = OutdoorSiteGeometry.DistanceToEdge(circle, entryPos);
            if (entryEdge < dropMinInsideM)
            {
                diagnostics.Add($"{label}: the entry is {entryEdge.ToString("0.##", CultureInfo.InvariantCulture)} m inside the circle; it must be at least {dropMinInsideM.ToString("0.##", CultureInfo.InvariantCulture)} m (drop_min_inside_m)");
                return false;
            }

            // The exit portal sits 5-10 m from the drop and never further out than it (R5).
            var exitPos = new OutdoorPos((ushort)(exitCell >> 16), exitX, exitY);
            var exitGap = OutdoorSiteGeometry.HorizontalDistance(entryPos, exitPos);
            if (exitGap < MinExitGapM || exitGap > MaxExitGapM)
            {
                diagnostics.Add($"{label}: the exit is {exitGap.ToString("0.##", CultureInfo.InvariantCulture)} m from the entry; it must be {MinExitGapM}-{MaxExitGapM} m");
                return false;
            }
            if (OutdoorSiteGeometry.DistanceToEdge(circle, exitPos) < entryEdge - ExitRadialToleranceM)
            {
                diagnostics.Add($"{label}: the exit is further from the circle centre than the entry (beyond the {ExitRadialToleranceM} m tolerance); it must be level with or toward the centre");
                return false;
            }
            // The boss anchor is exempt from the warning band but must still be inside the circle by the containment margin.
            var bossEdge = OutdoorSiteGeometry.DistanceToEdge(circle, new OutdoorPos((ushort)(f.BossAnchor.Cell >> 16), f.BossAnchor.X, f.BossAnchor.Y));
            if (bossEdge < containmentMarginM)
            {
                diagnostics.Add($"{label}: the boss anchor is {bossEdge.ToString("0.##", CultureInfo.InvariantCulture)} m inside the circle; it must be at least the containment margin ({containmentMarginM.ToString("0.##", CultureInfo.InvariantCulture)} m)");
                return false;
            }

            for (var i = 0; i < f.Points.Count; i++)
            {
                var p = f.Points[i];
                if (p.Kind != "outdoor" && p.Kind != "interior")
                { diagnostics.Add($"{label}: point {i} kind '{p.Kind}' must be outdoor or interior"); return false; }
                var edge = OutdoorSiteGeometry.DistanceToEdge(circle, new OutdoorPos((ushort)(p.Cell >> 16), p.X, p.Y));
                if (edge < warningBandM)
                {
                    diagnostics.Add($"{label}: point {i} is {edge.ToString("0.##", CultureInfo.InvariantCulture)} m inside the circle; non-boss points must be at least the warning band ({warningBandM.ToString("0.##", CultureInfo.InvariantCulture)} m) inside");
                    return false;
                }
            }

            // ---- areas ----
            f.Include ??= new List<OutdoorAreaDef>();
            f.Exclude ??= new List<OutdoorAreaDef>();
            foreach (var (list, name) in new[] { (f.Include, "include"), (f.Exclude, "exclude") })
                for (var i = 0; i < list.Count; i++)
                {
                    var a = list[i];
                    var hasCircle = a?.Circle != null;
                    var hasPoly = a?.Polygon != null;
                    var ok = a != null && hasCircle != hasPoly
                        && (!hasCircle || (a.Circle.R > 0 && !double.IsInfinity(a.Circle.R)))
                        && (!hasPoly || (a.Polygon.Count >= 3 && a.Polygon.All(v => v != null && v.Count == 2)));
                    if (!ok)
                    { diagnostics.Add($"{label}: {name}[{i}] must be exactly one of a circle (r > 0) or a polygon (3+ [gx, gy] vertices)"); return false; }
                }

            // Every non-boss OUTDOOR point must be somewhere a creature may stand (include / exclude); the boss is exempt.
            // Interior points keep the circle and band checks above but skip this one: an exclude polygon drawn around
            // a building footprint must not drop that building's interior points.
            var shape = new OutdoorSiteDef { Circle = circle, Include = f.Include, Exclude = f.Exclude };
            for (var i = 0; i < f.Points.Count; i++)
            {
                var p = f.Points[i];
                if (p.Kind == "outdoor" && !OutdoorSiteGeometry.InIncludeExclude(shape, new OutdoorPos((ushort)(p.Cell >> 16), p.X, p.Y)))
                { diagnostics.Add($"{label}: point {i} is outside the include areas or inside an exclude area"); return false; }
            }

            // ---- index-row checks shared with dungeons ----
            if (d.ExitPortalWcid == 0)
            { diagnostics.Add($"index.json: outdoor site '{id}' has exitPortalWcid 0"); return false; }
            if (d.ExitPortalWcid == WalkInExitPortalWcid)
            { diagnostics.Add($"index.json: outdoor site '{id}' names the walk-in exit {WalkInExitPortalWcid}; outdoor runs use the click-only exit (1003604)"); return false; }
            if (dungeons.ContainsKey(id))
            { diagnostics.Add($"index.json: duplicate dungeon id '{id}'"); return false; }

            // Per-site level range (R3): the index row's own minLevel/maxLevel. An omitted field reads as 0, which
            // for an outdoor row means the 1-500 default rather than "never rolls". The run-ceiling diagnostic is a
            // dungeon-only check: a site may deliberately cap below it. An inverted range still reports.
            if (d.MinLevel <= 0) d.MinLevel = 1;
            if (d.MaxLevel <= 0) d.MaxLevel = DungeonGemSpec.MaxRunLevel;
            if (d.MinLevel > d.MaxLevel)
                diagnostics.Add($"index.json: dungeon '{id}' minLevel {d.MinLevel} exceeds maxLevel {d.MaxLevel}; no gem level can roll it");

            d.Landblock = primary;
            if (string.IsNullOrEmpty(d.LandblockHex)) d.LandblockHex = $"0x{primary:X4}";
            d.Entry = f.Entry;
            d.Points = f.Points;
            d.BossAnchor = f.BossAnchor;
            d.Outdoor = new OutdoorSiteDef
            {
                Primary = primary,
                Footprint = footprint,
                Circle = circle,
                Exit = f.Exit,
                Include = f.Include,
                Exclude = f.Exclude,
                InteriorBuildings = f.InteriorBuildings ?? new List<OutdoorInteriorBuildingDef>(),
                TargetPoints = f.TargetPoints,
                Seed = f.Seed,
            };
            return true;
        }

        private static bool VersionSupported(int version, string fileName, List<string> diagnostics)
        {
            if (version == SupportedVersion)
                return true;

            diagnostics.Add($"{fileName}: unsupported version {version} (this server reads version {SupportedVersion}); file ignored");
            return false;
        }

        private static T Deserialize<T>(string json, string fileName, List<string> diagnostics) where T : class
        {
            if (string.IsNullOrWhiteSpace(json)) { diagnostics.Add($"{fileName}: empty"); return null; }
            try { return JsonSerializer.Deserialize<T>(json, JsonOptions); }
            catch (JsonException ex) { diagnostics.Add($"{fileName}: {ex.Message}"); return null; }
        }

        /// <summary>
        /// Reads the folder. TECH-DESIGN S9 invariant 5: a diagnostic and an empty store, never a throw -
        /// Initialize() runs from Program.Main outside any try (Program.cs:434), so an unreadable file here
        /// would abort server startup for a feature that ships disabled, and /dd reload would rethrow the
        /// same. Modelled on WorldEventAxisStore.Load.
        /// </summary>
        public static ThreadDungeonStore Load(string folder)
        {
            var diagnostics = new List<string>();

            string ReadOrEmpty(string name)
            {
                var path = Path.Combine(folder, name);

                if (!File.Exists(path))
                    return "";

                try
                {
                    return File.ReadAllText(path);
                }
                catch (Exception ex)
                {
                    diagnostics.Add($"{name}: could not read - {ex.Message}");
                    return "";
                }
            }

            var byStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string[] files;

            try
            {
                files = Directory.GetFiles(folder, "0x*.json");
            }
            catch (Exception ex)
            {
                diagnostics.Add($"{folder}: could not enumerate - {ex.Message}");
                files = new string[0];
            }

            foreach (var path in files)
            {
                var stem = Path.GetFileNameWithoutExtension(path);

                if (byStem.ContainsKey(stem))
                {
                    diagnostics.Add($"{stem}.json: duplicate spawn file '{path}' ignored");
                    continue;
                }

                try
                {
                    byStem[stem] = File.ReadAllText(path);
                }
                catch (Exception ex)
                {
                    diagnostics.Add($"{stem}.json: could not read - {ex.Message}");
                }
            }

            return Parse(ReadOrEmpty("index.json"), ReadOrEmpty("bosses.json"), ReadOrEmpty("modifiers.json"), byStem, diagnostics,
                attunementJson: ReadOrEmpty("attunement.json"), clearanceJson: ReadOrEmpty("clearance.json"), puzzleGatesJson: ReadOrEmpty("puzzle-gates.json"),
                pinnaclesJson: ReadOrEmpty("pinnacles.json"), outdoorJsonById: ReadOutdoorFiles(folder, diagnostics),
                outdoorWarningBandM: ReadWarningBand(), outdoorDropMinInsideM: ReadDropMinInside(), outdoorContainmentMarginM: ReadContainmentMargin(),
                weakPointsJson: ReadOrEmpty("weak-points.json"), encountersJson: ReadOrEmpty(ThreadEncounterStore.FileName));
        }

        /// <summary>outdoor/*.json keyed by file stem (the site id). A missing outdoor folder is normal (no sites).</summary>
        private static Dictionary<string, string> ReadOutdoorFiles(string folder, List<string> diagnostics)
        {
            var byId = new Dictionary<string, string>(StringComparer.Ordinal);
            var dir = Path.Combine(folder, "outdoor");
            if (!Directory.Exists(dir)) return byId;

            string[] files;
            try { files = Directory.GetFiles(dir, "*.json"); }
            catch (Exception ex) { diagnostics.Add($"outdoor: could not enumerate - {ex.Message}"); return byId; }

            foreach (var path in files)
            {
                var stem = Path.GetFileNameWithoutExtension(path);
                try { byId[stem] = File.ReadAllText(path); }
                catch (Exception ex) { diagnostics.Add($"outdoor/{stem}.json: could not read - {ex.Message}"); }
            }
            return byId;
        }

        /// <summary>
        /// The live drop_min_inside_m tunable, or the default when PropertyManager is not available (unit tests
        /// that call Load on the shipped folder never initialise it). Only Load reads it; Parse takes it as a parameter.
        /// </summary>
        private static double ReadDropMinInside()
        {
            try
            {
                var v = OutdoorSiteTunables.DropMinInsideM;
                return v >= 0 && !double.IsNaN(v) && !double.IsInfinity(v) ? v : OutdoorSiteTunables.DefaultDropMinInsideM;
            }
            catch (Exception)
            {
                return OutdoorSiteTunables.DefaultDropMinInsideM;
            }
        }

        /// <summary>The live containment_margin_m tunable, with the same fallback as <see cref="ReadDropMinInside"/>.</summary>
        private static double ReadContainmentMargin()
        {
            try
            {
                var v = OutdoorSiteTunables.ContainmentMarginM;
                return v >= 0 && !double.IsNaN(v) && !double.IsInfinity(v) ? v : OutdoorSiteTunables.DefaultContainmentMarginM;
            }
            catch (Exception)
            {
                return OutdoorSiteTunables.DefaultContainmentMarginM;
            }
        }

        /// <summary>The live warning_band_m tunable, with the same fallback as <see cref="ReadDropMinInside"/>.</summary>
        private static double ReadWarningBand()
        {
            try
            {
                var band = OutdoorSiteTunables.WarningBandM;
                return band >= 0 && !double.IsNaN(band) && !double.IsInfinity(band) ? band : OutdoorSiteTunables.DefaultWarningBandM;
            }
            catch (Exception)
            {
                return OutdoorSiteTunables.DefaultWarningBandM;
            }
        }

        /// <summary>
        /// The wcid checks Parse cannot make, because Parse is pure and the world database is not up when it
        /// runs. Call once the world database is available; returns one diagnostic string per problem, for
        /// the caller to log at WARN (mirrors ThreadDungeonManager.ValidateBossWeenies).
        ///
        /// Two kinds, and they end differently. An attunement component whose wcid does not resolve is
        /// REPORTED and left in place - it is a press ingredient, and dropping it would silently change what a
        /// player's fragment can be pressed with. A salvage_affinity modifier whose base wcid does not resolve
        /// is reported AND DROPPED: it can only ever produce a null from WorldObjectFactory at the death path,
        /// so every kill under it would pay a modifier the gem advertised and the corpse never carried.
        ///
        /// CALL THIS BEFORE PUBLISHING THE STORE, never after. The drop mutates the dictionary behind
        /// <see cref="Modifiers"/>, which is read unsynchronized from several threads once
        /// ThreadDungeonManager.Store points at this instance; see the remarks on the backing field.
        /// </summary>
        public IReadOnlyList<string> ValidateWorldWcids(Func<uint, bool> weenieExists)
        {
            var problems = new List<string>();

            foreach (var kv in Attunement?.Components ?? (IReadOnlyDictionary<uint, ComponentDef>)new Dictionary<uint, ComponentDef>())
            {
                if (!weenieExists(kv.Key))
                    problems.Add($"attunement.json: component wcid {kv.Key} '{kv.Value.Name}': no such weenie in the world database");
            }

            foreach (var id in modifiers.Where(kv => kv.Value.MonsterEffectKind == DungeonRewardMath.SalvageAffinity
                                                  && !weenieExists(kv.Value.SalvageBaseWcid))
                                        .Select(kv => kv.Key).ToList())
            {
                problems.Add($"modifiers.json: modifier '{id}' salvageBaseWcid {modifiers[id].SalvageBaseWcid}: no such weenie in the world database; modifier dropped");
                modifiers.Remove(id);
            }

            return problems;
        }

        /// <summary>The Thread data folder the server reads (Content/dungeons/dynamic by default), or null with the reason.</summary>
        public static string ResolveDataFolder(out string reason)
        {
            var overrideFolder = PropertyManager.GetString("dynamic_dungeons_data_folder").Item;
            var contentFolder = PropertyManager.GetString("content_folder").Item;
            var exeFolder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);

            return WorldEventAxisStore.ResolveFolder(overrideFolder, contentFolder, exeFolder, new[] { "dungeons", "dynamic" }, Directory.Exists, out reason);
        }

        public static ThreadDungeonStore LoadFromServerConfig()
        {
            var folder = ResolveDataFolder(out var reason);

            if (folder == null)
            {
                log.Warn("[DYNDUNGEON] no data folder found; store is empty");
                return Empty;
            }

            var store = Load(folder);
            log.Info($"[DYNDUNGEON] loaded {store.Dungeons.Count} dungeons, {store.Bosses.Count} bosses, {store.Modifiers.Count} modifiers from {folder} ({reason})");
            foreach (var d in store.Diagnostics)
                log.Warn($"[DYNDUNGEON] {d}");
            return store;
        }
    }
}
