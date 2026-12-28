using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Command.Handlers;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Mule Vendor (Docs/MuleVendor/DESIGN.md section 13): the pure parse of /mule's parameters,
    /// extracted into MuleCommandParser.Parse so it needs no live Session or Player.
    ///
    /// The parse is ambiguous by construction: "grant", "revoke", "access" and "log" are reserved
    /// words that could also be character names. These tests pin the resolution order (reserved words
    /// first) and the usage-error shape for every malformed input.
    /// </summary>
    [TestClass]
    public class MuleCommandParseTests
    {
        [TestMethod]
        public void NoArguments_IsSummonYourOwn()
        {
            var result = MuleCommandParser.Parse(new string[0]);

            Assert.AreEqual(MuleCommandKind.SummonOwn, result.Kind);
        }

        [TestMethod]
        public void NullParameters_IsSummonYourOwn()
        {
            // Fix round 1, F8: the live /mule path can never actually deliver null here -
            // CommandManager.GetCommandHandler returns InvalidCommand for a null parameters array, and
            // GameActionTalk only invokes a handler on Ok. This guard is defence for Parse's public
            // signature, not a reachable production path, and it must not throw regardless.
            var result = MuleCommandParser.Parse(null);

            Assert.AreEqual(MuleCommandKind.SummonOwn, result.Kind);
        }

        [TestMethod]
        public void OneName_IsSummonSomeoneElses()
        {
            var result = MuleCommandParser.Parse(new[] { "Bob" });

            Assert.AreEqual(MuleCommandKind.SummonOther, result.Kind);
            Assert.AreEqual("Bob", result.Name);
        }

        /// <summary>
        /// A QUOTED multi-word name reaches Parse as a single element, because
        /// CommandManager.ParseCommand has already reassembled it - on the console path and on the
        /// in-game path alike. This test is written the way the parser actually receives
        /// `/mule "Bob Smith"`, not the way the raw chat line looks.
        /// </summary>
        [TestMethod]
        public void OneQuotedMultiWordName_IsSummonSomeoneElses()
        {
            var result = MuleCommandParser.Parse(new[] { "Bob Smith" });

            Assert.AreEqual(MuleCommandKind.SummonOther, result.Kind);
            Assert.AreEqual("Bob Smith", result.Name);
        }

        /// <summary>
        /// The admin "+" prefix needs no quoting of its own and must survive at face value. Two forms:
        /// a bare "+Awfulwaffle" (no space, so one token) and a quoted "+Testing thing" (reassembled by
        /// ParseCommand into one token before it gets here).
        /// </summary>
        [TestMethod]
        public void AdminPrefixedNames_PassThroughAtFaceValue()
        {
            var bare = MuleCommandParser.Parse(new[] { "+Awfulwaffle" });

            Assert.AreEqual(MuleCommandKind.SummonOther, bare.Kind);
            Assert.AreEqual("+Awfulwaffle", bare.Name);

            var quoted = MuleCommandParser.Parse(new[] { "+Testing thing" });

            Assert.AreEqual(MuleCommandKind.SummonOther, quoted.Kind);
            Assert.AreEqual("+Testing thing", quoted.Name);
        }

        /// <summary>
        /// UNQUOTED extra tokens are a usage error rather than a silent join (repo owner's ruling,
        /// 2026-08-28). The error must name the fix - the quotes - because reprinting the grammar tells
        /// a player who already knows it nothing.
        /// </summary>
        [TestMethod]
        public void UnquotedMultiWordName_IsAQuotingError()
        {
            var result = MuleCommandParser.Parse(new[] { "Bob", "Smith" });

            Assert.AreEqual(MuleCommandKind.UsageError, result.Kind);
            Assert.AreEqual(MuleCommandParser.QuoteNameMessage, result.UsageError);
        }

        [TestMethod]
        public void Grant_WithoutWithdraw_IsDepositOnly()
        {
            var result = MuleCommandParser.Parse(new[] { "grant", "Bob" });

            Assert.AreEqual(MuleCommandKind.Grant, result.Kind);
            Assert.AreEqual("Bob", result.Name);
            Assert.IsFalse(result.CanWithdraw);
        }

        [TestMethod]
        public void Grant_WithWithdraw_IsDepositPlusWithdraw()
        {
            var result = MuleCommandParser.Parse(new[] { "grant", "Bob", "withdraw" });

            Assert.AreEqual(MuleCommandKind.Grant, result.Kind);
            Assert.AreEqual("Bob", result.Name);
            Assert.IsTrue(result.CanWithdraw);
        }

        [TestMethod]
        public void Grant_WithdrawIsCaseInsensitive()
        {
            var result = MuleCommandParser.Parse(new[] { "GRANT", "Bob", "WITHDRAW" });

            Assert.AreEqual(MuleCommandKind.Grant, result.Kind);
            Assert.AreEqual("Bob", result.Name);
            Assert.IsTrue(result.CanWithdraw);
        }

        [TestMethod]
        public void Grant_WithoutAName_IsAUsageError()
        {
            var result = MuleCommandParser.Parse(new[] { "grant" });

            Assert.AreEqual(MuleCommandKind.UsageError, result.Kind);
            Assert.IsFalse(string.IsNullOrEmpty(result.UsageError));
        }

        /// <summary>
        /// Fix round 1, F2: a trailing non-"withdraw" token is no longer unknown syntax - it joins the
        /// name. What was "grant Bob everything" (a usage error before this fix) is now a grant to the
        /// two-word character "Bob Everything".
        /// </summary>
        [TestMethod]
        public void Grant_WithAQuotedMultiWordName_ParsesTheWholeName()
        {
            var result = MuleCommandParser.Parse(new[] { "grant", "Bob Everything" });

            Assert.AreEqual(MuleCommandKind.Grant, result.Kind);
            Assert.AreEqual("Bob Everything", result.Name);
            Assert.IsFalse(result.CanWithdraw);
        }

        /// <summary>The repo owner's own example: /mule grant "+Testing thing" withdraw</summary>
        [TestMethod]
        public void Grant_WithAQuotedAdminName_AndWithdraw()
        {
            var result = MuleCommandParser.Parse(new[] { "grant", "+Testing thing", "withdraw" });

            Assert.AreEqual(MuleCommandKind.Grant, result.Kind);
            Assert.AreEqual("+Testing thing", result.Name);
            Assert.IsTrue(result.CanWithdraw);
        }

        [TestMethod]
        public void Grant_WithAnUnquotedMultiWordName_IsAQuotingError()
        {
            var result = MuleCommandParser.Parse(new[] { "grant", "Bob", "Smith" });

            Assert.AreEqual(MuleCommandKind.UsageError, result.Kind);
            Assert.AreEqual(MuleCommandParser.QuoteNameMessage, result.UsageError);
        }

        [TestMethod]
        public void Grant_WithAnUnquotedMultiWordName_AndWithdraw_IsAQuotingError()
        {
            var result = MuleCommandParser.Parse(new[] { "grant", "Bob", "Smith", "withdraw" });

            Assert.AreEqual(MuleCommandKind.UsageError, result.Kind);
            Assert.AreEqual(MuleCommandParser.QuoteNameMessage, result.UsageError);
        }

        /// <summary>
        /// The ambiguity requiring quotes was introduced to remove. A character literally named
        /// "Bob Withdraw" could not be granted DEPOSIT-ONLY under the old greedy join - the parser had
        /// no way to tell that last token from the flag. Quoted, the name is one argument and the
        /// absent flag is unambiguous.
        /// </summary>
        [TestMethod]
        public void Grant_ToACharacterNamedWithdraw_IsDepositOnlyWhenQuoted()
        {
            var result = MuleCommandParser.Parse(new[] { "grant", "Bob Withdraw" });

            Assert.AreEqual(MuleCommandKind.Grant, result.Kind);
            Assert.AreEqual("Bob Withdraw", result.Name);
            Assert.IsFalse(result.CanWithdraw, "the name ends in the flag word, but it is inside one quoted argument and is not the flag");
        }

        /// <summary>
        /// The same character, granted deposit AND withdraw: the quoted name plus a bare trailing flag.
        /// Together with the test above this pins both readings of the same words.
        /// </summary>
        [TestMethod]
        public void Grant_ToACharacterNamedWithdraw_CanStillAddTheFlag()
        {
            var result = MuleCommandParser.Parse(new[] { "grant", "Bob Withdraw", "withdraw" });

            Assert.AreEqual(MuleCommandKind.Grant, result.Kind);
            Assert.AreEqual("Bob Withdraw", result.Name);
            Assert.IsTrue(result.CanWithdraw);
        }

        /// <summary>
        /// A single-word character named "Withdraw" must still be grantable deposit-only. The flag is
        /// only consumed when something remains in front of it.
        /// </summary>
        [TestMethod]
        public void Grant_ToASingleWordCharacterNamedWithdraw_IsDepositOnly()
        {
            var result = MuleCommandParser.Parse(new[] { "grant", "Withdraw" });

            Assert.AreEqual(MuleCommandKind.Grant, result.Kind);
            Assert.AreEqual("Withdraw", result.Name);
            Assert.IsFalse(result.CanWithdraw);
        }

        [TestMethod]
        public void Revoke_ParsesTheName()
        {
            var result = MuleCommandParser.Parse(new[] { "revoke", "Bob" });

            Assert.AreEqual(MuleCommandKind.Revoke, result.Kind);
            Assert.AreEqual("Bob", result.Name);
        }

        [TestMethod]
        public void Revoke_WithAQuotedMultiWordName()
        {
            var result = MuleCommandParser.Parse(new[] { "revoke", "+Testing thing" });

            Assert.AreEqual(MuleCommandKind.Revoke, result.Kind);
            Assert.AreEqual("+Testing thing", result.Name);
        }

        [TestMethod]
        public void Revoke_WithAnUnquotedMultiWordName_IsAQuotingError()
        {
            var result = MuleCommandParser.Parse(new[] { "revoke", "Bob", "Smith" });

            Assert.AreEqual(MuleCommandKind.UsageError, result.Kind);
            Assert.AreEqual(MuleCommandParser.QuoteNameMessage, result.UsageError);
        }

        [TestMethod]
        public void Revoke_WithoutAName_IsAUsageError()
        {
            var result = MuleCommandParser.Parse(new[] { "revoke" });

            Assert.AreEqual(MuleCommandKind.UsageError, result.Kind);
        }

        [TestMethod]
        public void Access_TakesNoName()
        {
            var result = MuleCommandParser.Parse(new[] { "access" });

            Assert.AreEqual(MuleCommandKind.Access, result.Kind);
        }

        [TestMethod]
        public void Access_WithAnExtraArgument_IsAUsageError()
        {
            var result = MuleCommandParser.Parse(new[] { "access", "Bob" });

            Assert.AreEqual(MuleCommandKind.UsageError, result.Kind);
        }

        [TestMethod]
        public void Log_TakesNoName()
        {
            var result = MuleCommandParser.Parse(new[] { "log" });

            Assert.AreEqual(MuleCommandKind.Log, result.Kind);
        }

        [TestMethod]
        public void Log_WithAnExtraArgument_IsAUsageError()
        {
            var result = MuleCommandParser.Parse(new[] { "log", "Bob" });

            Assert.AreEqual(MuleCommandKind.UsageError, result.Kind);
        }

        /// <summary>
        /// DESIGN 13's accepted cost: a character literally named "Log" (or Grant/Revoke/Access)
        /// cannot be summoned by /mule &lt;name&gt;, because the reserved word wins over "just a name"
        /// resolution. This is a single token that is BOTH a valid reserved word and a plausible
        /// character name, so it is the one input that actually discriminates the resolution order.
        /// </summary>
        [TestMethod]
        public void SubcommandsWin_OverASameNamedCharacter()
        {
            var result = MuleCommandParser.Parse(new[] { "Log" });

            Assert.AreEqual(MuleCommandKind.Log, result.Kind,
                "the reserved word 'log' must win over treating it as a player name, even though 'Log' is also a plausible character name");
        }

        /// <summary>
        /// Fix round 1, F2 repoint: this test's original premise (a second token after a name is
        /// unknown syntax) no longer holds - see OneMultiWordName_IsSummonSomeoneElses above, which now
        /// covers exactly that input as a real case rather than an error. What remains a genuine usage
        /// error is a name that is whitespace-only once the reserved word is stripped off.
        /// </summary>
        [TestMethod]
        public void UnknownExtraArguments_AreAUsageError()
        {
            var result = MuleCommandParser.Parse(new[] { "grant", "   " });

            Assert.AreEqual(MuleCommandKind.UsageError, result.Kind);
        }

        // --------------------------------------------------------------------------- /mule search

        [TestMethod]
        public void Search_Alone_IsSearchWithAnEmptyPattern()
        {
            var result = MuleCommandParser.Parse(new[] { "search" });

            Assert.AreEqual(MuleCommandKind.Search, result.Kind);
            Assert.AreEqual("", result.Pattern);
        }

        /// <summary>
        /// The client splits chat on spaces, so a pattern containing spaces arrives as several separate
        /// parameters - "search legendary coord|legendary quick" is a 3-element array here, not one
        /// pre-joined string. This is free text, NOT the quoted-name rule the rest of this parser uses,
        /// so reassembly must happen unconditionally rather than only when quotes were seen.
        /// </summary>
        [TestMethod]
        public void Search_WithASpacedPattern_RejoinsWithSingleSpaces()
        {
            var result = MuleCommandParser.Parse(new[] { "search", "legendary", "coord|legendary", "quick" });

            Assert.AreEqual(MuleCommandKind.Search, result.Kind);
            Assert.AreEqual("legendary coord|legendary quick", result.Pattern);
        }

        [TestMethod]
        public void Search_IsCaseInsensitive()
        {
            var result = MuleCommandParser.Parse(new[] { "SEARCH", "pattern" });

            Assert.AreEqual(MuleCommandKind.Search, result.Kind);
            Assert.AreEqual("pattern", result.Pattern);
        }

        /// <summary>
        /// "search" is a reserved word like "grant"/"revoke"/"access"/"log"/"help" - a character
        /// literally named Search cannot be summoned by /mule Search.
        /// </summary>
        [TestMethod]
        public void Search_WinsOverASameNamedCharacter()
        {
            var result = MuleCommandParser.Parse(new[] { "Search" });

            Assert.AreEqual(MuleCommandKind.Search, result.Kind,
                "the reserved word 'search' must win over treating it as a player name");
        }

        // ------------------------------------------------------------- /mule search all | mine | <owner>

        [TestMethod]
        public void SearchAll_WithText_IsSearchAllWithTheRestJoined()
        {
            var result = MuleCommandParser.Parse(new[] { "search", "all", "legendary", "coord" });

            Assert.AreEqual(MuleCommandKind.SearchAll, result.Kind);
            Assert.AreEqual("legendary coord", result.Pattern);
        }

        [TestMethod]
        public void SearchMine_WithText_IsSearchMine()
        {
            var result = MuleCommandParser.Parse(new[] { "search", "MINE", "sword" });

            Assert.AreEqual(MuleCommandKind.SearchMine, result.Kind, "keywords are case-insensitive like every other /mule word");
            Assert.AreEqual("sword", result.Pattern);
        }

        /// <summary>
        /// THE RULE: a keyword or owner is only read from the first token when more text follows. A
        /// lone token is always search text, so "/mule search all" still searches for "all".
        /// </summary>
        [TestMethod]
        public void SearchAll_Alone_IsPlainSearchForTheWordAll()
        {
            var result = MuleCommandParser.Parse(new[] { "search", "all" });

            Assert.AreEqual(MuleCommandKind.Search, result.Kind);
            Assert.AreEqual("all", result.Pattern);
        }

        [TestMethod]
        public void SearchMine_Alone_IsPlainSearchForTheWordMine()
        {
            var result = MuleCommandParser.Parse(new[] { "search", "mine" });

            Assert.AreEqual(MuleCommandKind.Search, result.Kind);
            Assert.AreEqual("mine", result.Pattern);
        }

        /// <summary>
        /// Keywords beat a character with the same name: the parser never consults the name index, so a
        /// character literally named All cannot be searched as an owner. Same accepted cost as the
        /// reserved words; /mule All still summons them.
        /// </summary>
        [TestMethod]
        public void SearchAll_KeywordWinsOverACharacterNamedAll()
        {
            var result = MuleCommandParser.Parse(new[] { "search", "All", "sword" });

            Assert.AreEqual(MuleCommandKind.SearchAll, result.Kind);
            Assert.AreEqual("sword", result.Pattern);
        }

        /// <summary>
        /// A non-keyword first token stays a plain Search - owner-or-text is the handler's call - but
        /// the raw tokens ride along so a quoted owner name is still one token.
        /// </summary>
        [TestMethod]
        public void Search_WithAnOwnerShapedFirstToken_KeepsThePatternAndCarriesTheTokens()
        {
            var result = MuleCommandParser.Parse(new[] { "search", "+Testing thing", "sword", "of" });

            Assert.AreEqual(MuleCommandKind.Search, result.Kind);
            Assert.AreEqual("+Testing thing sword of", result.Pattern, "R3: the joined pattern is unchanged");
            CollectionAssert.AreEqual(new[] { "+Testing thing", "sword", "of" }, result.SearchTokens.ToArray());
        }

        [TestMethod]
        public void SearchTokens_IsEmptyNotNull_ForEveryOtherKind()
        {
            Assert.AreEqual(0, MuleCommandParser.Parse(new[] { "access" }).SearchTokens.Count);
            Assert.AreEqual(0, MuleCommandParser.Parse(new[] { "search", "all", "x" }).SearchTokens.Count);
            Assert.AreEqual(0, MuleCommandParser.Parse(new[] { "search" }).SearchTokens.Count);
        }

        [TestMethod]
        public void HelpText_DocumentsTheThreeNewSearchForms()
        {
            // Each form and its description, padded to the help list's shared column - the padding
            // width is presentation, so pin the words, not the spaces between them.
            StringAssert.Matches(MuleCommandParser.HelpText, new System.Text.RegularExpressions.Regex(@"/mule search all <text> +- search your mule and every mule shared with you \(results in chat\)\n"));
            StringAssert.Matches(MuleCommandParser.HelpText, new System.Text.RegularExpressions.Regex(@"/mule search mine <text> +- search your own mule\n"));
            StringAssert.Matches(MuleCommandParser.HelpText, new System.Text.RegularExpressions.Regex(@"/mule search <owner> <text> +- open a shared mule filtered to <text>\n"));
        }

        // ----------------------------------------------------------------------------- /mule help

        [TestMethod]
        public void Dismiss_ParsesToDismiss_AndTakesNoArgument()
        {
            Assert.AreEqual(MuleCommandKind.Dismiss, MuleCommandParser.Parse(new[] { "dismiss" }).Kind);
            Assert.AreEqual(MuleCommandKind.Dismiss, MuleCommandParser.Parse(new[] { "DISMISS" }).Kind);
            Assert.AreEqual(MuleCommandKind.UsageError, MuleCommandParser.Parse(new[] { "dismiss", "now" }).Kind);
        }

        [TestMethod]
        public void Status_ParsesToStatus_AndTakesNoArgument()
        {
            Assert.AreEqual(MuleCommandKind.Status, MuleCommandParser.Parse(new[] { "status" }).Kind);
            Assert.AreEqual(MuleCommandKind.Status, MuleCommandParser.Parse(new[] { "Status" }).Kind);
            Assert.AreEqual(MuleCommandKind.UsageError, MuleCommandParser.Parse(new[] { "status", "me" }).Kind);
        }

        [TestMethod]
        public void DismissAndStatus_AreInTheUsageMessageAndHelpText()
        {
            StringAssert.Contains(MuleCommandParser.UsageMessage, "dismiss");
            StringAssert.Contains(MuleCommandParser.UsageMessage, "status");
            StringAssert.Contains(MuleCommandParser.HelpText, "/mule dismiss");
            StringAssert.Contains(MuleCommandParser.HelpText, "/mule status");
        }

        [TestMethod]
        public void Help_TakesNoName()
        {
            var result = MuleCommandParser.Parse(new[] { "help" });

            Assert.AreEqual(MuleCommandKind.Help, result.Kind);
        }

        [TestMethod]
        public void Help_IsCaseInsensitive()
        {
            Assert.AreEqual(MuleCommandKind.Help, MuleCommandParser.Parse(new[] { "HELP" }).Kind);
        }

        [TestMethod]
        public void Help_WithAnExtraArgument_IsAUsageError()
        {
            var result = MuleCommandParser.Parse(new[] { "help", "me" });

            Assert.AreEqual(MuleCommandKind.UsageError, result.Kind);
        }

        /// <summary>
        /// The help text is used BOTH as the CommandHandler attribute's usage string and as what
        /// /mule help prints, from one constant, so the two cannot drift. This asserts the property
        /// that makes that worth doing: every subcommand the parser accepts appears in it. A new
        /// subcommand added without a help line fails here rather than shipping undiscoverable.
        /// </summary>
        [TestMethod]
        public void AutoSalvage_OnAndOff_AreSetsRegardlessOfCase()
        {
            var on = MuleCommandParser.Parse(new[] { "autosalvage", "on" });
            Assert.AreEqual(MuleCommandKind.AutoSalvageSet, on.Kind);
            Assert.AreEqual(true, on.Enabled);

            var off = MuleCommandParser.Parse(new[] { "autosalvage", "off" });
            Assert.AreEqual(MuleCommandKind.AutoSalvageSet, off.Kind);
            Assert.AreEqual(false, off.Enabled);

            var mixed = MuleCommandParser.Parse(new[] { "AUTOSALVAGE", "On" });
            Assert.AreEqual(MuleCommandKind.AutoSalvageSet, mixed.Kind);
            Assert.AreEqual(true, mixed.Enabled);
        }

        [TestMethod]
        public void AutoSalvage_Bare_IsStatus()
        {
            var result = MuleCommandParser.Parse(new[] { "autosalvage" });

            Assert.AreEqual(MuleCommandKind.AutoSalvageStatus, result.Kind);
            Assert.IsNull(result.Enabled);
        }

        [TestMethod]
        public void AutoSalvage_BadArguments_AreAUsageError_AndNeverASummon()
        {
            foreach (var args in new[] { new[] { "autosalvage", "maybe" }, new[] { "autosalvage", "on", "extra" }, new[] { "Autosalvage", "off", "off" } })
            {
                var result = MuleCommandParser.Parse(args);

                Assert.AreEqual(MuleCommandKind.UsageError, result.Kind);
                Assert.AreEqual("Usage: /mule autosalvage [on|off]", result.UsageError);
                Assert.AreNotEqual(MuleCommandKind.SummonOther, result.Kind, "the head is a reserved word, not a character name");
            }
        }

        [TestMethod]
        public void AutoSalvage_ReplyText_IsVerbatim_AndNotesAServerWideOff()
        {
            Assert.AreEqual("Auto-combine of partial salvage is now ON for your vault. Partial bags sold to your mule will be combined into full bags.",
                ACE.Server.WorldObjects.Player.FormatMuleAutoSalvageReply(true, true, true));
            Assert.AreEqual("Auto-combine of partial salvage is now OFF for your vault. Partial bags will be stored as they are.",
                ACE.Server.WorldObjects.Player.FormatMuleAutoSalvageReply(true, false, true));
            Assert.AreEqual("Auto-combine of partial salvage is ON for your vault.",
                ACE.Server.WorldObjects.Player.FormatMuleAutoSalvageReply(false, true, true));
            Assert.AreEqual("Auto-combine of partial salvage is OFF for your vault. (Currently disabled server-wide.)",
                ACE.Server.WorldObjects.Player.FormatMuleAutoSalvageReply(false, false, false));
            Assert.AreEqual("Auto-combine of partial salvage is now OFF for your vault. Partial bags will be stored as they are. (Currently disabled server-wide.)",
                ACE.Server.WorldObjects.Player.FormatMuleAutoSalvageReply(true, false, false));
        }

        [TestMethod]
        public void AutoSalvage_IsInTheUsageMessageAndHelpText()
        {
            StringAssert.Contains(MuleCommandParser.UsageMessage, "autosalvage");
            StringAssert.Contains(MuleCommandParser.HelpText, "autosalvage");
            Assert.IsTrue(MuleCommandParser.UsageMessage.IndexOf("autosalvage") < MuleCommandParser.UsageMessage.IndexOf("help"));
        }

        [TestMethod]
        public void HelpText_MentionsEverySubcommand()
        {
            foreach (var subcommand in new[] { "/mule grant", "/mule revoke", "/mule access", "/mule log", "/mule search", "/mule withdraw", "/mule help" })
                StringAssert.Contains(MuleCommandParser.HelpText, subcommand);

            StringAssert.Contains(MuleCommandParser.HelpText, "must be quoted", "the quoting rule is the one piece of grammar a player cannot guess");
        }

        /// <summary>
        /// HelpLines is what actually reaches the client - one system chat line each, because a single
        /// message with embedded newlines is not reliably rendered as the aligned block this text is
        /// written to be. Derived from HelpText rather than maintained beside it.
        /// </summary>
        [TestMethod]
        public void HelpLines_SplitsTheHelpTextAndIsNeverEmpty()
        {
            Assert.IsTrue(MuleCommandParser.HelpLines.Length >= 7, $"expected a line per subcommand plus the quoting note; got {MuleCommandParser.HelpLines.Length}");

            foreach (var line in MuleCommandParser.HelpLines)
            {
                Assert.IsFalse(string.IsNullOrWhiteSpace(line), "a blank help line would render as an empty chat message");
                Assert.IsFalse(line.Contains("\n"), "each element must already be one line");
            }
        }

        [TestMethod]
        public void HelpHint_PointsAtTheHelpCommand()
        {
            StringAssert.Contains(MuleCommandParser.HelpHint, "/mule help");
        }

        // ------------------------------------------------- QuoteNameIfNeeded (the grant notification)

        /// <summary>
        /// The inverse of the parser's rule, used to build the command the grant notification tells a
        /// grantee to type. Round-tripped rather than asserted on the string alone: whatever
        /// QuoteNameIfNeeded emits must parse back to the same name, which is the property that
        /// actually matters and the one a hand-written quote would break.
        /// </summary>
        [TestMethod]
        public void QuoteNameIfNeeded_RoundTripsThroughTheParser()
        {
            foreach (var name in new[] { "Bob", "+Awfulwaffle", "Bob Smith", "+Testing thing" })
            {
                var quoted = MuleCommandParser.QuoteNameIfNeeded(name);

                // What CommandManager.ParseCommand does to that argument before a handler sees it:
                // a quoted run becomes one element with the quotes stripped.
                var asParameters = quoted.StartsWith("\"")
                    ? new[] { quoted.Trim('"') }
                    : quoted.Split(' ');

                var result = MuleCommandParser.Parse(asParameters);

                Assert.AreEqual(MuleCommandKind.SummonOther, result.Kind, $"'{quoted}' must parse as a summon");
                Assert.AreEqual(name, result.Name, $"'{quoted}' must round-trip back to '{name}'");
            }
        }

        [TestMethod]
        public void QuoteNameIfNeeded_LeavesASpacelessNameBare()
        {
            Assert.AreEqual("Bob", MuleCommandParser.QuoteNameIfNeeded("Bob"));
            Assert.AreEqual("+Awfulwaffle", MuleCommandParser.QuoteNameIfNeeded("+Awfulwaffle"), "the admin prefix is not whitespace and needs no quoting");
        }

        [TestMethod]
        public void QuoteNameIfNeeded_WrapsANameWithASpace()
        {
            Assert.AreEqual("\"+Testing thing\"", MuleCommandParser.QuoteNameIfNeeded("+Testing thing"));
        }

        // ---------------------------------------------------------------- B1: /mule slash interception
        //
        // Fix round B, B1: GameActionTalk.Handle only recognises a command when it starts with "@" -
        // everything else is broadcast as ordinary local chat. MuleCommands.IsMuleSlashCommand is the
        // pure recognition GameActionTalk intercepts on BEFORE that branch, so it needs no live Session
        // to test. Before this fix, "/mule grant Bob withdraw" was not a command at all: it fell through
        // to HandleActionTalk and was broadcast, disclosing who the player shares vault access with.

        [TestMethod]
        public void IsMuleSlashCommand_MatchesABareSlashMule()
        {
            Assert.IsTrue(MuleCommands.IsMuleSlashCommand("/mule"));
        }

        [TestMethod]
        public void IsMuleSlashCommand_IsCaseInsensitive()
        {
            Assert.IsTrue(MuleCommands.IsMuleSlashCommand("/MULE"));
        }

        [TestMethod]
        public void IsMuleSlashCommand_MatchesWithArguments()
        {
            Assert.IsTrue(MuleCommands.IsMuleSlashCommand("/mule grant Bob"));
        }

        [TestMethod]
        public void IsMuleSlashCommand_DoesNotMatchTheAtForm()
        {
            // The "@" form never reaches this helper in production (it is handled by the existing "@"
            // branch already), but the helper itself must not claim it - "/mule" specifically means a
            // leading slash.
            Assert.IsFalse(MuleCommands.IsMuleSlashCommand("@mule"));
        }

        [TestMethod]
        public void IsMuleSlashCommand_DoesNotMatchALongerWord()
        {
            Assert.IsFalse(MuleCommands.IsMuleSlashCommand("/mulish"));
        }

        [TestMethod]
        public void IsMuleSlashCommand_DoesNotMatchAShorterPrefix()
        {
            Assert.IsFalse(MuleCommands.IsMuleSlashCommand("/mul"));
        }

        [TestMethod]
        public void IsMuleSlashCommand_DoesNotMatchABareSlash()
        {
            Assert.IsFalse(MuleCommands.IsMuleSlashCommand("/"));
        }
    

        // ------------------------------------------------- /mule withdraw salvage

        [TestMethod]
        public void WithdrawSalvage_OneWordMaterial_WithACount()
        {
            var result = MuleCommandParser.Parse(new[] { "withdraw", "salvage", "amethyst", "12" });

            Assert.AreEqual(MuleCommandKind.WithdrawSalvage, result.Kind);
            Assert.AreEqual(ACE.Entity.Enum.MaterialType.Amethyst, result.SalvageMaterial);
            Assert.AreEqual(12, result.SalvageCount);
            Assert.IsNull(result.Name, "no from clause means the caller's own vault");
        }

        [TestMethod]
        public void WithdrawSalvage_TwoWordMaterial_All()
        {
            var result = MuleCommandParser.Parse(new[] { "Withdraw", "SALVAGE", "tiger", "eye", "ALL" });

            Assert.AreEqual(MuleCommandKind.WithdrawSalvage, result.Kind);
            Assert.AreEqual(ACE.Entity.Enum.MaterialType.TigerEye, result.SalvageMaterial);
            Assert.IsNull(result.SalvageCount, "all is a null count");
        }

        /// <summary>Any salvage material may be withdrawn, not only the six a Hammer exists for.</summary>
        [TestMethod]
        public void WithdrawSalvage_AcceptsAMaterialWithNoHammer()
        {
            var result = MuleCommandParser.Parse(new[] { "withdraw", "salvage", "white", "sapphire", "3" });

            Assert.AreEqual(MuleCommandKind.WithdrawSalvage, result.Kind);
            Assert.AreEqual(ACE.Entity.Enum.MaterialType.WhiteSapphire, result.SalvageMaterial);
        }

        [TestMethod]
        public void WithdrawSalvage_FromABareOwner()
        {
            var result = MuleCommandParser.Parse(new[] { "withdraw", "salvage", "tiger", "eye", "5", "from", "Bob" });

            Assert.AreEqual(MuleCommandKind.WithdrawSalvage, result.Kind);
            Assert.AreEqual(ACE.Entity.Enum.MaterialType.TigerEye, result.SalvageMaterial);
            Assert.AreEqual(5, result.SalvageCount);
            Assert.AreEqual("Bob", result.Name);
        }

        /// <summary>A quoted spaced owner has already been reassembled into one parameter by CommandManager.ParseCommand.</summary>
        [TestMethod]
        public void WithdrawSalvage_FromAQuotedAdminOwner()
        {
            var result = MuleCommandParser.Parse(new[] { "withdraw", "salvage", "green", "jade", "all", "FROM", "+Testing thing" });

            Assert.AreEqual(MuleCommandKind.WithdrawSalvage, result.Kind);
            Assert.AreEqual(ACE.Entity.Enum.MaterialType.GreenJade, result.SalvageMaterial);
            Assert.IsNull(result.SalvageCount);
            Assert.AreEqual("+Testing thing", result.Name);
        }

        [TestMethod]
        public void WithdrawSalvage_UnquotedTwoWordOwner_IsAQuotingError()
        {
            var result = MuleCommandParser.Parse(new[] { "withdraw", "salvage", "tiger", "eye", "all", "from", "Bob", "Smith" });

            Assert.AreEqual(MuleCommandKind.UsageError, result.Kind);
            Assert.AreEqual(MuleCommandParser.QuoteNameMessage, result.UsageError);
        }

        [TestMethod]
        public void WithdrawSalvage_BadShapes_AreTheUsageLine()
        {
            foreach (var args in new[]
            {
                new[] { "withdraw" },
                new[] { "Withdraw" },
                new[] { "withdraw", "pyreals" },
                new[] { "withdraw", "salvage" },
                new[] { "withdraw", "salvage", "all" },
                new[] { "withdraw", "salvage", "tiger", "eye" },
                new[] { "withdraw", "salvage", "tiger", "eye", "0" },
                new[] { "withdraw", "salvage", "tiger", "eye", "-3" },
                new[] { "withdraw", "salvage", "tiger", "eye", "x" },
                new[] { "withdraw", "salvage", "tiger", "eye", "99999999999" },
                new[] { "withdraw", "salvage", "tiger", "eye", "all", "from" },
                new[] { "withdraw", "salvage", "all", "from", "Bob" },
                new[] { "withdraw", "salvage", "3", "tiger", "eye", "all" },
                new[] { "withdraw", "salvage", "tiger", "3", "eye", "5" },
                new[] { "withdraw", "salvage", "tiger2eye", "all" },
            })
            {
                var result = MuleCommandParser.Parse(args);

                Assert.AreEqual(MuleCommandKind.UsageError, result.Kind, string.Join(" ", args));
                Assert.AreEqual("Usage: /mule withdraw salvage <material> <count|all> [from <owner>]", result.UsageError, string.Join(" ", args));
                Assert.AreNotEqual(MuleCommandKind.SummonOther, result.Kind, "withdraw is a reserved word, not a character name");
            }
        }

        [TestMethod]
        public void WithdrawSalvage_UnknownMaterial_NamesTheTypedText()
        {
            var unknown = MuleCommandParser.Parse(new[] { "withdraw", "salvage", "foo", "bar", "all" });

            Assert.AreEqual(MuleCommandKind.UsageError, unknown.Kind);
            Assert.AreEqual("\"foo bar\" is not a salvage material. Example: /mule withdraw salvage tiger eye all", unknown.UsageError);

            // A category header has no bag and is refused the same way.
            var header = MuleCommandParser.Parse(new[] { "withdraw", "salvage", "cloth", "1" });

            Assert.AreEqual(MuleCommandKind.UsageError, header.Kind);
            Assert.AreEqual("\"cloth\" is not a salvage material. Example: /mule withdraw salvage tiger eye all", header.UsageError);
        }

        /// <summary>The reserved word only claims the head: granting a character named Withdraw is unchanged.</summary>
        [TestMethod]
        public void WithdrawSalvage_ReservedWord_DoesNotChangeGrantOfACharacterNamedWithdraw()
        {
            var result = MuleCommandParser.Parse(new[] { "grant", "Withdraw" });

            Assert.AreEqual(MuleCommandKind.Grant, result.Kind);
            Assert.AreEqual("Withdraw", result.Name);
            Assert.IsFalse(result.CanWithdraw);
        }

        [TestMethod]
        public void WithdrawSalvage_UsageAndHelp_TextIsVerbatim_AndUnder255()
        {
            Assert.AreEqual("Usage: /mule withdraw salvage <material> <count|all> [from <owner>]", MuleCommandParser.WithdrawSalvageUsage);

            CollectionAssert.Contains(MuleCommandParser.HelpLines,
                "/mule withdraw salvage <material> <count|all> [from <owner>] - move full bags of one salvage material into your pack");

            StringAssert.Contains(MuleCommandParser.UsageMessage, "| withdraw salvage <material> <count|all> [from <owner>] | dismiss | status | help");

            Assert.IsTrue(MuleCommandParser.UsageMessage.Length < 255, $"usage line is {MuleCommandParser.UsageMessage.Length} chars");

            foreach (var line in MuleCommandParser.HelpLines)
                Assert.IsTrue(line.Length < 255, $"help line is {line.Length} chars: {line}");

            Assert.IsTrue(MuleCommandParser.UnknownSalvageMaterialMessage(new string('x', 120)).Length < 255);
        }
    }
}
