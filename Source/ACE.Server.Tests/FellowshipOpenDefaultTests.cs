using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using ACE.Server.Command.Handlers;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// New fellowships start Open ('fellowship_open_default'), and /fship open|close. The create, team and restore paths
    /// need a live Session or match, so their wiring is pinned against the source text; the constructor and the refusal
    /// rule are tested directly.
    /// </summary>
    [TestClass]
    public class FellowshipOpenDefaultTests
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Character>k__BackingField")]
        private static extern ref ACE.Database.Models.Shard.Character CharacterField(Player player);

        private const string NotInFellowship = "You are not in a fellowship.";
        private const string NotLeader = "Only the fellowship leader can open or close the fellowship.";

        [TestMethod]
        public void OpennessRefusal_NotInAFellowship_IsRefused()
        {
            foreach (var wantOpen in new[] { true, false })
                Assert.AreEqual(NotInFellowship, FellowshipCommands.OpennessRefusal(false, false, false, wantOpen));
        }

        [TestMethod]
        public void OpennessRefusal_NotTheLeader_IsRefused_WhateverTheState()
        {
            foreach (var isOpen in new[] { true, false })
                foreach (var wantOpen in new[] { true, false })
                    Assert.AreEqual(NotLeader, FellowshipCommands.OpennessRefusal(true, false, isOpen, wantOpen));
        }

        [TestMethod]
        public void OpennessRefusal_AlreadyInThatState_IsRefused()
        {
            Assert.AreEqual("Your fellowship is already open.", FellowshipCommands.OpennessRefusal(true, true, true, true));
            Assert.AreEqual("Your fellowship is already closed.", FellowshipCommands.OpennessRefusal(true, true, false, false));
        }

        [TestMethod]
        public void OpennessRefusal_LeaderChangingTheState_IsAllowed()
        {
            Assert.IsNull(FellowshipCommands.OpennessRefusal(true, true, false, true));
            Assert.IsNull(FellowshipCommands.OpennessRefusal(true, true, true, false));
        }

        [TestMethod]
        public void Constructor_SetsOpen_FromItsArgument()
        {
            WithSeeded(() =>
            {
                foreach (var open in new[] { true, false })
                {
                    var fellowship = new Fellowship(Leader(), "Openness", false, open);

                    try
                    {
                        Assert.AreEqual(open, fellowship.Open);
                    }
                    finally
                    {
                        FellowshipManager.Unregister(fellowship);
                    }
                }
            });
        }

        /// <summary>A leader with just enough of a Player for the Fellowship constructor. It has no Session.</summary>
        private static Player Leader()
        {
            var leader = FightingMuleTestKit.BarePlayer();
            CharacterField(leader) = new ACE.Database.Models.Shard.Character();
            return leader;
        }

        private static void WithSeeded(System.Action test)
        {
            FightingMuleTestKit.EnsureReady();

            const string leechKey = "fellowship_leech_check_default";
            const string openKey = "fellowship_open_default";
            PropertyManager.ModifyBool(leechKey, false);
            PropertyManager.ModifyBool(openKey, true);

            try
            {
                test();
            }
            finally
            {
                PropertyManager.ModifyBool(leechKey, DefaultPropertyManager.DefaultBooleanProperties[leechKey].Item);
                PropertyManager.ModifyBool(openKey, DefaultPropertyManager.DefaultBooleanProperties[openKey].Item);
            }
        }

        [TestMethod]
        public void CreateRestored_KeepsTheOpennessItIsGiven()
        {
            WithSeeded(() =>
            {
                foreach (var open in new[] { true, false })
                {
                    var fellowship = Fellowship.CreateRestored(Leader(), "Restored", false, open);
                    Assert.IsNotNull(fellowship);

                    try
                    {
                        Assert.AreEqual(open, fellowship.Open);
                    }
                    finally
                    {
                        FellowshipManager.Unregister(fellowship);
                    }
                }
            });
        }

        [TestMethod]
        public void CreatePvpTeam_IsClosed_WhileTheSettingSaysOpen()
        {
            WithSeeded(() =>
            {
                var fellowship = Fellowship.CreatePvpTeam(Leader(), "Team", System.Guid.NewGuid());
                Assert.IsNotNull(fellowship);

                try
                {
                    Assert.IsFalse(fellowship.Open);
                }
                finally
                {
                    FellowshipManager.Unregister(fellowship);
                }
            });
        }

        [TestMethod]
        public void Setting_DefaultsToOpen()
        {
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["fellowship_open_default"].Item);
        }

        [TestMethod]
        public void CreatedOpenNotice_Text()
        {
            Assert.AreEqual("Your fellowship is open, so anyone can join it. To close it, use the fellowship panel or type /fship close.",
                Fellowship.CreatedOpenNotice);
        }

        [TestMethod]
        public void Wiring_FellowshipCreate_PassesTheSetting_AndTellsTheLeaderOnlyWhenOpen()
        {
            var body = Body("WorldObjects/Player_Fellowship.cs", "public void FellowshipCreate(string fellowshipName, bool shareXP)");

            AssertMatches(body, @"var\s+open\s*=\s*PropertyManager\.GetBool\(\s*""fellowship_open_default""\s*\)\.Item\s*;");
            AssertMatches(body, @"new\s+Fellowship\(\s*this\s*,\s*fellowshipName\s*,\s*shareXP\s*,\s*open\s*\)");
            AssertMatches(body, @"if\s*\(\s*Fellowship\.Open\s*\)\s*Session\.Network\.EnqueueSend\(\s*new\s+GameMessageSystemChat\(\s*Fellowship\.CreatedOpenNotice\s*,\s*ChatMessageType\.Fellowship\s*\)\s*\)\s*;");
        }

        [TestMethod]
        public void Wiring_CreatePvpTeam_StaysClosed()
        {
            var body = Body("Entity/Fellowship_PvpTeam.cs", "public static Fellowship CreatePvpTeam(Player leader, string name, Guid matchId)");

            AssertMatches(body, @"new\s+Fellowship\(\s*leader\s*,\s*name\s*,\s*false\s*,\s*open:\s*false\s*\)");
        }

        [TestMethod]
        public void Wiring_Restore_CarriesTheRecordedOpenness()
        {
            var live = PooledLootSourceText.Read("Source/ACE.Server/Pvp/PvpTeamFellowshipLive.cs");

            AssertMatches(live, @"Fellowship\.CreateRestored\(\s*p\s*,\s*record\.Group\.Name\s*,\s*record\.Group\.ShareXP\s*,\s*record\.Group\.Open\s*\)");

            var body = Body("Entity/Fellowship_PvpTeam.cs", "public static Fellowship CreateRestored(Player leader, string name, bool shareXP, bool open)");

            AssertMatches(body, @"new\s+Fellowship\(\s*leader\s*,\s*name\s*,\s*shareXP\s*,\s*open\s*\)");
        }

        [TestMethod]
        public void Wiring_PremadeGroup_CapturesTheOpenness()
        {
            var body = Body("Pvp/PvpTeamFellowshipLive.cs", "public void Form(Guid matchId, IReadOnlyList<PvpTeamFellowshipTeam> teams)");

            AssertMatches(body, @"new\s+PremadeGroup\s*\{[^}]*\bOpen\s*=\s*current\.Open\b");
        }

        [TestMethod]
        public void Wiring_FshipOpenAndClose_UseThePanelPath()
        {
            const string commands = "Command/Handlers/FellowshipCommands.cs";

            var dispatch = Body(commands, "public static void HandleFship(Session session, params string[] parameters)");

            AssertMatches(dispatch, @"case\s+""open""\s*:\s*HandleOpenness\(\s*player\s*,\s*true\s*\)\s*;");
            AssertMatches(dispatch, @"case\s+""close""\s*:\s*HandleOpenness\(\s*player\s*,\s*false\s*\)\s*;");

            var handler = Body(commands, "private static void HandleOpenness(Player player, bool open)");

            AssertMatches(handler, @"player\.HandleActionFellowshipChangeOpenness\(\s*open\s*\)\s*;");
        }

        private static string Body(string serverRelativePath, string signature) =>
            PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/" + serverRelativePath), signature);

        private static void AssertMatches(string text, string pattern) =>
            Assert.IsTrue(Regex.IsMatch(text, pattern), $"no match for: {pattern}");
    }
}
