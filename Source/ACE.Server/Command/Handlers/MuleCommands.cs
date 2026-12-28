using System;
using System.Collections.Generic;

using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WorldObjects;

namespace ACE.Server.Command.Handlers
{
    /// <summary>
    /// Mule Vendor (Docs/MuleVendor/DESIGN.md section 13, and the audit half of section 10): the
    /// player-facing /mule command family - summon, grant, revoke, access, log.
    ///
    /// House pattern (DESIGN 11.1, /dn's template at PlayerCommands.cs:1244-1256): this handler is
    /// thin. It only parses and validates parameters, then delegates every piece of actual work to a
    /// HandleActionX method on Player. Nothing here touches AccountVaultStore, AccountVaultManager or
    /// MuleSummonHandler directly.
    /// </summary>
    public static class MuleCommands
    {
        [CommandHandler("mule", AccessLevel.Player, CommandHandlerFlag.RequiresWorld, 0,
            "Summon your account vault's vendor, or manage who can use it.",
            MuleCommandParser.HelpText)]
        public static void HandleMule(Session session, params string[] parameters)
        {
            var player = session.Player;

            if (player == null)
                return;

            // PvP template (economy lock): no mule vault while templated.
            if (player.PvpTemplateRefuses(ACE.Server.Pvp.Templates.PvpTemplateAction.Mule))
                return;

            Dispatch(MuleCommandParser.Parse(parameters), new PlayerMuleCommandTarget(player));
        }

        /// <summary>
        /// Fix round 1, F1: the dispatch switch itself, pulled out of <see cref="HandleMule"/> and
        /// driven through <see cref="IMuleCommandTarget"/> so it is reachable from a test with no live
        /// Session/Player - see MuleCommandDispatchTests.cs. Before this fix nothing in the test suite
        /// executed this switch at all: transposing the Grant and Revoke arms made "/mule grant Bob
        /// withdraw" REVOKE and "/mule revoke Bob" GRANT WITHDRAW ACCESS while the full suite stayed
        /// green (confirmed locally - see the fix's report for the before line).
        /// </summary>
        /// <summary>
        /// Fix round B, B1: pure recognition of a leading "/mule" slash command, extracted so
        /// GameActionTalk.Handle can intercept it BEFORE its "@" command branch with no live Session -
        /// see GameActionTalk.cs's own remarks for why this one command earns that intercept.
        ///
        /// A bare "/mule" (no arguments) matches. "/mule ..." with anything after the word matches only
        /// when the next character is whitespace, so "/mulesomething" is a different word entirely and
        /// is left alone to fall through as ordinary chat like any other unrecognised text.
        /// </summary>
        internal static bool IsMuleSlashCommand(string message)
        {
            if (string.IsNullOrEmpty(message) || !message.StartsWith("/mule", StringComparison.OrdinalIgnoreCase))
                return false;

            return message.Length == 5 || char.IsWhiteSpace(message[5]);
        }

        /// <summary>
        /// A leading "/mk" slash command, recognised the same way as <see cref="IsMuleSlashCommand"/> so a typed "/mk off" is a command
        /// and never reaches local chat (acclient does not know it).
        /// </summary>
        internal static bool IsMkSlashCommand(string message)
        {
            if (string.IsNullOrEmpty(message) || !message.StartsWith("/mk", StringComparison.OrdinalIgnoreCase))
                return false;

            return message.Length == 3 || char.IsWhiteSpace(message[3]);
        }

        [CommandHandler("mk", AccessLevel.Player, CommandHandlerFlag.RequiresWorld, 0,
            "Turn mule kill (your mule fighting other players' mules) on or off.",
            "/mk [on|off]")]
        public static void HandleMk(Session session, params string[] parameters)
        {
            var player = session.Player;

            if (player == null)
                return;

            var text = MuleKillCommand.Run(parameters, player.Account?.AccountId ?? 0);

            player.SendMuleChat(text);
        }

        [CommandHandler("mulelevel", AccessLevel.Developer, CommandHandlerFlag.RequiresWorld, 2,
            "Sets your account's Fighting Mule level for one form (live-test aid).",
            "<formWcid> <level>\nRaising awards the XP difference through the normal path; lowering rewrites the level and keeps stamps.")]
        public static void HandleMuleLevel(Session session, params string[] parameters)
        {
            var player = session.Player;

            if (player == null)
                return;

            if (player.PvpTemplateRefuses(ACE.Server.Pvp.Templates.PvpTemplateAction.Mule))
                return;

            var accountId = player.Account?.AccountId ?? 0;

            if (accountId == 0)
                return;

            var text = MuleLevelCommand.Run(parameters, accountId, player.Guid.Full, player.Name,
                (form, award) => player.EarnMuleXp(form, award, monsterKill: false),
                (form, level) => player.RestampLiveMule(form, level),
                Player.MuleRefreshVaultCaps);

            player.SendMuleChat(text);
        }

