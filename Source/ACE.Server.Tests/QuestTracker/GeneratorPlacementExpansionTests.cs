using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using ACE.Entity.Enum;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Where a creature is when only a generator spawns it (<see cref="GeneratorPlacementExpansion"/>). The Mosswart Muckers of the camp (wcid 1461) have no
    /// landblock_instance row of their own at the camp: generator 1471 is placed there and one profile creates 1461. Pure: a fake world, no database, no
    /// process static (<c>WorldWcidPlacements.Instance</c> is never touched; each test builds its own).
    /// </summary>
    [TestClass]
    public class GeneratorPlacementExpansionTests
    {
        private const uint Mucker = 1461;
        private const uint CampGen = 1471;
        private const uint HoldingGen = 87734;
        private const uint Scatter = (uint)RegenLocationType.Scatter;
        private const uint Specific = (uint)RegenLocationType.Specific;
        private const uint OnTop = (uint)RegenLocationType.OnTop;

        private sealed class FakeRows : IWcidPlacementRows
        {
            public readonly Dictionary<uint, List<PlacedSite>> Placed = new();
            public readonly List<(uint Creates, GeneratorProfileRow Row)> Profiles = new();

            /// <summary>How often each wcid was asked about, by each of the two reads.</summary>
            public readonly Dictionary<uint, int> DirectAsks = new();
            public readonly Dictionary<uint, int> ProfileAsks = new();

            /// <summary>The event each event-gated generator names (the seam's EventGate).</summary>
            public readonly Dictionary<uint, string> Gates = new();

            public string EventGate(uint generator) => Gates.TryGetValue(generator, out var e) ? e : null;

            public IReadOnlyList<PlacedSite> Direct(uint wcid)
            {
                DirectAsks[wcid] = DirectAsks.GetValueOrDefault(wcid) + 1;
                return Placed.TryGetValue(wcid, out var l) ? l : new List<PlacedSite>();
            }

            public IReadOnlyList<GeneratorProfileRow> ProfilesCreating(uint wcid)
            {
                ProfileAsks[wcid] = ProfileAsks.GetValueOrDefault(wcid) + 1;
                return Profiles.Where(p => p.Creates == wcid).Select(p => p.Row).ToList();
            }

            public FakeRows Place(uint wcid, params WcidPlacement[] at) => PlaceRotated(wcid, Quaternion.Identity, at);

            public FakeRows PlaceRotated(uint wcid, Quaternion rotation, params WcidPlacement[] at)
            {
                if (!Placed.TryGetValue(wcid, out var l))
                    Placed[wcid] = l = new List<PlacedSite>();

                l.AddRange(at.Select(a => new PlacedSite(a, rotation)));
                return this;
            }

            public List<WcidPlacement> Own(uint wcid) => Placed[wcid].Select(s => s.Place).ToList();

            public FakeRows Creates(uint generator, uint spawns, uint where = 2, uint cell = 0, float x = 0, float y = 0, float z = 0)
            {
                Profiles.Add((spawns, new GeneratorProfileRow(generator, where, cell, x, y, z)));
                return this;
            }
        }

        private static FakeRows MosswartWorld()
            => new FakeRows()
                .Place(Mucker, new WcidPlacement(0xBB6C0000, 88.2086f, 180.516f, 6.0055f))
                .Place(CampGen, new WcidPlacement(0xD85D0000, 29.3903f, 11.6813f, 8.0083f))
                .Creates(CampGen, Mucker, Scatter)
                .Creates(HoldingGen, Mucker, Scatter);

        [TestMethod]
        public void TheCampGeneratorsSpawnPlaceJoinsTheWcidsOwnRow()
        {
            var found = GeneratorPlacementExpansion.Resolve(Mucker, MosswartWorld());

            Assert.AreEqual(2, found.Count);
            Assert.AreEqual(new WcidPlacement(0xBB6C0000, 88.2086f, 180.516f, 6.0055f), found[0], "the wcid's own row first, Via 0");
            Assert.AreEqual(new WcidPlacement(0xD85D0000, 29.3903f, 11.6813f, 8.0083f, null, CampGen), found[1], "the camp, tagged with the generator's wcid");
        }

        [TestMethod]
        public void AWcidNoGeneratorCreatesIsExactlyItsOwnRows()
        {
            var rows = new FakeRows().Place(42, new WcidPlacement(0x11110001, 1, 2, 3), new WcidPlacement(0x22220001, 4, 5, 6, 7));

            CollectionAssert.AreEqual(rows.Own(42), GeneratorPlacementExpansion.Resolve(42, rows).ToList());
        }

        [TestMethod]
        public void AGeneratorPlacedManyTimesGivesOneSpawnPlacePerPlacement_WithItsRealm()
        {
            var rows = new FakeRows()
                .Place(HoldingGen, new WcidPlacement(0xEB1D013F, 273.9f, 150.6f, 0f), new WcidPlacement(0xEB1D013E, 274f, 159f, 0f), new WcidPlacement(0xEB1D013E, 5f, 5f, 0f, 9))
                .Creates(HoldingGen, Mucker, Scatter);

            var found = GeneratorPlacementExpansion.Resolve(Mucker, rows);

            Assert.AreEqual(3, found.Count);
            Assert.IsTrue(found.All(p => p.Via == HoldingGen));
            Assert.AreEqual((ushort?)9, found.Single(p => p.X == 5f).Realm, "a realm-placed generator spawns in its realm");
        }

        [TestMethod]
        public void ASpecificProfileWithItsOwnCell_IsThatAbsolutePlace_NotTheGeneratorsSpot()
        {
            var rows = new FakeRows()
                .Place(CampGen, new WcidPlacement(0xD85D0000, 29f, 11f, 8f))
                .Creates(CampGen, Mucker, Specific, 0x31310005, 70f, 80f, 2f);

            var found = GeneratorPlacementExpansion.Resolve(Mucker, rows).Single();

            Assert.AreEqual(new WcidPlacement(0x31310005, 70f, 80f, 2f, null, CampGen), found);
        }

        [TestMethod]
        public void ASpecificProfileWithNoCell_IsTheGeneratorsSpotPlusTheOffset()
        {
            var rows = new FakeRows()
                .Place(CampGen, new WcidPlacement(0x01010101, 10f, 20f, 1f))
                .Creates(CampGen, Mucker, Specific, 0, 3f, -4f, 0.5f);

            var found = GeneratorPlacementExpansion.Resolve(Mucker, rows).Single();

            Assert.AreEqual(0x01010101u, found.Cell, "an indoor cell stays the same cell");
            Assert.AreEqual(13f, found.X, 1e-4);
            Assert.AreEqual(16f, found.Y, 1e-4);
            Assert.AreEqual(1.5f, found.Z, 1e-4);
            Assert.AreEqual(CampGen, found.Via);
        }

        [TestMethod]
        public void AnOffsetThatCrossesALandblockEdge_LandsInTheNextLandblockAndCell()
        {
            // Outdoors: landblock 0x5050, cell 0x0040 (the last, at x 168..192 and y 168..192), 10 m east of its edge plus a 20 m offset east.
            var rows = new FakeRows()
                .Place(CampGen, new WcidPlacement(0x50500040, 185f, 100f, 3f))
                .Creates(CampGen, Mucker, Specific, 0, 20f, 0f, 0f);

            var found = GeneratorPlacementExpansion.Resolve(Mucker, rows).Single();

            Assert.AreEqual(0x5150u, found.Cell >> 16, "carried into the next landblock east");
            Assert.AreEqual(13f, found.X, 1e-3, "205 - 192");
            Assert.AreEqual(100f, found.Y, 1e-3);
            Assert.AreEqual(5u, found.Cell & 0xFFFF, "outdoor cell id recomputed from the new x (0..24 is cell column 0) and y (96..120 is row 4): column 0 * 8 + row 4 + 1");
        }

        [TestMethod]
        public void OnTop_AScatterProfileThatNamesACell_AndAScatterWithNoOffset_UseTheGeneratorsSpot()
        {
            var rows = new FakeRows()
                .Place(CampGen, new WcidPlacement(0xD85D0000, 29f, 11f, 8f))
                .Creates(CampGen, Mucker, OnTop, 0x99990001, 1f, 1f, 1f)
                .Creates(CampGen, 77, Scatter, 0x99990001, 1f, 1f, 1f);

            Assert.AreEqual(new WcidPlacement(0xD85D0000, 29f, 11f, 8f, null, CampGen), GeneratorPlacementExpansion.Resolve(Mucker, rows).Single());
            Assert.AreEqual(new WcidPlacement(0xD85D0000, 29f, 11f, 8f, null, CampGen), GeneratorPlacementExpansion.Resolve(77, rows).Single(), "the server throws a Scatter profile's cell away and uses the generator's");
        }

        [TestMethod]
        public void ContainWieldShopAndTreasureProfilesCreateNothingPlaceable()
        {
            var rows = new FakeRows().Place(CampGen, new WcidPlacement(0xD85D0000, 29f, 11f, 8f));

            foreach (var where in new[] { (uint)RegenLocationType.Contain, (uint)RegenLocationType.Wield, (uint)RegenLocationType.Shop, (uint)RegenLocationType.ScatterTreasure, (uint)RegenLocationType.SpecificTreasure, 0u })
                rows.Creates(CampGen, Mucker, where);

            Assert.AreEqual(0, GeneratorPlacementExpansion.Resolve(Mucker, rows).Count);
        }

        [TestMethod]
        public void ANestedGenerator_IsFollowedThroughItsParent_AndTaggedWithTheImmediateGenerator()
        {
            // Parent 500 is placed; it creates generator 501 (Scatter, no offset), which creates the Mucker.
            var rows = new FakeRows()
                .Place(500, new WcidPlacement(0x20200001, 8f, 9f, 1f))
                .Creates(500, 501, Scatter)
                .Creates(501, Mucker, Scatter);

            var found = GeneratorPlacementExpansion.Resolve(Mucker, rows).Single();

            Assert.AreEqual(new WcidPlacement(0x20200001, 8f, 9f, 1f, null, 501), found);
        }

        [TestMethod]
        public void NestingStopsAtMaxDepth_AndACycleEnds()
        {
            // A chain 600 -> 601 -> 602 -> 603 -> Mucker (placed 600): the Mucker's generators are 603 (depth 1), 602 (2), 601 (3); 600 would be depth 4.
            var chain = new FakeRows().Place(600, new WcidPlacement(0x20200001, 1f, 1f, 1f));
            chain.Creates(600, 601, Scatter).Creates(601, 602, Scatter).Creates(602, 603, Scatter).Creates(603, Mucker, Scatter);

            Assert.AreEqual(0, GeneratorPlacementExpansion.Resolve(Mucker, chain).Count, "a chain deeper than MaxDepth is not followed");

            var shallow = new FakeRows().Place(602, new WcidPlacement(0x20200001, 1f, 1f, 1f));
            shallow.Creates(602, 603, Scatter).Creates(603, Mucker, Scatter);

            Assert.AreEqual(1, GeneratorPlacementExpansion.Resolve(Mucker, shallow).Count);

            var loop = new FakeRows().Place(700, new WcidPlacement(0x20200001, 1f, 1f, 1f));
            loop.Creates(700, 701, Scatter).Creates(701, 700, Scatter).Creates(700, Mucker, Scatter).Creates(701, Mucker, Scatter);

            var found = GeneratorPlacementExpansion.Resolve(Mucker, loop);

            Assert.IsTrue(found.Count > 0 && found.Count <= 4, "a cycle terminates: " + found.Count);
        }

        [TestMethod]
        public void TheResultHasNoDuplicates_WhenTwoProfilesOfOneGeneratorCreateTheSameWcid()
        {
            var rows = new FakeRows().Place(CampGen, new WcidPlacement(0xD85D0000, 29f, 11f, 8f)).Creates(CampGen, Mucker, Scatter).Creates(CampGen, Mucker, Scatter);

            Assert.AreEqual(1, GeneratorPlacementExpansion.Resolve(Mucker, rows).Count);
        }

        [TestMethod]
        public void ASpecificOffset_IsTurnedByTheGeneratorsRotation_WhenTheSettingIsOn()
        {
            // Generator faces +90 degrees about Z (a quarter turn): an offset of +10 east becomes +10 north (x 10 -> y 10), as Spawn_Specific does.
            var quarterTurn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)(System.Math.PI / 2));
            var rows = new FakeRows()
                .PlaceRotated(CampGen, quarterTurn, new WcidPlacement(0x01010101, 10f, 20f, 1f))
                .Creates(CampGen, Mucker, Specific, 0, 10f, 0f, 0f);

            var turned = GeneratorPlacementExpansion.Resolve(Mucker, rows, rotateOffset: true).Single();
            var plain = GeneratorPlacementExpansion.Resolve(Mucker, rows, rotateOffset: false).Single();

            Assert.AreEqual(10f, turned.X, 1e-4, "10 east turned a quarter: no east left");
            Assert.AreEqual(30f, turned.Y, 1e-4, "20 + 10 north");
            Assert.AreEqual(20f, plain.X, 1e-4, "setting off: the offset as it is");
            Assert.AreEqual(20f, plain.Y, 1e-4);
        }

        [TestMethod]
        public void TheRotationSettingDefaultsOn_SoResolveTurnsTheOffsetWithoutBeingTold()
        {
            var quarterTurn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)(System.Math.PI / 2));
            var rows = new FakeRows().PlaceRotated(CampGen, quarterTurn, new WcidPlacement(0x01010101, 10f, 20f, 1f)).Creates(CampGen, Mucker, Specific, 0, 10f, 0f, 0f);

            Assert.AreEqual(GeneratorPlacementExpansion.Resolve(Mucker, rows, true).Single(), GeneratorPlacementExpansion.Resolve(Mucker, rows).Single());
        }

        [TestMethod]
        public void AScatterOffset_IsNeverTurned_EvenWhenTheSettingIsOn()
        {
            // Spawn_Scatter adds the origin as it is.
            var quarterTurn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)(System.Math.PI / 2));
            var rows = new FakeRows().PlaceRotated(CampGen, quarterTurn, new WcidPlacement(0x01010101, 10f, 20f, 1f)).Creates(CampGen, Mucker, Scatter, 0, 10f, 0f, 0f);

            var at = GeneratorPlacementExpansion.Resolve(Mucker, rows, rotateOffset: true).Single();

            Assert.AreEqual(20f, at.X, 1e-4);
            Assert.AreEqual(20f, at.Y, 1e-4);
        }

        [TestMethod]
        public void ANestedGenerator_CarriesItsParentsRotation_ThroughAScatterProfile_ButNotThroughASpecificOne()
        {
            var quarterTurn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)(System.Math.PI / 2));

            // Parent 500 (turned) creates 501 by Scatter, no offset: 501 sits at 500's spot, still turned. 501's Specific profile then turns its +10 east offset.
            var viaScatter = new FakeRows().PlaceRotated(500, quarterTurn, new WcidPlacement(0x01010101, 10f, 20f, 1f)).Creates(500, 501, Scatter).Creates(501, Mucker, Specific, 0, 10f, 0f, 0f);
            var a = GeneratorPlacementExpansion.Resolve(Mucker, viaScatter).Single();

            Assert.AreEqual(10f, a.X, 1e-4);
            Assert.AreEqual(30f, a.Y, 1e-4);

            // The same chain with a Specific first profile (no offset, no cell): the created generator is taken as unrotated, so its offset is not turned.
            var viaSpecific = new FakeRows().PlaceRotated(500, quarterTurn, new WcidPlacement(0x01010101, 10f, 20f, 1f)).Creates(500, 501, Specific).Creates(501, Mucker, Specific, 0, 10f, 0f, 0f);
            var b = GeneratorPlacementExpansion.Resolve(Mucker, viaSpecific).Single();

            Assert.AreEqual(20f, b.X, 1e-4);
            Assert.AreEqual(20f, b.Y, 1e-4);
        }

        // ---------------------------------------------------------------- each read is made once per Resolve

        [TestMethod]
        public void AGeneratorNamedByManyProfileRows_IsAskedAboutOnce()
        {
            // Twenty profile rows of one generator all create the Mucker (different spots), and a second generator has a profile too.
            var rows = new FakeRows().Place(CampGen, new WcidPlacement(0xD85D0000, 29f, 11f, 8f));

            for (var i = 0; i < 20; i++)
                rows.Creates(CampGen, Mucker, Specific, 0, i + 1f, 0f, 0f);

            rows.Place(HoldingGen, new WcidPlacement(0xEB1D013F, 1f, 1f, 1f)).Creates(HoldingGen, Mucker, Scatter);

            var found = GeneratorPlacementExpansion.Resolve(Mucker, rows);

            Assert.AreEqual(21, found.Count);
            Assert.AreEqual(1, rows.DirectAsks[CampGen], "twenty rows, one read of the generator's placements");
            Assert.AreEqual(1, rows.DirectAsks[HoldingGen]);
            Assert.AreEqual(1, rows.DirectAsks[Mucker], "the wcid's own rows once");
            Assert.AreEqual(1, rows.ProfileAsks[Mucker]);
        }

        [TestMethod]
        public void ADiamond_ReachedByTwoPaths_IsAskedAboutOnce_AndGivesTheSameResultAsBefore()
        {
            // Mucker <- 601, 602; both of those <- 600 (placed). Two paths reach 600; its reads are made once, and both paths still yield a place (as two profile routes).
            var rows = new FakeRows().Place(600, new WcidPlacement(0x20200001, 1f, 1f, 1f))
                .Creates(601, Mucker, Scatter).Creates(602, Mucker, Scatter)
                .Creates(600, 601, Scatter).Creates(600, 602, Scatter);

            var found = GeneratorPlacementExpansion.Resolve(Mucker, rows);

            Assert.AreEqual(2, found.Count, "one place per generator that creates it (Via 601 and Via 602)");
            CollectionAssert.AreEquivalent(new uint[] { 601, 602 }, found.Select(p => p.Via).ToList());
            Assert.AreEqual(1, rows.DirectAsks[600], "the shared ancestor is read once");
            Assert.AreEqual(1, rows.ProfileAsks[601]);
            Assert.AreEqual(1, rows.ProfileAsks[602]);
        }


        // ---------------------------------------------------------------- event-gated generators (the expansion half; the live half is GeneratorEventGateTests)
        // The rule: a wcid with at least one LIVE place answers with the live ones only; a wcid with none answers with every place, event-only ones included.

        private const string Alert = "TestAlertEvent";
        private const string Parade = "TestParadeEvent";
        private const uint LiveGen = 900;
        private static readonly WcidPlacement LiveSpot = new(0x30300001, 1f, 1f, 1f, null, LiveGen);

        private static Func<string, bool> Off(params string[] off) => e => off.Contains(e);

        private static FakeRows GatedWorld()
            => new FakeRows()
                .Place(CampGen, new WcidPlacement(0xD85D0000, 29.3903f, 11.6813f, 8.0083f))
                .Creates(CampGen, Mucker, Scatter);

        /// <summary>An ungated generator that also creates the Mucker, somewhere else: the wcid's one live place.</summary>
        private static FakeRows WithALivePlace(FakeRows rows)
            => rows.Place(LiveGen, new WcidPlacement(0x30300001, 1f, 1f, 1f)).Creates(LiveGen, Mucker, Scatter);

        [TestMethod]
        public void AWcidWithBothLiveAndGatedPlaces_ReturnsOnlyTheLiveOnes_WhileTheEventIsOff()
        {
            var rows = WithALivePlace(GatedWorld());
            rows.Gates[CampGen] = Alert;

            Assert.AreEqual(LiveSpot, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off(Alert)).Single());
        }

        [TestMethod]
        public void AWcidWithBothLiveAndGatedPlaces_ReturnsAllOfThem_WhenTheEventRuns()
        {
            var rows = WithALivePlace(GatedWorld());
            rows.Gates[CampGen] = Alert;

            Assert.AreEqual(2, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off()).Count);
        }

        [TestMethod]
        public void AWcidWithOnlyGatedPlaces_ReturnsThemAll_WhateverTheEventsSay()
        {
            var rows = GatedWorld().Place(CampGen, new WcidPlacement(0xD85E0000, 5f, 5f, 5f));
            rows.Gates[CampGen] = Alert;

            Assert.AreEqual(2, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off(Alert)).Count, "no live place: the event-only ones are all there is");
            Assert.AreEqual(2, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off()).Count);
        }

        [TestMethod]
        public void AWcidWhoseGatedPlacesHangUnderDifferentEvents_ReturnsThemAll_WhenNoneRuns_AndTheRunningOnesWhenOneDoes()
        {
            var rows = GatedWorld().Place(900, new WcidPlacement(0x30300001, 1f, 1f, 1f)).Creates(900, Mucker, Scatter);
            rows.Gates[CampGen] = Alert;
            rows.Gates[900] = Parade;

            Assert.AreEqual(2, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off(Alert, Parade)).Count);
            Assert.AreEqual(LiveSpot, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off(Alert)).Single(), "Parade runs: its place is the live one");
        }

        [TestMethod]
        public void AnUngatedGenerator_IsUnchanged_WhateverEventsAreOff()
        {
            var rows = GatedWorld();

            Assert.AreEqual(1, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off(Alert, Parade)).Count);
            CollectionAssert.AreEqual(GeneratorPlacementExpansion.Resolve(Mucker, rows).ToList(), GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off(Alert)).ToList());
        }

        [TestMethod]
        public void TheWcidsOwnRow_IsLive_SoAGatedGeneratorsPlaceIsDroppedWhileItsEventIsOff()
        {
            var rows = GatedWorld().Place(Mucker, new WcidPlacement(0xBB6C0000, 88f, 180f, 6f));
            rows.Gates[CampGen] = Alert;

            Assert.AreEqual(0u, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off(Alert)).Single().Via);
            Assert.AreEqual(2, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off()).Count);
        }

        [TestMethod]
        public void ANestedChain_UnderAGatedParent_IsDropped_WhenTheWcidHasALivePlace()
        {
            // Parent 500 (gated by Alert) creates 501 (ungated), which creates the Mucker: the parent's event gates the whole chain below it.
            var rows = WithALivePlace(new FakeRows()
                .Place(500, new WcidPlacement(0x20200001, 8f, 9f, 1f))
                .Creates(500, 501, Scatter)
                .Creates(501, Mucker, Scatter));
            rows.Gates[500] = Alert;

            Assert.AreEqual(LiveSpot, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off(Alert)).Single());
            Assert.AreEqual(2, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off()).Count);
        }

        [TestMethod]
        public void ANestedChain_UnderAGatedParent_IsKept_WhenItIsTheWcidsOnlyPlace()
        {
            var rows = new FakeRows()
                .Place(500, new WcidPlacement(0x20200001, 8f, 9f, 1f))
                .Creates(500, 501, Scatter)
                .Creates(501, Mucker, Scatter);
            rows.Gates[500] = Alert;

            Assert.AreEqual(1, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off(Alert)).Count);
        }

        [TestMethod]
        public void ANestedChain_NeedsEveryEventOnItRunning()
        {
            var rows = WithALivePlace(new FakeRows()
                .Place(500, new WcidPlacement(0x20200001, 8f, 9f, 1f))
                .Creates(500, 501, Scatter)
                .Creates(501, Mucker, Scatter));
            rows.Gates[500] = Alert;
            rows.Gates[501] = Parade;

            Assert.AreEqual(LiveSpot, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off(Parade)).Single(), "the child's own event off");
            Assert.AreEqual(LiveSpot, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off(Alert)).Single(), "the parent's event off");
            Assert.AreEqual(2, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off()).Count, "both running");
        }

        [TestMethod]
        public void AGatedChild_UnderAnUngatedParent_IsDroppedByItsOwnEvent_WhenTheWcidHasALivePlace()
        {
            var rows = WithALivePlace(new FakeRows()
                .Place(500, new WcidPlacement(0x20200001, 8f, 9f, 1f))
                .Creates(500, 501, Scatter)
                .Creates(501, Mucker, Scatter));
            rows.Gates[501] = Alert;

            Assert.AreEqual(LiveSpot, GeneratorPlacementExpansion.Resolve(Mucker, rows, true, Off(Alert)).Single());
        }

        [TestMethod]
        public void OnePlaceReachedByAGatedAndAnUngatedGenerator_IsLive_WhileEitherSpawns()
        {
            // Generator 600 creates the Mucker and is only ever created by 700 (gated) and by 701 (ungated), both placed at the very same spot: one place, two chains.
            // A second, gated-only place proves the selection: the shared place is live, so it alone is returned.
            var rows = new FakeRows()
                .Place(700, new WcidPlacement(0x20200001, 8f, 9f, 1f))
                .Place(701, new WcidPlacement(0x20200001, 8f, 9f, 1f))
                .Creates(700, 600, Scatter)
                .Creates(701, 600, Scatter)
                .Creates(600, Mucker, Scatter)
                .Place(CampGen, new WcidPlacement(0xD85D0000, 29f, 11f, 8f))
                .Creates(CampGen, Mucker, Scatter);
            rows.Gates[700] = Alert;
            rows.Gates[CampGen] = Alert;

            var all = GeneratorPlacementExpansion.ResolveGated(Mucker, rows);

            Assert.AreEqual(2, all.All.Count, "the shared place and the camp");
            Assert.AreEqual(1, all.Live(Off(Alert)).Count, "the shared place stays (701 spawns it); the camp, gated only, goes");
            Assert.AreEqual(2, all.Live(Off()).Count);
        }

        [TestMethod]
        public void TheGatedResultAnswersFromTheEventPredicateEachTime()
        {
            var rows = WithALivePlace(GatedWorld());
            rows.Gates[CampGen] = Alert;
            var gated = GeneratorPlacementExpansion.ResolveGated(Mucker, rows);
            var off = true;

            Assert.AreEqual(1, gated.Live(e => off).Count);
            off = false;
            Assert.AreEqual(2, gated.Live(e => off).Count);
            off = true;
            Assert.AreEqual(1, gated.Live(e => off).Count);
            Assert.AreEqual(2, gated.All.Count, "the unfiltered expansion keeps every place whatever the events say");
        }

        // ---------------------------------------------------------------- the production source and its consumers

        private static IReadOnlyList<WcidPlacement> Await(WorldWcidPlacements source, uint wcid)
        {
            // The source loads on a background task and answers "still loading" until it is done: wait, bounded, instead of assuming it finished.
            var deadline = Environment.TickCount64 + 10_000;

            while (!source.TryGet(wcid, out var list))
            {
                Assert.IsTrue(Environment.TickCount64 < deadline, "the placement load did not finish within 10 s");
                System.Threading.Thread.Sleep(5);
            }

            source.TryGet(wcid, out var done);
            return done;
        }

        [TestMethod]
        public void TheProductionSource_AsksTheExpansion_SoOneLookupSeesTheDirectRowAndTheGeneratorSpawn()
        {
            var world = MosswartWorld();
            var source = new WorldWcidPlacements(w => GeneratorPlacementExpansion.Resolve(w, world));

            var list = Await(source, Mucker);

            CollectionAssert.AreEquivalent(new[] { 0u, CampGen }, list.Select(p => p.Via).ToList());
        }

        [TestMethod]
        public void TheWorldDatabaseLoader_ResolvesThroughTheExpansion()
        {
            // The thin wire the fake world above cannot reach: LoadFromWorldDatabase must hand the wcid to the expansion, not stop at the direct rows.
            var body = PooledLootSourceText.ExpressionBody(PooledLootSourceText.Read("Source/ACE.Server/QuestTracker/QuestPinPlanner.cs"), "LoadFromWorldDatabase(uint wcid)");

            StringAssert.Contains(body, "GeneratorPlacementExpansion.ResolveGated(wcid");
        }

        [TestMethod]
        public void TheWorldDatabaseLoader_PassesTheRotationSetting()
        {
            var body = PooledLootSourceText.ExpressionBody(PooledLootSourceText.Read("Source/ACE.Server/QuestTracker/QuestPinPlanner.cs"), "LoadFromWorldDatabase(uint wcid)");

            StringAssert.Contains(body, "GetBool(\"use_generator_rotation_offset\")");
        }

        [TestMethod]
        public void ARowWithNoAngles_IsPlacedUnrotated_AndAnglesAreNormalised()
        {
            Assert.AreEqual(Quaternion.Identity, WorldDatabaseWcidRows.Site(1, 0, 0, 0, null, 0f, 0f, 0f, 0f).Rotation);

            var turned = WorldDatabaseWcidRows.Site(1, 0, 0, 0, null, 0f, 0f, 2f, 2f).Rotation;

            Assert.AreEqual(1.0f, turned.Length(), 1e-5);
        }

        [TestMethod]
        public void TheDatabaseProfileRow_ReadsNullCellAndOriginAsZero()
        {
            var row = WorldWcidPlacements.ProfileRow(new ACE.Database.Models.World.WeeniePropertiesGenerator { ObjectId = CampGen, WhereCreate = Scatter });

            Assert.AreEqual(new GeneratorProfileRow(CampGen, Scatter, 0, 0f, 0f, 0f), row);
        }
    }
}
