using System.Collections.Generic;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Avatars.Gauntlet;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents.Hold;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.HealthFeed
{
    /// <summary>
    /// Which creatures the feed covers, decided on real creatures through the real tracker: never a player, a pet always,
    /// anything else only when the client is told it is attackable.
    /// </summary>
    [TestClass]
    public class HealthFeedCoverageTests
    {
        // the mule and pet cases read settings; without the defaults they pass only after another class seeded them
        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            ACE.Server.Managers.DefaultPropertyManager.LoadDefaultProperties();
        }

        private static Creature Hurt(Creature creature)
        {
            creature.Health.Current = creature.Health.MaxValue / 2;
            return creature;
        }

        private static List<uint> SnapshotGuids(params Creature[] creatures)
        {
            var rig = new TrackerRig(creatures);
            var msgs = rig.Flush();
            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual((byte)ACE.Server.HealthFeed.HealthFeedKind.Snapshot, msgs[0].Kind);
            return msgs[0].Entries.ConvertAll(e => e.Guid);
        }

        [TestMethod]
        public void AnAttackableMonsterIsSent_AFriendlyNpcIsNot()
        {
            var monster = Hurt(HoldFixtures.MakeCreature(attackable: true));
            var npc = Hurt(HoldFixtures.MakeCreature(attackable: false));

            CollectionAssert.AreEqual(new[] { monster.Guid.Full }, SnapshotGuids(monster, npc));
            Assert.AreEqual(50, monster.ReadHealthPercent());
            Assert.AreEqual(100, npc.ReadHealthPercent());
        }

        [TestMethod]
        public void TheThreadsDefensePillar_IsNeverSent_AKnightThatShowsItsBarIs()
        {
            var view = new ThreadDefenseHoldView(ThreadDefenseHoldView.BuildTuning(30, 60));

            var pillar = HoldFixtures.MakeCreature("pillar", attackable: false);
            Assert.IsTrue(pillar.SetWorldEventHoldTag(ThreadDefenseHold.PillarTag(view)));
            Hurt(pillar);

            var knight = HoldFixtures.MakeCreature("knight", attackable: false);
            Assert.IsTrue(knight.SetWorldEventHoldTag(new WorldEventHoldTag { RunId = 7, Kind = HoldUnitKind.Knight, ShowHealthBar = true }));
            Hurt(knight);

            CollectionAssert.AreEqual(new[] { knight.Guid.Full }, SnapshotGuids(pillar, knight));
        }

        [TestMethod]
        public void APetIsSent_EvenWhenTheClientIsToldItIsNotAttackable()
        {
            FightingMuleTestKit.EnsureReady();
            var pet = FightingMuleTestKit.PetOf(FightingMuleTestKit.BarePlayer());
            pet.Attackable = false;
            Hurt(pet);

            Assert.IsFalse(pet.IsSentAsAttackable, "positive control: only the pet rule can cover it");
            CollectionAssert.AreEqual(new[] { pet.Guid.Full }, SnapshotGuids(pet));
        }

        [TestMethod]
        public void AFightingMule_WhichTheClientIsToldIsAPlayer_IsNeverSent()
        {
            FightingMuleTestKit.EnsureReady();
            var mule = FightingMuleTestKit.MuleOf(FightingMuleTestKit.BarePlayer());
            Hurt(mule);

            Assert.IsTrue(mule is Pet && mule.IsSentAsAttackable, "positive control: only the mule rule can exclude it");
            Assert.IsFalse(mule.IsHealthFeedCovered);
            Assert.AreEqual(100, mule.ReadHealthPercent());
            Assert.AreEqual(0, SnapshotGuids(mule).Count);
        }

        [TestMethod]
        public void APlayerIsNeverSent()
        {
            FightingMuleTestKit.EnsureReady();
            var player = FightingMuleTestKit.BarePlayer();

            Assert.IsTrue(player.IsSentAsAttackable, "positive control: only the player rule can exclude it");
            Assert.IsFalse(player.IsHealthFeedCovered);
            Assert.AreEqual(100, player.ReadHealthPercent());
        }

        [TestMethod]
        public void CoverageIsDecidedWhenTheCreatureIsRead_NotWhenItIsTracked()
        {
            var creature = Hurt(HoldFixtures.MakeCreature(attackable: false));
            var rig = new TrackerRig(creature);
            Assert.AreEqual(0u, rig.Flush()[0].Count);

            creature.Attackable = true;
            creature.MarkHealthFeedDirty();
            var shown = rig.Flush();
            Assert.AreEqual(50, shown[0].Entries[0].Percent);

            creature.Attackable = false;
            creature.MarkHealthFeedDirty();
            Assert.AreEqual(100, rig.Flush()[0].Entries[0].Percent, "no longer covered, so the held value is cleared");
        }

        [TestMethod]
        public void TheDescriptionFlag_AndTheFeed_ReadTheSameMember()
        {
            var source = ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/WorldObject_Networking.cs");

            StringAssert.Contains(source, "UpdateObjectDescriptionFlag(ObjectDescriptionFlag.Attackable, IsSentAsAttackable);");
        }
    }
}
