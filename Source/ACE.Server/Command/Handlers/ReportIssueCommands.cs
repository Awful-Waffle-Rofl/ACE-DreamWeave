using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

using log4net;

using ACE.Common;
using ACE.Entity.Enum;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WorldObjects;

namespace ACE.Server.Command.Handlers
{
    /// <summary>
    /// @reportissue reply text. The "[ISSUE] " lines are a wire contract parsed by the web client: keep them byte-exact.
    /// The web client matches success with ^\[ISSUE\] Report (R-[A-Z0-9]{4,8}) sent\. Thank you!$ and shows any other
    /// "[ISSUE] " line verbatim.
    /// </summary>
    internal static class ReportIssueCommandText
    {
        internal const string Prefix = "[ISSUE] ";
        internal const string DisabledText = "[ISSUE] Issue reports are turned off on this server.";
        internal const string DailyLimitText = "[ISSUE] You have reached today's report limit. Please post on Discord instead.";
        internal const string TooShortText = "[ISSUE] Please describe the issue (at least 10 characters).";

        internal static string Sent(string reportId) => $"[ISSUE] Report {reportId} sent. Thank you!";

        internal static string Cooldown(int seconds) => $"[ISSUE] You are sending reports too quickly. Try again in {seconds} seconds.";
    }

    /// <summary>The parsed inbound command text.</summary>
    internal sealed class ParsedIssueReport
    {
        public string Category = "other";
        public string Description = "";

        /// <summary>Client diagnostics in arrival order, already sanitised and capped.</summary>
        public List<KeyValuePair<string, string>> Diagnostics = new List<KeyValuePair<string, string>>();
    }

    /// <summary>Pure parser for the @reportissue wire format (v1 header form and plain typed text).</summary>
    internal static class ReportIssueParser
    {
        internal const int MinDescriptionLength = 10;
        internal const int MaxDescriptionLength = 1000;
        internal const int MaxDiagnosticKeys = 20;
        internal const int MaxKeyLength = 16;
        internal const int MaxValueLength = 120;

        internal static readonly string[] Categories = { "bug", "stuck", "graphics", "performance", "disconnect", "quest", "other" };

        internal static ParsedIssueReport Parse(string raw)
        {
            var result = new ParsedIssueReport();
            var text = (raw ?? "").Trim();

            if (!text.StartsWith("v1|", StringComparison.Ordinal))
            {
                result.Description = CleanDescription(text);
                return result;
            }

            // Header runs from after "v1|" to the first "||"; everything after is the description, verbatim.
            var end = text.IndexOf("||", 2, StringComparison.Ordinal);
            string header, description;
            if (end < 0)
            {
                header = text.Substring(3);
                description = "";
            }
            else
            {
                header = end >= 3 ? text.Substring(3, end - 3) : "";
                description = text.Substring(end + 2);
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var field in header.Split('|'))
            {
                var eq = field.IndexOf('=');
                if (eq <= 0)
                    continue;

                var key = field.Substring(0, eq).Trim().ToLowerInvariant();
                var value = CollapseToLine(field.Substring(eq + 1));

                if (key == "cat")
                {
                    var cat = value.Trim().ToLowerInvariant();
                    if (Array.IndexOf(Categories, cat) >= 0)
                        result.Category = cat;
                    continue;
                }

                if (!IsValidKey(key) || !seen.Add(key) || result.Diagnostics.Count >= MaxDiagnosticKeys)
                    continue;

                result.Diagnostics.Add(new KeyValuePair<string, string>(key, Truncate(value, MaxValueLength)));
            }

            result.Description = CleanDescription(description);
            return result;
        }

        private static bool IsValidKey(string key)
        {
            if (key.Length == 0 || key.Length > MaxKeyLength)
                return false;

            foreach (var c in key)
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_'))
                    return false;

            return true;
        }