        internal static void Dispatch(MuleCommandResult result, IMuleCommandTarget target)
        {
            switch (result.Kind)
            {
                case MuleCommandKind.SummonOwn:
                    target.SummonMule("");
                    break;

                case MuleCommandKind.SummonOther:
                    target.SummonMule(result.Name);
                    break;

                case MuleCommandKind.Grant:
                    target.MuleGrant(result.Name, result.CanWithdraw);
                    break;

                case MuleCommandKind.Revoke:
                    target.MuleRevoke(result.Name);
                    break;

                case MuleCommandKind.Access:
                    target.MuleAccess();
                    break;

                case MuleCommandKind.Log:
                    target.MuleLog();
                    break;

                case MuleCommandKind.Search:
                    target.MuleSearch(result.Pattern, result.SearchTokens);
                    break;

                case MuleCommandKind.SearchAll:
                    target.MuleSearchAll(result.Pattern);
                    break;

                case MuleCommandKind.SearchMine:
                    target.MuleSearchMine(result.Pattern);
                    break;

                case MuleCommandKind.Upgrade:
                    target.MuleUpgrade();
                    break;

                case MuleCommandKind.AutoSalvageSet:
                case MuleCommandKind.AutoSalvageStatus:
                    target.MuleAutoSalvage(result.Enabled);
                    break;

                case MuleCommandKind.WithdrawSalvage:
                    target.MuleWithdrawSalvage(result.SalvageMaterial ?? default, result.SalvageCount, result.Name);
                    break;

                case MuleCommandKind.Dismiss:
                    target.MuleDismiss();
                    break;

                case MuleCommandKind.Status:
                    target.MuleStatus();
                    break;

                case MuleCommandKind.Help:
                    target.MuleHelp();
                    break;

                case MuleCommandKind.UsageError:
                default:
                    target.UsageError(result.UsageError ?? MuleCommandParser.UsageMessage);
                    break;
            }
        }
    }

    /// <summary>
    /// Fix round 1, F1: the seam <see cref="MuleCommands.Dispatch"/> is driven through, so the dispatch
    /// switch is testable without a live Session/Player. One method per <see cref="MuleCommandKind"/>,
    /// deliberately - a recording test double can then assert exactly one distinct call per kind.
    /// </summary>
    internal interface IMuleCommandTarget
    {
        void SummonMule(string playerName);
        void MuleGrant(string name, bool canWithdraw);
        void MuleRevoke(string name);
        void MuleAccess();
        void MuleLog();
        void MuleSearch(string pattern, IReadOnlyList<string> tokens);
        void MuleSearchAll(string pattern);
        void MuleSearchMine(string pattern);
        void MuleUpgrade();

        /// <summary>/mule autosalvage: null enabled is the status query, a value sets the preference.</summary>
        void MuleAutoSalvage(bool? enabled);

        /// <summary>/mule withdraw salvage: a null count is "all"; a null owner is the caller's own vault.</summary>
        void MuleWithdrawSalvage(MaterialType material, int? count, string owner);

        /// <summary>/mule dismiss: send the combat mule back to the vault.</summary>
        void MuleDismiss();

        /// <summary>/mule status: the combat mule's level and capacity bonus.</summary>
        void MuleStatus();
        void MuleHelp();
        void UsageError(string message);
    }

    /// <summary>
    /// Production <see cref="IMuleCommandTarget"/>: a thin adapter over a live Player's HandleActionX
    /// methods. Fix round 1, F9: usage errors go through GameMessageSystemChat, the same persistent
    /// chat-log channel every success path already uses - SendTransientError's floating text does not
    /// persist, and a usage string is the one message a player needs to be able to read twice.
    /// </summary>
    internal sealed class PlayerMuleCommandTarget : IMuleCommandTarget
    {
        private readonly Player player;

        public PlayerMuleCommandTarget(Player player)
        {
            this.player = player;
        }

        public void SummonMule(string playerName) => player.HandleActionSummonMule(playerName);

        public void MuleGrant(string name, bool canWithdraw) => player.HandleActionMuleGrant(name, canWithdraw);

        public void MuleRevoke(string name) => player.HandleActionMuleRevoke(name);

        public void MuleAccess() => player.HandleActionMuleAccess();

        public void MuleLog() => player.HandleActionMuleLog();

        public void MuleSearch(string pattern, IReadOnlyList<string> tokens) => player.HandleActionMuleSearch(pattern, tokens);

