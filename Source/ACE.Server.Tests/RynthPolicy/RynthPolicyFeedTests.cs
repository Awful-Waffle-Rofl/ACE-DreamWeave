using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.Enum;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.Handlers;
using ACE.Server.Tests.Pvp;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WebRynthPolicy;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.RynthPolicy
{
    [TestClass]
    public class RynthPolicyFeedTests
    {
        private const string Key = "web_rynth_enabled";

        private sealed class Fake : IRynthPolicySubscriber
        {
            public bool RynthPolicySubscribed { get; set; }
            public readonly List<bool> Sent = new List<bool>();
            public Action OnFirstSend;

            public void MarkRynthPolicySubscribed() => RynthPolicySubscribed = true;

            public void SendRynthPolicy(bool allowed)
            {
                var first = OnFirstSend;
                OnFirstSend = null;
                first?.Invoke();

                Sent.Add(allowed);
            }
        }

        private sealed class Broken : IRynthPolicySubscriber
        {
            public bool RynthPolicySubscribed => true;
            public void MarkRynthPolicySubscribed() { }
            public void SendRynthPolicy(bool allowed) => throw new InvalidOperationException("session gone");
        }

        /// <summary>
        /// Seeds the setting, and swaps the feed's two seams (and the audit sink of the edit commands) for in-memory
        /// ones. <see cref="RunWorld"/> is the world thread taking what was queued for it.
        /// </summary>
        private sealed class World : IDisposable
        {
            private readonly PropertyCacheSeed seed;
            private readonly Action<IAction> enqueue = RynthPolicyFeed.EnqueueOnWorld;
            private readonly Func<IEnumerable<IRynthPolicySubscriber>> sessions = RynthPolicyFeed.Sessions;
            private readonly Action<Player, string> auditInGame = PropertyAdminService.AuditInGame;
            private readonly Action<string, string> auditAs = PropertyAdminService.AuditAs;
            private readonly ActionQueue queue = new ActionQueue();

            public readonly List<IRynthPolicySubscriber> Sessions = new List<IRynthPolicySubscriber>();
            public int Queued;

            public World(bool allowed)
            {
                seed = PropertyCacheSeed.Bool(Key, allowed);
                RynthPolicyFeed.EnqueueOnWorld = a => { Queued++; queue.EnqueueAction(a); };
                RynthPolicyFeed.Sessions = () => Sessions;
                PropertyAdminService.AuditInGame = (_, _) => { };
                PropertyAdminService.AuditAs = (_, _) => { };
            }

            public Fake Add(bool subscribed)
            {
                var fake = new Fake { RynthPolicySubscribed = subscribed };
                Sessions.Add(fake);
                return fake;
            }

            public void RunWorld() => queue.RunActions();

            public void Dispose()
            {
                RynthPolicyFeed.EnqueueOnWorld = enqueue;
                RynthPolicyFeed.Sessions = sessions;
                PropertyAdminService.AuditInGame = auditInGame;
                PropertyAdminService.AuditAs = auditAs;
                seed.Dispose();
            }
        }

        private static readonly bool[] OnlyFalse = { false };
        private static readonly bool[] OnlyTrue = { true };

        [TestMethod]
        public void Subscribe_MarksAndSendsTheCurrentValueAtOnce()
        {
            foreach (var allowed in new[] { true, false })
            {
                using var world = new World(allowed);
                var fake = world.Add(subscribed: false);

                RynthPolicyFeed.Subscribe(fake);

                Assert.IsTrue(fake.RynthPolicySubscribed);
                CollectionAssert.AreEqual(new[] { allowed }, fake.Sent);
                Assert.AreEqual(0, world.Queued, "a subscribe answers directly, it queues nothing");
            }
        }

        [TestMethod]
        public void AChange_ReachesEverySubscribed_AndNoOther()
        {
            using var world = new World(true);
            var first = world.Add(subscribed: true);
            var retail = world.Add(subscribed: false);
            var second = world.Add(subscribed: true);

            Assert.IsTrue(PropertyManager.ModifyBool(Key, false));

            Assert.AreEqual(0, first.Sent.Count, "the push waits for the world thread");
            world.RunWorld();

            CollectionAssert.AreEqual(OnlyFalse, first.Sent);
            CollectionAssert.AreEqual(OnlyFalse, second.Sent);
            Assert.AreEqual(0, retail.Sent.Count);

            PropertyManager.ModifyBool(Key, true);
            world.RunWorld();

            CollectionAssert.AreEqual(new[] { false, true }, first.Sent);
            CollectionAssert.AreEqual(new[] { false, true }, second.Sent);
            Assert.AreEqual(0, retail.Sent.Count);
        }

        [TestMethod]
        public void TheSameValueAgain_SendsNothing()
        {
            using var world = new World(true);
            var fake = world.Add(subscribed: true);

            PropertyManager.ModifyBool(Key, true);
            Assert.AreEqual(0, world.Queued);

            PropertyManager.ModifyBool(Key, false);
            PropertyManager.ModifyBool(Key, false);
            world.RunWorld();

            Assert.AreEqual(1, world.Queued);
            CollectionAssert.AreEqual(OnlyFalse, fake.Sent);
        }

        [TestMethod]
        public void TheOwnersCommand_PushesOnce()
        {
            using var world = new World(true);
            var fake = world.Add(subscribed: true);

            // The body of @modifybool web_rynth_enabled false, with no session (console).
            var result = PropertyAdminService.TryModify(PropertyAdminService.TypeBool, Key, "false", PropertyAdminActor.InGame(null));
            Assert.AreEqual(PropertyModifyOutcome.Updated, result.Outcome);
            world.RunWorld();
            CollectionAssert.AreEqual(OnlyFalse, fake.Sent);

            var again = PropertyAdminService.TryModify(PropertyAdminService.TypeBool, Key, "false", PropertyAdminActor.InGame(null));
            Assert.AreEqual(PropertyModifyOutcome.Unchanged, again.Outcome);
            world.RunWorld();
            CollectionAssert.AreEqual(OnlyFalse, fake.Sent);
        }

        [TestMethod]
        public void TheWebAdminSettingsEdit_Pushes()
        {
            using var world = new World(false);
            var fake = world.Add(subscribed: true);

            var result = PropertyAdminService.TryModify(PropertyAdminService.TypeBool, Key, "true", PropertyAdminActor.Web("admin"),
                PropertyManager.FormatBool(false));
            Assert.AreEqual(PropertyModifyOutcome.Updated, result.Outcome);
            world.RunWorld();

            CollectionAssert.AreEqual(OnlyTrue, fake.Sent);
        }

        [TestMethod]
        public void AChangeThatLandsWhileASubscribeIsAnswered_IsTheLastThingTheClientHears()
        {
            using var world = new World(true);
            var fake = world.Add(subscribed: false);

            // The subscribe has read "true" and is about to hand it over when a console edit lands.
            fake.OnFirstSend = () => PropertyManager.ModifyBool(Key, false);

            RynthPolicyFeed.Subscribe(fake);
            world.RunWorld();

            CollectionAssert.AreEqual(new[] { true, false }, fake.Sent);
        }

        [TestMethod]
        public void ThePush_CarriesTheValueWhenItIsSent_NotWhenItWasQueued()
        {
            using var world = new World(true);
            var fake = world.Add(subscribed: true);

            PropertyManager.ModifyBool(Key, false);
            PropertyManager.ModifyBool(Key, true);
            world.RunWorld();

            CollectionAssert.AreEqual(new[] { true, true }, fake.Sent);
        }

        [TestMethod]
        public void OneFailingRecipient_DoesNotStopTheOthers()
        {
            using var world = new World(true);
            var before = world.Add(subscribed: true);
            world.Sessions.Add(new Broken());
            var after = world.Add(subscribed: true);

            PropertyManager.ModifyBool(Key, false);
            world.RunWorld();

            CollectionAssert.AreEqual(OnlyFalse, before.Sent);
            CollectionAssert.AreEqual(OnlyFalse, after.Sent);
        }

        [TestMethod]
        public void AFailedQueue_DoesNotFailTheEdit()
        {
            using var world = new World(true);
            RynthPolicyFeed.EnqueueOnWorld = _ => throw new InvalidOperationException("no world");

            Assert.IsTrue(PropertyManager.ModifyBool(Key, false));
            Assert.IsFalse(PropertyManager.GetBool(Key).Item);
        }

        // ---- the database resync (DoWork), whose DB reads cannot run here ----

        private static (bool Changed, bool Value) Merge(ConfigurationEntry<bool> cached, bool row, bool whenAbsent = true)
        {
            var cache = new ConcurrentDictionary<string, ConfigurationEntry<bool>>();
            if (cached != null)
                cache[Key] = cached;

            var rows = new List<(string, bool, string)> { (Key, row, "row") };
            var changed = PropertyManager.BoolChangedBy(cache, Key, whenAbsent, () => PropertyManager.MergeReloadedInPlace(cache, rows));
            return (changed, cache[Key].Item);
        }

        [TestMethod]
        public void Resync_ReportsAChangeMadeInTheDatabase()
        {
            Assert.AreEqual((true, false), Merge(new ConfigurationEntry<bool>(false, true, "d"), row: false));
            Assert.AreEqual((true, true), Merge(new ConfigurationEntry<bool>(false, false, "d"), row: true));
            Assert.AreEqual((true, false), Merge(null, row: false), "an uncached key reads as the default, true");
        }

        [TestMethod]
        public void Resync_ReportsNothing_WhenTheValueDidNotChange()
        {
            Assert.AreEqual((false, true), Merge(new ConfigurationEntry<bool>(false, true, "d"), row: true));
            Assert.AreEqual((false, true), Merge(null, row: true));
            // An edit made here and not yet written wins over the old row, and its own hook already pushed it.
            Assert.AreEqual((false, false), Merge(new ConfigurationEntry<bool>(true, false, "d"), row: true));
        }

        [TestMethod]
        public void Resync_PushesThroughTheSameHook_OutsideTheLock()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Managers/PropertyManager.cs"), "private static void DoWork(");

            StringAssert.Matches(body, new System.Text.RegularExpressions.Regex(
                @"webRynthChanged = BoolChangedBy\(CachedBooleanSettings, RynthPolicyFeed\.SettingKey, whenAbsent: true,\s*\(\) => MergeReloadedInPlace\(CachedBooleanSettings, reloadedBools\)\);"));
            StringAssert.Matches(body, new System.Text.RegularExpressions.Regex(@"if \(webRynthChanged\)\s*RynthPolicyFeed\.SettingChanged\(\);"));

            var lastLockEnd = body.IndexOf("worldClosedAfter = CachedBooleanSettings", StringComparison.Ordinal);
            var push = body.IndexOf("RynthPolicyFeed.SettingChanged();", StringComparison.Ordinal);
            Assert.IsTrue(lastLockEnd > 0 && push > body.IndexOf('}', lastLockEnd), "the push must follow the locked merge");
        }

        // ---- the live wiring ----

        [TestMethod]
        public void LiveSeams_AreTheWorldQueueAndEverySession()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/WebClient/RynthPolicyFeed.cs");

            StringAssert.Contains(src, "EnqueueOnWorld = action => WorldManager.ActionQueue.EnqueueAction(action);");
            StringAssert.Contains(src, "Sessions = () => NetworkManager.GetSessions();");

            // Every session held, not only those in the world: nothing filters the copy by state or character.
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Network/Managers/NetworkManager.cs"), "internal static List<Session> GetSessions(");
            StringAssert.Contains(body, "return sessionMap.Where(s => s != null).ToList();");
        }

        // ---- the real Session, through its real send path ----

        /// <summary>A Session in the world whose outbound bundles are readable, built without sockets.</summary>
        private sealed class Client
        {
            public readonly Session Session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
            private readonly NetworkBundle[] bundles = new NetworkBundle[(int)GameMessageGroup.QueueMax];

            public Client()
            {
                var locks = new object[bundles.Length];
                for (var i = 0; i < bundles.Length; i++)
                {
                    locks[i] = new object();
                    bundles[i] = new NetworkBundle();
                }

                var network = (NetworkSession)RuntimeHelpers.GetUninitializedObject(typeof(NetworkSession));
                PvpTemplatePlayerTests.SetField(typeof(NetworkSession), network, "session", Session);
                PvpTemplatePlayerTests.SetField(typeof(NetworkSession), network, "currentBundleLocks", locks);
                PvpTemplatePlayerTests.SetField(typeof(NetworkSession), network, "currentBundles", bundles);
                Session.Network = network;
                Session.State = SessionState.WorldConnected;
            }

            public void ToCharacterSelect()
            {
                Session.SetPlayer(null);
                Session.State = SessionState.AuthConnected;
            }

            /// <summary>Takes everything queued for this client since the last call.</summary>
            public List<byte[]> Take()
            {
                var taken = new List<byte[]>();
                foreach (var bundle in bundles)
                    while (bundle.HasMoreMessages)
                        taken.Add(bundle.Dequeue().Data.ToArray());
                return taken;
            }
        }

        private static void AssertOneUpdate(Client client, bool allowed)
        {
            var taken = client.Take();
            Assert.AreEqual(1, taken.Count);
            CollectionAssert.AreEqual(RynthPolicyWire.BuildUpdate(allowed), taken.Single());
        }

        [TestMethod]
        public void ASessionBackAtCharacterSelect_IsStillTold()
        {
            using var world = new World(true);
            var client = new Client();
            world.Sessions.Add(client.Session);

            RynthPolicyFeed.Subscribe(client.Session);
            AssertOneUpdate(client, true);

            client.ToCharacterSelect();
            PropertyManager.ModifyBool(Key, false);
            world.RunWorld();
            AssertOneUpdate(client, false);

            PropertyManager.ModifyBool(Key, true);
            world.RunWorld();
            AssertOneUpdate(client, true);
        }

        [TestMethod]
        public void ASecondSubscribeAfterARelog_IsAnswered_AndDoesNotSubscribeTwice()
        {
            using var world = new World(true);
            var client = new Client();
            world.Sessions.Add(client.Session);

            RynthPolicyFeed.Subscribe(client.Session);
            client.ToCharacterSelect();
            client.Session.State = SessionState.WorldConnected;
            client.Take();

            RynthPolicyFeed.Subscribe(client.Session);
            AssertOneUpdate(client, true);

            PropertyManager.ModifyBool(Key, false);
            world.RunWorld();
            AssertOneUpdate(client, false);
        }

        [TestMethod]
        public void TheLiveHandler_AnswersNothing_WithoutAPlayer()
        {
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();
            using var world = new World(true);
            var client = new Client();
            var subscribe = new byte[] { 0x16, 0x00, 0x57, 0x44, 1, 0, 0, 0, 0, 0, 0, 0 };

            DreamWeaveRynthPolicyHandler.RynthPolicySubscribe(new ClientMessage(subscribe), client.Session);

            Assert.AreEqual(0, client.Take().Count);
            Assert.IsFalse(((IRynthPolicySubscriber)client.Session).RynthPolicySubscribed);

            // The control: the same client and message with a player are answered, so the silence above is the guard's.
            client.Session.SetPlayer((Player)RuntimeHelpers.GetUninitializedObject(typeof(Player)));
            DreamWeaveRynthPolicyHandler.RynthPolicySubscribe(new ClientMessage(subscribe), client.Session);

            AssertOneUpdate(client, true);
        }

        [TestMethod]
        public void ASessionThatNeverSubscribed_IsSentNothing()
        {
            using var world = new World(true);
            var retail = new Client();
            world.Sessions.Add(retail.Session);

            PropertyManager.ModifyBool(Key, false);
            world.RunWorld();

            Assert.AreEqual(0, retail.Take().Count);
        }

        [TestMethod]
        public void ASessionThatIsEnding_IsSentNothing()
        {
            using var world = new World(true);
            var client = new Client();
            world.Sessions.Add(client.Session);
            RynthPolicyFeed.Subscribe(client.Session);
            client.Take();

            client.Session.PendingTermination = new SessionTerminationDetails();
            PropertyManager.ModifyBool(Key, false);
            world.RunWorld();

            Assert.AreEqual(0, client.Take().Count);
        }
    }
}
