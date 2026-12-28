using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;

using ACE.Server.Entity;
using ACE.Server.HazardMechanics;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Position = ACE.Entity.Position;

namespace ACE.Server.Tests.HazardMechanics
{
    /// <summary>
    /// A player in portal space (WorldObject.Teleporting) is never hit or targeted by an event or boss hazard (owner 2026-12-27:
    /// balls landing on the portal drop killed players who were still in portal space). HitPlayers and PlayersInRegion through the
    /// players and damage seams; the routes that need a live Player or world (HitPlayer, HitPlayerFlat, the digsite boss hit,
    /// Hotspot) are pinned in the source.
    /// </summary>
    [TestClass]
    public class HazardPortalSpaceTests
    {
        private const ushort Anchor = 0x7F7F;

        private sealed class FakePlayers : HazardContext.IPlayerSource
        {
            public readonly List<HazardContext.PlayerSighting> List = new List<HazardContext.PlayerSighting>();

            public int Count(Landblock landblock) => List.Count;

            public bool TryGet(Landblock landblock, int index, out HazardContext.PlayerSighting sighting)
            {
                sighting = List[index];
                return true;
            }

            public static HazardContext.PlayerSighting Sighting(uint guid, float x, bool teleporting)
                => new HazardContext.PlayerSighting(null, guid, new Position(((uint)Anchor << 16) | 0x0001, x, 96f, 5f, 0f, 0f, 0f, 1f, 0),
                    false, false, null, teleporting);
        }

        private sealed class Fixture
        {
            public readonly FakePlayers Players = new FakePlayers();
            public readonly List<uint> Hit = new List<uint>();
            public readonly HazardContext Ctx;
            public readonly HazardHandle Source;

            public Fixture()
            {
                var world = new HazardSpanTests.FakeWorld();
                var lb = world.Add(Anchor, new object());
                var region = HazardRegion.ArenaCircle("arena", Anchor, 0, 96f, 96f, 20f, 1.5f, 0f, 20f);
                var run = new HazardRun(1, "test", null, region, HazardArgs.Empty, 1, null, null, null, DateTime.UtcNow);

                Ctx = run.Context;
                Ctx.Span = HazardSpan.For(region, lb, world);
                Ctx.Span.Refresh();
                Ctx.PlayerSource = Players;
                Ctx.DamageForTest = (src, seen, fraction, type, text) => { Hit.Add(seen.Guid); return 7; };
                Ctx.SetNow(1.0);

                var wo = (GenericObject)RuntimeHelpers.GetUninitializedObject(typeof(GenericObject));
                Source = new HazardHandle(1, wo, new HazardSpawnSpec { Wcid = 1006951, Tag = "ball" }, Vector3.Zero);
            }

            public int Strike() => Ctx.HitPlayers(Source, new Vector3(96f, 96f, 5f), 4f);
        }

        [TestMethod]
        public void A_player_in_portal_space_is_not_hit_and_spends_no_hit_window()
        {
            var f = new Fixture();

            f.Players.List.Add(FakePlayers.Sighting(1, 96f, teleporting: true));
            f.Players.List.Add(FakePlayers.Sighting(2, 97f, teleporting: false));

            Assert.AreEqual(1, f.Strike());
            CollectionAssert.AreEqual(new uint[] { 2 }, f.Hit, "the one in portal space is skipped");

            // they land while the same ball is still there: the window (once per hazard lifetime) was never spent on them
            f.Players.List[0] = FakePlayers.Sighting(1, 96f, teleporting: false);

            Assert.AreEqual(1, f.Strike());
            CollectionAssert.AreEqual(new uint[] { 2, 1 }, f.Hit, "no grace period after landing");
        }

        [TestMethod]
        public void A_player_in_portal_space_is_not_a_target()
        {
            var f = new Fixture();

            f.Players.List.Add(FakePlayers.Sighting(1, 96f, teleporting: true));
            f.Players.List.Add(FakePlayers.Sighting(2, 100f, teleporting: false));

            var inside = f.Ctx.PlayersInRegion();

            Assert.AreEqual(1, inside.Count, "nothing aims at the portal drop");
            Assert.AreEqual(100f, inside[0].Position.X);
        }