        public void MuleSearchAll(string pattern) => player.HandleActionMuleSearchAll(pattern);

        public void MuleSearchMine(string pattern) => player.HandleActionMuleSearchMine(pattern);

        public void MuleUpgrade() => player.HandleActionMuleUpgrade();

        public void MuleAutoSalvage(bool? enabled) => player.HandleActionMuleAutoSalvage(enabled);

        public void MuleWithdrawSalvage(MaterialType material, int? count, string owner) => player.HandleActionMuleWithdrawSalvage(material, count, owner);

        public void MuleDismiss() => player.HandleActionMuleDismiss();

        public void MuleStatus() => player.HandleActionMuleStatus();

        /// <summary>
        /// Deliberately NOT routed through a HandleActionX on Player the way every other arm is: help
        /// touches no vault state, needs no store, and has no cooldown to respect, so giving it a
        /// Player method would only add an indirection with nothing in it.
        /// </summary>
        public void MuleHelp()
        {
            foreach (var line in MuleCommandParser.HelpLines)
                player.Session.Network.EnqueueSend(new GameMessageSystemChat(line, ChatMessageType.System));
        }

        public void UsageError(string message) =>
            player.Session.Network.EnqueueSend(new GameMessageSystemChat(message, ChatMessageType.System));
    }

    /// <summary>What /mule's parameters resolved to. See <see cref="MuleCommandParser"/>.</summary>
    public enum MuleCommandKind
    {
        SummonOwn,
        SummonOther,
        Grant,
        Revoke,
        Access,
        Log,
        Search,
        SearchAll,
        SearchMine,
        Upgrade,
        AutoSalvageSet,
        AutoSalvageStatus,
        WithdrawSalvage,
        Dismiss,
        Status,
        Help,
        UsageError
    }

    /// <summary>
    /// The outcome of parsing /mule's parameters. Immutable, and built only through the named factory
    /// methods below so an invalid combination (e.g. Grant with a null Name) cannot be constructed.
    /// </summary>
    public sealed class MuleCommandResult
    {
        public MuleCommandKind Kind { get; }

        /// <summary>
        /// The target character name, for SummonOther, Grant and Revoke; for WithdrawSalvage the vault owner named by
        /// "from &lt;owner&gt;", or null for the caller's own vault. Null otherwise.
        /// </summary>
        public string Name { get; }

        /// <summary>Only meaningful for Grant.</summary>
        public bool CanWithdraw { get; }

        /// <summary>Only meaningful for UsageError.</summary>
        public string UsageError { get; }

        /// <summary>
        /// Only meaningful for AutoSalvageSet: the preference to store. Null for every other kind,
        /// including AutoSalvageStatus. Deliberately not CanWithdraw, which means something else.
        /// </summary>
        public bool? Enabled { get; }

        /// <summary>
        /// Only meaningful for Search - the free-text pattern to filter on. May be an empty string,
        /// meaning "clear the filter", but is never null for a Search result.
        /// </summary>
        public string Pattern { get; }

        /// <summary>
        /// Only meaningful for Search: the raw tokens after "search", exactly as they arrived (a quoted
        /// name is still ONE token). Pattern is these joined with single spaces. Kept alongside it
        /// because the handler may read the FIRST token as a mule owner - "/mule search Bob sword" -
        /// and only the tokens can tell a quoted "+Testing thing" apart from two words. Empty, never
        /// null, for every other kind.
        /// </summary>
        public IReadOnlyList<string> SearchTokens { get; }

        /// <summary>Only meaningful for WithdrawSalvage: the material to withdraw. Null for every other kind.</summary>
        public MaterialType? SalvageMaterial { get; }

        /// <summary>Only meaningful for WithdrawSalvage: how many full bags, or null for "all". Never zero or negative.</summary>
        public int? SalvageCount { get; }

        private MuleCommandResult(MuleCommandKind kind, string name, bool canWithdraw, string usageError, string pattern, IReadOnlyList<string> searchTokens = null, bool? enabled = null,
                                  MaterialType? salvageMaterial = null, int? salvageCount = null)
        {
            SalvageMaterial = salvageMaterial;
            SalvageCount = salvageCount;
            Enabled = enabled;
            Kind = kind;
            Name = name;
            CanWithdraw = canWithdraw;
            UsageError = usageError;
            Pattern = pattern;
            SearchTokens = searchTokens ?? Array.Empty<string>();
        }

