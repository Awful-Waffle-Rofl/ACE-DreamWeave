using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The 25 Facility Hub trophy guides (Brighteyes tusks, Behdo Yii pincers) over the SHIPPED catalog: the shared shape, the
    /// per-guide pins (trophy wcid, dungeon landblock, level), and that both turn-in pins resolve to the hub landblock 0x8A02 at the
    /// NPC's placed position in Content/placements/facility_hub_npcs.sql.
    /// </summary>
    [TestClass]
    public class FacilityHubTrophyGuidesTests
    {
        private const int Brighteyes = 22642;
        private const int BehdoYii = 10842;

        // id, trophy wcid, giver wcid, dungeon landblock, level.min (hub portal MinLevel), level.recommended (dropper level)
        private static readonly (string Id, int Trophy, int Giver, ushort Dungeon, int Min, int Rec)[] Expected =
        {
            ("FemaleTuskerTusk", 22423, Brighteyes, 0x5748, 15, 15),
            ("MaleTuskerTusk", 22427, Brighteyes, 0x5749, 15, 20),
            ("TuskerCrimsonbackTusk", 22421, Brighteyes, 0x5B46, 15, 30),
            ("GoldenbackTuskerTusk", 22424, Brighteyes, 0x5C43, 15, 30),
            ("TuskerRedeemerTusk", 22430, Brighteyes, 0x5C45, 20, 60),
            ("TuskerLiberatorTusk", 22426, Brighteyes, 0x5B47, 25, 60),
            ("TuskerSlaveTusk", 22432, Brighteyes, 0x5B4A, 30, 80),
            ("TuskerGuardTusk", 22425, Brighteyes, 0x5A48, 40, 80),
            ("SilverTuskerTusk", 22431, Brighteyes, 0x5A4A, 45, 80),
            ("ArmoredTuskerTusk", 22419, Brighteyes, 0x5948, 50, 100),
            ("RampagerTusk", 22429, Brighteyes, 0x5B48, 60, 100),
            ("PlatedTuskerTusk", 22428, Brighteyes, 0x5D45, 70, 100),
            ("AssailerTusk", 22420, Brighteyes, 0x5A49, 80, 115),
            ("DevastatorTusk", 22422, Brighteyes, 0x5949, 100, 135),
            ("SnowTuskerLeaderTusk", 51351, Brighteyes, 0x586F, 200, 240),
            ("HarvesterPincer", 10845, BehdoYii, 0x0284, 15, 20),
            ("GardenerPincer", 10844, BehdoYii, 0x0283, 20, 30),
            ("WorkerPincer", 27591, BehdoYii, 0x6679, 30, 50),
            ("SoldierPincer", 10847, BehdoYii, 0x0282, 35, 60),
            ("LegionaryPincer", 10846, BehdoYii, 0x027C, 40, 60),
            ("EvisceratorPincer", 10843, BehdoYii, 0x027D, 50, 80),
            ("WarriorPincer", 27590, BehdoYii, 0x6678, 70, 115),
            ("MutilatorPincer", 27589, BehdoYii, 0x667A, 80, 115),
            ("HiveEvisceratorPincer", 51211, BehdoYii, 0x586D, 200, 220),
            ("HiveWarriorPincer", 51214, BehdoYii, 0x586E, 200, 240),
        };

        // Golden values from ace_world: id, hub portal's landing landblock (weenie position_Type 2), the portal's hub cell and x, y, z
        // (landblock_instance in 0x8A02). The landing is in the dungeon set too, so the portal itself ticks the travel step.
        private static readonly (string Id, ushort Landing, ushort Cell, double X, double Y, double Z)[] Portals =
        {
            ("FemaleTuskerTusk", 0xF981, 0x0118, 71.69, -31.667, -12.0504),
            ("MaleTuskerTusk", 0xF97F, 0x0119, 70, -40, -12.0504),
            ("TuskerCrimsonbackTusk", 0xF97F, 0x011A, 72.688, -48.437, -12.0504),
            ("GoldenbackTuskerTusk", 0xF880, 0x011F, 80, -50, -12.0504),
            ("TuskerRedeemerTusk", 0xF67B, 0x0123, 88.309, -48.327, -12.0504),
            ("TuskerLiberatorTusk", 0xF77E, 0x0122, 90, -40, -12.0504),
            ("TuskerSlaveTusk", 0xF67C, 0x0121, 87.245, -31.588, -12.0504),
            ("TuskerGuardTusk", 0xF07E, 0x011E, 80, -40, -12.0504),
            ("SilverTuskerTusk", 0x5A4A, 0x0122, 92.0104, -35.0251, -12.05),
            ("ArmoredTuskerTusk", 0x5948, 0x0122, 92.0104, -44.9749, -12.05),
            ("RampagerTusk", 0x5B48, 0x011F, 84.9749, -52.0104, -12.05),
            ("PlatedTuskerTusk", 0x5D45, 0x011F, 75.0251, -52.0104, -12.05),
            ("AssailerTusk", 0x5A49, 0x0119, 67.9896, -44.9749, -12.05),
            ("DevastatorTusk", 0x5949, 0x0119, 67.9896, -35.0251, -12.05),
            ("SnowTuskerLeaderTusk", 0x586F, 0x011D, 75.0251, -27.9896, -12.05),
            ("HarvesterPincer", 0x18B3, 0x0112, 50, -40, -12.0504),
            ("GardenerPincer", 0x29B6, 0x0111, 48.301, -31.73, -12.0504),
            ("WorkerPincer", 0x2AB9, 0x0109, 40, -30, -12.0504),
            ("SoldierPincer", 0x20B7, 0x0102, 31.723, -31.727, -12.0504),
            ("LegionaryPincer", 0x24C1, 0x0103, 30, -40, -12.0504),
            ("EvisceratorPincer", 0x027D, 0x0112, 52.0104, -44.9749, -12.05),
            ("WarriorPincer", 0x6678, 0x0112, 52.0104, -35.0251, -12.05),
            ("MutilatorPincer", 0x667A, 0x0109, 44.9749, -27.9896, -12.05),
            ("HiveEvisceratorPincer", 0x586D, 0x0109, 35.0251, -27.9896, -12.05),
            ("HiveWarriorPincer", 0x586E, 0x0103, 27.9896, -35.0251, -12.05),
        };

        private static string repoRoot;
        private static QuestGuideCatalog shipped;

        private static string Root()
        {
            if (repoRoot != null)
                return repoRoot;

            var dir = new DirectoryInfo(ShippedGuides.RepoRoot());

            Assert.IsNotNull(dir, "Content/quest-guides not found walking up from the test directory");
            return repoRoot = dir.FullName;
        }

        private static QuestGuide Guide(string id)
        {
            shipped ??= QuestGuideCatalog.Load(Path.Combine(Root(), "Content", QuestGuideCatalog.FolderName));
            var g = shipped.Get(id);
            Assert.IsNotNull(g, id + " did not load: " + string.Join("\n", shipped.Diagnostics));
            return g;
        }

        [TestMethod]
        public void There_are_25_trophy_guides_with_distinct_ids_and_trophies()
        {
            Assert.AreEqual(25, Expected.Length);
            Assert.AreEqual(25, Expected.Select(e => e.Id).Distinct().Count());
            Assert.AreEqual(25, Expected.Select(e => e.Trophy).Distinct().Count());
            Assert.AreEqual(15, Expected.Count(e => e.Giver == Brighteyes));
            Assert.AreEqual(10, Expected.Count(e => e.Giver == BehdoYii));
        }

        [TestMethod]
        public void Every_guide_has_the_shared_shape()
        {
            foreach (var e in Expected)
            {
                var g = Guide(e.Id);
                var pincer = e.Giver == BehdoYii;

                Assert.AreEqual(QuestGuideTier.A, g.Tier, e.Id);
                Assert.AreEqual("curated", g.Source.Kind, e.Id);
                Assert.IsFalse(g.Exclusive, e.Id);
                Assert.AreEqual(0, g.Requires.Count, e.Id);
                Assert.AreEqual(QuestGuideSpoilers.All, g.Spoilers, e.Id);
                Assert.AreEqual(0, g.Realm, e.Id);
                Assert.IsNull(g.Next, e.Id);
                Assert.IsNull(g.UntrackOnLeave, e.Id);
                Assert.IsNull(g.Repeat?.ResetOn, e.Id);
                Assert.IsNull(g.Repeat?.CooldownStamp, e.Id);
                Assert.IsTrue(g.Title.StartsWith(pincer ? "Pincer: " : "Tusk: "), e.Id + " title: " + g.Title);
                Assert.AreEqual(e.Giver, g.Giver.Wcid, e.Id);
                Assert.IsInstanceOfType(g.Complete, typeof(AllStepsCondition), e.Id);
            }
        }

        [TestMethod]
        public void Landblock_sets_are_the_hub_plus_exactly_one_dungeon_set()
        {
            foreach (var e in Expected)
            {
                var g = Guide(e.Id);

                CollectionAssert.AreEquivalent(new[] { "dungeon", "hub" }, g.LandblockSets.Keys.ToArray(), e.Id);
                CollectionAssert.AreEqual(new ushort[] { 0x8A02 }, g.LandblockSets["hub"].ToArray(), e.Id);
                var landing = Portals.Single(p => p.Id == e.Id).Landing;
                var want = landing == e.Dungeon ? new[] { e.Dungeon } : new[] { e.Dungeon, landing };
                CollectionAssert.AreEqual(want, g.LandblockSets["dungeon"].ToArray(), e.Id);
            }
        }

        [TestMethod]
        public void Level_is_the_portal_minimum_and_the_dropper_level()
        {
            foreach (var e in Expected)
            {
                var g = Guide(e.Id);

                Assert.AreEqual(e.Min, g.Level.Min, e.Id);
                Assert.AreEqual(e.Rec, g.Level.Recommended, e.Id);
                Assert.IsNull(g.Level.Max, e.Id);
                Assert.IsTrue(g.Level.Min <= g.Level.Recommended, e.Id);
            }
        }

        [TestMethod]
        public void Steps_are_travel_kill_return_all_required_and_detected()
        {
            foreach (var e in Expected)
            {
                var g = Guide(e.Id);

                CollectionAssert.AreEqual(new[] { "travel", "kill", "return" }, g.Steps.Select(s => s.Id).ToArray(), e.Id);

                foreach (var s in g.Steps)
                {
                    Assert.IsFalse(s.Optional, e.Id + ":" + s.Id);
                    Assert.IsFalse(s.Bypassable, e.Id + ":" + s.Id);
                    Assert.IsTrue(s.Text.Length > 0 && System.Text.Encoding.UTF8.GetByteCount(s.Text) <= 64, e.Id + ":" + s.Id + " text length");
                    Assert.IsTrue(s.Text.All(c => c < 128), e.Id + ":" + s.Id + " text must be ASCII");
                }

                var travel = (EnterCondition)g.Steps[0].Done;
                Assert.AreEqual("dungeon", travel.Set, e.Id);

                var kill = (HasItemCondition)g.Steps[1].Done;
                Assert.AreEqual(e.Trophy, kill.Wcid, e.Id);
                Assert.AreEqual(1, kill.Count, e.Id);

                var ret = (HandInCondition)g.Steps[2].Done;
                CollectionAssert.AreEqual(new[] { e.Trophy }, ret.Wcids.ToArray(), e.Id);
                CollectionAssert.AreEqual(new[] { e.Giver }, ret.Npcs.ToArray(), e.Id);
                Assert.AreEqual(e.Giver, g.Steps[2].Npc, e.Id);
            }
        }

        [TestMethod]
        public void Travel_and_return_pins_are_relative_to_the_hub()
        {
            foreach (var e in Expected)
            {
                var g = Guide(e.Id);

                foreach (var i in new[] { 0, 2 })
                {
                    var pin = g.Steps[i].Pin as RelativeLocation;
                    Assert.IsNotNull(pin, e.Id + ":" + g.Steps[i].Id + " must carry a relative pin, never a wcid pin");
                    Assert.AreEqual("hub", pin.Set, e.Id);
                }

                var killPin = g.Steps[1].Pin as RelativeLocation;
                Assert.IsNotNull(killPin, e.Id + ":kill must carry a relative dungeon pin");
                Assert.AreEqual("dungeon", killPin.Set, e.Id);
            }
        }

        [TestMethod]
        public void Every_travel_pin_is_the_hub_portal_cell_and_position()
        {
            Assert.AreEqual(25, Portals.Length);

            foreach (var p in Portals)
            {
                var pin = (RelativeLocation)Guide(p.Id).Steps[0].Pin;

                Assert.AreEqual("hub", pin.Set, p.Id);
                Assert.AreEqual(p.Cell, pin.Cell, p.Id + " travel pin cell");
                Assert.AreEqual(p.X, pin.X, 1e-4, p.Id);
                Assert.AreEqual(p.Y, pin.Y, 1e-4, p.Id);
                Assert.AreEqual(p.Z, pin.Z, 1e-4, p.Id);
            }
        }

        [TestMethod]
        public void The_portal_landing_lands_in_the_dungeon_set_and_ticks_travel()
        {
            foreach (var p in Portals)
            {
                var g = Guide(p.Id);
                var plan = QuestTrackerDetectors.Plan(g, new FakeTrackerFacts(), false, new DetectorTrigger.Enter(p.Landing, 0));

                Assert.AreEqual(g.DetectorStamp(0), plan.Single().Stamp, p.Id + ": arriving from the hub portal ticks travel");
                Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, new FakeTrackerFacts(), false, new DetectorTrigger.Enter(0x8A02, 0)).Count, p.Id + ": the hub itself does not");
                Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, new FakeTrackerFacts(), false, new DetectorTrigger.Enter(p.Landing, 1)).Count, p.Id + ": realm 1 is not realm 0");
            }
        }

        [TestMethod]
        public void A_tusk_and_a_pincer_walk_through_the_detectors_to_completion()
        {
            foreach (var (id, trophy, giver) in new[] { ("MaleTuskerTusk", 22427, Brighteyes), ("HarvesterPincer", 10845, BehdoYii) })
            {
                var g = Guide(id);
                var landing = Portals.Single(p => p.Id == id).Landing;
                var f = new FakeTrackerFacts();

                // portal landing ticks travel
                f.Stamp(QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.Enter(landing, 0)).Single().Stamp);
                Assert.AreEqual(1, QuestTrackerEvaluator.Evaluate(g, f).CurrentIndex, id + ": kill is current");
                Assert.IsFalse(QuestTrackerEvaluator.Evaluate(g, f).Complete, id);

                // the trophy makes return current
                f.Items((uint)trophy, 1);
                Assert.AreEqual(2, QuestTrackerEvaluator.Evaluate(g, f).CurrentIndex, id + ": return is current");

                // the wrong giver or item does nothing; the right hand-in completes
                Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.HandIn(trophy, giver == Brighteyes ? BehdoYii : Brighteyes)).Count, id);
                Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.HandIn(trophy + 1, giver)).Count, id);
                f.Stamp(QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.HandIn(trophy, giver)).Single().Stamp);
                Assert.IsTrue(QuestTrackerEvaluator.Evaluate(g, f).Complete, id + ": complete after the hand-in");
            }
        }

        [TestMethod]
        public void The_return_pin_resolves_to_the_hub_landblock_at_the_placed_NPC()
        {
            var sql = File.ReadAllText(Path.Combine(Root(), "Content", "placements", "facility_hub_npcs.sql"));

            foreach (var giver in new[] { Brighteyes, BehdoYii })
            {
                var m = Regex.Match(sql, @"\(0x[0-9A-Fa-f]+,\s*" + giver + @",\s*0x([0-9A-Fa-f]{8}),\s*(-?[0-9.]+),\s*(-?[0-9.]+),\s*(-?[0-9.]+),");
                Assert.IsTrue(m.Success, "placement row for " + giver);

                var cell = Convert.ToUInt32(m.Groups[1].Value, 16);
                var x = double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                var y = double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
                var z = double.Parse(m.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture);

                foreach (var e in Expected.Where(t => t.Giver == giver))
                {
                    var g = Guide(e.Id);
                    var pin = (RelativeLocation)g.Steps[2].Pin;
                    var resolved = ((uint)g.LandblockSets[pin.Set][0] << 16) | pin.Cell;

                    Assert.AreEqual((ushort)0x8A02, (ushort)(resolved >> 16), e.Id);
                    Assert.AreEqual(cell, resolved, e.Id + " return pin cell");
                    Assert.AreEqual(x, pin.X, 1e-4, e.Id);
                    Assert.AreEqual(y, pin.Y, 1e-4, e.Id);
                    Assert.AreEqual(z, pin.Z, 1e-4, e.Id);
                }
            }
        }
    }
}
