using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

using log4net;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;

namespace ACE.Server.Command.Handlers
{
    /// <summary>
    /// Admin command family for World Events (TECH-DESIGN 2.14, 5.3). One dispatcher, one switch over
    /// parameters[0], matching the ClassAbilityCommands / ProvingGroundsAdminCommands precedent. Every
    /// mutating subcommand (start/stop/reload) writes an audit line via
    /// PlayerManager.BroadcastToAuditChannel. Nothing here ever throws out of the handler - the outer
    /// try/catch turns any escaping exception into a chat reply.
    ///
    /// WP-04 owns WorldEventAnnouncer.Audit(Player, string); this file predates it and must not depend on
    /// it, so audit lines go straight through PlayerManager.BroadcastToAuditChannel.
    /// </summary>
    public static class WorldEventCommands
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        // TECH-DESIGN 5.3, one line per subcommand collapsed onto one usage string per CommandHandlerAttribute.
        private const string Usage =
            "start random [--here | --anchor <name>] [--source <id>] [--family <id>[,<id2>]] [--goal <id>] [--boss <id>] [--hazard <random|none|wisps|balls|rain>] [--element <frost|acid|fire|lightning|earth> (pins the run's element: a sky_rift shows that colour; refused when the source cannot host it)] [--warlords <bossA>,<bossB> (Battle only)] [--dry] [--teaser <seconds>] (rolls whichever axes are not pinned by a flag; an unpinned family rolls a PAIR) | " +
            "start <preset> [--here | --anchor <name>] [--source <id>] [--family <id>[,<id2>]] [--boss <id> (required for kill_boss; auto = a named boss bound to either composed family, random named boss if none bound)] [--goal <id>] [--reward <id>] [--hazard <random|none|wisps|balls|rain>] [--element <frost|acid|fire|lightning|earth> (pins the run's element: a sky_rift shows that colour; refused when the source cannot host it)] [--warlords <bossA>,<bossB> (Battle only: pins each army's warlord, side A first; a manual-only boss may be pinned; fills --reward from a warlord's rewardId when none is given)] [--min-duration <seconds> (completion hold; default 0 = none)] [--teaser <seconds>] [--dry] | " +
            "stop [fail|abort] | " +
            "status | " +
            "list [axes|families|presets] | " +
            "reload | " +
            "properties [substring] (every world_events_ server property, one chat line each; '*' marks a non-default value) | " +
            "simulate [--players <n>] [--level <L>] [--source <id>] [--family <id>[,<id2>]] [--goal <id>] | " +
            "scene <sourceId> [--players <n>] [--yaw <deg>] | scene clear [<n>] | scene list | " +
            "settings [describe [group|all|set|<name>]] | settings check <name> <value> | settings set <name> <value> | settings reset <name|group|all> | settings export <name> [--all] | settings import <name> [--merge] (global-scope tuning of typed world_events_ properties) | " +
            "hold settings [group|all|set|<key>] | hold check <key> <value> | hold set <key> <value> | hold reset <key|group|all> | hold export <name> [--all] | hold import <name> [--merge] (the Hold goal's own tuning; never writes a global key) | " +
            "battle settings [group|all|set|<key>] | battle check <key> <value> | battle set <key> <value> | battle reset <key|group|all> | battle export <name> [--all] | battle import <name> [--merge] (the Battle goal's own tuning; never writes a global key)";

        private const string DisabledMessage = "World events are disabled (world_events_enabled).";

        [CommandHandler("worldevent", AccessLevel.Admin, CommandHandlerFlag.None, 0,
            "Start, stop and inspect World Events", Usage)]
        public static void HandleWorldEvent(Session session, params string[] parameters)
        {
            try
            {
                if (parameters == null || parameters.Length == 0)
                {
                    foreach (var piece in WrapChatLine(Usage, 240))
                        Reply(session, piece);

                    return;
                }

                var subcommand = parameters[0].ToLowerInvariant();
                var rest = parameters.Skip(1).ToArray();

                switch (subcommand)
                {
                    case "start":
                        HandleStart(session, rest);
                        break;

                    case "stop":
                        HandleStop(session, rest);
                        break;

                    case "status":
                        Reply(session, WorldEventManager.StatusText());

                        foreach (var line in WorldEventScheduler.Live.StatusLines())
                            Reply(session, line);

                        break;

                    case "list":
                        HandleList(session, rest);
                        break;

                    case "reload":
                        HandleReload(session);
                        break;

                    case "properties":
                        HandleProperties(session, rest);
                        break;

                    case "simulate":
                        HandleSimulate(session, rest);
                        break;

                    case "scene":
                        HandleScene(session, rest);
                        break;

                    case "settings":
                        HandleSettings(session, rest);
                        break;

                    case "hold":
                        HandleHold(session, rest);
                        break;

                    case "battle":
                        HandleBattle(session, rest);
                        break;

                    default:
                        foreach (var piece in WrapChatLine(Usage, 240))
                            Reply(session, piece);
                        break;
                }
            }
            catch (Exception ex)
            {
                log.Error("[WORLDEVENT] worldevent command threw", ex);
                Reply(session, $"worldevent: {ex.Message}");
            }
        }

