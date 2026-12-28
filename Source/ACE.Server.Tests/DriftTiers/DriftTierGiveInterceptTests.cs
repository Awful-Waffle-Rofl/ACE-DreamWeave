using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The give intercept that carries a tome turn-in past a busy NPC: the npc/tome match, a give to a real NPC whose
    /// EmoteManager is busy (where the old Refuse-set route is dropped), and the intercept's place ahead of the emote lookup.
    /// </summary>
    [TestClass]
    public class DriftTierGiveInterceptTests
    {
        private static readonly uint[] Tomes = { 1008755, 1008756, 1008757 };
        private const uint RewardTulmada = 39387;

        private static uint nextGuid = 0x7F5D0000;

        /// <summary>A Creature reads the vital tables in its constructor; inject the synthetic ones (idempotent).</summary>
        [ClassInitialize]
        public static void Init(TestContext _) => TestGameTables.EnsureInitialized();

        private static DriftTierStore Store(bool enabled = true)
        {
            var o = DriftTierTestData.Good();
            o["enabled"] = enabled;
            return DriftTierStore.Parse(new[] { ("testtier.json", o.ToJsonString()) });
        }

        private static Creature Npc(uint wcid = RewardTulmada)
        {
            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Captain Tulmada" } },
            };

            var npc = new Creature(weenie, new ObjectGuid(nextGuid++));
            npc.Location = new Position(0x72C80025, 108f, 112f, 169.672f, 0f, 0f, 0f, 1f, 0);
            return npc;
        }

        private sealed class FakePlayer
        {
            public readonly HashSet<uint> Pack = new HashSet<uint>(Tomes);
            public readonly List<string> Told = new List<string>();
            public bool Trading;

            public DriftTurnInPlayer Seams() => new DriftTurnInPlayer
            {
                Starter = new DriftTierStarter(0x50000001, "Raider"),
                Held = w => Pack.Contains(w) ? 1 : 0,
                Consume = w => Pack.Remove(w),
                Tell = Told.Add,
                Trading = () => Trading,
            };
        }

        // ---- the match -------------------------------------------------------------------------------------------

        [TestMethod]
        public void MatchGive_OnlyAnEnabledTiersTome_ToItsTurnInNpc()
        {
            var store = Store();

            foreach (var tome in Tomes)
                Assert.AreEqual("testtier", DriftTierTurnIn.MatchGive(store, RewardTulmada, tome)?.Id, $"tome {tome}");

            Assert.IsNull(DriftTierTurnIn.MatchGive(store, 39420, Tomes[0]), "the start Tulmada is not this tier's turn-in NPC");
            Assert.IsNull(DriftTierTurnIn.MatchGive(store, RewardTulmada, 40251), "a retail tome keeps its retail emotes");
            Assert.IsNull(DriftTierTurnIn.MatchGive(store, RewardTulmada, 0));
            Assert.IsNull(DriftTierTurnIn.MatchGive(store, 0, Tomes[0]));
            Assert.IsNull(DriftTierTurnIn.MatchGive(null, RewardTulmada, Tomes[0]));
            Assert.IsNull(DriftTierTurnIn.MatchGive(Store(enabled: false), RewardTulmada, Tomes[0]), "a draft tier never intercepts");
        }

        // ---- a busy NPC --------------------------------------------------------------------------------------------

        [TestMethod]
        public void GiveToABusyNpc_StillArmsTheRun_AndTakesTheTomes()
        {
            var manager = new DriftTierManager(new DriftTierEnvironment(), Store());
            var npc = Npc();
            var player = new FakePlayer();

            npc.EmoteManager.IsBusy = true;

            // Control: this is the old route. A Refuse set fired on this NPC now is dropped before any of its emotes run.
            Assert.IsFalse(npc.EmoteManager.ExecuteEmoteSet(new PropertiesEmote { Category = EmoteCategory.Refuse }, null),
                "control: a busy NPC drops a fired emote set");

            var result = DriftTierTurnIn.HandleGiveCore(manager, npc, Tomes[1], player.Seams());

            Assert.AreEqual(DriftTurnInDecision.Accepted, result);
            Assert.AreEqual(DriftTierState.Armed, manager.StateOf("testtier"));
            CollectionAssert.AreEqual(Tomes, manager.RunOf("testtier").TakenTomeWcids.ToList());
            Assert.AreEqual(0, player.Pack.Count, "one of each tome taken");
            CollectionAssert.AreEqual(new[] { "Accepted." }, player.Told);
            Assert.AreEqual(npc.Guid.Full, manager.RunOf("testtier").NpcGuid);
            Assert.IsTrue(npc.EmoteManager.IsBusy, "the intercept never touched the NPC's emote state");
        }

        [TestMethod]
        public void GiveToABusyNpc_MissingATome_TellsAndTakesNothing()
        {
            var manager = new DriftTierManager(new DriftTierEnvironment(), Store());
            var npc = Npc();
            npc.EmoteManager.IsBusy = true;
            var player = new FakePlayer();
            player.Pack.Remove(Tomes[2]);

            Assert.AreEqual(DriftTurnInDecision.MissingTomes, DriftTierTurnIn.HandleGiveCore(manager, npc, Tomes[0], player.Seams()));
            Assert.AreEqual(DriftTierState.Idle, manager.StateOf("testtier"));
            Assert.AreEqual(2, player.Pack.Count);
            CollectionAssert.AreEqual(new[] { "Bring all three." }, player.Told);
        }

        [TestMethod]
        public void GiveWhileTrading_IsRefused_AndTakesNothing()
        {
            var manager = new DriftTierManager(new DriftTierEnvironment(), Store());
            var player = new FakePlayer { Trading = true };

            Assert.AreEqual(DriftTurnInDecision.Busy, DriftTierTurnIn.HandleGiveCore(manager, Npc(), Tomes[0], player.Seams()));
            Assert.AreEqual(DriftTierState.Idle, manager.StateOf("testtier"));
            Assert.AreEqual(3, player.Pack.Count, "no tome taken while a trade window is open");
            CollectionAssert.AreEqual(new[] { DriftTierTurnIn.FinishTradeText }, player.Told);

            player.Trading = false;
            Assert.AreEqual(DriftTurnInDecision.Accepted, DriftTierTurnIn.HandleGiveCore(manager, Npc(), Tomes[0], player.Seams()), "the same give works once the trade is closed");
        }

        [TestMethod]
        public void Source_LivePlayerSeams_ReadIsTrading()
            => Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(
                PooledLootSourceText.ExpressionBody(PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftTierTurnIn.cs"),
                    "public static DriftTurnInPlayer Of(WorldObject npc, Player player)"),
                @"Trading\s*=\s*\(\)\s*=>\s*player\.IsTrading"), "the live turn-in knows when the player is trading");

        [TestMethod]
        public void NonTurnInGive_IsNotHandled()
        {
            var manager = new DriftTierManager(new DriftTierEnvironment(), Store());
            var player = new FakePlayer();

            Assert.IsNull(DriftTierTurnIn.HandleGiveCore(manager, Npc(39420), Tomes[0], player.Seams()));
            Assert.IsNull(DriftTierTurnIn.HandleGiveCore(manager, Npc(), 40251, player.Seams()));
            Assert.AreEqual(DriftTierState.Idle, manager.StateOf("testtier"));
            Assert.AreEqual(0, player.Told.Count);
        }

        // ---- the intercept's place ---------------------------------------------------------------------------------

        private static string GiveBody() => PooledLootSourceText.MethodBody(
            PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Inventory.cs"),
            "private void GiveObjectToNPC(WorldObject target, WorldObject item, Container itemFoundInContainer, Container itemRootOwner, bool itemWasEquipped, int amount)");

        [TestMethod]
        public void Source_InterceptSitsBeforeTheEmoteLookup_AndBouncesThenHandles()
        {
            var body = GiveBody();

            var intercept = body.IndexOf("DriftTierTurnIn.IsTurnInGive(target, item)", System.StringComparison.Ordinal);
            var lookup = body.IndexOf("HasGiveOrRefuseEmoteForItem(", System.StringComparison.Ordinal);

            Assert.IsTrue(intercept > 0, "GiveObjectToNPC asks DriftTierTurnIn.IsTurnInGive");
            Assert.IsTrue(lookup > 0, "anchor: the emote lookup is still in GiveObjectToNPC");
            Assert.IsTrue(intercept < lookup, "the intercept runs before the emote lookup, so a busy NPC cannot drop the turn-in");

            var busyGuard = body.IndexOf("if (target.EmoteManager.IsBusy)", System.StringComparison.Ordinal);
            Assert.IsTrue(busyGuard > 0, "anchor: GiveObjectToNPC still refuses gives to a busy NPC");
            Assert.IsTrue(intercept < busyGuard, "the intercept runs before the busy-NPC guard, which would refuse the give otherwise");

            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(body,
                @"if\s*\(\s*ACE\.Server\.DriftTiers\.DriftTierTurnIn\.IsTurnInGive\(target,\s*item\)\s*\)\s*\{\s*" +
                @"Session\.Network\.EnqueueSend\(new GameMessageSystemChat\([^;]*\);\s*" +
                @"Session\.Network\.EnqueueSend\(new GameEventInventoryServerSaveFailed\(Session,\s*item\.Guid\.Full,\s*WeenieError\.TradeAiRefuseEmote\)\);\s*" +
                @"ACE\.Server\.DriftTiers\.DriftTierTurnIn\.HandleGive\(this,\s*target,\s*item\);\s*return;\s*\}"),
                "the block bounces the tome like a Refuse, hands the give to HandleGive, and returns");
        }
    }
}