        /// <summary>Trim, drop control characters except newline/tab, cap at 1000 chars with a "..." suffix.</summary>
        internal static string CleanDescription(string text)
        {
            var sb = new StringBuilder();
            foreach (var c in (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n'))
                if (c == '\n' || c == '\t' || !char.IsControl(c))
                    sb.Append(c);

            var s = sb.ToString().Trim();
            return s.Length > MaxDescriptionLength ? SafeCut(s, MaxDescriptionLength - 3) + "..." : s;
        }

        internal static string CollapseToLine(string text)
        {
            var sb = new StringBuilder();
            foreach (var c in text ?? "")
                sb.Append(char.IsControl(c) ? ' ' : c);
            return sb.ToString().Trim();
        }

        internal static string Truncate(string text, int max)
            => text == null ? "" : text.Length <= max ? text : SafeCut(text, max);

        /// <summary>Cut to at most max chars without leaving half a surrogate pair.</summary>
        private static string SafeCut(string text, int max)
        {
            if (text.Length <= max)
                return text;
            if (max > 0 && char.IsHighSurrogate(text[max - 1]))
                max--;
            return text.Substring(0, max);
        }

        internal static string DisplayCategory(string cat)
            => string.IsNullOrEmpty(cat) ? "Other" : char.ToUpperInvariant(cat[0]) + cat.Substring(1);
    }

    /// <summary>
    /// In-memory per-ACCOUNT report limiter: a cooldown between reports and a rolling-24-hour cap. Only reports passed to
    /// Record count (the handler records after a report is accepted). The clock is injected for tests.
    /// </summary>
    internal sealed class ReportIssueLimiter
    {
        private readonly Func<DateTime> utcNow;
        private readonly Dictionary<uint, List<DateTime>> sent = new Dictionary<uint, List<DateTime>>();
        private readonly object sync = new object();

        internal static readonly TimeSpan Window = TimeSpan.FromHours(24);

        public ReportIssueLimiter(Func<DateTime> utcNow = null)
        {
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        internal static readonly ReportIssueLimiter Live = new ReportIssueLimiter();

        public enum Verdict { Allowed, Cooldown, DailyLimit }

        /// <summary>Checks without recording. remainingSeconds is the ceiling of the wait, at least 1, only for Cooldown.</summary>
        public Verdict Check(uint accountId, int cooldownSeconds, int dailyLimit, out int remainingSeconds)
        {
            remainingSeconds = 0;
            var now = utcNow();

            lock (sync)
            {
                if (!sent.TryGetValue(accountId, out var list))
                    return Verdict.Allowed;

                list.RemoveAll(t => now - t >= Window);

                if (list.Count == 0)
                {
                    sent.Remove(accountId);
                    return Verdict.Allowed;
                }

                if (dailyLimit > 0 && list.Count >= dailyLimit)
                    return Verdict.DailyLimit;

                var elapsed = (now - list[list.Count - 1]).TotalSeconds;
                if (cooldownSeconds > 0 && elapsed < cooldownSeconds)
                {
                    remainingSeconds = Math.Max(1, (int)Math.Ceiling(cooldownSeconds - elapsed));
                    return Verdict.Cooldown;
                }

                return Verdict.Allowed;
            }
        }

        public void Record(uint accountId, int dailyLimit = 0)
        {
            var now = utcNow();

            lock (sync)
            {
                if (!sent.TryGetValue(accountId, out var list))
                    sent[accountId] = list = new List<DateTime>();

                list.RemoveAll(t => now - t >= Window);
                list.Add(now);

                var cap = Math.Max(dailyLimit, 1);
                if (list.Count > cap)
                    list.RemoveRange(0, list.Count - cap);
            }
        }

        internal int TrackedEntries(uint accountId)
        {
            lock (sync)
                return sent.TryGetValue(accountId, out var list) ? list.Count : 0;
        }
    }

    /// <summary>The authoritative server-side facts about one report, already formatted for display.</summary>
    internal sealed class IssueReport
    {
        public string Id;
        public string Category = "other";
        public string Description = "";
        public List<KeyValuePair<string, string>> Diagnostics = new List<KeyValuePair<string, string>>();

        public string CharacterName = "";
        public string AccountName = "";
        public uint AccountId;
        public string CharacterGuid = "";
        public string Level = "?";
        public string Location = "";
        public string Landblock = "";
        public string Realm = "";
        public string PkStatus = "";
        public string Vitals = "";
        public string Combat = "";
        public string OnlineTime = "";
        public DateTime UtcTime;
        public string Build = "";
    }

    /// <summary>Pure id generation, log line and Discord payload building for an issue report.</summary>
    internal static class ReportIssueBuilder
    {
        internal const string IdAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
        internal const int EmbedColor = 0xE67E22;

        internal const int MaxThreadName = 100;
        internal const int ThreadSnippetLength = 60;
        internal const int MaxTitle = 256;
        internal const int MaxDescription = 4096;
        internal const int MaxFieldValue = 1024;
        internal const int MaxEmbedTotal = 6000;

        internal static string NewId(Random rng = null)
        {
            rng ??= Random.Shared;
            var chars = new char[5];
            for (var i = 0; i < chars.Length; i++)
                chars[i] = IdAlphabet[rng.Next(IdAlphabet.Length)];
            return "R-" + new string(chars);
        }

        internal static string BuildLogLine(IssueReport r)
        {
            var desc = ReportIssueParser.CollapseToLine(r.Description);
            return $"[ISSUE] {r.Id} char=\"{r.CharacterName}\" account=\"{r.AccountName}\" ({r.AccountId}) loc={r.Location} cat={r.Category} desc=\"{desc}\"";
        }

        internal static string BuildThreadName(IssueReport r)
        {
            var snippet = ReportIssueParser.CollapseToLine(r.Description);
            snippet = System.Text.RegularExpressions.Regex.Replace(snippet, @"\s+", " ");
            snippet = ReportIssueParser.Truncate(snippet, ThreadSnippetLength);
            return ReportIssueParser.Truncate($"{r.Id} {ReportIssueParser.DisplayCategory(r.Category)}: {snippet}", MaxThreadName);
        }

        internal static string BuildCharacterField(IssueReport r)
        {
            var sb = new StringBuilder();
            sb.Append($"Account: {r.AccountName} ({r.AccountId})\n");
            sb.Append($"Guid: {r.CharacterGuid}\n");
            sb.Append($"Level: {r.Level}\n");
            sb.Append($"PK: {r.PkStatus}\n");
            sb.Append($"Vitals: {r.Vitals}");
            if (!string.IsNullOrEmpty(r.Combat))
                sb.Append($"\nCombat: {r.Combat}");
            return sb.ToString();
        }

        internal static string BuildLocationField(IssueReport r)
        {
            var sb = new StringBuilder();
            sb.Append($"{r.Location}\nLandblock: {r.Landblock}");
            if (!string.IsNullOrEmpty(r.Realm))
                sb.Append($"\nRealm: {r.Realm}");
            return sb.ToString();
        }

        internal static string BuildSessionField(IssueReport r)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(r.OnlineTime))
                sb.Append($"Online: {r.OnlineTime}\n");
            sb.Append($"UTC: {r.UtcTime:yyyy-MM-dd HH:mm:ss}");
            if (!string.IsNullOrEmpty(r.Build))
                sb.Append($"\nBuild: {r.Build}");
            return sb.ToString();
        }

        internal static string BuildClientField(IssueReport r)
            => string.Join("\n", r.Diagnostics.Select(d => $"{d.Key}: {d.Value}"));

        /// <summary>
        /// The webhook JSON for one report. Forum channels need thread_name; allowed_mentions is empty so nothing pings.
        /// Total embed text (title + description + field names + values) is kept at or under 6000 chars, cutting the
        /// Client field first and then the description.
        /// </summary>
        internal static string BuildPayload(IssueReport r)
        {
            var title = ReportIssueParser.Truncate($"{r.Id} - {ReportIssueParser.DisplayCategory(r.Category)} - {r.CharacterName}", MaxTitle);
            var description = ReportIssueParser.Truncate(r.Description, MaxDescription);

            var fields = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("Location", ReportIssueParser.Truncate(BuildLocationField(r), MaxFieldValue)),
                new KeyValuePair<string, string>("Character", ReportIssueParser.Truncate(BuildCharacterField(r), MaxFieldValue)),
                new KeyValuePair<string, string>("Session", ReportIssueParser.Truncate(BuildSessionField(r), MaxFieldValue)),
            };

            var client = ReportIssueParser.Truncate(BuildClientField(r), MaxFieldValue);
            var hasClient = client.Length > 0;

            int Total() => title.Length + description.Length
                + fields.Sum(f => f.Key.Length + f.Value.Length)
                + (hasClient ? "Client".Length + client.Length : 0);

            var over = Total() - MaxEmbedTotal;
            if (over > 0 && hasClient)
            {
                client = ReportIssueParser.Truncate(client, Math.Max(0, client.Length - over));
                hasClient = client.Length > 0;
                over = Total() - MaxEmbedTotal;
            }
            if (over > 0)
                description = ReportIssueParser.Truncate(description, Math.Max(0, description.Length - over));

            if (hasClient)
                fields.Add(new KeyValuePair<string, string>("Client", client));

            var payload = new Dictionary<string, object>
            {
                ["thread_name"] = BuildThreadName(r),
                ["allowed_mentions"] = new Dictionary<string, object> { ["parse"] = Array.Empty<string>() },
                ["embeds"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["title"] = title,
                        ["description"] = description,
                        ["color"] = EmbedColor,
                        ["fields"] = fields.Select(f => new Dictionary<string, object>
                        {
                            ["name"] = f.Key,
                            ["value"] = f.Value,
                            ["inline"] = false,
                        }).ToArray(),
                    },
                },
            };

