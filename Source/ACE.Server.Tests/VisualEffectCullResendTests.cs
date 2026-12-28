using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.DebuffFeed;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Physics;
using ACE.Server.Physics.Common;
using ACE.Server.QuestStatus;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.WorldObjects;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A persistent visual effect (PropertyDataId.VisualEffectScript) after the 25s out-of-view cull, on every
    /// teleport_flush_scope: it comes back, once. These run the real Player.TrackObject / TrackEquippedObject, the real
    /// ObjectMaint expiry and the real Player.OnClientObjectsCulled, and feed what the session enqueued to a model of
    /// the retail client's create and delete rules. The server cannot tell whether the client dropped an object, so each
    /// case is run against both: <see cref="ModelClient"/> "drops" loses it at the cull, "holds" keeps it. The /fi
    /// re-send (TrackObject with resend) has the same unknown and the same two clients.
    /// </summary>
    [TestClass]
    public class VisualEffectCullResendTests
    {
        private const uint Script = 0x33000AAA;
        private const uint ItemScript = 0x33000BBB;

        private static uint nextItemGuid = 0x7E200000;

        [ClassInitialize]
        public static void Setup(TestContext context)
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            FightingMuleTestKit.EnsureReady();
        }

        [DataTestMethod]
        [DataRow(0L)]
        [DataRow(1L)]
        [DataRow(2L)]
        public void CulledCreature_ShowsItsEffectAgain_Once(long scope) => WithScope(scope, () =>
        {
            var session = new Harness();
            var creature = Carrier(Script);

            session.Player.TrackObject(creature);
            var first = session.Deliver();

            Assert.AreEqual(1, Scripts(first, creature), "an object in view that is tracked once gets exactly one script");
            Assert.AreEqual(0, Deletes(first, creature));

            session.Cull(creature);
            session.Player.TrackObject(creature);
            var back = session.Deliver();

            Assert.AreEqual(1, Scripts(back, creature), "sent twice in total");
            session.AssertOneEmitterEach(creature);
        });

        [DataTestMethod]
        [DataRow(0L)]
        [DataRow(1L)]
        [DataRow(2L)]
        public void CulledCreature_WieldedItemShowsItsEffectAgain_Once(long scope) => WithScope(scope, () =>
        {
            var session = new Harness();
            var creature = Carrier(Script);
            var weapon = Wield(creature, Item(ItemScript));

            session.Player.TrackObject(creature);
            Assert.AreEqual(1, Scripts(session.Deliver(), weapon), "precondition: the wielded item's script went out once");

            session.Cull(creature);
            session.Player.TrackObject(creature);

            Assert.AreEqual(1, Scripts(session.Deliver(), weapon));
            session.AssertOneEmitterEach(creature, weapon);
        });

        [DataTestMethod]
        [DataRow(0L)]
        [DataRow(1L)]
        [DataRow(2L)]
        public void CulledCreature_BareItselfButWieldingAnEffect_IsRebuiltForTheItem(long scope) => WithScope(scope, () =>
        {
            var session = new Harness();
            var creature = Carrier(null);
            var weapon = Wield(creature, Item(ItemScript));

            session.Player.TrackObject(creature);
            session.Deliver();

            session.Cull(creature);
            session.Player.TrackObject(creature);

            Assert.AreEqual(1, Scripts(session.Deliver(), weapon));
            session.AssertOneEmitterEach(weapon);
        });

        [DataTestMethod]
        [DataRow(0L)]
        [DataRow(1L)]
        [DataRow(2L)]
        public void ItemCulledOnItsOwn_ThenWielded_ShowsItsEffectOnce(long scope) => WithScope(scope, () =>
        {
            var session = new Harness();
            var weapon = Item(ItemScript);

            session.Player.TrackObject(weapon);
            session.Deliver();
            session.Cull(weapon);

            var creature = Carrier(null);
            Wield(creature, weapon);
            session.Player.TrackEquippedObject(creature, weapon);

            Assert.AreEqual(1, Scripts(session.Deliver(), weapon));
            session.AssertOneEmitterEach(weapon);
        });

        [DataTestMethod]
        [DataRow(0L)]
        [DataRow(1L)]
        [DataRow(2L)]
        public void GuidReusedAfterACull_TheNewObjectShowsItsEffect(long scope) => WithScope(scope, () =>
        {
            var session = new Harness();
            var creature = Carrier(Script);

            session.Player.TrackObject(creature);
            session.Deliver();

            // culled, then destroyed out of view: no delete ever reaches this player, and the guid is handed out again
            session.Cull(creature);
            var successor = Item(ItemScript, creature.Guid.Full);
            session.Player.TrackObject(successor);

            Assert.AreEqual(1, Scripts(session.Deliver(), successor));
            session.AssertOneEmitterEach(successor);
        });

        [DataTestMethod]
        [DataRow(0L)]
        [DataRow(1L)]
        [DataRow(2L)]
        public void Rebuild_IsOnlyForEffectBearers_AndOnlyOnceAfterTheCull(long scope) => WithScope(scope, () =>
        {
            var session = new Harness();
            var scripted = Carrier(Script);
            var bare = Carrier(null);

            session.Player.TrackObject(scripted);
            session.Player.TrackObject(bare);
            session.Deliver();

            session.Cull(scripted);
            session.Cull(bare);
            session.Player.TrackObject(scripted);
            session.Player.TrackObject(bare);
            var back = session.Deliver();

            Assert.AreEqual(1, Deletes(back, scripted), "a client still holding the old copy must lose it before the script is sent again");
            Assert.AreEqual(0, Deletes(back, bare), "an object with no effect costs nothing extra after a cull");

            // still in view and tracked again (a double create): nothing more
            session.Player.TrackObject(scripted);
            var again = session.Deliver();

            Assert.AreEqual(0, Deletes(again, scripted));
            Assert.AreEqual(0, Scripts(again, scripted));
            session.AssertOneEmitterEach(scripted);
        });

        /// <summary>Scope 1 is the one that used to keep them: both trackers must forget on the cull there too.</summary>
        [TestMethod]
        public void Cull_UnderScope1_TellsBothTrackers() => WithScope(1, () =>
        {
            var session = new Harness();
            var creature = Carrier(Script);
            var debuffs = new DebuffFeedTracker(() => Array.Empty<IDebuffFeedSource>(), _ => { }, () => true, 1);
            var quests = new QuestStatusTracker(new FakeQuestFacts(), () => Array.Empty<(uint, object)>(), _ => { }, () => true, 1);
            session.Player.DebuffFeed = debuffs;
            session.Player.QuestStatus = quests;

            session.Player.TrackObject(creature);
            var debuffsBefore = debuffs.QueuedEventCount;
            var questsBefore = quests.QueuedEventCount;

            session.Cull(creature);

            Assert.AreEqual(debuffsBefore + 1, debuffs.QueuedEventCount, "DebuffFeed.OnForgotten");
            Assert.AreEqual(questsBefore + 1, quests.QueuedEventCount, "QuestStatus.OnForgotten");
        });

        /// <summary>The message order of a rebuild: everything built, everything deleted, then the ordinary create and scripts.</summary>
        [TestMethod]
        public void Rebuild_WithAWieldedItem_SendsInThisOrder() => WithScope(1, () =>
        {
            var session = new Harness();
            var creature = Carrier(Script);
            var weapon = Wield(creature, Item(ItemScript));

            session.Player.TrackObject(creature);
            session.Cull(creature);
            session.Player.TrackObject(creature);

            CollectionAssert.AreEqual(new[]
                {
                    "create creature", "create item", "delete creature", "delete item",
                    "create creature", "script creature", "create item", "script item",
                },
                session.Deliver().Select(m => Describe(m, creature, weapon)).ToArray());
        });

        [DataTestMethod]
        [DataRow(0L)]
        [DataRow(1L)]
        [DataRow(2L)]
        public void FixInvisible_ShowsEachEffectOnce_WhetherTheClientKeptTheCreatureOrNot(long scope) => WithScope(scope, () =>
        {
            var session = new Harness();
            var creature = Carrier(Script);
            var weapon = Wield(creature, Item(ItemScript));

            session.Player.TrackObject(creature);
            session.Deliver();

            // no server cull: one client still draws it, the other lost it on its own (what /fi is for)
            session.ClientDrops(creature);
            session.Player.TrackObject(creature, resend: true);
            session.AssertOneEmitterEach(creature, weapon);

            session.Player.TrackObject(creature, resend: true);
            session.AssertOneEmitterEach(creature, weapon);
        });

        [DataTestMethod]
        [DataRow(0L)]
        [DataRow(1L)]
        [DataRow(2L)]
        public void FixInvisible_OnACreatureWithNoEffect_SendsNoDelete(long scope) => WithScope(scope, () =>
        {
            var session = new Harness();
            var creature = Carrier(null);
            var weapon = Wield(creature, Item(null));

            session.Player.TrackObject(creature);
            session.Deliver();
            session.Player.TrackObject(creature, resend: true);
            var resent = session.Deliver();

            Assert.AreEqual(1, resent.OfType<GameMessageCreateObject>().Count(m => m.ObjectId == creature.Guid.Full), "precondition: it was re-sent");
            Assert.AreEqual(0, resent.OfType<GameMessageDeleteObject>().Count(), "client plugins must not see a destroy for an ordinary creature");
        });

        /// <summary>The creature itself was never culled, so only its delete's forget lets its own script go out again.</summary>
        [DataTestMethod]
        [DataRow(0L)]
        [DataRow(1L)]
        [DataRow(2L)]
        public void ScriptedItemCulledAlone_ThenWielded_CreatureTrackedAgain_ShowsBoth(long scope) => WithScope(scope, () =>
        {
            var session = new Harness();
            var creature = Carrier(Script);
            var weapon = Item(ItemScript);

            session.Player.TrackObject(creature);
            session.Player.TrackObject(weapon);
            session.Deliver();
            session.Cull(weapon);

            Wield(creature, weapon);
            session.Player.TrackObject(creature);

            session.AssertOneEmitterEach(creature, weapon);
        });

        /// <summary>A send between the cull and the equip leaves a record that the rebuild's delete has to forget.</summary>
        [DataTestMethod]
        [DataRow(0L)]
        [DataRow(1L)]
        [DataRow(2L)]
        public void ItemSentAScriptBetweenItsCullAndTheEquip_StillShowsItOnce(long scope) => WithScope(scope, () =>
        {
            var session = new Harness();
            var weapon = Item(ItemScript);

            session.Player.TrackObject(weapon);
            session.Deliver();
            session.Cull(weapon);
            VisualEffectManager.SendTo(session.Player.Session, weapon);

            var creature = Carrier(null);
            Wield(creature, weapon);
            session.Player.TrackEquippedObject(creature, weapon);

            session.AssertOneEmitterEach(weapon);
        });

        // ---------------- helpers ----------------

        private static string Describe(GameMessage message, WorldObject creature, WorldObject item)
        {
            var (verb, guid) = message switch
            {
                GameMessageCreateObject create => ("create", create.ObjectId),
                GameMessageDeleteObject delete => ("delete", delete.ObjectId),
                _ when message.Opcode == GameMessageOpcode.PlayScriptId => ("script", PlayScriptGuid(message)),
                _ => (message.Opcode.ToString(), 0u),
            };

            return $"{verb} {(guid == creature.Guid.Full ? "creature" : guid == item.Guid.Full ? "item" : "other")}";
        }

        private static void WithScope(long scope, Action test)
        {
            try
            {
                Assert.IsTrue(PropertyManager.ModifyLong("teleport_flush_scope", scope));
                test();
            }
            finally
            {
                PropertyManager.ModifyLong("teleport_flush_scope", TeleportFlushPolicy.DefaultScope);
            }
        }

        private static Creature Carrier(uint? script)
        {
            var creature = TestCreatures.CreateEffectCarrier();
            creature.VisualEffectScript = script;
            return creature;
        }

        private static WorldObject Item(uint? script, uint? guid = null)
        {
            var weenie = new Weenie
            {
                WeenieClassId = TestCreatures.NextWcid(),
                WeenieType = WeenieType.Generic,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Glowing Thing" } },
            };

            var item = new GenericObject(weenie, new ObjectGuid(guid ?? nextItemGuid++));
            item.VisualEffectScript = script;
            return item;
        }

        private static WorldObject Wield(Creature creature, WorldObject item)
        {
            item.ValidLocations = EquipMask.MeleeWeapon;
            item.CurrentWieldedLocation = EquipMask.MeleeWeapon;
            creature.EquippedObjects[item.Guid] = item;
            return item;
        }

        private static int Scripts(List<GameMessage> messages, WorldObject wo) =>
            messages.Count(m => m.Opcode == GameMessageOpcode.PlayScriptId && PlayScriptGuid(m) == wo.Guid.Full);

        private static int Deletes(List<GameMessage> messages, WorldObject wo) =>
            messages.OfType<GameMessageDeleteObject>().Count(m => m.ObjectId == wo.Guid.Full);

        private static uint PlayScriptGuid(GameMessage message) => BitConverter.ToUInt32(message.Data.ToArray(), 4);

        /// <summary>
        /// What retail does with a create, a delete and a script (acclient.exe 11.4186). HandleCreateObject @ 00454c80:
        /// an object it holds with the same instance sequence is updated in place, emitters and all; otherwise it is
        /// built with none, and blobs queued against the guid are then replayed. HandleDeleteObject @ 00451ea0: a delete
        /// for a guid it does not hold is queued on a placeholder (CObjectMaint::QueueBlobForObject), not ignored.
        /// Each script adds one endless emitter.
        /// </summary>
        private sealed class ModelClient
        {
            private readonly Dictionary<uint, int> emitters = new Dictionary<uint, int>();
            private readonly HashSet<uint> queuedDeletes = new HashSet<uint>();

            public void Receive(GameMessage message)
            {
                if (message is GameMessageCreateObject create)
                {
                    if (!emitters.ContainsKey(create.ObjectId) && !queuedDeletes.Remove(create.ObjectId))
                        emitters[create.ObjectId] = 0;
                }
                else if (message is GameMessageDeleteObject delete)
                {
                    if (!emitters.Remove(delete.ObjectId))
                        queuedDeletes.Add(delete.ObjectId);
                }
                else if (message.Opcode == GameMessageOpcode.PlayScriptId)
                {
                    var guid = PlayScriptGuid(message);
                    if (emitters.ContainsKey(guid))
                        emitters[guid]++;
                }
            }

            public void Drop(uint guid) => emitters.Remove(guid);

            /// <summary>Running emitters on the object, or -1 when the client is not drawing it at all.</summary>
            public int Emitters(uint guid) => emitters.TryGetValue(guid, out var count) ? count : -1;
        }

        /// <summary>A Player that is only a session: enough for the tracking and cull paths.</summary>
        private sealed class Harness
        {
            public readonly Player Player;

            private readonly NetworkBundle[] bundles = new NetworkBundle[(int)GameMessageGroup.QueueMax];
            private readonly ModelClient holds = new ModelClient();
            private readonly ModelClient drops = new ModelClient();
            private readonly PhysicsObj viewer = new PhysicsObj { ID = 0x50000077 };

            public Harness()
            {
                Player = FightingMuleTestKit.BarePlayer();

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
                Set(typeof(NetworkSession), network, "distinctCreatedGuids", new ConcurrentDictionary<uint, uint>());
                // the client object book hook hands a followed message back to the real bundle enqueue
                var intoBundle = typeof(NetworkSession).GetMethod("EnqueueIntoBundle", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(intoBundle, "NetworkSession.EnqueueIntoBundle was not found by reflection - has it been renamed?");
                Set(typeof(NetworkSession), network, "enqueueIntoBundle", (Action<GameMessage>)Delegate.CreateDelegate(typeof(Action<GameMessage>), network, intoBundle));
                Set(typeof(NetworkSession), network, "noteBookFailure", new Action<Exception>(e => Assert.Fail(e.ToString())));
                session.Network = network;
                Set(typeof(Session), session, "<Player>k__BackingField", Player);

                Set(typeof(Player), Player, "<Session>k__BackingField", session);
                Set(typeof(Player), Player, "<VisualEffectsSent>k__BackingField", new HashSet<uint>());
                SetIfPresent(typeof(Player), Player, "<VisualEffectsCulled>k__BackingField", new HashSet<uint>());
            }

            /// <summary>Everything enqueued since the last call, handed to both client models in order.</summary>
            public List<GameMessage> Deliver()
            {
                var field = typeof(NetworkBundle).GetField("messages", BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.IsNotNull(field, "NetworkBundle.messages was not found by reflection - has it been renamed?");

                var sent = new List<GameMessage>();
                foreach (var bundle in bundles)
                {
                    var queue = (Queue<GameMessage>)field.GetValue(bundle);
                    sent.AddRange(queue);
                    queue.Clear();
                }

                foreach (var message in sent)
                {
                    holds.Receive(message);
                    drops.Receive(message);
                }

                return sent;
            }

            /// <summary>The server's own 25s expiry of one object, and what the player does with the result.</summary>
            public void Cull(WorldObject wo)
            {
                Deliver();

                var target = new PhysicsObj { ID = wo.Guid.Full, WeenieObj = new WeenieObject(wo) };
                viewer.ObjMaint.AddVisibleObject(target);
                viewer.ObjMaint.AddKnownObject(target);

                List<PhysicsObj> expired;
                var savedTicks = Timers.PortalYearTicks;
                try
                {
                    Timers.PortalYearTicks = 1000.0;
                    viewer.ObjMaint.AddObjectToBeDestroyed(target);
                    Timers.PortalYearTicks = 1000.0 + 26.0;
                    expired = viewer.ObjMaint.DestroyObjects();
                }
                finally
                {
                    Timers.PortalYearTicks = savedTicks;
                }

                CollectionAssert.Contains(expired, target, "precondition: the object expired");
                Player.OnClientObjectsCulled(expired);
                Assert.AreEqual(0, Deliver().Count, "the cull itself sends nothing");

                ClientDrops(wo);
            }

            /// <summary>One of the two client models loses the object, and a creature's wielded items with it.</summary>
            public void ClientDrops(WorldObject wo)
            {
                drops.Drop(wo.Guid.Full);
                if (wo is Creature creature)
                {
                    foreach (var item in creature.EquippedObjects.Values)
                        drops.Drop(item.Guid.Full);
                }
            }

            public void AssertOneEmitterEach(params WorldObject[] objects)
            {
                Deliver();

                foreach (var wo in objects)
                {
                    Assert.AreEqual(1, drops.Emitters(wo.Guid.Full), $"a client that dropped 0x{wo.Guid.Full:X8} at the cull must show its effect once (0 = bare, -1 = invisible)");
                    Assert.AreEqual(1, holds.Emitters(wo.Guid.Full), $"a client that still held 0x{wo.Guid.Full:X8} must not have it doubled (2 = doubled, -1 = invisible)");
                }
            }

            private static void Set(Type type, object target, string name, object value)
            {
                var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(field, $"{type.Name}.{name} was not found by reflection - has it been renamed?");
                field.SetValue(target, value);
            }

            // VisualEffectsCulled is the fix's own field: tolerating its absence lets these tests run against a reverted fix
            private static void SetIfPresent(Type type, object target, string name, object value) =>
                type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(target, value);
        }
    }
}