        public static MuleCommandResult SummonOwn() => new MuleCommandResult(MuleCommandKind.SummonOwn, null, false, null, null);
        public static MuleCommandResult SummonOther(string name) => new MuleCommandResult(MuleCommandKind.SummonOther, name, false, null, null);
        public static MuleCommandResult Grant(string name, bool canWithdraw) => new MuleCommandResult(MuleCommandKind.Grant, name, canWithdraw, null, null);
        public static MuleCommandResult Revoke(string name) => new MuleCommandResult(MuleCommandKind.Revoke, name, false, null, null);
        public static MuleCommandResult Access() => new MuleCommandResult(MuleCommandKind.Access, null, false, null, null);
        public static MuleCommandResult Help() => new MuleCommandResult(MuleCommandKind.Help, null, false, null, null);
        public static MuleCommandResult Log() => new MuleCommandResult(MuleCommandKind.Log, null, false, null, null);
        public static MuleCommandResult Search(string pattern) => new MuleCommandResult(MuleCommandKind.Search, null, false, null, pattern ?? string.Empty);
        public static MuleCommandResult Search(string pattern, IReadOnlyList<string> tokens) => new MuleCommandResult(MuleCommandKind.Search, null, false, null, pattern ?? string.Empty, tokens);
        public static MuleCommandResult SearchAll(string pattern) => new MuleCommandResult(MuleCommandKind.SearchAll, null, false, null, pattern ?? string.Empty);
        public static MuleCommandResult SearchMine(string pattern) => new MuleCommandResult(MuleCommandKind.SearchMine, null, false, null, pattern ?? string.Empty);
        public static MuleCommandResult Upgrade() => new MuleCommandResult(MuleCommandKind.Upgrade, null, false, null, null);
        public static MuleCommandResult AutoSalvageSet(bool enabled) => new MuleCommandResult(MuleCommandKind.AutoSalvageSet, null, false, null, null, null, enabled);
        public static MuleCommandResult AutoSalvageStatus() => new MuleCommandResult(MuleCommandKind.AutoSalvageStatus, null, false, null, null);
        public static MuleCommandResult WithdrawSalvage(MaterialType material, int? count, string owner) => new MuleCommandResult(MuleCommandKind.WithdrawSalvage, owner, false, null, null, null, null, material, count);
        public static MuleCommandResult Dismiss() => new MuleCommandResult(MuleCommandKind.Dismiss, null, false, null, null);
        public static MuleCommandResult Status() => new MuleCommandResult(MuleCommandKind.Status, null, false, null, null);
        public static MuleCommandResult Error(string message) => new MuleCommandResult(MuleCommandKind.UsageError, null, false, message, null);
    }

    /// <summary>
    /// Pure parse of /mule's parameters (DESIGN section 13), extracted from the command handler so it
    /// is testable with no live Session/Player - see MuleCommandParseTests.cs.
    ///
    /// The parse is ambiguous by construction: "grant", "revoke", "access", "log", "search", "upgrade",
    /// "autosalvage", "withdraw" and "help" are reserved words that could also be character names. RESERVED WORDS ARE RESOLVED FIRST, always, so a
    /// player literally named one of them cannot be summoned by /mule &lt;name&gt; - that is an
    /// accepted cost of the spec's chosen surface (DESIGN 13), not a bug. /mule access still shows
    /// that owner's grant, so they are not left wondering whether the sharing silently failed.
    ///
    /// A PLAYER NAME IS EXACTLY ONE ARGUMENT. A name with no space is written bare; a name with a
    /// space must be wrapped in double quotes, admin "+" prefix included:
    ///
    ///     /mule grant Bob withdraw
    ///     /mule grant "+Testing thing" withdraw
    ///
    /// This costs nothing to support, because CommandManager.ParseCommand already reassembles a quoted
    /// multi-token argument into one parameter before a handler ever sees it, on the console path and
    /// on the in-game path alike (GameActionTalk.Handle:57 calls the same method). So by the time Parse
    /// runs, a correctly quoted name has arrived as a single element and needs no reassembly here.
    ///
    /// Earlier rounds instead string.Join'd every trailing token, matching what AdminCommands.cs does
    /// for @gag, @teleto, @teletome and @telereturn. That accepted an unquoted "grant Bob Smith", and
    /// the repo owner's ruling on 2026-08-28 is that it should not: requiring the quotes is what makes
    /// the trailing "withdraw" token UNAMBIGUOUS. Under the join, a character named "Bob Withdraw"
    /// could not be granted deposit-only at all, because the parser had no way to tell that last token
    /// from the flag. Quoted, it can - "Bob Withdraw" is one argument and any bare trailing "withdraw"
    /// is always the flag.
    ///
    /// So extra unquoted tokens are now a usage error rather than a silent join, and the error names
    /// the fix rather than reprinting the usage line: a player who typed a two-word name unquoted has
    /// made exactly one mistake and needs exactly one correction.
    /// </summary>
    public static class MuleCommandParser
    {
        public const string UsageMessage =
            "Usage: /mule [playername] | grant <name> [withdraw] | revoke <name> | access | log | search [all|mine|<owner>] [pattern] | upgrade | autosalvage [on|off] | withdraw salvage <material> <count|all> [from <owner>] | dismiss | status | help";

