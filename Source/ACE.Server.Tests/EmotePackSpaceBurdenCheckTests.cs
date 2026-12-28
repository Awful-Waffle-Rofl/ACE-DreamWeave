using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.ClassAbilities;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Network.Sequence;
using ACE.Server.Tests.Pvp;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Entity;

using RuntimeBiota = ACE.Entity.Models.Biota;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The burden half of EmoteType.InqPackSpace. The emote counts slots only, and Player.GiveFromEmote also
    /// drops a reward on burden, so an over-burdened player at a task NPC was paid and stamped and lost the
    /// item. These run the real emote engine (EmoteManager.ExecuteEmoteSet) against a seeded Player with a
    /// session, and read which branch ran from a counter each branch bumps on the player.
    ///
    /// The player has Strength 10, so it can carry 4500; every reward weighs 1000.
    /// </summary>
    [TestClass]
    public class EmotePackSpaceBurdenCheckTests
    {
        private const uint RewardWcid = 995801;
        private const uint TokenWcid = 995802;
        private const int RewardBurden = 1000;
        private const int TokenBurden = 800;
        private const int UnitBurden = 100;

        private const PropertyInt SuccessCounter = PropertyInt.ChessRank;
        private const PropertyInt FailureCounter = PropertyInt.ChessTotalGames;
        private const PropertyInt ScratchCounter = PropertyInt.ChessGamesWon;

        private const string NpcName = "Test Tallykeeper";
        private const string Refusal = "You are too encumbered to accept what Test Tallykeeper would give you in return!";

        private static uint nextGuid = 0x7F600000;

        private Func<bool> savedEnabled;
        private Func<bool> savedGiveGate;
        private int worldQueuedBefore;
        private int delayedBefore;

        [ClassInitialize]
        public static void SeedStatics(TestContext context)
        {
            // chat messages are written in code page 1252, which the server registers at startup and a test host does not
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

            TestGameTables.EnsureInitialized();
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();

            SeedWeenie(RewardWcid, RewardBurden);
            SeedWeenie(TokenWcid, TokenBurden);
        }

        [TestInitialize]
        public void ArmTheCheck()
        {
            savedEnabled = EmotePackSpaceBurdenCheck.EnabledSource;
            savedGiveGate = EmoteGivePreflight.EnabledSource;
            worldQueuedBefore = WorldQueued();
            delayedBefore = Delayed();
            EmotePackSpaceBurdenCheck.EnabledSource = () => true;
        }

        [TestCleanup]
        public void RestoreTheFlag()
        {
            EmotePackSpaceBurdenCheck.EnabledSource = savedEnabled;
            EmoteGivePreflight.EnabledSource = savedGiveGate;

            // Anything left here outlives the test and is run by the next one that starts the world thread
            // (StartupTests.WorldManager_Initialize), against this class's half-built player.
            Assert.IsTrue(WorldQueued() <= worldQueuedBefore, $"the test left {WorldQueued() - worldQueuedBefore} action(s) on WorldManager.ActionQueue");
            Assert.IsTrue(Delayed() <= delayedBefore, $"the test left {Delayed() - delayedBefore} action(s) on WorldManager.DelayManager");
        }

        private static int WorldQueued()
        {
            var queue = typeof(ActionQueue).GetProperty("Queue", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(queue, "ActionQueue.Queue was not found by reflection - has it been renamed?");

            return ((ConcurrentQueue<IAction>)queue.GetValue(WorldManager.ActionQueue)).Count;
        }

        private static int Delayed()
        {
            var heap = typeof(DelayManager).GetField("delayHeap", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(heap, "DelayManager.delayHeap was not found by reflection - has it been renamed?");

            var actions = (SortedSet<DelayAction>)heap.GetValue(WorldManager.DelayManager);

            lock (actions)
                return actions.Count;
        }

        // ================= fixtures =================

        private static void SeedWeenie(uint wcid, int burden)
        {
            var field = typeof(WorldDatabaseWithEntityCache).GetField("weenieCache", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, "WorldDatabaseWithEntityCache.weenieCache was not found by reflection - has it been renamed?");

            ((ConcurrentDictionary<uint, Weenie>)field.GetValue(DatabaseManager.World))[wcid] = new Weenie
            {
                WeenieClassId = wcid,
                WeenieType = WeenieType.Generic,
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.EncumbranceVal, burden } },
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Test Item " + wcid } },
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
            };
        }

        private static void Set(Type owner, object target, string name, object value) => PvpTemplatePlayerTests.SetField(owner, target, name, value);

        private static Player CarryingPlayer(int encumbrance, bool withStrength = true)
        {
            var biota = new RuntimeBiota
            {
                WeenieType = WeenieType.Creature,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    { PropertyInt.EncumbranceVal, encumbrance },
                    { PropertyInt.ItemsCapacity, 102 },
                    { PropertyInt.ContainersCapacity, 7 },
                },
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Burdened" } },
                PropertiesAttribute = new Dictionary<PropertyAttribute, PropertiesAttribute> { { PropertyAttribute.Strength, new PropertiesAttribute { InitLevel = 10 } } },
                PropertiesEnchantmentRegistry = new List<PropertiesEnchantmentRegistry>(),
            };

            var player = PvpTemplatePlayerTests.SeededPlayer(biota);
            Set(typeof(WorldObject), player, "<Sequences>k__BackingField", new SequenceManager());

            var attributes = new Dictionary<PropertyAttribute, CreatureAttribute>();
            Set(typeof(Creature), player, "Attributes", attributes);
            if (withStrength)
                attributes[PropertyAttribute.Strength] = new CreatureAttribute(player, PropertyAttribute.Strength);

            var bundles = new NetworkBundle[(int)GameMessageGroup.QueueMax];
            var locks = new object[bundles.Length];
            for (var i = 0; i < bundles.Length; i++)
            {
                locks[i] = new object();
                bundles[i] = new NetworkBundle();
            }

            var session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
            var network = (NetworkSession)RuntimeHelpers.GetUninitializedObject(typeof(NetworkSession));
            Set(typeof(NetworkSession), network, "session", session);
            Set(typeof(NetworkSession), network, "currentBundleLocks", locks);
            Set(typeof(NetworkSession), network, "currentBundles", bundles);
            Set(typeof(NetworkSession), network, "enqueueIntoBundle", new Action<GameMessage>(m => { }));
            Set(typeof(NetworkSession), network, "noteBookFailure", new Action<Exception>(e => { }));
            session.Network = network;
            Set(typeof(Session), session, "<Player>k__BackingField", player);

            Set(typeof(Player), player, "<Session>k__BackingField", session);

            return player;
        }

        private static List<string> Chat(Player player)
        {
            var bundlesField = typeof(NetworkSession).GetField("currentBundles", BindingFlags.NonPublic | BindingFlags.Instance);
            var messagesField = typeof(NetworkBundle).GetField("messages", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(messagesField, "NetworkBundle.messages was not found by reflection - has it been renamed?");

            return ((NetworkBundle[])bundlesField.GetValue(player.Session.Network))
                .SelectMany(bundle => (Queue<GameMessage>)messagesField.GetValue(bundle))
                .OfType<GameMessageSystemChat>()
                .Select(message => message.Text)
                .ToList();
        }

        private static WorldObject HeldToken(Player player, bool equipped = false)
        {
            var guid = ++nextGuid;
            var item = new GenericObject(new RuntimeBiota
            {
                Id = guid,
                WeenieClassId = TokenWcid,
                WeenieType = WeenieType.Generic,
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.EncumbranceVal, TokenBurden } },
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Token" } },
            });

            if (equipped)
                player.EquippedObjects[item.Guid] = item;
            else
                player.Inventory[item.Guid] = item;

            return item;
        }

        private static PropertiesEmoteAction Row(EmoteType type, string message = null) => new PropertiesEmoteAction { Type = (uint)type, Message = message };

        private static PropertiesEmoteAction PackSpace(string quest, int amount = 1)
        {
            var row = Row(EmoteType.InqPackSpace, quest);
            row.Amount = amount;
            return row;
        }

        private static PropertiesEmoteAction Count(PropertyInt counter)
        {
            var row = Row(EmoteType.IncrementIntStat);
            row.Stat = (int)counter;
            return row;
        }

        private static PropertiesEmoteAction Give(uint wcid = RewardWcid)
        {
            var row = Row(EmoteType.Give);
            row.WeenieClassId = wcid;
            row.StackSize = 1;
            return row;
        }

        private static PropertiesEmoteAction Take(int amount = 1)
        {
            var row = Row(EmoteType.TakeItems);
            row.WeenieClassId = TokenWcid;
            row.StackSize = amount;
            return row;
        }

        private static PropertiesEmote Emotes(EmoteCategory category, string quest, params PropertiesEmoteAction[] rows) =>
            new PropertiesEmote { Category = category, Quest = quest, Probability = 1, PropertiesEmoteAction = rows.ToList() };

        /// <summary>A tally turn-in: Use runs InqPackSpace, success counts and runs <paramref name="successRows"/>, failure counts.</summary>
        private static PropertiesEmote[] TallySets(params PropertiesEmoteAction[] successRows) => new[]
        {
            Emotes(EmoteCategory.Use, null, PackSpace("Turnin")),
            Emotes(EmoteCategory.TestSuccess, "Turnin", new[] { Count(SuccessCounter) }.Concat(successRows).ToArray()),
            Emotes(EmoteCategory.TestFailure, "Turnin", Count(FailureCounter)),
        };

        /// <summary>
        /// An emoter that keeps what the engine queues on it. EmoteType.Give queues the give on its emoter, and an
        /// object with no landblock would pass it on to the process-wide world queue.
        /// </summary>
        private sealed class CapturingNpc : GenericObject
        {
            public CapturingNpc(RuntimeBiota biota) : base(biota) { }

            public List<IAction> Queued { get; } = new List<IAction>();

            public override void EnqueueAction(IAction action) => Queued.Add(action);
        }

        private static CapturingNpc Npc(params PropertiesEmote[] sets) =>
            new CapturingNpc(new RuntimeBiota
            {
                Id = ++nextGuid,
                WeenieClassId = 995800,
                WeenieType = WeenieType.Generic,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, NpcName } },
                PropertiesEmote = sets.ToList(),
            });

        private static CapturingNpc Speak(Player player, params PropertiesEmote[] sets)
        {
            var npc = Npc(sets);
            Assert.IsTrue(npc.EmoteManager.ExecuteEmoteSet(sets[0], player));

            return npc;
        }

        /// <summary>A stack of the token, at <see cref="UnitBurden"/> a unit.</summary>
        private static void HeldStack(Player player, int size)
        {
            var item = HeldToken(player);
            item.SetProperty(PropertyInt.StackSize, size);
            item.SetProperty(PropertyInt.StackUnitEncumbrance, UnitBurden);
            item.SetProperty(PropertyInt.EncumbranceVal, size * UnitBurden);
        }

        /// <summary>Success goes through <paramref name="links"/> Goto sets before the Give.</summary>
        private static PropertiesEmote[] DeepTallySets(int links)
        {
            var sets = TallySets(Row(EmoteType.Goto, "L1")).ToList();

            for (var i = 1; i <= links; i++)
                sets.Add(Emotes(EmoteCategory.GotoSet, "L" + i, i == links ? Give() : Row(EmoteType.Goto, "L" + (i + 1))));

            return sets.ToArray();
        }

        /// <summary>
        /// Counts the rows read from one set. Reading past <see cref="ReadBudget"/> throws, so a walk that has lost
        /// its bound ends here, long before the test timeout, and leaves no thread spinning in the test host.
        /// </summary>
        private sealed class CountingRows : System.Collections.ObjectModel.Collection<PropertiesEmoteAction>
        {
            public const int ReadBudget = 20000;

            public int Reads { get; private set; }

            public CountingRows(IList<PropertiesEmoteAction> rows) : base(rows) { }

            public PropertiesEmoteAction Read(int index)
            {
                if (++Reads > ReadBudget)
                    throw new InvalidOperationException("read budget exceeded");

                return Items[index];
            }
        }

        /// <summary>An IList over <see cref="CountingRows"/> whose indexer counts; the walk and the engine both read rows by index.</summary>
        private sealed class CountedList : IList<PropertiesEmoteAction>
        {
            private readonly CountingRows rows;

            public CountedList(IList<PropertiesEmoteAction> source) => rows = new CountingRows(source);

            public int Reads => rows.Reads;
            public PropertiesEmoteAction this[int index] { get => rows.Read(index); set => rows[index] = value; }
            public int Count => rows.Count;
            public bool IsReadOnly => false;
            public void Add(PropertiesEmoteAction item) => rows.Add(item);
            public void Clear() => rows.Clear();
            public bool Contains(PropertiesEmoteAction item) => rows.Contains(item);
            public void CopyTo(PropertiesEmoteAction[] array, int arrayIndex) => rows.CopyTo(array, arrayIndex);
            public IEnumerator<PropertiesEmoteAction> GetEnumerator() => rows.GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => rows.GetEnumerator();
            public int IndexOf(PropertiesEmoteAction item) => rows.IndexOf(item);
            public void Insert(int index, PropertiesEmoteAction item) => rows.Insert(index, item);
            public bool Remove(PropertiesEmoteAction item) => rows.Remove(item);
            public void RemoveAt(int index) => rows.RemoveAt(index);
        }

        /// <summary>
        /// Success runs <paramref name="count"/> two-way branches one after another and then
        /// <paramref name="tail"/>. Both arms of every branch resume the same set, so there are 2^count routes.
        /// </summary>
        private static PropertiesEmote[] BranchingTallySets(int count, params PropertiesEmoteAction[] tail)
        {
            var rows = Enumerable.Range(1, count).Select(i => Row(EmoteType.InqOwnsItems, "B" + i)).Concat(tail).ToArray();
            var sets = TallySets(rows).ToList();

            for (var i = 1; i <= count; i++)
            {
                sets.Add(Emotes(EmoteCategory.TestSuccess, "B" + i, Count(ScratchCounter)));
                sets.Add(Emotes(EmoteCategory.TestFailure, "B" + i, Count(ScratchCounter)));
            }

            return sets.ToArray();
        }

        /// <summary>Success claims once and the claim's own branch gives <paramref name="count"/> rewards.</summary>
        private static PropertiesEmote[] ClaimTallySets(int count)
        {
            var give = Give();
            give.StackSize = count;

            return TallySets(Row(EmoteType.ClaimRewardOnce, "Claim")).Concat(new[]
            {
                Emotes(EmoteCategory.TestSuccess, "Claim", give),
                Emotes(EmoteCategory.TestFailure, "Claim", Row(EmoteType.Tell, "already claimed")),
            }).ToArray();
        }

        /// <summary>The item hand-in gate itself (Player.PreflightEmoteGive), armed, on the success set of <paramref name="sets"/>.</summary>
        private static bool HandInGateAllows(Player player, PropertiesEmote[] sets)
        {
            EmoteGivePreflight.EnabledSource = () => true;

            // the gate's log context reads Player.Name, which needs a character row; the row in turn makes the
            // attribute bonus look for class abilities, so give it an empty cache
            Set(typeof(Player), player, "<Character>k__BackingField", new ACE.Database.Models.Shard.Character { IsPlussed = true });
            Set(typeof(Player), player, "classAbilityCache", new Dictionary<ClassAbilityId, int>());

            var gate = typeof(Player).GetMethod("PreflightEmoteGive", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(gate, "Player.PreflightEmoteGive was not found by reflection - has it been renamed?");

            return (bool)gate.Invoke(player, new object[] { Npc(sets), HeldToken(player), sets[1], 1 });
        }

        private static int Ran(Player player, PropertyInt counter) => player.GetProperty(counter) ?? 0;

        private static void AssertRefused(Player player)
        {
            Assert.AreEqual(0, Ran(player, SuccessCounter), "nothing in TestSuccess may run");
            Assert.AreEqual(1, Ran(player, FailureCounter), "TestFailure runs instead");
            CollectionAssert.Contains(Chat(player), Refusal);
        }

        private static void AssertAccepted(Player player)
        {
            Assert.AreEqual(1, Ran(player, SuccessCounter), "TestSuccess runs");
            Assert.AreEqual(0, Ran(player, FailureCounter));
            CollectionAssert.DoesNotContain(Chat(player), Refusal);
        }

        // ================= the symptom =================

        [TestMethod]
        public void OverBurdened_IsRefused_ThenAcceptedAfterDroppingWeight()
        {
            var player = CarryingPlayer(4000);

            Speak(player, TallySets(Give()));
            AssertRefused(player);

            player.EncumbranceVal = 3000;
            var npc = Speak(player, TallySets(Give()));

            Assert.AreEqual(1, npc.Queued.Count, "the reward give is queued");
            Assert.AreEqual(1, Ran(player, SuccessCounter), "the same player is paid once the weight is gone");
            Assert.AreEqual(1, Ran(player, FailureCounter), "no second failure");
        }

        [TestMethod]
        public void TwoRewardsThatOnlyFitOneAtATime_AreRefused()
        {
            var player = CarryingPlayer(3000);

            Speak(player, TallySets(Give(), Give()));

            AssertRefused(player);
        }

        [TestMethod]
        public void NestedBranch_LeadingToTheGive_IsRefused()
        {
            var player = CarryingPlayer(4000);

            var owns = Row(EmoteType.InqOwnsItems, "Owns");
            owns.WeenieClassId = TokenWcid;
            owns.StackSize = 1;
            HeldToken(player);

            var sets = TallySets(owns).Concat(new[]
            {
                Emotes(EmoteCategory.TestSuccess, "Owns", Row(EmoteType.Goto, "Pay")),
                Emotes(EmoteCategory.GotoSet, "Pay", Give()),
            }).ToArray();

            Speak(player, sets);

            AssertRefused(player);
        }

        // ================= TakeItems =================

        [DataTestMethod]
        [DataRow(false, DisplayName = "token in the pack")]
        [DataRow(true, DisplayName = "token equipped")]
        public void TradeThatFitsOnlyAfterTheHandOver_IsAccepted(bool equipped)
        {
            var player = CarryingPlayer(4000);
            HeldToken(player, equipped);

            Speak(player, TallySets(Take(), Give()));

            Assert.AreEqual(1, Ran(player, SuccessCounter), "800 freed + 500 spare holds a 1000 reward");
            CollectionAssert.DoesNotContain(Chat(player), Refusal);
        }

        [TestMethod]
        public void TradeThatDoesNotFitEvenAfterTheHandOver_IsRefused_AndTakesNothing()
        {
            var player = CarryingPlayer(4400);
            var token = HeldToken(player);

            Speak(player, TallySets(Take(), Give()));

            AssertRefused(player);
            Assert.IsTrue(player.Inventory.ContainsKey(token.Guid), "the token stays in the pack");
        }

        [TestMethod]
        public void OneHeldItemTakenTwice_IsCreditedOnce()
        {
            var player = CarryingPlayer(4400);
            HeldToken(player);

            Speak(player, TallySets(Take(), Take(), Give()));

            AssertRefused(player);
        }

        [TestMethod]
        public void TakeAfterTheGive_DoesNotCountForIt()
        {
            var player = CarryingPlayer(4000);
            HeldToken(player);

            Speak(player, TallySets(Give(), Take()));

            AssertRefused(player);
        }

        [TestMethod]
        public void GiveNestedTenBranchesDeep_IsRefused()
        {
            var player = CarryingPlayer(4000);

            Speak(player, DeepTallySets(10));

            AssertRefused(player);
        }

        [TestMethod]
        public void RewardsBehindClaimRewardOnce_AreWeighedInFull()
        {
            // room for one reward, which is all the claim's own room check looks for; the claim set gives three
            var player = CarryingPlayer(3000);

            Speak(player, ClaimTallySets(3));

            AssertRefused(player);
        }

        [TestMethod]
        public void RefusalStands_WhenTellingThePlayerThrows()
        {
            var player = CarryingPlayer(4000);
            player.Session.Network = null;

            Speak(player, TallySets(Give()));

            Assert.AreEqual(0, Ran(player, SuccessCounter), "a player who cannot carry the reward is not paid");
            Assert.AreEqual(1, Ran(player, FailureCounter));
        }

        [DataTestMethod]
        [DataRow(10, 5, true, DisplayName = "half of a stack frees 500, enough")]
        [DataRow(10, 4, false, DisplayName = "four of a stack free 400, not enough")]
        [DataRow(5, -1, true, DisplayName = "take-all of five frees 500, enough")]
        [DataRow(4, -1, false, DisplayName = "take-all of four frees 400, not enough")]
        public void StackCredit_IsPerUnitTaken(int held, int taken, bool accepted)
        {
            // 500 spare against a 1000 reward, so the hand-over has to free 500
            var player = CarryingPlayer(4000);
            HeldStack(player, held);

            Speak(player, TallySets(Take(taken), Give()));

            Assert.AreEqual(accepted ? 1 : 0, Ran(player, SuccessCounter));
            Assert.AreEqual(accepted ? 0 : 1, Ran(player, FailureCounter));
        }

        // ================= the walk is bounded =================

        [TestMethod]
        [Timeout(60000)]
        public void ThirtySixBranchesInSequence_AreTruncatedWithoutWalkingEveryRoute()
        {
            var sets = BranchingTallySets(36);
            var rows = new CountedList(sets[1].PropertiesEmoteAction);
            sets[1].PropertiesEmoteAction = rows;

            var forecast = EmoteRewardForecast.Build(sets[1], sets, EmotePackSpaceBurdenCheck.ForecastMaxDepth, EmotePackSpaceBurdenCheck.ForecastMaxPaths, true, stopWhenTruncated: true);

            Assert.IsTrue(forecast.Truncated);
            // the set's counter row, then one branch row per level of depth
            Assert.IsTrue(rows.Reads <= EmotePackSpaceBurdenCheck.ForecastMaxDepth + 1, $"read {rows.Reads} rows");
        }

        [TestMethod]
        [Timeout(60000)]
        public void InqPackSpace_DoesNotWalkEveryRouteOfATruncatedSet()
        {
            var sets = BranchingTallySets(36);
            var rows = new CountedList(sets[1].PropertiesEmoteAction);
            sets[1].PropertiesEmoteAction = rows;
            var player = CarryingPlayer(4000);

            Speak(player, sets);

            // the walk reads 33 rows and the engine then runs the 37; a walk without the bound spends the whole budget
            Assert.IsTrue(rows.Reads < 200, $"read {rows.Reads} rows");
            AssertAccepted(player);
        }

        [TestMethod]
        [Timeout(60000)]
        public void WithoutTheStopOption_TheWalkStillExploresEveryRoute()
        {
            // the hand-in gate's walk: depth 8, so 12 branches in sequence are cut off on every route
            var sets = BranchingTallySets(12);
            var rows = new CountedList(sets[1].PropertiesEmoteAction);
            sets[1].PropertiesEmoteAction = rows;

            var forecast = EmoteRewardForecast.Build(sets[1], sets);

            Assert.IsTrue(forecast.Truncated);
            Assert.AreEqual(0, forecast.Paths.Count);
            Assert.IsTrue(rows.Reads > 200, $"read {rows.Reads} rows");
        }

        [TestMethod]
        public void OneHundredAndTwentyEightRoutes_EndingInAHeavyGive_AreRefused()
        {
            var player = CarryingPlayer(4000);

            Speak(player, BranchingTallySets(7, Give()));

            AssertRefused(player);
        }

        // ================= the hand-in gate is unchanged =================

        [TestMethod]
        public void HandInGate_StillStopsAtDepthEight_AndIgnoresClaimRewardOnce()
        {
            // the gate credits the 800 of the item being handed in, so 4400 carried leaves 900 for a 1000 reward.
            // control: the gate is armed and does refuse what it can see
            Assert.IsFalse(HandInGateAllows(CarryingPlayer(4400), TallySets(Give())));

            Assert.IsTrue(HandInGateAllows(CarryingPlayer(4400), DeepTallySets(10)), "nested past 8 is truncated, so the gate allows it");
            Assert.IsTrue(HandInGateAllows(CarryingPlayer(4400), ClaimTallySets(3)), "the gate does not look behind ClaimRewardOnce");

            var deep = DeepTallySets(10);
            Assert.IsTrue(EmoteRewardForecast.Build(deep[1], deep).Truncated);

            var claim = ClaimTallySets(3);
            var forecast = EmoteRewardForecast.Build(claim[1], claim);
            Assert.IsFalse(forecast.Truncated);
            Assert.AreEqual(1, forecast.Paths.Count);
            Assert.AreEqual(0, forecast.Paths[0].Count);
        }

        // ================= allowed through =================

        [TestMethod]
        public void SuccessSetWithNoItemReward_IsNeverRefused()
        {
            // over the limit already, so anything that refuses on capacity alone would refuse here
            var player = CarryingPlayer(6000);
            HeldToken(player);

            Speak(player, TallySets(Take()));

            Assert.AreEqual(1, Ran(player, SuccessCounter));
            CollectionAssert.DoesNotContain(Chat(player), Refusal);
        }

        [TestMethod]
        public void ExceptionWhileCosting_LetsTheSetRun()
        {
            // control: the same turn-in is refused while the player can be measured
            var measurable = CarryingPlayer(4000);
            Speak(measurable, TallySets(Give()));
            AssertRefused(measurable);

            // no Strength record: GetAvailableBurden throws inside the costing, and nowhere else in this run
            var player = CarryingPlayer(4000, withStrength: false);
            Speak(player, TallySets(Give()));

            AssertAccepted(player);
        }

        [TestMethod]
        public void ExceptionOutsideTheForecast_LetsTheSetRun()
        {
            EmotePackSpaceBurdenCheck.EnabledSource = () => throw new InvalidOperationException("flag read");
            var player = CarryingPlayer(4000);

            Speak(player, TallySets(Give()));

            AssertAccepted(player);
        }

        [TestMethod]
        public void PropertyOff_RunsTheSuccessSetAsBefore()
        {
            EmotePackSpaceBurdenCheck.EnabledSource = () => false;
            var player = CarryingPlayer(4000);

            Speak(player, TallySets(Give()));

            AssertAccepted(player);
        }

        // ================= slots are unchanged =================

        [TestMethod]
        public void SlotTestFailure_RunsTestFailureWithoutABurdenLine()
        {
            var player = CarryingPlayer(4000);

            Speak(player,
                Emotes(EmoteCategory.Use, null, PackSpace("Turnin", 103)),
                Emotes(EmoteCategory.TestSuccess, "Turnin", Count(SuccessCounter), Give()),
                Emotes(EmoteCategory.TestFailure, "Turnin", Count(FailureCounter)));

            Assert.AreEqual(0, Ran(player, SuccessCounter));
            Assert.AreEqual(1, Ran(player, FailureCounter));
            CollectionAssert.DoesNotContain(Chat(player), Refusal);
        }

        // ================= the property =================

        [TestMethod]
        public void Property_DefaultsOn()
        {
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties[EmotePackSpaceBurdenCheck.PropertyKey].Item);
        }

        // ================= the forecast records takes without changing rewards =================

        [TestMethod]
        public void Forecast_RecordsTakesAheadOfEachReward_AndCountsOnlyRewards()
        {
            var root = Emotes(EmoteCategory.TestSuccess, "Turnin", Give(), Take(10), Row(EmoteType.Goto, "Pay"), Take(0));
            var pay = Emotes(EmoteCategory.GotoSet, "Pay", Take(-1), Give());

            var forecast = EmoteRewardForecast.Build(root, new List<PropertiesEmote> { root, pay });

            Assert.AreEqual(1, forecast.Paths.Count);
            Assert.AreEqual(2, forecast.Paths[0].Count, "a TakeItems row is not a reward");
            Assert.AreEqual(2, EmoteGivePreflight.TotalRewardCount(forecast));
            Assert.AreEqual(0, forecast.Paths[0][0].TakenBefore.Count);
            CollectionAssert.AreEqual(new[] { 10, -1 }, forecast.Paths[0][1].TakenBefore.Select(t => t.Amount).ToArray());
        }
    }
}