        private static void HandleStart(Session session, string[] args)
        {
            if (!WorldEventManager.Enabled)
            {
                Reply(session, DisabledMessage);
                return;
            }

            if (!TryParseStartArgs(args, out var parsed, out var parseError))
            {
                Reply(session, $"worldevent start: {parseError}");
                return;
            }

            if (!string.IsNullOrEmpty(parsed.Preset))
            {
                Reply(session, "presets arrive with P2; pass every axis explicitly (--source --family --goal [--boss] [--reward]), or use \"start random\"");
                return;
            }

            if (session?.Player == null)
            {
                Reply(session, "this subcommand needs an in-game session");
                return;
            }

            string anchorId = null;
            Position anchorPosition = null;
            string anchorLabel = null;

            if (parsed.Here)
            {
                // A NEW Position copy (keeps Instance) - the composition must not alias the live player's
                // mutable Location.
                anchorPosition = new Position(session.Player.Location);
                // Nearest Town Network town plus map coordinates, e.g. "Holtburg (43.2N, 34.0E)", with the distance
                // ("a spot 18 clicks from Holtburg (...)") away from it: players navigate by town, not by coordinate.
                anchorLabel = WorldEventTownIndex.Describe(session.Player.Location);
            }
            else
            {
                // Mutual exclusivity with --here is already enforced by TryParseStartArgs; reaching here
                // means parsed.AnchorId is set. The named anchors are the city list in anchors.json.
                var anchorKey = parsed.AnchorId.Trim().ToLowerInvariant();

                if (!WorldEventManager.Store.Anchors.TryGetValue(anchorKey, out var namedAnchor))
                {
                    Reply(session, $"unknown anchor '{anchorKey}' (known: {string.Join(", ", WorldEventManager.Store.Anchors.Keys.OrderBy(k => k, StringComparer.Ordinal))})");
                    return;
                }

                // A city with maxRadius 0 hosts nothing; a pinned source that is too big for it is refused by the composer.
                var anchorRefusal = WorldEventAnchorRules.AnchorRefusal(namedAnchor);

                if (anchorRefusal != null)
                {
                    Reply(session, $"worldevent start: {anchorRefusal}");
                    return;
                }

                anchorId = parsed.AnchorId;
            }

            var request = BuildStartRequest(parsed, anchorId, anchorPosition, anchorLabel, session.Player.Name);

            // Identifies a randomly composed run in the reply/audit text - "[WORLDEVENT] compose" log
            // lines and ToAxisSummary() stay a fixed format (TECH-DESIGN 5.2, monitoring reads them), so
            // the tag is added here rather than to the composition itself.
            var randomTag = parsed.Random ? "[random] " : string.Empty;

            // Checked here as well as in TryStart, because "--dry" returns before TryStart ever runs and a
            // dry run that silently accepted a rejected minimum would be worse than useless.
            // The effective maximum depends on the goal, which is only known once composed, so a run with no
            // explicit maximum is checked against it below, on the dry path and in TryStart.
            if (request.MaxDurationSeconds != null
                && !WorldEvent.ValidateDurations(request.MinDurationSeconds, request.MaxDurationSeconds.Value, out var durationError))
            {
                Reply(session, $"worldevent start: {durationError}");
                return;
            }

            if (parsed.Dry)
            {
                // TryComposeForStart, not TryCompose: a random start skips a candidate whose goal cannot fit the requested
                // minimum, so the dry run has to report the candidate the live start would actually reach.
                if (!WorldEventManager.TryComposeForStart(request, out var composition, out var composeError))
                {
                    Reply(session, composeError);
                    return;
                }

                if (!WorldEvent.ValidateDurations(request.MinDurationSeconds,
                        WorldEvent.ResolveMaxDuration(request.MaxDurationSeconds, composition.Goal?.MaxDurationSeconds ?? 0),
                        out var dryDurationError))
                {
                    Reply(session, $"worldevent start: {dryDurationError}");
                    return;
                }

                foreach (var line in DryRunLines(randomTag, composition, request.Element, request.RewardId))
                    Reply(session, line);

                return;
            }

            if (!WorldEventManager.TryStart(request, out var evt, out var startError))
            {
                Reply(session, startError);
                return;
            }

            var began = evt.TeaserLeadSeconds > 0
                ? $"teaser out, staging in {evt.TeaserLeadSeconds}s"
                : "started";

            Reply(session, $"{randomTag}World event run {evt.RunId} {began}: {evt.Composition.ToAxisSummary()}{(string.IsNullOrEmpty(request.Element) ? string.Empty : $", element={request.Element}")}");
            Audit(session, $"{randomTag}{session.Player.Name} started world event run {evt.RunId} ({evt.Composition.ToAxisSummary()})");

            foreach (var line in PinnedWarlordLines(evt.Composition, request.RewardId))
                Reply(session, line);

            var kinWarning = evt.Composition.BattleSameKinWarning();

            if (kinWarning != null)
                Reply(session, kinWarning);
        }

        /// <summary>The request "/worldevent start" hands the manager, built from the parsed flags (pure, so a test pins every forwarded flag).</summary>
        internal static WorldEventRequest BuildStartRequest(WorldEventStartArgs parsed, string anchorId, Position anchorPosition, string anchorLabel, string invoker)
        {
            return new WorldEventRequest
            {
                SourceId = parsed.SourceId,
                FamilyIds = new List<string>(parsed.FamilyIds),
                BossId = parsed.BossId,
                GoalId = parsed.GoalId,
                RewardId = parsed.RewardId,
                AnchorId = anchorId,
                AnchorPosition = anchorPosition,
                AnchorLabel = anchorLabel,
                Invoker = invoker,
                DryRun = parsed.Dry,
                Hazard = parsed.Hazard,
                Element = parsed.Element,
                WarlordIds = parsed.WarlordIds,
                MinDurationSeconds = parsed.MinDurationSeconds,
                Random = parsed.Random,
                TeaserLeadSeconds = parsed.TeaserLeadSeconds
            };
        }

        /// <summary>
        /// The lines a pinned Battle adds to the dry run and to the live start reply (pure): the pinned warlords, then the note that side A's
        /// reward was used when the two warlords differ and no --reward was given. Empty for an unpinned Battle.
        /// </summary>
        internal static IEnumerable<string> PinnedWarlordLines(WorldEventComposition composition, string explicitReward)
        {
            if (composition == null || !composition.WarlordsPinned)
                yield break;

            yield return $"pinned {composition.BattleWarlordsSummary()}";

            if (!string.IsNullOrWhiteSpace(composition.WarlordRewardNote) && string.IsNullOrWhiteSpace(explicitReward))
                yield return composition.WarlordRewardNote;
        }

        /// <summary>
        /// The reply lines of "/worldevent start --dry" (pure): the composition summary, then the same-kin Battle warning a live
        /// start shows, so a dry run reports everything the start would.
        /// </summary>
        internal static IEnumerable<string> DryRunLines(string randomTag, WorldEventComposition composition, string element = null, string explicitReward = null)
        {
            var elementTag = string.IsNullOrEmpty(element) ? string.Empty : $", element={element}";

            yield return $"{randomTag}{composition.ToAxisSummary()}{elementTag}, dry run, nothing started";

            // A pinned Battle names its warlords (and says which reward rode in from them); an unpinned one adds nothing.
            foreach (var line in PinnedWarlordLines(composition, explicitReward))
                yield return line;

            var kinWarning = composition.BattleSameKinWarning();

            if (kinWarning != null)
                yield return kinWarning;
        }

        private static void HandleStop(Session session, string[] args)
        {
            if (!WorldEventManager.Enabled)
            {
                Reply(session, DisabledMessage);
                return;
            }

            var mode = args != null && args.Length > 0 ? args[0].ToLowerInvariant() : "abort";

            if (mode != "abort" && mode != "fail")
            {
                Reply(session, Usage);
                return;
            }

            if (session?.Player == null)
            {
                Reply(session, "this subcommand needs an in-game session");
                return;
            }

            var current = WorldEventManager.Current;

            if (current == null || current.State == WorldEventState.Done)
            {
                Reply(session, "no world event is running");
                return;
            }

            var runId = current.RunId;
            var invoker = session.Player.Name;

            if (mode == "fail")
            {
                // There is no admin-specific "Failed" outcome in the fixed WorldEventOutcome enum
                // (TECH-DESIGN 5.1), so "fail" reuses FailedTimeout. That is deliberate: FailedTimeout is
                // the outcome that pays the CONSOLATION reward instead of destroying everything with
                // nothing paid out, which is the whole reason "fail" exists as distinct from "abort".
                WorldEventManager.StopCurrent(WorldEventOutcome.FailedTimeout, invoker);

                Reply(session, $"world event run {runId} stopped as FAILED (outcome=FailedTimeout) - this pays the consolation reward rather than aborting with nothing.");
                Audit(session, $"{invoker} stopped world event run {runId} as FAILED (consolation payout, outcome=FailedTimeout)");
            }
            else
            {
                WorldEventManager.StopCurrent(WorldEventOutcome.AbortedAdmin, invoker);

                Reply(session, $"world event run {runId} aborted (outcome=AbortedAdmin).");
                Audit(session, $"{invoker} aborted world event run {runId} (outcome=AbortedAdmin)");
            }
        }