        /// <summary>
        /// The one copy of /mule's help. Used BOTH as the CommandHandler attribute's usage string and
        /// as what "/mule help" prints in game, so the two cannot drift - the attribute needs a compile
        /// time constant, which is why this is a const and the per-line split below is derived from it
        /// rather than maintained beside it.
        /// </summary>
        public const string HelpText =
            "/mule                          - summon your own vault's vendor\n"
            + "/mule <playername>             - summon a vault you have been granted access to\n"
            + "/mule grant <name> [withdraw]  - share with every character on <name>'s account: deposit only, or add withdraw\n"
            + "/mule revoke <name>            - remove access for every character on <name>'s account\n"
            + "/mule access                   - list who can access your vault\n"
            + "/mule log                      - recent activity on your vault\n"
            + "/mule search <pattern>         - show only vault entries whose name, spells, or item set match <pattern> (regex, case-insensitive, no double quotes); bare /mule search clears it\n"
            + "/mule search all <text>        - search your mule and every mule shared with you (results in chat)\n"
            + "/mule search mine <text>       - search your own mule\n"
            + "/mule search <owner> <text>    - open a shared mule filtered to <text>\n"
            + "/mule upgrade                  - buy +100 vault entries for your account (price rises each time)\n"
            + "/mule autosalvage [on|off]     - combine partial salvage bags as they are stored (default on)\n"
            + "/mule withdraw salvage <material> <count|all> [from <owner>] - move full bags of one salvage material into your pack\n"
            + "/mule dismiss                  - send your combat mule back to your vault\n"
            + "/mule status                   - your mule's level and capacity bonus\n"
            + "/mule help                     - show this list\n"
            + "/mk [on|off]                   - mule kill on/off (off only for 1 hour after your mule is killed by another mule)\n"
            + "A name with a space must be quoted: /mule grant \"+Testing thing\" withdraw";

        /// <summary>
        /// <see cref="HelpText"/> as one chat line each. Sent line by line rather than as a single
        /// embedded-newline message, because a system chat line is the unit the client wraps and logs -
        /// one long message with newlines in it is not reliably rendered as the aligned block this text
        /// is written to be.
        /// </summary>
        public static readonly string[] HelpLines = HelpText.Split('\n');

        /// <summary>
        /// Appended to a successful summon so the other subcommands are discoverable at all. Summoning
        /// is the ONLY thing most players will ever do with /mule, and nothing else in the feature
        /// mentions that sharing, the access list or the audit log exist. Emitted on the shared summon
        /// path in MuleSummonHandler.TrySummon rather than at the command call site, for the same
        /// reason the vault-fullness line is: the contract item never touches this class.
        /// </summary>
        public const string HelpHint = "Type /mule help for sharing, access and log options.";

        private const string GrantUsage = "Usage: /mule grant <name> [withdraw]";
        private const string RevokeUsage = "Usage: /mule revoke <name>";

        /// <summary>
        /// Shown instead of a usage line when the only thing wrong is an unquoted name with a space in
        /// it, which is by far the likeliest way to get this wrong. Naming the fix beats reprinting the
        /// grammar: the player already knows the grammar, they just did not know the name was one
        /// argument. The example carries the "+" so an admin character reads as covered.
        /// </summary>
        public const string QuoteNameMessage =
            "A player name is one argument. Wrap a name containing a space in quotes, e.g. /mule grant \"+Testing thing\" withdraw";
        private const string AccessUsage = "Usage: /mule access";
        private const string LogUsage = "Usage: /mule log";
        private const string UpgradeUsage = "Usage: /mule upgrade";
        private const string HelpUsage = "Usage: /mule help";
        private const string DismissUsage = "Usage: /mule dismiss";
        private const string StatusUsage = "Usage: /mule status";
        public const string AutoSalvageUsage = "Usage: /mule autosalvage [on|off]";
        public const string WithdrawSalvageUsage = "Usage: /mule withdraw salvage <material> <count|all> [from <owner>]";