        [TestMethod]
        public void A_fan_still_rolls_when_the_only_player_present_is_in_portal_space()
        {
            var (run, mechanic) = StartFan(FakePlayers.Sighting(1, 100f, teleporting: true));

            try
            {
                Assert.IsFalse(run.IsEnded, "someone is present, so the run is not over: " + run.EndReason);
                StringAssert.StartsWith(mechanic.Describe(run.Context), "wave 1/", "the wave was planned and started");
            }
            finally
            {
                HazardManager.Stop(run, HazardOutcome.Stopped, "test cleanup");
            }
        }

        [TestMethod]
        public void A_fan_with_no_player_at_all_completes_the_run()
        {
            var (run, _) = StartFan();

            Assert.IsTrue(run.IsEnded);
            Assert.AreEqual(HazardOutcome.Completed, run.Outcome);
            Assert.AreEqual("no player in the region", run.EndReason);
        }

        /// <summary>A fan run with these players, ticked once (which runs Start and plans wave 1). No landblock, so nothing spawns.</summary>
        private static (HazardRun Run, RollingBallMechanic Mechanic) StartFan(params HazardContext.PlayerSighting[] sightings)
        {
            var players = new FakePlayers();
            players.List.AddRange(sightings);

            var world = new HazardSpanTests.FakeWorld();
            var lb = world.Add(Anchor, new object());
            var region = HazardRegion.ArenaCircle("arena", Anchor, 0, 96f, 96f, 20f, 1.5f, 0f, 20f);
            var mechanic = new RollingBallMechanic();
            var run = HazardManager.RegisterForTest("balls", mechanic, region, null, DateTime.UtcNow, BallPatterns.Fan,
                HazardArgs.Merge(HazardArgs.Parse("waves=3"), HazardArgs.Parse(HazardDefaults.Balls)));

            run.Context.Span = HazardSpan.For(region, lb, world);
            run.Context.Span.Refresh();
            run.Context.PlayerSource = players;

            HazardManager.TickRun(run, DateTime.UtcNow);

            return (run, mechanic);
        }

        [TestMethod]
        public void The_live_sighting_and_the_single_player_hit_routes_read_Teleporting()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/HazardMechanics/HazardContext.cs");

            var live = PooledLootSourceText.MethodBody(src, "public bool TryGet(Landblock landblock, int index, out PlayerSighting sighting)");
            StringAssert.Contains(live, "player.Level ?? 1, player.Teleporting)");

            foreach (var sig in new[] { "public int HitPlayer(HazardHandle source, Player player", "public int HitPlayerFlat(HazardHandle source, Player player" })
            {
                var body = PooledLootSourceText.MethodBody(src, sig);
                StringAssert.Contains(body, "if (player == null || player.IsDead || player.IsDestroyed || player.Teleporting)", sig);
            }
        }

        [TestMethod]
        public void The_digsite_boss_hit_and_hotspots_skip_a_player_in_portal_space()
        {
            var digsite = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/MlDigsite/MlDigsiteBossMechanics.cs"),
                "public void Hit(Player player, double damage, DamageType damageType, bool nonLethal = false)");
            var guard = digsite.IndexOf("player.Teleporting", StringComparison.Ordinal);
            var damage = digsite.IndexOf("player.TakeDamage(", StringComparison.Ordinal);
            Assert.IsTrue(damage > 0, "marker: the damage call");
            Assert.IsTrue(guard > digsite.IndexOf("new ActionEventDelegate", StringComparison.Ordinal) && guard < damage,
                "the digsite hit reads Teleporting inside the queued action, before the damage");

            var hotspot = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Hotspot.cs"),
                "private void Activate(Creature creature)");
            var spare = hotspot.IndexOf("if (player != null && player.Teleporting) return;", StringComparison.Ordinal);
            var first = hotspot.IndexOf("switch (DamageType)", StringComparison.Ordinal);
            Assert.IsTrue(first > 0, "marker: the damage switch");
            Assert.IsTrue(spare >= 0 && spare < first, "a hotspot spares a player in portal space before any vital write");
        }
    }
}
