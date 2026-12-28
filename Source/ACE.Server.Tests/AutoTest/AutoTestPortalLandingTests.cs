using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.AutoTest;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.AutoTest
{
    /// <summary>
    /// <c>/test goto set</c> falls back to a portal's landing position in a landblock with no usable placed instance. Pure over the lookup seams: the
    /// composition (<see cref="AutoTestSpotSource.Compose"/>) and the pick (<see cref="AutoTestSetPlan.Resolve"/>) run with no world database.
    /// </summary>
    [TestClass]
    public class AutoTestPortalLandingTests
    {
        private const ushort Lb = 0x4321;
        private const ushort Other = 0x1111;

        private static QuestGuide Guide(int realm = 0)
            => Gd.Guide("G", new[] { Step("enter", EnterDet("zone")) }, sets: new Dictionary<string, IReadOnlyList<ushort>> { ["zone"] = new ushort[] { Lb } }, realm: realm);

        private static AutoTestSpot Spot(ushort lb, uint cellLow, int tier, float x = 1, float y = 2, float z = 3)
            => new AutoTestSpot((uint)lb << 16 | cellLow, x, y, z, tier);

        private static (uint Cell, float X, float Y, float Z) Landing(ushort lb, uint cellLow, float x, float y, float z)
            => ((uint)lb << 16 | cellLow, x, y, z);

        /// <summary>The whole production path minus the database: compose the instance spots with the portal landings, then resolve.</summary>
        private static AutoTestSetResult Run(IReadOnlyList<AutoTestSpot> instances, IReadOnlyList<(uint Cell, float X, float Y, float Z)> landings, int realm = 0)
            => AutoTestSetPlan.Resolve(Guide(realm), "zone", 0, AutoTestSetPlan.Immediate((lb, r) => AutoTestSpotSource.Compose(lb, instances, () => landings)));

        [TestMethod]
        public void AnEmptyLandblock_FallsBackToAPortalLanding()
        {
            var r = Run(new List<AutoTestSpot>(), new[] { Landing(Lb, 0x0017, 71.2f, 152.8f, 16.7f) });

            Assert.AreEqual(AutoTestSetStatus.Ok, r.Status);
            Assert.AreEqual(0x43210017u, r.Spot.Cell);
            Assert.AreEqual(71.2f, r.Spot.X);
            Assert.AreEqual(152.8f, r.Spot.Y);
            Assert.AreEqual(16.7f, r.Spot.Z);
            Assert.AreEqual(AutoTestSetPlan.PortalLandingTier, r.Spot.Tier);
        }

        [TestMethod]
        public void ALandblockWithOnlyUnusablePlacedInstances_FallsBackToAPortalLanding()
        {
            // a placed portal or generic weenie is tier -1 (skipped): that is the "portal plus generic" landblock
            var r = Run(new[] { Spot(Lb, 0x0101, -1), Spot(Lb, 0x0102, -1) }, new[] { Landing(Lb, 0x0017, 5, 6, 7) });

            Assert.AreEqual(AutoTestSetStatus.Ok, r.Status);
            Assert.AreEqual(AutoTestSetPlan.PortalLandingTier, r.Spot.Tier);
            Assert.AreEqual(0x43210017u, r.Spot.Cell);
        }

        [TestMethod]
        public void ALinkChildWithANeighboursCell_DoesNotBlockTheFallback()
        {
            var r = Run(new[] { Spot(Other, 0x0001, 0) }, new[] { Landing(Lb, 0x0017, 5, 6, 7) });

            Assert.AreEqual(AutoTestSetStatus.Ok, r.Status);
            Assert.AreEqual(AutoTestSetPlan.PortalLandingTier, r.Spot.Tier);
        }

        [TestMethod]
        public void ALandblockWithACreature_KeepsTheCreature_AndNeverReadsThePortals()
        {
            var read = false;
            var instances = new[] { Spot(Lb, 0x0100, 1, 10, 20, 30) };

            var spots = AutoTestSpotSource.Compose(Lb, instances, () => { read = true; return new[] { Landing(Lb, 0x0017, 5, 6, 7) }; });

            Assert.IsFalse(read, "the portal query is the fallback only");
            CollectionAssert.AreEqual(instances, spots.ToList());

            var r = AutoTestSetPlan.Resolve(Guide(), "zone", 0, AutoTestSetPlan.Immediate((lb, realm) => spots));
            Assert.AreEqual(AutoTestSetStatus.Ok, r.Status);
            Assert.AreEqual(0x43210100u, r.Spot.Cell);
            Assert.AreEqual(1, r.Spot.Tier);
        }

        [TestMethod]
        public void EveryUsableTier_BeatsAPortalLanding_EvenIfAPortalSpotIsHandedToResolveAlongside()
        {
            foreach (var tier in new[] { 0, 1, 2, 3 })
            {
                var spots = new[]
                {
                    Spot(Lb, 0x0001, AutoTestSetPlan.PortalLandingTier),
                    Spot(Lb, 0x0200, tier),
                };

                var r = AutoTestSetPlan.Resolve(Guide(), "zone", 0, AutoTestSetPlan.Immediate((lb, realm) => spots));
                Assert.AreEqual(tier, r.Spot.Tier, $"tier {tier}");
                Assert.AreEqual(0x43210200u, r.Spot.Cell, $"tier {tier}");
            }
        }

        [TestMethod]
        public void ALandblockWithNoPortalIntoIt_StillReturnsNoPlacement()
        {
            Assert.AreEqual(AutoTestSetStatus.NoPlacement, Run(new List<AutoTestSpot>(), new List<(uint Cell, float X, float Y, float Z)>()).Status);
            Assert.AreEqual(AutoTestSetStatus.NoPlacement, Run(new[] { Spot(Lb, 0x0101, -1) }, new List<(uint Cell, float X, float Y, float Z)>()).Status);
            Assert.AreEqual(AutoTestSetStatus.NoPlacement, Run(null, null).Status, "a null answer from either source is an empty one");
        }

        [TestMethod]
        public void ALandingInAnotherLandblock_IsNeverUsed()
        {
            // the query is by landblock, but the composer re-checks the cell as Resolve does for instances
            var r = Run(new List<AutoTestSpot>(), new[] { Landing(Other, 0x0017, 5, 6, 7) });

            Assert.AreEqual(AutoTestSetStatus.NoPlacement, r.Status);
        }

        [TestMethod]
        public void SeveralPortalsLandingThere_PickTheSameSpot_InAnyOrder()
        {
            var a = Landing(Lb, 0x0017, 71.2f, 152.8f, 16.7f);
            var b = Landing(Lb, 0x0005, 90, 10, 2);
            var c = Landing(Lb, 0x0017, 10, 152.8f, 16.7f);
            var dup = a;

            var orders = new[]
            {
                new[] { a, b, c, dup },
                new[] { dup, c, b, a },
                new[] { c, a, dup, b },
                new[] { b, c, a, dup },
            };

            var picks = orders.Select(o => Run(new List<AutoTestSpot>(), o).Spot).ToList();

            foreach (var pick in picks)
                Assert.AreEqual(picks[0], pick);

            Assert.AreEqual(0x43210005u, picks[0].Cell, "the lowest cell wins");

            var composed = AutoTestSpotSource.Compose(Lb, new List<AutoTestSpot>(), () => orders[0]);
            Assert.AreEqual(3, composed.Count, "a landing shared by two portals is one spot");
        }

        [TestMethod]
        public void TheGuidesRealm_ReachesTheInstanceLookup_AndAFallbackStillResolvesInIt()
        {
            var seen = new List<(ushort, int)>();
            var r = AutoTestSetPlan.Resolve(Guide(realm: 7), "zone", 0, AutoTestSetPlan.Immediate((lb, realm) =>
            {
                seen.Add((lb, realm));
                return AutoTestSpotSource.Compose(lb, new List<AutoTestSpot>(), () => new[] { Landing(lb, 0x0017, 1, 2, 3) });
            }));

            CollectionAssert.AreEqual(new[] { (Lb, 7) }, seen);
            Assert.AreEqual(AutoTestSetStatus.Ok, r.Status);
        }

        [TestMethod]
        public void TheFallback_IsReadOncePerLandblock_ThroughTheNonBlockingCache()
        {
            var loads = 0;
            var cache = new AutoTestSpotCache((lb, realm) =>
            {
                loads++;
                return AutoTestSpotSource.Compose(lb, new List<AutoTestSpot>(), () => new[] { Landing(lb, 0x0017, 1, 2, 3) });
            });

            Assert.IsFalse(cache.TryGet(Lb, 0, out _), "cold: PEND");

            IReadOnlyList<AutoTestSpot> spots = null;
            var ok = false;

            for (var i = 0; i < 500 && !ok; i++)
            {
                ok = cache.TryGet(Lb, 0, out spots);

                if (!ok)
                    System.Threading.Thread.Sleep(10);
            }

            Assert.IsTrue(ok);
            Assert.AreEqual(1, spots.Count);
            Assert.IsTrue(cache.TryGet(Lb, 0, out _));
            Assert.AreEqual(1, loads);
        }

        [TestMethod]
        public void PortalLandingTier_RanksBelowEveryUsableTier()
        {
            foreach (var type in new[] { ACE.Entity.Enum.WeenieType.LifeStone, ACE.Entity.Enum.WeenieType.Vendor, ACE.Entity.Enum.WeenieType.Creature, ACE.Entity.Enum.WeenieType.Cow, ACE.Entity.Enum.WeenieType.Chest })
                foreach (var attackable in new[] { false, true })
                    Assert.IsTrue(AutoTestSetPlan.PortalLandingTier > AutoTestSetPlan.TierOf(type, attackable), $"{type} attackable={attackable}");

            Assert.AreEqual(-1, AutoTestSetPlan.TierOf(ACE.Entity.Enum.WeenieType.Portal, false), "a placed portal is still never a spot");
        }
    }
}
