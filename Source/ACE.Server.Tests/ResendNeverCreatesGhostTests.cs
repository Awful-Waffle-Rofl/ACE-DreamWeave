using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Managers;
using ACE.Server.Physics;
using ACE.Server.Physics.Common;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Ghost objects on a client: a CreateObject sent for an object that is already destroyed (or no longer in a landblock) leaves the client
    /// holding it with nothing ever to delete it. Prod case (Quark's Mule, 2026-12-19): the /mule macro replaces the combat mule every 60 s
    /// while the /fi macro re-sends every creature the player's known list holds, in the same second.
    ///
    /// Three rules, each pinned on what the client or the known list would receive:
    /// 1. TrackObject (the one place every create from a known list or a deferred action passes) never sends a destroyed object.
    /// 2. /fi and /objsend never re-create a destroyed or detached object; they drop the stale entry and delete it on the client.
    /// 3. Destroying an object purges every player in its landblock that still holds it, not only the ones on its broadcast list.
    /// </summary>
    [TestClass]
    public class ResendNeverCreatesGhostTests
    {
        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<PhysicsObj>k__BackingField")]
        private static extern ref PhysicsObj PhysicsObjField(WorldObject wo);

        /// <summary>A mule whose physics object is <paramref name="physics"/>, in no landblock (CurrentLandblock stays null).</summary>
        private static FightingMule MuleWithPhysics(Player owner, PhysicsObj physics)
        {
            var mule = FightingMuleTestKit.MuleOf(owner);
            PhysicsObjField(mule) = physics;
            return mule;
        }

        // ---- rule 1: TrackObject ------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TrackObject_sends_nothing_for_a_destroyed_object()
        {
            // A bare player has no session, so a create that reaches the send throws on the missing session: the missing exception is the
            // "nothing was sent" signal. The control below proves that send is reachable for a live object (otherwise the signal is empty).
            var owner = FightingMuleTestKit.BarePlayer();
            var live = FightingMuleTestKit.MuleOf(owner);
            var destroyed = FightingMuleTestKit.MuleOf(owner);
            destroyed.Destroy();

            Assert.IsTrue(destroyed.IsDestroyed);

            Exception control = null;

            try
            {
                owner.TrackObject(live);
            }
            catch (Exception ex)
            {
                control = ex;
            }

            Assert.IsNotNull(control, "control: a live object does reach the send (and throws here for want of a session)");

            owner.TrackObject(destroyed, resend: true);
            owner.TrackObject(destroyed, delay: true);
        }

        // ---- rule 2: /fi and /objsend --------------------------------------------------------------------------------------------

        [TestMethod]
        public void CanResendCreate_asks_the_physics_cell_not_the_landblock()
        {
            var owner = FightingMuleTestKit.BarePlayer();

            var inCell = new PhysicsObj { CurCell = new ObjCell() };
            var cellless = new PhysicsObj();

            // in a cell but CurrentLandblock null: the middle of an adjacency move (Landblock.RemoveWorldObjectInternal sets it null)
            var crossingSeam = MuleWithPhysics(owner, inCell);
            var removed = MuleWithPhysics(owner, cellless);
            var destroyed = MuleWithPhysics(owner, new PhysicsObj { CurCell = new ObjCell() });
            destroyed.Destroy();

            Assert.IsNull(crossingSeam.CurrentLandblock);
            Assert.IsFalse(Player.CanResendCreate(null));
            Assert.IsTrue(Player.CanResendCreate(crossingSeam), "a mob crossing a landblock seam is still in the world: no flicker");
            Assert.IsFalse(Player.CanResendCreate(removed), "no physics cell means it is out of the world");
            Assert.IsFalse(Player.CanResendCreate(destroyed), "a destroyed object is never re-created, whatever its cell says");
            Assert.IsTrue(Player.CanResendCreate(owner), "a player is in no landblock for a moment while it teleports; only destroyed decides");
        }

        [TestMethod]
        public void PartitionResend_sends_the_live_and_names_the_stale()
        {
            var owner = FightingMuleTestKit.BarePlayer();
            var live = FightingMuleTestKit.MuleOf(owner);
            var destroyed = FightingMuleTestKit.MuleOf(owner);
            var detached = FightingMuleTestKit.MuleOf(owner);
            destroyed.Destroy();

            // the live one is "in a landblock" through the seam; the detached one is not
            Func<WorldObject, bool> canResend = wo => !wo.IsDestroyed && !ReferenceEquals(wo, detached);

            Player.PartitionResend(new List<Creature> { live, destroyed, detached }, out var send, out var stale, canResend);

            CollectionAssert.AreEqual(new List<Creature> { live }, send);
            CollectionAssert.AreEquivalent(new List<Creature> { destroyed, detached }, stale);

            // and the default rule: a bare mule is in no physics cell, so nothing is sent
            Player.PartitionResend(new List<Creature> { live, destroyed }, out var defaultSend, out var defaultStale);

            Assert.AreEqual(0, defaultSend.Count);
            Assert.AreEqual(2, defaultStale.Count);
        }

        [TestMethod]
        public void Fi_and_objsend_partition_before_they_create_anything()
        {
            var fi = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Command/Handlers/PlayerCommands.cs"), "public static void HandleFixInvisible(");
            var objsend = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Command/Handlers/PlayerCommands.cs"), "public static void HandleObjSend(");

            foreach (var body in new[] { fi, objsend })
            {
                var partition = body.IndexOf("Player.PartitionResend(", StringComparison.Ordinal);
                var track = body.IndexOf("TrackObject(", StringComparison.Ordinal);

                Assert.IsTrue(partition > 0, "the known list is partitioned first");
                Assert.IsTrue(track > partition, "TrackObject only ever sees the partitioned live list");
                StringAssert.Contains(body, "ForgetStaleKnownObject(");
            }

            // /fi iterates the partitioned list, never the raw known list
            Assert.IsFalse(Regex.IsMatch(fi, @"foreach\s*\(\s*var\s+creature\s+in\s+session\.Player\.ObjMaint\.GetKnownObjectsValuesAsCreature\s*\(\s*\)\s*\)"));
        }

        // ---- rule 3: destroy purges every holder ---------------------------------------------------------------------------------

        private static PhysicsObj Obj(uint id)
        {
            var obj = new PhysicsObj();
            obj.ID = id;
            obj.set_weenie_obj(new WeenieObject());
            return obj;
        }

        [TestMethod]
        public void A_holder_the_object_does_not_list_is_found_and_a_mutual_one_is_not()
        {
            var mutual = Obj(0x50000A01);
            var oneWay = Obj(0x50000A02);
            var stranger = Obj(0x50000A03);
            var creature = Obj(0x7F100001);

            mutual.ObjMaint.AddKnownObject(creature);   // both directions
            oneWay.ObjMaint.AddKnownObject(creature);
            creature.ObjMaint.RemoveKnownPlayer(oneWay);    // the creature no longer lists this holder: a destroy broadcast skips it

            var missed = creature.ObjMaint.FindHoldersMissedByBroadcast(new[] { mutual, oneWay, stranger, null });

            CollectionAssert.AreEqual(new[] { oneWay }, missed);
        }

        [TestMethod]
        public void DestroyObject_alone_leaves_the_one_way_holder_which_is_what_the_sweep_exists_for()
        {
            var oneWay = Obj(0x50000A12);
            var creature = Obj(0x7F100002);

            oneWay.ObjMaint.AddKnownObject(creature);
            creature.ObjMaint.RemoveKnownPlayer(oneWay);

            creature.ObjMaint.DestroyObject();

            Assert.IsTrue(oneWay.ObjMaint.KnownObjectsContainsKey(creature.ID), "the stale entry a later /fi would re-create on the client");

            oneWay.ObjMaint.RemoveObject(creature);

            Assert.IsFalse(oneWay.ObjMaint.KnownObjectsContainsKey(creature.ID));
        }

        [TestMethod]
        public void SweepMissedHolders_purges_each_holder_and_enqueues_one_delete_each_and_none_for_non_holders()
        {
            var owner = FightingMuleTestKit.BarePlayer();
            var dead = Obj(0x7F100010);
            var mule = MuleWithPhysics(owner, dead);

            var h1 = Obj(0x50000B01);
            var h2 = Obj(0x50000B02);
            var bystander = Obj(0x50000B03);   // never knew the object
            var p1 = FightingMuleTestKit.BarePlayer(9601, "Holder One");
            var p2 = FightingMuleTestKit.BarePlayer(9602, "Holder Two");
            var pBystander = FightingMuleTestKit.BarePlayer(9603, "Bystander");
            var playerOf = new Dictionary<PhysicsObj, Player> { [h1] = p1, [h2] = p2, [bystander] = pBystander };

            foreach (var holder in new[] { h1, h2 })
            {
                holder.ObjMaint.AddKnownObject(dead);
                dead.ObjMaint.RemoveKnownPlayer(holder);   // the broadcast list no longer names it
            }

            var missed = dead.ObjMaint.FindHoldersMissedByBroadcast(new[] { h1, h2, bystander });

            CollectionAssert.AreEquivalent(new[] { h1, h2 }, missed);

            var enqueued = new List<Player>();

            ACE.Server.Entity.Landblock.SweepMissedHolders(missed, mule, false, null, (player, action) => enqueued.Add(player), holder => playerOf[holder]);

            Assert.IsFalse(h1.ObjMaint.KnownObjectsContainsKey(dead.ID), "holder one's known list no longer holds it");
            Assert.IsFalse(h2.ObjMaint.KnownObjectsContainsKey(dead.ID), "holder two's known list no longer holds it");
            CollectionAssert.AreEquivalent(new[] { p1, p2 }, enqueued, "exactly one delete per holder");
            Assert.IsFalse(enqueued.Contains(pBystander), "none for a player that never held it");
        }

        [TestMethod]
        public void SweepMissedHolders_purges_a_holder_with_no_player_behind_it_and_enqueues_nothing_for_it()
        {
            var owner = FightingMuleTestKit.BarePlayer();
            var dead = Obj(0x7F100011);
            var mule = MuleWithPhysics(owner, dead);
            var holder = Obj(0x50000B11);

            holder.ObjMaint.AddKnownObject(dead);
            dead.ObjMaint.RemoveKnownPlayer(holder);

            var enqueued = 0;

            ACE.Server.Entity.Landblock.SweepMissedHolders(new[] { holder }, mule, false, null, (player, action) => enqueued++, h => null);

            Assert.IsFalse(holder.ObjMaint.KnownObjectsContainsKey(dead.ID));
            Assert.AreEqual(0, enqueued);
        }

        [TestMethod]
        public void Landblock_removal_finds_holders_before_it_destroys_and_sweeps_after()
        {
            // secondary pin: the helper above is what is tested; this keeps the live method calling it in the right order, same landblock only
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Entity/Landblock.cs"), "private void RemoveWorldObjectInternal(");

            Assert.IsTrue(Regex.IsMatch(body, @"IsHolderMissedByBroadcast\([^;]*;[\s\S]*wo\.PhysicsObj\.DestroyObject\(\)\s*;[\s\S]*SweepMissedHolders\(\s*missedHolders\s*,\s*wo\s*,\s*fromPickup\s*,\s*sharedDelete\s*\)"),
                "holders are found before DestroyObject clears the broadcast list, and swept after it");
            Assert.IsTrue(Regex.IsMatch(body, @"players\.Count\s*>\s*0"), "no players in the landblock: no sweep at all");
        }
    }
}