        /// <summary>
        /// The inverse of this parser's own rule, for building a /mule command that is shown TO a
        /// player to type back. A name with no space is returned bare; a name with any whitespace comes
        /// back wrapped in double quotes. The admin "+" prefix needs no quoting on its own - it is not
        /// whitespace and CommandManager.ParseCommand passes it through untouched - so "+Awfulwaffle"
        /// stays bare and only "+Testing thing" is wrapped.
        ///
        /// This exists because the grant notification tells the grantee the exact command to type
        /// (Player_Mule_Vendor.HandleActionMuleGrant). Interpolating a spaced owner name straight into
        /// it produced an instruction that could not work, and the one player guaranteed to see it is
        /// the one who has no other way to find out the command.
        /// </summary>
        public static string QuoteNameIfNeeded(string name)
        {
            if (string.IsNullOrEmpty(name))
                return name;

            foreach (var c in name)
            {
                if (char.IsWhiteSpace(c))
                    return "\"" + name + "\"";
            }

            return name;
        }

        public static MuleCommandResult Parse(string[] parameters)
        {
            // Defence, not a production path: CommandManager.GetCommandHandler returns InvalidCommand
            // for a null parameters array and GameActionTalk only ever invokes a handler on Ok, so the
            // live /mule path can never actually deliver null here. Parse is public, though, and must
            // not throw for a caller that does.
            if (parameters == null || parameters.Length == 0)
                return MuleCommandResult.SummonOwn();

            var head = parameters[0];

            if (string.Equals(head, "grant", StringComparison.OrdinalIgnoreCase))
                return ParseGrant(parameters);

            if (string.Equals(head, "revoke", StringComparison.OrdinalIgnoreCase))
                return ParseRevoke(parameters);

            if (string.Equals(head, "access", StringComparison.OrdinalIgnoreCase))
                return parameters.Length == 1 ? MuleCommandResult.Access() : MuleCommandResult.Error(AccessUsage);

            if (string.Equals(head, "log", StringComparison.OrdinalIgnoreCase))
                return parameters.Length == 1 ? MuleCommandResult.Log() : MuleCommandResult.Error(LogUsage);

            // "search" joins the reserved words too, but unlike them its argument is free text, not a
            // quoted single name: everything after "search" is rejoined with single spaces (the client
            // splits chat on spaces, so a multi-word pattern arrives as several parameters - see
            // /market search's identical handling in MarketCommands.cs). A bare "/mule search" is valid
            // and means "clear the filter", so it is not a usage error the way a bare "grant" is.
            if (string.Equals(head, "search", StringComparison.OrdinalIgnoreCase))
                return ParseSearch(parameters);

            if (string.Equals(head, "upgrade", StringComparison.OrdinalIgnoreCase))
                return parameters.Length == 1 ? MuleCommandResult.Upgrade() : MuleCommandResult.Error(UpgradeUsage);

            // "autosalvage" is a reserved word too, with the same accepted cost: a character literally
            // named Autosalvage cannot be summoned by "/mule Autosalvage". It takes one optional on/off
            // argument; anything else, or any extra token, is a usage error.
            if (string.Equals(head, "autosalvage", StringComparison.OrdinalIgnoreCase))
                return ParseAutoSalvage(parameters);

            // "withdraw" is a reserved word too, with the same accepted cost: a character literally named Withdraw
            // cannot be summoned by "/mule Withdraw". "/mule grant Withdraw" is unaffected, because grant's argument is
            // parsed by ParseGrant and never reaches this check.
            if (string.Equals(head, "withdraw", StringComparison.OrdinalIgnoreCase))
                return ParseWithdraw(parameters);

            // "dismiss" and "status" (Fighting Mules) are reserved words too, with the same accepted cost: a
            // character literally named Dismiss or Status cannot be summoned by "/mule Dismiss". Neither
            // takes an argument.
            if (string.Equals(head, "dismiss", StringComparison.OrdinalIgnoreCase))
                return parameters.Length == 1 ? MuleCommandResult.Dismiss() : MuleCommandResult.Error(DismissUsage);

            if (string.Equals(head, "status", StringComparison.OrdinalIgnoreCase))
                return parameters.Length == 1 ? MuleCommandResult.Status() : MuleCommandResult.Error(StatusUsage);

            // "help" joins grant/revoke/access/log as a reserved word, with the same accepted cost this
            // class's remarks already record: a character literally named Help cannot be summoned by
            // "/mule Help". Unlike the others it takes no argument at all, so anything after it is a
            // usage error rather than a name.
            if (string.Equals(head, "help", StringComparison.OrdinalIgnoreCase))
                return parameters.Length == 1 ? MuleCommandResult.Help() : MuleCommandResult.Error(HelpUsage);

            // Not a reserved word, so it is a player name - and a name is exactly one argument (see
            // this class's remarks). A correctly quoted "Bob Smith" has already been reassembled into
            // this single element by CommandManager.ParseCommand; anything left over is an unquoted
            // multi-word name.
            if (parameters.Length > 1)
                return MuleCommandResult.Error(QuoteNameMessage);

            return string.IsNullOrWhiteSpace(head) ? MuleCommandResult.Error(UsageMessage) : MuleCommandResult.SummonOther(head);
        }