        private static void HandleList(Session session, string[] args)
        {
            var mode = args != null && args.Length > 0 ? args[0].ToLowerInvariant() : "axes";

            switch (mode)
            {
                case "axes":
                    Reply(session, BuildAxesListing());
                    break;

                case "families":
                    Reply(session, BuildFamiliesListing());
                    break;

                case "presets":
                    Reply(session, "no presets in P1");
                    break;

                default:
                    Reply(session, Usage);
                    break;
            }
        }

        private static void HandleReload(Session session)
        {
            var summary = WorldEventManager.Reload();

            // The same command reloads the Test Your Might tuning file (its contests are world event follow-ups); the next contest uses it.
            var tymSummary = ACE.Server.TestYourMight.TestYourMightManager.LoadTuning();

            Reply(session, summary);
            Reply(session, tymSummary);
            Audit(session, $"{session?.Player?.Name ?? "console"} reloaded World Events axes: {summary}; {tymSummary}");
        }

        /// <summary>
        /// "/worldevent properties [substring]" - every world_events_ server property (TECH-DESIGN "Live
        /// overrides"), one chat line each so the client does not truncate a combined block. Sorted by key,
        /// with a leading '*' on any line whose current value differs from its default - the live-override
        /// dials default to 0 ("use the JSON value"), so a '*' line is exactly one that is currently
        /// overriding a source/boss.
        /// </summary>
        private static void HandleProperties(Session session, string[] args)
        {
            var filter = args != null && args.Length > 0 ? args[0] : null;

            var rows = PropertyManager.EnumerateWithPrefix("world_events_").ToList();

            if (!string.IsNullOrEmpty(filter))
                rows = rows.Where(r => r.key.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

            if (rows.Count == 0)
            {
                Reply(session, string.IsNullOrEmpty(filter) ? "no world_events_ properties found" : $"no world_events_ properties matching '{filter}'");
                return;
            }

            foreach (var row in rows)
            {
                var changed = !string.Equals(row.current, row.@default, StringComparison.Ordinal);
                var mark = changed ? "* " : "";

                Reply(session, $"{mark}{row.key} = {row.current} (default {row.@default}) - {row.description}");
            }
        }

        /// <summary>
        /// "/worldevent settings ...": the scoped settings registry. This command is the Global-scope admin surface, so it can only
        /// write Global rows; a goal's rows are reached by that goal's own command with its own scope (WorldEventSettingsService).
        /// One chat line per reply entry so the client does not truncate a combined block.
        /// </summary>
        internal static void HandleSettings(Session session, string[] args)
        {
            foreach (var line in SettingsReplies(SettingsService(), SettingsCaller, args, session))
                foreach (var piece in WrapChatLine(line, 240))
                    Reply(session, piece);
        }

        /// <summary>
        /// "/worldevent hold ...": the Hold goal's settings, through the same <see cref="SettingsReplies"/> path as the global command
        /// but at <see cref="HoldCaller"/> scope, so it lists, writes, resets, exports and imports Hold rows only and refuses a global key.
        /// </summary>
        internal static void HandleHold(Session session, string[] args)
        {
            foreach (var line in HoldReplies(SettingsService(), args, session))
                foreach (var piece in WrapChatLine(line, 240))
                    Reply(session, piece);
        }

        /// <summary>The scope "/worldevent hold" writes as: the Hold goal's.</summary>
        internal static readonly SettingScope HoldCaller = WorldEventSettingsRegistry.HoldScope;

        /// <summary>The reply lines of "/worldevent hold &lt;args&gt;": "settings" is the listing; the rest are the settings subcommands unchanged.</summary>
        internal static List<string> HoldReplies(WorldEventSettingsService service, string[] args, Session session) =>
            GoalReplies(service, HoldCaller, args, session);

        /// <summary>
        /// "/worldevent battle ...": the Battle goal's settings (world_events_battle_*), through the same path as the Hold command at
        /// <see cref="BattleCaller"/> scope, so it lists, writes, resets, exports and imports Battle rows only and refuses a global key.
        /// </summary>
        internal static void HandleBattle(Session session, string[] args)
        {
            foreach (var line in BattleReplies(SettingsService(), args, session))
                foreach (var piece in WrapChatLine(line, 240))
                    Reply(session, piece);
        }

        /// <summary>The scope "/worldevent battle" writes as: the Battle goal's.</summary>
        internal static readonly SettingScope BattleCaller = WorldEventSettingsRegistry.BattleScope;

        /// <summary>The reply lines of "/worldevent battle &lt;args&gt;": "settings" is the listing; the rest are the settings subcommands unchanged.</summary>
        internal static List<string> BattleReplies(WorldEventSettingsService service, string[] args, Session session) =>
            GoalReplies(service, BattleCaller, args, session);

        /// <summary>The reply lines of a goal's own settings command ("/worldevent hold|battle &lt;args&gt;") at that goal's scope.</summary>
        private static List<string> GoalReplies(WorldEventSettingsService service, SettingScope caller, string[] args, Session session)
        {
            var sub = args == null || args.Length == 0 ? "settings" : args[0].ToLowerInvariant();
            var rest = args == null ? new string[0] : args.Skip(1).ToArray();

            if (sub == "settings")
                return SettingsReplies(service, caller, new[] { "describe" }.Concat(rest).ToArray(), session);

            if (sub == "describe")
                return SettingsReplies(service, caller, args, session);

            switch (sub)
            {
                case "check":
                case "set":
                case "reset":
                case "export":
                case "import":
                    return SettingsReplies(service, caller, args, session);

                default:
                    return SettingsReplies(service, caller, new[] { "?" }, session);
            }
        }

        /// <summary>The scope "/worldevent settings" writes as. Global only: a goal's rows are reached by that goal's own command.</summary>
        internal static readonly SettingScope SettingsCaller = SettingScope.Global;

        /// <summary>Test seam: the service the command runs against (default: the shipped registry over PropertyManager).</summary>
        internal static Func<WorldEventSettingsService> SettingsService = () => WorldEventSettingsService.Default;

        /// <summary>
        /// Reads "&lt;name&gt; [flag]" with the flag in ANY position: every argument starting with "-" must be the one allowed flag,
        /// and the name is the single remaining argument (a name that starts with "-" is therefore never taken as a name).
        /// </summary>
        internal static bool TakePresetArgs(string[] args, string flag, out string name, out bool flagged)
        {
            name = null;
            flagged = false;

            foreach (var a in args ?? new string[0])
            {
                if (a.StartsWith("-", StringComparison.Ordinal))
                {
                    if (!a.Equals(flag, StringComparison.OrdinalIgnoreCase))
                        return false;

                    flagged = true;
                }
                else if (name == null)
                    name = a;
                else
                    return false;
            }

            return name != null;
        }

        /// <summary>Splits a reply at spaces into pieces of at most <paramref name="max"/> characters (the client cuts a chat line at 255).</summary>
        internal static List<string> WrapChatLine(string line, int max)
        {
            var pieces = new List<string>();
            var rest = line ?? "";

            while (rest.Length > max)
            {
                var cut = rest.LastIndexOf(' ', max);

                if (cut <= 0)
                    cut = max;

                pieces.Add(rest.Substring(0, cut));
                rest = rest.Substring(cut).TrimStart();
            }

            pieces.Add(rest);
            return pieces;
        }

        internal static List<string> SettingsReplies(WorldEventSettingsService service, SettingScope caller, string[] args, Session session)
        {
            var use = caller.IsGlobal
                ? "Use: /worldevent settings [describe [group|all|set|name]] | check <name> <value> | set <name> <value> | reset <name|group|all> | export <name> [--all] | import <name> [--merge]"
                : $"Use: /worldevent {caller.GoalType} settings [group|all|set|key] | check <key> <value> | set <key> <value> | reset <key|group|all> | export <name> [--all] | import <name> [--merge]";

            // The global command lists every row, as it always has; a goal command lists and checks only its own scope.
            var listScope = caller.IsGlobal ? null : caller;

            var sub = args == null || args.Length == 0 ? "describe" : args[0].ToLowerInvariant();
            var rest = args == null ? new string[0] : args.Skip(1).ToArray();

            switch (sub)
            {
                case "describe":
                    return service.DescribeLines(listScope, rest.Length > 0 ? rest[0] : null);

                case "check":
                    return rest.Length < 2 ? new List<string> { use } : new List<string> { service.CheckReply(listScope, rest[0], string.Join(" ", rest.Skip(1))) };

                case "set":
                    return rest.Length < 2 ? new List<string> { use } : new List<string> { service.Set(caller, rest[0], string.Join(" ", rest.Skip(1)), session).Reply };

                case "reset":
                    return new List<string> { service.Reset(caller, rest.Length > 0 ? rest[0] : null, session).Reply };

                case "export":
                    return TakePresetArgs(rest, "--all", out var exportName, out var exportAll)
                        ? new List<string> { service.Export(caller, exportName, exportAll).Reply }
                        : new List<string> { use };

                case "import":
                    return TakePresetArgs(rest, "--merge", out var importName, out var importMerge)
                        ? new List<string> { service.Import(caller, importName, importMerge, session).Reply }
                        : new List<string> { use };

                default:
                    return new List<string> { use };
            }
        }

        private static void HandleSimulate(Session session, string[] args)
        {
            if (!TryParseSimulateArgs(args, out var parsed, out var parseError))
            {
                Reply(session, $"worldevent simulate: {parseError}");
                return;
            }

            if (string.IsNullOrEmpty(parsed.SourceId) || parsed.FamilyIds.Count == 0 || string.IsNullOrEmpty(parsed.GoalId))
            {
                Reply(session, "worldevent simulate: --source, --family and --goal are required");
                return;
            }

            if (session?.Player == null)
            {
                Reply(session, "this subcommand needs an in-game session");
                return;
            }

            var levels = Enumerable.Repeat(parsed.Level, parsed.Players).ToList();
            var estimate = WorldEventRosterSelector.EstimateFromLevels(levels);

            var request = new WorldEventRequest
            {
                SourceId = parsed.SourceId,
                FamilyIds = new List<string>(parsed.FamilyIds),
                GoalId = parsed.GoalId,
                BossId = "none",
                RewardId = "standard",
                AnchorPosition = new Position(session.Player.Location),
                AnchorLabel = "simulation",
                Invoker = session.Player.Name,
                DryRun = true
            };

            if (!WorldEventManager.TryCompose(request, out var composition, out var composeError))
            {
                Reply(session, composeError);
                return;
            }

            var lines = new List<string>
            {
                composition.ToAxisSummary(),
                $"estimate {estimate}"
            };

            var theme = composition.Source;

            // Every preview draw uses the UNION roster, exactly like a live run's SpawnWave/PickChampion do
            // (two-family composition, 2026-08-29). For a one-family simulate this is that family's roster.
            var family = composition.Roster;

            var trashBand = WorldEventRosterSelector.TrashBand(estimate.MedianLevel);
            var eliteBand = WorldEventRosterSelector.EliteBand(estimate.P90Level);

            var catalog = WorldEventManager.Catalog;

            // One line per composed family with its pairing profile, so a two-family preview shows WHY the
            // pair is legal (which half reaches the floor, which half brings the casters) rather than only
            // the merged result.
            foreach (var composedFamily in composition.Families)
            {
                var profile = catalog.Profile(composedFamily.Id);

                lines.Add($"family: {composedFamily.Id} \"{composedFamily.DisplayName}\" " +
                          $"members {profile.MemberCount} levels {profile.MinLevel}-{profile.MaxLevel} " +
                          $"casters {profile.CasterCount}");
            }

            var bandDials = WorldEventRosterSelector.DialSource();
            lines.Add($"band dials: trash x{bandDials.TrashLow:F2}-x{bandDials.TrashHigh:F2}, " +
                      $"elite x{bandDials.EliteLow:F2}-x{bandDials.EliteHigh:F2}, " +
                      $"family floor: {WorldEventFamilyPairing.FloorLevel()}");

            // The stat-uplift dials (world_events_stat_curve / _threads_uplift / _magic_attack_skill_cap) and the
            // stat-curve pivot over the live species tables: above the pivot an uplifted creature follows the
            // Threads curve. The pivot is computed directly, NOT through WorldEventBandMemo: a command may run off the
            // world thread, and the memo's maps are written by the world thread only (see its class remarks).
            var upliftDials = WorldEventUplift.Current();
            var curvePivot = ACE.Server.ThreadDungeons.DungeonPopulationBuilder.ReachUpPivot(
                ACE.Server.ThreadDungeons.DungeonPopulationBuilder.AuthoredTopLevel(WorldEventManager.Store?.SpeciesTables, w => WorldEventSpawner.LiveProfileOf(w)?.Level ?? 0),
                WorldEventBandMemo.CurveBandHigh);
            var magicCeiling = ACE.Server.ThreadDungeons.DungeonCombatNormalizer.MagicAttackCeilingFor(upliftDials.MagicAttackSkillCap);
            lines.Add($"stat uplift: curve {(upliftDials.StatCurve ? "on" : "off")} (pivot {(curvePivot > 0 ? curvePivot.ToString() : "none")}), " +
                      $"threads uplift {(upliftDials.ThreadsUplift ? "on" : "off")}, " +
                      $"magic attack ceiling {magicCeiling?.ToString() ?? "off"}");

            // The damage ceiling (world_events_damage_ceiling) at the median participant level, the trash slot level a
            // live wave samples most: the Threads construction computed directly through WorldEventDamageCeiling, NOT through
            // WorldEventBandMemo, for the same off-world-thread reason as the pivot above.
            var ceilingLevel = Math.Min(estimate.MedianLevel, WorldEventRosterSelector.MaxConsideredLevel);

            if (upliftDials.DamageCeiling && ceilingLevel > 0)
            {
                // Known (code review R3, not fixed): recomputed uncached on every simulate (100-300 ms); admin-only.
                var ceilingBaseline = WorldEventDamageCeiling.ComputeLive(WorldEventManager.Store?.SpeciesTables, ceilingLevel);
                var (ceilingCap, ceilingTop) = WorldEventDamageCeiling.CapAndTop(ceilingBaseline, upliftDials);

                lines.Add(ceilingBaseline.Median > 0
                    ? $"damage ceiling: level {ceilingLevel} median per-hit {ceilingBaseline.Median:0.#} (n {ceilingBaseline.SampleSize}), cap x{ceilingCap:0.##} = {ceilingCap * ceilingBaseline.Median:0.#}, top x{ceilingTop:0.##}"
                    : $"damage ceiling: level {ceilingLevel} has no per-hit median; damage would NOT be capped");
            }
            else
                lines.Add($"damage ceiling: off{(upliftDials.DamageCeiling ? " (no participant level)" : "")}");

            // TECH-DESIGN 2.15: the CROWD half of the health multiplier only. The pace half is a runtime
            // measurement of how fast this particular group is actually clearing waves, so it has no
            // honest value to preview - a simulate line that showed one would be inventing it.
            var crowd = theme.CrowdHealth ?? new CrowdHealthDef();
            var crowdMult = crowd.Resolve(estimate.Count);

            lines.Add($"crowd health: x{crowdMult:F2} at {estimate.Count} participants " +
                      $"(startAt {crowd.EffectiveStartAt}, cap x{crowd.EffectiveCap:F2}); pace multiplier is runtime-only");

            lines.Add(WorldEventOverrides.ActiveOverridesSummary());

            // WP-24: legend for the '*' marker the wave lines below use.
            lines.Add("* = synthetic promotion (role-0 member renamed and health-buffed to fill an empty elite/champion slot)");

            for (var waveIndex = 0; waveIndex < 3; waveIndex++)
            {
                // currentAlive 0 and quantityBonus 0: this previews the pick for a fixed cohort on an EMPTY
                // field, which is the only state a preview can honestly assume.
                var wave = WorldEventRosterSelector.PickWave(family, estimate, theme, waveIndex, currentAlive: 0);

                if (wave.IsEmpty)
                {
                    lines.Add($"wave {waveIndex}: empty");
                    continue;
                }

                // WP-24: a '*' marks a synthetic elite/champion - a role-0 member promoted (renamed, extra
                // health) because the roster had no real one - see the legend line appended below.
                var trashDescriptions = wave.Trash.Select((wcid, i) =>
                    ((i == wave.EliteIndex && wave.EliteSynthetic) ? "*" : "") +
                    DescribeMember(family, wcid, trashBand, eliteBand));

                var championDescriptions = wave.Champions.Select((wcid, i) =>
                    $"OVERFLOW {((i < wave.ChampionsSynthetic.Count && wave.ChampionsSynthetic[i]) ? "*" : "")}" +
                    DescribeMember(family, wcid, trashBand, eliteBand));

                var descriptions = trashDescriptions.Concat(championDescriptions);

                // world_events_band_uplift: how many of this wave's slots are drawn from BELOW the natural
                // band and would be normalized up at spawn. Shown only when there are any.
                var uplifted = wave.TrashUplift.Count(u => u > 0) + wave.ChampionsUplift.Count(u => u > 0);
                var upliftNote = uplifted > 0 ? $" [band uplift: {uplifted} of {wave.Total} slot(s)]" : "";

                lines.Add($"wave {waveIndex}: trash {wave.Trash.Count}, champions {wave.Champions.Count}, " +
                          $"health x{crowdMult:F2} (raw {wave.Sizing.Raw}, ceiling {wave.Sizing.Ceiling}, " +
                          $"overflow {wave.Sizing.Overflow}): {string.Join(", ", descriptions)}{upliftNote}");
            }

            var championPick = WorldEventRosterSelector.PickChampion(family, estimate);

            if (championPick.IsNone)
            {
                lines.Add("champion: none - the roster has no role-2, role-1 or role-0 member");
            }
            else
            {
                lines.Add($"champion: {(championPick.Synthetic ? "*" : "")}{DescribeMember(family, championPick.Wcid, trashBand, eliteBand)} " +
                          $"- arrives at the pacing horizon ({WorldEvent.DefaultPacingSeconds}s by default, " +
                          $"--min-duration above 0 overrides), not at a fixed wave index" +
                          (championPick.UpliftLevel > 0 ? $" [band uplift to level {championPick.UpliftLevel}]" : ""));
            }

            // WP-14 decor: what the theme would hang over the anchor. One line per entry, in file order,
            // which is the order the layers are placed.
            foreach (var decor in theme.Decor ?? new List<DecorDef>())
            {
                lines.Add($"decor: wcid {decor.Wcid} scale {decor.Scale} speed {decor.Speed} dz {decor.Dz} " +
                          $"yaw {decor.Yaw} {(decor.Inverted ? "inverted" : "upright")}");
            }

            // WP-25 decor styles: how many color variants the theme could pick from at spawn time.
            if (theme.DecorStyles != null && theme.DecorStyles.Count > 0)
                lines.Add($"decorStyles: {theme.DecorStyles.Count}");

            // WP-15 npcs: the attendants the theme would stand around the anchor, in file order. Offsets are
            // metres from the geometry centre (x east, y north, z up) and yaw is the heading they face.
            foreach (var npc in theme.Npcs ?? new List<NpcDef>())
                lines.Add($"npc: wcid {npc.Wcid} at ({npc.Dx}, {npc.Dy}, {npc.Dz}) yaw {npc.Yaw}");

            // Monster selection does not read the crowd's level (owner ruling 2026-12-20): every member of the roster is drawable at
            // any audience, so there is no band coverage gap to report. What the audience level sets is how a drawn member is scaled
            // (the "scaled to slot" mark on a wave line, and the band uplift note).
            Reply(session, string.Join("\n", lines));
        }

        /// <summary>
        /// WP-22: "worldevent scene &lt;sourceId&gt; [--players n] [--yaw deg]" places one theme's decor,
        /// npcs and objectives at the admin's feet without running an event - see WorldEventScenePreview's
        /// class remarks. "worldevent scene clear [n]" and "worldevent scene list" are routed here too since
        /// they share the "scene" subcommand token.
        /// </summary>
        private static void HandleScene(Session session, string[] args)
        {
            if (args == null || args.Length == 0)
            {
                Reply(session, "worldevent scene: a source theme id, \"clear\" or \"list\" is required. " + Usage);
                return;
            }

            var mode = args[0].ToLowerInvariant();

            if (mode == "clear")
            {
                HandleSceneClear(session, args.Skip(1).ToArray());
                return;
            }

            if (mode == "list")
            {
                Reply(session, WorldEventScenePreview.List());
                return;
            }

            if (session?.Player == null)
            {
                Reply(session, "this subcommand needs an in-game session");
                return;
            }

            if (!TryParseSceneArgs(args, out var parsed, out var parseError))
            {
                Reply(session, $"worldevent scene: {parseError}");
                return;
            }

            if (!WorldEventManager.Store.Sources.TryGetValue(parsed.SourceId, out var theme))
            {
                Reply(session, $"worldevent scene: unknown source id \"{parsed.SourceId}\"; known ids: {string.Join(", ", WorldEventManager.Store.Sources.Keys)}");
                return;
            }

            var landblock = session.Player.CurrentLandblock;

            if (landblock == null)
            {
                Reply(session, "worldevent scene: no current landblock");
                return;
            }

            // A NEW Position copy, the same reason HandleStart's --here does it: the placement must not
            // alias the live player's mutable Location.
            var centre = new Position(session.Player.Location);

            var summary = WorldEventScenePreview.Spawn(theme, centre, parsed.Players, parsed.Yaw, landblock);

            Reply(session, summary);
            Audit(session, $"{session.Player.Name} placed {summary}");
        }

        private static void HandleSceneClear(Session session, string[] args)
        {
            int? sceneNumber = null;

            if (args != null && args.Length > 0)
            {
                if (!int.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                {
                    Reply(session, "worldevent scene clear: expected a scene number");
                    return;
                }

                sceneNumber = n;
            }

            var summary = WorldEventScenePreview.Clear(sceneNumber);

            Reply(session, summary);
            Audit(session, $"{session?.Player?.Name ?? "console"} {summary}");
        }

        private static string DescribeMember(FamilyDef family, uint wcid, LevelBand trashBand, LevelBand eliteBand)
        {
            var member = family?.Members?.FirstOrDefault(m => m.Wcid == wcid);

            if (member == null)
                return $"wcid={wcid}";

            var roleName = member.Role switch
            {
                0 => "trash",
                1 => "elite",
                2 => "champion",
                _ => $"role{member.Role}"
            };

            var band = member.Role == 0 ? trashBand : eliteBand;
            var fallthrough = member.Level < band.Low ? " (below slot band: uplifted to slot)"
                : member.Level > band.High ? " (above slot band)"
                : "";

            // Which of the composed families this member came from (two-family composition, 2026-08-29).
            // Without it a two-family wave line is unreadable: the wcids are merged and there is no other
            // way to see which half of the pair a slot was filled from. Blank only for a hand-built member
            // that predates the catalog carrying it.
            var familyTag = string.IsNullOrEmpty(member.FamilyId) ? "" : $" family={member.FamilyId}";

            return $"wcid={member.Wcid} name=\"{member.Name}\" level={member.Level} role={roleName}{fallthrough}{familyTag}";
        }

        private static string FormatWeight(double weight) => weight.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>"portal/1 (group 1)" for a grouped source (its own share, then the bucket's weight); a bare weight otherwise.</summary>
        private static string DescribeSourceRandom(ACE.Server.WorldEvents.WorldEventAxisStore store, ACE.Server.WorldEvents.Defs.SourceThemeDef source)
        {
            if (source.RandomGroup != null && store.RandomGroups.TryGetValue(source.RandomGroup, out var groupWeight))
                return $"{source.RandomGroup}/{FormatWeight(source.RandomWeight)} (group {FormatWeight(groupWeight)})";

            return FormatWeight(source.RandomWeight);
        }

        private static string BuildAxesListing()
        {
            var store = WorldEventManager.Store;
            var lines = new List<string> { $"axis folder: {store.ResolvedFolder ?? "none"}" };

            foreach (var source in store.Sources.Values.OrderBy(s => s.Id, StringComparer.Ordinal))
            {
                lines.Add($"source {source.Id}: {source.DisplayName}, geometry={source.GeometryKind} " +
                          $"interval={source.EffectiveWaveIntervalSeconds}s maxAlive={source.EffectiveMaxAlive} " +
                          $"compatibleGoals={JoinOrNone(source.CompatibleGoals)} " +
                          $"random={DescribeSourceRandom(store, source)}");
            }

            foreach (var boss in store.Bosses.Values.OrderBy(b => b.Id, StringComparer.Ordinal))
                lines.Add($"boss {boss.Id}: {boss.DisplayName}" + DescribeBossPins(boss));

            foreach (var goal in store.Goals.Values.OrderBy(g => g.Id, StringComparer.Ordinal))
            {
                lines.Add($"goal {goal.Id}: {goal.DisplayName}, type={goal.TypeKind} " +
                          $"count={FormatCount(goal.Count)} mvpRule={goal.RuleKind} random={FormatWeight(goal.RandomWeight)}");
            }

            foreach (var reward in store.Rewards.Values.OrderBy(r => r.Id, StringComparer.Ordinal))
            {
                var poolSuffix = reward.CacheWcids != null && reward.CacheWcids.Count > 0
                    ? $" cachePoolOnSuccess=[{string.Join(",", reward.CacheWcids)}]"
                    : string.Empty;

                // coalWcid is OPTIONAL, so report the inert case in words rather than printing a bare 0 an
                // operator would have to know how to read. This is the only place the participation payout
                // is visible without reading the axis file off disk.
                var coalSuffix = reward.CoalWcid != 0
                    ? $" coal={reward.CoalWcid}"
                    : " coal=none (participation payout inert for this axis)";

                lines.Add($"reward {reward.Id}: {reward.DisplayName}, successCrate={reward.SuccessCrateWcid} " +
                          $"consolationCrate={reward.ConsolationCrateWcid} cacheOnFailure={reward.CacheWcid}{poolSuffix}{coalSuffix}, " +
                          $"gates: char={reward.GateByCharacter} account={reward.GateByAccount} ip={reward.GateByIp}");
            }

            foreach (var anchor in store.Anchors.Values.OrderBy(a => a.Id, StringComparer.Ordinal))
                lines.Add($"anchor {anchor.Id}: {anchor.DisplayName}");

            foreach (var diagnostic in store.Diagnostics)
                lines.Add($"diagnostic: {diagnostic}");

            return string.Join("\n", lines);
        }

        private static string BuildFamiliesListing()
        {
            var store = WorldEventManager.Store;
            var catalog = WorldEventManager.Catalog;

            var ids = new SortedSet<string>(StringComparer.Ordinal);

            foreach (var id in catalog.Families.Keys)
                ids.Add(id);

            foreach (var id in store.Families.Keys)
                ids.Add(id);

            var lines = ids.Select(id => catalog.DescribeCoverage(id)).ToList();

            foreach (var diagnostic in catalog.Diagnostics)
                lines.Add($"diagnostic: {diagnostic}");

            return lines.Count == 0 ? "no families" : string.Join("\n", lines);
        }

        private static string FormatCount(ScaledCount count)
        {
            return count == null ? "n/a" : $"base={count.Base} perParticipant={count.PerParticipant} cap={count.Cap}";
        }

        /// <summary>The list line's tail for a boss that brings pins of its own (empty for an ordinary boss, so existing lines are unchanged).</summary>
        internal static string DescribeBossPins(BossDef boss)
        {
            var parts = new List<string>();

            if (boss.ManualOnly)
                parts.Add("manualOnly");

            if (boss.MinionFamilyIds != null && boss.MinionFamilyIds.Count > 0)
                parts.Add($"minions={string.Join("+", boss.MinionFamilyIds)}");

            if (!string.IsNullOrEmpty(boss.RewardId))
                parts.Add($"reward={boss.RewardId}");

            return parts.Count == 0 ? string.Empty : " [" + string.Join(", ", parts) + "]";
        }

        private static string JoinOrNone(List<string> ids)
        {
            return ids == null || ids.Count == 0 ? "none" : string.Join(",", ids);
        }

        /// <summary>
        /// Null-safe: CommandHandlerFlag.None (deliberately - status/list/reload/simulate must work from
        /// the console per TECH-DESIGN 2.14/5.3) means CommandManager both permits and actually invokes
        /// this handler with session == null for console dispatch. CommandHandlerHelper.WriteOutputInfo
        /// already routes a null session to log.Info instead of a network send, so every reply - success,
        /// error, or the outer catch's "worldevent: &lt;message&gt;" - reaches the console operator instead
        /// of NREing silently.
        /// </summary>
        private static void Reply(Session session, string message)
        {
            CommandHandlerHelper.WriteOutputInfo(session, message, ChatMessageType.Broadcast);
        }

        private static void Audit(Session session, string message)
        {
            PlayerManager.BroadcastToAuditChannel(session?.Player, $"[WORLDEVENT] {message}");
        }

        // ---------------------------------------------------------------------------------------------
        // Parser (TECH-DESIGN D6 / 2.14) - pure static, public, no reflection needed for tests.
        // ---------------------------------------------------------------------------------------------

        public class WorldEventStartArgs
        {
            public string Preset { get; set; }

            /// <summary>The leading "random" token (case-insensitive). Mutually exclusive with Preset.</summary>
            public bool Random { get; set; }

            public bool Here { get; set; }
            public string AnchorId { get; set; }
            public string SourceId { get; set; }

            /// <summary>
            /// "--family a" or "--family a,b" (two-family composition, 2026-08-29). Empty when the flag was
            /// not passed, which on "start random" is the signal to ROLL a pair.
            /// </summary>
            public List<string> FamilyIds { get; set; } = new List<string>();

            /// <summary>The first parsed family id, or null. Convenience for callers and tests that only ever deal in one.</summary>
            public string FamilyId => FamilyIds != null && FamilyIds.Count > 0 ? FamilyIds[0] : null;

            public string BossId { get; set; }
            public string GoalId { get; set; }
            public string RewardId { get; set; }

            /// <summary>"--hazard &lt;x&gt;", lowercased: random | none | wisps | balls | rain. Null when the flag was not passed (the source default).</summary>
            public string Hazard { get; set; }

            /// <summary>"--element &lt;x&gt;", lowercased: fire | acid | frost | lightning | earth. Null when the flag was not passed.</summary>
            public string Element { get; set; }

            /// <summary>"--warlords a,b": two distinct named-boss ids, side A first (a Battle's warlords). Null when the flag was not passed.</summary>
            public List<string> WarlordIds { get; set; }

            public bool Dry { get; set; }

            /// <summary>
            /// "--min-duration &lt;seconds&gt;" (TECH-DESIGN 2.15). Defaults to the run default rather than
            /// to 0, so omitting the flag is not the same as asking for no minimum.
            /// </summary>
            public int MinDurationSeconds { get; set; } = WorldEvent.DefaultMinDurationSeconds;

            /// <summary>
            /// "--teaser &lt;seconds&gt;". Null when the flag was not passed, which is the signal to use the
            /// world_events_teaser_lead_seconds tunable (WorldEventRequest.TeaserLeadSeconds).
            /// </summary>
            public int? TeaserLeadSeconds { get; set; }
        }

        public class WorldEventSimulateArgs
        {
            public int Players { get; set; } = 8;
            public int Level { get; set; } = 100;
            public string SourceId { get; set; }

            /// <summary>"--family a" or "--family a,b" (two-family composition, 2026-08-29).</summary>
            public List<string> FamilyIds { get; set; } = new List<string>();

            /// <summary>The first parsed family id, or null. Convenience for callers and tests that only ever deal in one.</summary>
            public string FamilyId => FamilyIds != null && FamilyIds.Count > 0 ? FamilyIds[0] : null;

            public string GoalId { get; set; }
        }

        public class WorldEventSceneArgs
        {
            public string SourceId { get; set; }
            public int Players { get; set; } = 1;
            public float Yaw { get; set; }
        }

        /// <summary>
        /// Parses the arguments to "/worldevent start" (everything after the "start" token itself). Pure,
        /// no engine dependency (D6).
        /// </summary>
        public static bool TryParseStartArgs(string[] args, out WorldEventStartArgs parsed, out string error)
        {
            parsed = null;
            error = null;

            args ??= Array.Empty<string>();

            var result = new WorldEventStartArgs();

            var i = 0;

            if (args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal))
            {
                if (string.Equals(args[0], "random", StringComparison.OrdinalIgnoreCase))
                    result.Random = true;
                else
                    result.Preset = args[0];

                i = 1;
            }

            var hereSeen = false;
            var anchorSeen = false;

            while (i < args.Length)
            {
                var flag = args[i].ToLowerInvariant();

                switch (flag)
                {
                    case "--here":
                        result.Here = true;
                        hereSeen = true;
                        i++;
                        break;

                    case "--dry":
                        result.Dry = true;
                        i++;
                        break;

                    case "--anchor":
                        if (!TryTakeValue(args, ref i, flag, out var anchorId, out error))
                            return false;
                        result.AnchorId = anchorId.ToLowerInvariant();
                        anchorSeen = true;
                        break;

                    case "--source":
                        if (!TryTakeValue(args, ref i, flag, out var sourceId, out error))
                            return false;
                        result.SourceId = sourceId.ToLowerInvariant();
                        break;

                    case "--family":
                        if (!TryTakeValue(args, ref i, flag, out var familyId, out error))
                            return false;
                        if (!TrySplitFamilyIds(familyId, out var startFamilyIds, out error))
                            return false;
                        result.FamilyIds = startFamilyIds;
                        break;

                    case "--boss":
                        if (!TryTakeValue(args, ref i, flag, out var bossId, out error))
                            return false;
                        result.BossId = bossId.ToLowerInvariant();
                        break;

                    case "--goal":
                        if (!TryTakeValue(args, ref i, flag, out var goalId, out error))
                            return false;
                        result.GoalId = goalId.ToLowerInvariant();
                        break;

                    case "--reward":
                        if (!TryTakeValue(args, ref i, flag, out var rewardId, out error))
                            return false;
                        result.RewardId = rewardId.ToLowerInvariant();
                        break;

                    case "--hazard":
                        if (!TryTakeValue(args, ref i, flag, out var hazardRaw, out error))
                            return false;

                        if (!WorldEventHazards.TryNormalizeRequest(hazardRaw, out var hazardWord, out var hazardError) || hazardWord == null)
                        {
                            error = $"--hazard must be one of {string.Join(", ", WorldEventHazards.RequestWords)}";
                            return false;
                        }

                        result.Hazard = hazardWord;
                        break;

                    case "--element":
                        if (!TryTakeValue(args, ref i, flag, out var elementRaw, out error))
                            return false;

                        if (!WorldEventElementPin.TryNormalize(elementRaw, out var elementWord, out var elementError) || elementWord == null)
                        {
                            error = $"--{elementError ?? "element needs a value: " + string.Join(", ", WorldEventElementPin.Words)}";
                            return false;
                        }

                        result.Element = elementWord;
                        break;

                    case "--warlords":
                        if (!TryTakeValue(args, ref i, flag, out var warlordsRaw, out error))
                            return false;

                        if (!WorldEventWarlordPin.TrySplit(warlordsRaw, out var warlordIds, out var warlordsError))
                        {
                            error = $"--{warlordsError}";
                            return false;
                        }

                        result.WarlordIds = warlordIds;
                        break;

                    case "--min-duration":
                        if (!TryTakeValue(args, ref i, flag, out var minDurationRaw, out error))
                            return false;

                        if (!int.TryParse(minDurationRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minDuration)
                            || minDuration < 0)
                        {
                            error = "--min-duration needs a whole number of seconds, 0 or more";
                            return false;
                        }

                        // The upper bound is checked against the run's MAXIMUM duration, which lives on the
                        // request rather than in the arg list, so WorldEvent.ValidateDurations owns it and
                        // WorldEventManager.TryStart is where it fires (TECH-DESIGN 2.15).
                        result.MinDurationSeconds = minDuration;
                        break;

                    case "--teaser":
                        if (!TryTakeValue(args, ref i, flag, out var teaserRaw, out error))
                            return false;

                        if (!int.TryParse(teaserRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var teaserLead)
                            || teaserLead < 0)
                        {
                            error = "--teaser needs a whole number of seconds, 0 or more";
                            return false;
                        }

                        if (teaserLead > WorldEvent.MaxTeaserLeadSeconds)
                        {
                            error = $"--teaser cannot exceed {WorldEvent.MaxTeaserLeadSeconds} seconds";
                            return false;
                        }

                        result.TeaserLeadSeconds = teaserLead;
                        break;

                    default:
                        error = $"unknown flag {args[i]}";
                        return false;
                }
            }

            if (hereSeen && anchorSeen)
            {
                error = "use --here or --anchor, not both";
                return false;
            }

            if (!hereSeen && !anchorSeen)
            {
                error = "one of --here or --anchor is required";
                return false;
            }

            parsed = result;
            return true;
        }

        /// <summary>
        /// Parses the arguments to "/worldevent simulate" (everything after the "simulate" token itself).
        /// Pure, no engine dependency (D6).
        /// </summary>
        public static bool TryParseSimulateArgs(string[] args, out WorldEventSimulateArgs parsed, out string error)
        {
            parsed = null;
            error = null;

            args ??= Array.Empty<string>();

            var result = new WorldEventSimulateArgs();

            var i = 0;

            while (i < args.Length)
            {
                var flag = args[i].ToLowerInvariant();

                switch (flag)
                {
                    case "--players":
                        if (!TryTakeValue(args, ref i, flag, out var playersRaw, out error))
                            return false;

                        if (!int.TryParse(playersRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var players) || players <= 0)
                        {
                            error = "--players needs a positive integer";
                            return false;
                        }

                        result.Players = players;
                        break;

                    case "--level":
                        if (!TryTakeValue(args, ref i, flag, out var levelRaw, out error))
                            return false;

                        if (!int.TryParse(levelRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var level) || level <= 0)
                        {
                            error = "--level needs a positive integer";
                            return false;
                        }

                        result.Level = level;
                        break;

                    case "--source":
                        if (!TryTakeValue(args, ref i, flag, out var sourceId, out error))
                            return false;
                        result.SourceId = sourceId.ToLowerInvariant();
                        break;

                    case "--family":
                        if (!TryTakeValue(args, ref i, flag, out var familyId, out error))
                            return false;
                        if (!TrySplitFamilyIds(familyId, out var simulateFamilyIds, out error))
                            return false;
                        result.FamilyIds = simulateFamilyIds;
                        break;

                    case "--goal":
                        if (!TryTakeValue(args, ref i, flag, out var goalId, out error))
                            return false;
                        result.GoalId = goalId.ToLowerInvariant();
                        break;

                    default:
                        error = $"unknown flag {args[i]}";
                        return false;
                }
            }

            parsed = result;
            return true;
        }

        /// <summary>
        /// Splits a "--family" value into one or two lowercased ids (two-family composition, 2026-08-29).
        /// Shared by start and simulate so the two can never disagree about what is accepted.
        ///
        /// Refusals, each with its own message: an empty element ("a,", ",b", "a,,b"), the same id twice,
        /// and more than <see cref="WorldEventComposer.MaxComposedFamilies"/> ids. Refused HERE rather than
        /// left to the composer so an admin gets the mistake back before anything is composed, but the
        /// composer checks the same three things anyway - it is reachable from paths that never parse a
        /// command line.
        /// </summary>
        public static bool TrySplitFamilyIds(string raw, out List<string> familyIds, out string error)
        {
            familyIds = new List<string>();
            error = null;

            var parts = (raw ?? "").Split(',');

            foreach (var part in parts)
            {
                var id = part.Trim().ToLowerInvariant();

                if (id.Length == 0)
                {
                    error = "--family takes one or two family ids separated by a comma, with no empty entries";
                    return false;
                }

                if (familyIds.Contains(id, StringComparer.Ordinal))
                {
                    error = $"--family lists '{id}' twice - a run's two families must be different";
                    return false;
                }

                familyIds.Add(id);
            }

            if (familyIds.Count > WorldEventComposer.MaxComposedFamilies)
            {
                error = $"--family takes at most {WorldEventComposer.MaxComposedFamilies} family ids, got {familyIds.Count}";
                familyIds = new List<string>();
                return false;
            }

            return true;
        }

        /// <summary>
        /// Parses the arguments to "/worldevent scene &lt;sourceId&gt;" (everything after "scene" itself,
        /// including the source id token - "clear"/"list" are intercepted by HandleScene before this is
        /// called). Pure, no engine dependency (D6).
        /// </summary>
        public static bool TryParseSceneArgs(string[] args, out WorldEventSceneArgs parsed, out string error)
        {
            parsed = null;
            error = null;

            args ??= Array.Empty<string>();

            if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
            {
                error = "a source theme id is required";
                return false;
            }

            var result = new WorldEventSceneArgs { SourceId = args[0].ToLowerInvariant() };

            var i = 1;

            while (i < args.Length)
            {
                var flag = args[i].ToLowerInvariant();

                switch (flag)
                {
                    case "--players":
                        if (!TryTakeValue(args, ref i, flag, out var playersRaw, out error))
                            return false;

                        if (!int.TryParse(playersRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var players) || players < 0)
                        {
                            error = "--players needs a non-negative integer";
                            return false;
                        }

                        result.Players = players;
                        break;

                    case "--yaw":
                        if (!TryTakeValue(args, ref i, flag, out var yawRaw, out error))
                            return false;

                        if (!float.TryParse(yawRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var yaw) || !float.IsFinite(yaw))
                        {
                            error = "--yaw needs a finite number";
                            return false;
                        }

                        result.Yaw = yaw;
                        break;

                    default:
                        error = $"unknown flag {args[i]}";
                        return false;
                }
            }

            parsed = result;
            return true;
        }

        private static bool TryTakeValue(string[] args, ref int i, string flag, out string value, out string error)
        {
            value = null;
            error = null;

            if (i + 1 >= args.Length)
            {
                error = $"{flag} needs a value";
                return false;
            }

            value = args[i + 1];
            i += 2;
            return true;
        }
    }
}