            return JsonSerializer.Serialize(payload);
        }
    }

    /// <summary>
    /// @reportissue (also /reportissue, rewritten in GameActionTalk): files an in-game issue report. The server adds the
    /// authoritative character and location facts, rate-limits per account, logs the report and queues one Discord forum
    /// post. The reply is a single System chat line (see ReportIssueCommandText).
    /// </summary>
    public static class ReportIssueCommands
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>
        /// True for "/reportissue" and "/reportissue ...": acclient does not ship the command, so GameActionTalk rewrites it
        /// onto the "@" path before the chat fallthrough. "/reportissueX" is left alone as ordinary chat.
        /// </summary>
        internal static bool IsReportIssueSlashCommand(string message)
        {
            const string word = "/reportissue";

            if (string.IsNullOrEmpty(message) || !message.StartsWith(word, StringComparison.OrdinalIgnoreCase))
                return false;

            // CommandManager.ParseCommand splits on ' ' only, so only a space may follow the word.
            return message.Length == word.Length || message[word.Length] == ' ';
        }

        private static int relayWarned;

        [CommandHandler("reportissue", AccessLevel.Player, CommandHandlerFlag.RequiresWorld, includeRaw: true, parameterCount: -1,
            description: "Send an issue report to the DreamWeave team.", usage: "<what went wrong>")]
        public static void HandleReportIssue(Session session, params string[] parameters)
        {
            var player = session?.Player;

            if (player == null)
                return;

            var raw = parameters != null && parameters.Length > 0 ? parameters[0] : "";

            var enabled = PropertyManager.GetBool("issue_report_enabled").Item;
            var cooldown = (int)Math.Clamp(PropertyManager.GetLong("issue_report_cooldown_seconds").Item, 0L, 86400L);
            var dailyLimit = (int)Math.Clamp(PropertyManager.GetLong("issue_report_daily_limit").Item, 0L, 10000L);

            var reply = Execute(ReportIssueLimiter.Live, enabled, cooldown, dailyLimit, session.AccountId, raw,
                parsed => BuildReport(session, player, parsed), out var report);

            if (report != null)
            {
                log.Info(ReportIssueBuilder.BuildLogLine(report));
                DiscordRelayManager.QueueIssue(ReportIssueBuilder.BuildPayload(report));

                if (!DiscordRelayManager.IssuesRelayActive && System.Threading.Interlocked.Exchange(ref relayWarned, 1) == 0)
                    log.Warn("[ISSUE] Issue reports are only going to the server log: discord_relay_enabled is off or discord_webhook_url_issues is empty.");
            }

            session.Network.EnqueueSend(new GameMessageSystemChat(reply, ChatMessageType.System));
        }

        /// <summary>
        /// The decision logic, free of Session/Player/PropertyManager. Returns the reply line; report is non-null only when
        /// the report was accepted (and recorded against the account's limits).
        /// </summary>
        internal static string Execute(ReportIssueLimiter limiter, bool enabled, int cooldownSeconds, int dailyLimit, uint accountId,
            string raw, Func<ParsedIssueReport, IssueReport> buildReport, out IssueReport report)
        {
            report = null;

            if (!enabled)
                return ReportIssueCommandText.DisabledText;

            var parsed = ReportIssueParser.Parse(raw);

            if (parsed.Description.Length < ReportIssueParser.MinDescriptionLength)
                return ReportIssueCommandText.TooShortText;

            switch (limiter.Check(accountId, cooldownSeconds, dailyLimit, out var remaining))
            {
                case ReportIssueLimiter.Verdict.DailyLimit:
                    return ReportIssueCommandText.DailyLimitText;
                case ReportIssueLimiter.Verdict.Cooldown:
                    return ReportIssueCommandText.Cooldown(remaining);
            }

            // Build first: a throwing build must not spend the account's quota.
            var built = buildReport(parsed);
            limiter.Record(accountId, dailyLimit);

            report = built;
            return ReportIssueCommandText.Sent(report.Id);
        }

        private static IssueReport BuildReport(Session session, Player player, ParsedIssueReport parsed)
        {
            var loc = player.Location;
            var now = DateTime.UtcNow;

            var report = new IssueReport
            {
                Id = ReportIssueBuilder.NewId(),
                Category = parsed.Category,
                Description = parsed.Description,
                Diagnostics = parsed.Diagnostics,
                CharacterName = player.Name ?? "",
                AccountName = session.Account ?? "",
                AccountId = session.AccountId,
                CharacterGuid = $"0x{player.Guid.Full:X8}",
                Level = player.Level?.ToString() ?? "?",
                Location = loc?.ToLOCString() ?? "unknown",
                Landblock = loc != null ? $"0x{loc.LandblockId.Landblock:X4}" : "unknown",
                Realm = loc != null ? $"{loc.RealmID} (instance 0x{loc.Instance:X8})" : "",
                PkStatus = player.PlayerKillerStatus.ToString(),
                Vitals = $"HP {player.Health.Current}/{player.Health.MaxValue}, Stam {player.Stamina.Current}/{player.Stamina.MaxValue}, Mana {player.Mana.Current}/{player.Mana.MaxValue}",
                Combat = player.CombatMode != CombatMode.NonCombat ? player.CombatMode.ToString() : "",
                UtcTime = now,
                Build = ServerBuildInfo.FullVersion,
            };

            var login = player.LoginTimestamp;
            if (login.HasValue && login.Value > 0)
            {
                var online = TimeSpan.FromSeconds(Math.Max(0, Time.GetUnixTime() - login.Value));
                report.OnlineTime = $"{(int)online.TotalHours}h {online.Minutes}m";
            }

            return report;
        }
    }
}