        private static MuleCommandResult ParseAutoSalvage(string[] parameters)
        {
            if (parameters.Length == 1)
                return MuleCommandResult.AutoSalvageStatus();

            if (parameters.Length == 2)
            {
                if (string.Equals(parameters[1], "on", StringComparison.OrdinalIgnoreCase))
                    return MuleCommandResult.AutoSalvageSet(true);

                if (string.Equals(parameters[1], "off", StringComparison.OrdinalIgnoreCase))
                    return MuleCommandResult.AutoSalvageSet(false);
            }

            return MuleCommandResult.Error(AutoSalvageUsage);
        }

        /// <summary>
        /// withdraw salvage &lt;material...&gt; &lt;n|all&gt; [from &lt;owner&gt;]. The material may be several words
        /// ("tiger eye"); the token after them is the count; an optional trailing "from" takes exactly ONE owner
        /// argument, quoted when it holds a space, like every other name on this command. More than one token after
        /// "from" is the unquoted-name mistake and gets <see cref="QuoteNameMessage"/>. A count of zero, a negative or
        /// non-numeric count, a digit anywhere in the material text, a missing material or a missing owner is a
        /// usage error. A material
        /// <see cref="SalvageMaterialNames.TryParse"/> does not know gets its own line naming the text that was typed.
        /// </summary>
        private static MuleCommandResult ParseWithdraw(string[] parameters)
        {
            if (parameters.Length < 2 || !string.Equals(parameters[1], "salvage", StringComparison.OrdinalIgnoreCase))
                return MuleCommandResult.Error(WithdrawSalvageUsage);

            var end = parameters.Length;
            string owner = null;

            var from = Array.FindIndex(parameters, 2, p => string.Equals(p, "from", StringComparison.OrdinalIgnoreCase));

            if (from >= 0)
            {
                var ownerTokens = end - from - 1;

                if (ownerTokens == 0)
                    return MuleCommandResult.Error(WithdrawSalvageUsage);

                if (ownerTokens > 1)
                    return MuleCommandResult.Error(QuoteNameMessage);

                owner = parameters[from + 1];

                if (string.IsNullOrWhiteSpace(owner))
                    return MuleCommandResult.Error(WithdrawSalvageUsage);

                end = from;
            }

            // At least one material word plus the count.
            if (end - 2 < 2)
                return MuleCommandResult.Error(WithdrawSalvageUsage);

            var countText = parameters[end - 1];
            int? count;

            if (string.Equals(countText, "all", StringComparison.OrdinalIgnoreCase))
                count = null;
            else if (int.TryParse(countText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0)
                count = n;
            else
                return MuleCommandResult.Error(WithdrawSalvageUsage);

            var materialText = string.Join(" ", parameters, 2, end - 3);

            // A digit in the material text is a misplaced count ("withdraw salvage 3 tiger eye all"), which
            // TryParse would otherwise ignore, because it drops every non-letter.
            foreach (var c in materialText)
            {
                if (char.IsDigit(c))
                    return MuleCommandResult.Error(WithdrawSalvageUsage);
            }

            if (!SalvageMaterialNames.TryParse(materialText, out var material))
                return MuleCommandResult.Error(UnknownSalvageMaterialMessage(materialText));

            return MuleCommandResult.WithdrawSalvage(material, count, owner);
        }

        /// <summary>The line for a material the parser does not know, naming the text the player typed.</summary>
        public static string UnknownSalvageMaterialMessage(string text) =>
            $"\"{text}\" is not a salvage material. Example: /mule withdraw salvage tiger eye all";

        private static MuleCommandResult ParseGrant(string[] parameters)
        {
            // Shape is exactly [grant, name] or [grant, name, withdraw]. The trailing flag is consumed
            // first, and only when there is a name in front of it - "grant withdraw" on its own names
            // a character called Withdraw, and granting THEM deposit-only has to stay possible.
            var end = parameters.Length;

            var canWithdraw = end > 2 && string.Equals(parameters[end - 1], "withdraw", StringComparison.OrdinalIgnoreCase);

            if (canWithdraw)
                end--;

            if (end < 2)
                return MuleCommandResult.Error(GrantUsage);

            // Exactly one argument may remain, and it is the name. More than one means the name was
            // written with spaces and no quotes.
            if (end > 2)
                return MuleCommandResult.Error(QuoteNameMessage);

            var name = parameters[1];

            return string.IsNullOrWhiteSpace(name) ? MuleCommandResult.Error(GrantUsage) : MuleCommandResult.Grant(name, canWithdraw);
        }

        /// <summary>
        /// The search family. THE RULE: the first token after "search" is a keyword ("all", "mine") or
        /// a mule owner ONLY when more text follows it. A lone token is always search text, so
        /// "/mule search all" searches for "all" and "/mule search Bob" searches for "Bob" - exactly
        /// what they did before these forms existed.
        ///
        /// Keywords win over a character with the same name, the same accepted cost as the reserved
        /// words above: "/mule search all sword" always means every mule, never a character named All.
        /// That character's mule is still reachable with /mule All.
        ///
        /// Whether a non-keyword first token names an owner is NOT decided here - that needs the name
        /// index and the grant list. The parser hands the handler the raw tokens (SearchTokens) and the
        /// joined Pattern, and the handler falls back to the whole joined string as text when the first
        /// token is not a mule it can open.
        /// </summary>
        private static MuleCommandResult ParseSearch(string[] parameters)
        {
            var count = parameters.Length - 1;

            if (count == 0)
                return MuleCommandResult.Search(string.Empty);

            var tokens = new string[count];
            Array.Copy(parameters, 1, tokens, 0, count);

            var joined = string.Join(" ", tokens);

            if (count >= 2)
            {
                var rest = string.Join(" ", tokens, 1, count - 1);

                if (string.Equals(tokens[0], "all", StringComparison.OrdinalIgnoreCase))
                    return MuleCommandResult.SearchAll(rest);

                if (string.Equals(tokens[0], "mine", StringComparison.OrdinalIgnoreCase))
                    return MuleCommandResult.SearchMine(rest);
            }

            return MuleCommandResult.Search(joined, tokens);
        }

        private static MuleCommandResult ParseRevoke(string[] parameters)
        {
            if (parameters.Length < 2)
                return MuleCommandResult.Error(RevokeUsage);

            if (parameters.Length > 2)
                return MuleCommandResult.Error(QuoteNameMessage);

            var name = parameters[1];

            return string.IsNullOrWhiteSpace(name) ? MuleCommandResult.Error(RevokeUsage) : MuleCommandResult.Revoke(name);
        }
    }
}

namespace ACE.Server.Command.Handlers
{
    /// <summary>
    /// /mk: the pure parser and text for the mule kill toggle (<see cref="ACE.Server.Entity.AccountVault.MuleKillProtection"/>), applied to
    /// one account id. No session, so every branch is testable.
    /// </summary>
    internal static class MuleKillCommand
    {
        /// <summary>Runs "/mk" with its arguments for <paramref name="accountId"/> and returns the one line to tell the player.</summary>
        internal static string Run(string[] parameters, uint accountId)
        {
            var window = ACE.Server.Entity.AccountVault.MuleKillProtection.Length();

            if (parameters == null || parameters.Length == 0)
            {
                if (window <= System.TimeSpan.Zero)
                    return ACE.Server.Entity.AccountVault.MuleKillText.Disabled;

                var statusLeft = ACE.Server.Entity.AccountVault.MuleKillProtection.IsProtected(accountId)
                    ? ACE.Server.Entity.AccountVault.MuleKillProtection.WindowLeft(accountId)
                    : System.TimeSpan.Zero;

                return statusLeft > System.TimeSpan.Zero
                    ? ACE.Server.Entity.AccountVault.MuleKillText.StatusOff(statusLeft)
                    : ACE.Server.Entity.AccountVault.MuleKillText.StatusOn;
            }

            if (parameters.Length > 1)
                return ACE.Server.Entity.AccountVault.MuleKillText.Usage;

            switch (parameters[0].Trim().ToLowerInvariant())
            {
                case "on":
                    return ACE.Server.Entity.AccountVault.MuleKillProtection.SetOn(accountId)
                        ? ACE.Server.Entity.AccountVault.MuleKillText.OnInside
                        : ACE.Server.Entity.AccountVault.MuleKillText.OnOutside;

                case "off":
                    if (window <= System.TimeSpan.Zero)
                        return ACE.Server.Entity.AccountVault.MuleKillText.Disabled;

                    return ACE.Server.Entity.AccountVault.MuleKillProtection.TrySetOff(accountId, out var left)
                        ? ACE.Server.Entity.AccountVault.MuleKillText.OffInside(left, window)
                        : ACE.Server.Entity.AccountVault.MuleKillText.OffOutside(window);

                default:
                    return ACE.Server.Entity.AccountVault.MuleKillText.Usage;
            }
        }
    }
}
