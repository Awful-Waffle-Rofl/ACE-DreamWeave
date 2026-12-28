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
    /// The hazard level gate (IHazardHost.MinPlayerLevel, the Drift Tier rule TargetLevelGate.RefusesLevel): a host gated at 250
    /// never hits a level-249 player (HitPlayers) and never lists them in PlayersInRegion (so no wisp follows them and no fan aims
    /// at them), and the refused player spends no ledger entry. A host with the default 0 is unchanged. Through the players and
    /// damage seams (HazardSpanHitPlayersTests' recipe): no world, no PropertyManager.
    /// </summary>
    [TestClass]
    public class HazardLevelGateTests
    {
        private const ushort Anchor = 0x7F7F;

        private sealed class GatedHost : IHazardHost
        {
            public int Min;

            public void OnEnded(HazardRun run, HazardOutcome outcome) { }

            public int MinPlayerLevel => Min;
        }

        private sealed class FakePlayers : HazardContext.IPlayerSource
        {
            public readonly List<HazardContext.PlayerSighting> List = new List<HazardContext.PlayerSighting>();

            public int Count(Landblock landblock) => List.Count;

            public bool TryGet(Landblock landblock, int index, out HazardContext.PlayerSighting sighting)
            {
                sighting = List[index];
                return true;
            }

            public void Put(uint guid, float x, float y, int? level)
                => List.Add(new HazardContext.PlayerSighting(null, guid, new Position(((uint)Anchor << 16) | 0x0001, x, y, 5f, 0f, 0f, 0f, 1f, 0), false, false, level));
        }

        private sealed class Fixture
        {
            public readonly GatedHost Host = new GatedHost();
            public readonly FakePlayers Players = new FakePlayers();
            public readonly List<uint> Hit = new List<uint>();
            public readonly HazardContext Ctx;
            public readonly HazardHandle Source;

            public Fixture(int min)
            {
                Host.Min = min;

                var world = new HazardSpanTests.FakeWorld();
                var lb = world.Add(Anchor, new object());
                var region = HazardRegion.ArenaCircle("arena", Anchor, 0, 96f, 96f, 20f, 1.5f, 0f, 20f);
                var run = new HazardRun(1, "test", null, region, HazardArgs.Empty, 1, Host, null, null, DateTime.UtcNow);

                Ctx = run.Context;
                Ctx.Span = HazardSpan.For(region, lb, world);
                Ctx.Span.Refresh();
                Ctx.PlayerSource = Players;
                Ctx.DamageForTest = (src, seen, fraction, type, text) => { Hit.Add(seen.Guid); return 7; };
                Ctx.SetNow(1.0);

                var wo = (GenericObject)RuntimeHelpers.GetUninitializedObject(typeof(GenericObject));
                Source = new HazardHandle(1, wo, new HazardSpawnSpec { Wcid = 1006951, Tag = "ball" }, Vector3.Zero);
            }
        }

        [TestMethod]
        public void A_host_gated_at_250_never_hits_a_249_and_spends_no_ledger_entry_on_them()
        {
            var f = new Fixture(250);

            f.Players.Put(1, 96f, 96f, 249);
            f.Players.Put(2, 97f, 96f, 250);
            f.Players.Put(3, 95f, 96f, 600);

            Assert.AreEqual(2, f.Ctx.HitPlayers(f.Source, new Vector3(96f, 96f, 5f), 4f));
            CollectionAssert.AreEquivalent(new uint[] { 2, 3 }, f.Hit, "250 and above are hit; 249 is not");

            // the gate lifted (as a host whose dial changed would): the 249 was never put in the ledger, so the same hazard hits them now
            f.Host.Min = 0;

            Assert.AreEqual(1, f.Ctx.HitPlayers(f.Source, new Vector3(96f, 96f, 5f), 4f));
            CollectionAssert.AreEquivalent(new uint[] { 2, 3, 1 }, f.Hit);
        }

        [TestMethod]
        public void A_host_gated_at_250_drops_a_249_from_PlayersInRegion()
        {
            var f = new Fixture(250);

            f.Players.Put(1, 96f, 96f, 249);
            f.Players.Put(2, 100f, 96f, 250);

            var inside = f.Ctx.PlayersInRegion();

            Assert.AreEqual(1, inside.Count, "only the 250 is a target");
            Assert.AreEqual(100f, inside[0].Position.X);
        }

        [TestMethod]
        public void Scatter_bias_leans_only_on_players_the_gate_lets_through_because_the_attractors_come_from_PlayersInRegion()
        {
            // the gate itself (a 249 is no target on a 250 host) is pinned by A_host_gated_at_250_drops_a_249_from_PlayersInRegion; this pins
            // the chain from the director's attractors to it. A fake-handle Player cannot be built here (its Guid), so the chain is read from source.
            var port = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/HazardMechanics/WispSquadMechanic.cs"),
                "public IReadOnlyList<(Vector3 Position, uint Id)> FollowCandidates()");
            StringAssert.Contains(port, "ctx.PlayersInRegion()");

            var director = PooledLootSourceText.Read("Source/ACE.Server/HazardMechanics/WispDirector.cs");
            StringAssert.Contains(director, "port.FollowCandidates().Select(c => new Vector2(c.Position.X, c.Position.Y))");
            StringAssert.Contains(director, "WispFormations.Plan(region, planSettings, pattern, port.Rng, attractors)");
        }

        [TestMethod]
        public void The_default_host_gates_nothing()
        {
            var f = new Fixture(0);

            f.Players.Put(1, 96f, 96f, 1);
            f.Players.Put(2, 97f, 96f, 249);

            Assert.AreEqual(2, f.Ctx.HitPlayers(f.Source, new Vector3(96f, 96f, 5f), 4f));
            Assert.AreEqual(2, f.Ctx.PlayersInRegion().Count);
            Assert.AreEqual(0, new HazardRun(2, "test", null, HazardRegion.ArenaCircle("arena", Anchor, 0, 96f, 96f, 20f, 1.5f, 0f, 20f), HazardArgs.Empty, 1, null, null, null, DateTime.UtcNow).Context.MinPlayerLevel,
                "a run with no host (NullHazardHost) gates nothing");
        }

        [TestMethod]
        public void An_unknown_level_is_never_refused()
        {
            var f = new Fixture(250);

            f.Players.Put(1, 96f, 96f, null);

            Assert.AreEqual(1, f.Ctx.HitPlayers(f.Source, new Vector3(96f, 96f, 5f), 4f));
            Assert.AreEqual(1, f.Ctx.PlayersInRegion().Count);
        }

        [TestMethod]
        public void HitPlayer_and_HitPlayerFlat_refuse_through_TargetLevelGate()
        {
            // HitPlayer and HitPlayerFlat take a live Player, which this harness cannot build; pin their gate in the source instead.
            var src = ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/HazardMechanics/HazardContext.cs");

            foreach (var sig in new[] { "public int HitPlayer(HazardHandle source, Player player", "public int HitPlayerFlat(HazardHandle source, Player player" })
            {
                var body = ThreadDungeons.PooledLootSourceText.MethodBody(src, sig);

                StringAssert.Contains(body, "if (TargetLevelGate.Refuses(MinPlayerLevel, player))", sig);
                Assert.IsTrue(body.IndexOf("TargetLevelGate.Refuses(", StringComparison.Ordinal) < body.IndexOf("DamagePlayer(", StringComparison.Ordinal) ||
                              body.IndexOf("DamagePlayer(", StringComparison.Ordinal) < 0, $"{sig}: the gate runs before any damage");
            }

            var live = ThreadDungeons.PooledLootSourceText.MethodBody(src, "public bool TryGet(Landblock landblock, int index, out PlayerSighting sighting)");
            StringAssert.Contains(live, "player.Level ?? 1", "the live sighting carries the player's level (a missing level reads as 1)");
        }
    }
}
