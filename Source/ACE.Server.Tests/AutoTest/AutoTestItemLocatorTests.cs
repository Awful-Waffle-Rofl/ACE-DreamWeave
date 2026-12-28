using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using ACE.Database;
using ACE.Entity;
using ACE.Server.AutoTest;
using ACE.Server.QuestTracker.Portals.Nav;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoTest
{
    /// <summary>The pure half of the item locator (database rows to candidates, the stable order, the pick), the nav override, and the load cache the static answer sits behind.</summary>
    [TestClass]
    public class AutoTestItemLocatorTests
    {
        private static WorldDatabase.InstancePlacement Inst(uint guid, uint cell, ushort? realm = null) => new WorldDatabase.InstancePlacement(guid, cell, 1f, 2f, 3f, realm);

        private static WorldDatabase.InstanceLinkParent Link(uint child, uint parent, uint parentWcid, ushort? realm = null) => new WorldDatabase.InstanceLinkParent(child, realm, parent, parentWcid);

        // ---- Classify: the three static kinds

        [TestMethod]
        public void Classify_ALinkChildOfAGeneratorParent_IsLinked_AtItsOwnPlace_WithItsOwner()
        {
            var rows = new AutoTestItemRows
            {
                Instances = new[] { Inst(100, 0x01AD0001) },
                Links = new[] { Link(100, 99, 15759) },
                GeneratorParents = new HashSet<uint> { 15759 },
            };

            var c = AutoTestItemLocator.Classify(rows).Single();

            Assert.AreEqual(AutoTestItemKind.Linked, c.Kind);
            Assert.AreEqual(0x01AD0001u, c.Cell);
            Assert.AreEqual(15759u, c.GenWcid);
            Assert.AreEqual(99u, c.GenGuid, "the parent instance: the generator regen finds in the landblock");
            Assert.AreEqual(100u, c.ProfileId, "the child's own guid is the profile id the generator gives it");
            Assert.IsFalse(c.NoStamp);
        }

        [TestMethod]
        public void Classify_ALinkChildOfANonGeneratorParent_IsPlain_AndSoIsAnUnlinkedInstance()
        {
            var rows = new AutoTestItemRows
            {
                Instances = new[] { Inst(100, 0x01AD0001), Inst(101, 0x01AE0001) },
                Links = new[] { Link(100, 99, 4242) },                 // a door, say: not a generator
                GeneratorParents = new HashSet<uint> { 15759 },
            };

            var found = AutoTestItemLocator.Classify(rows);

            Assert.AreEqual(2, found.Count);
            Assert.IsTrue(found.All(c => c.Kind == AutoTestItemKind.Plain));
            Assert.IsTrue(found.All(c => c.NoStamp), "a plain placement's pickup does not stamp");
            Assert.IsTrue(found.All(c => c.GenWcid == 0 && c.GenGuid == 0));
        }

        [TestMethod]
        public void Classify_AGeneratorProfile_YieldsOneCandidatePerPlacementOfTheGenerator()
        {
            var rows = new AutoTestItemRows
            {
                Profiles = new[] { new AutoTestProfileRow(9000, 0, 0, 0, 0) },
                GeneratorPlacements = new Dictionary<uint, IReadOnlyList<WorldDatabase.InstancePlacement>>
                {
                    [9000] = new[] { Inst(500, 0x01AD0001), Inst(501, 0x01AE0001, realm: 5) },
                },
            };

            var found = AutoTestItemLocator.Classify(rows);

            Assert.AreEqual(2, found.Count);
            Assert.IsTrue(found.All(c => c.Kind == AutoTestItemKind.Generator && c.GenWcid == 9000 && !c.NoStamp));
            CollectionAssert.AreEquivalent(new uint[] { 500, 501 }, found.Select(c => c.GenGuid).ToArray());
            Assert.AreEqual((ushort)5, found.Single(c => c.GenGuid == 501).Realm);
            Assert.AreEqual((ushort)0, found.Single(c => c.GenGuid == 500).Realm, "a base row is realm 0, the convention goto npc uses");
        }

        [TestMethod]
        public void Classify_AProfileThatNamesACell_UsesIt_AndAGeneratorWithNoPlacementYieldsNothing()
        {
            var rows = new AutoTestItemRows
            {
                Profiles = new[] { new AutoTestProfileRow(9000, 0x01AF0001, 7f, 8f, 9f), new AutoTestProfileRow(9001, 0, 0, 0, 0) },
                GeneratorPlacements = new Dictionary<uint, IReadOnlyList<WorldDatabase.InstancePlacement>>
                {
                    [9000] = new[] { Inst(500, 0x01AD0001) },
                    [9001] = Array.Empty<WorldDatabase.InstancePlacement>(),
                },
            };

            var c = AutoTestItemLocator.Classify(rows).Single();

            Assert.AreEqual(0x01AF0001u, c.Cell);
            Assert.AreEqual(7f, c.X);
            Assert.AreEqual(500u, c.GenGuid, "the owner is still the placed generator");
        }

        [TestMethod]
        public void Classify_ALinkOnlyCountsInItsOwnRealm()
        {
            var rows = new AutoTestItemRows
            {
                Instances = new[] { Inst(100, 0x01AD0001), Inst(100, 0x01AD0001, realm: 3) },
                Links = new[] { Link(100, 99, 15759, realm: 3) },       // the link belongs to realm 3's copy only
                GeneratorParents = new HashSet<uint> { 15759 },
            };

            var found = AutoTestItemLocator.Classify(rows);

            Assert.AreEqual(AutoTestItemKind.Plain, found.Single(c => c.Realm == 0).Kind);
            Assert.AreEqual(AutoTestItemKind.Linked, found.Single(c => c.Realm == 3).Kind);
        }

        [TestMethod]
        public void Classify_TheOnboardingShape_26LinkedPlacementsOfOneGeneratorParent()
        {
            // 13239 (Leather Cap) in the retail world data: 26 placements, every one the child of a parent with wcid 15759 ("Linkable Item Generator"),
            // which has one generator profile row (the 3666 placeholder). Built here the same way: 26 linked, none plain, none direct-generator.
            var rows = new AutoTestItemRows
            {
                Instances = Enumerable.Range(0, 26).Select(i => Inst((uint)(1000 + i), 0x01AD0001 + (uint)i * 0x10000)).ToList(),
                Links = Enumerable.Range(0, 26).Select(i => Link((uint)(1000 + i), (uint)(2000 + i), 15759)).ToList(),
                GeneratorParents = new HashSet<uint> { 15759 },
            };

            var found = AutoTestItemLocator.Classify(rows);

            Assert.AreEqual(26, found.Count);
            Assert.IsTrue(found.All(c => c.Kind == AutoTestItemKind.Linked));
        }

        [TestMethod]
        public void Classify_AProfileThatNamesACellInAnotherLandblock_KeepsTheGeneratorsOwnCell_ForFindingIt()
        {
            var rows = new AutoTestItemRows
            {
                Profiles = new[] { new AutoTestProfileRow(9000, 0x01AF0001, 7f, 8f, 9f) },
                GeneratorPlacements = new Dictionary<uint, IReadOnlyList<WorldDatabase.InstancePlacement>> { [9000] = new[] { Inst(500, 0x01AD0001, realm: 4) } },
            };

            var c = AutoTestItemLocator.Classify(rows).Single();

            Assert.AreEqual(0x01AF0001u, c.Cell, "the item stands where the profile says");
            Assert.AreEqual(0x01AD0001u, c.GenCell, "the generator stands where it is placed");
            Assert.AreEqual((ushort)0x01AD, (ushort)(c.GeneratorPosition().Cell >> 16), "regen looks in the generator's landblock, not the item's");
            Assert.AreEqual((ushort)0x01AF, (ushort)(c.ToPosition().Cell >> 16));
            Assert.AreEqual((ushort)4, c.GeneratorPosition().RealmID);
        }

        [TestMethod]
        public void GeneratorPosition_FallsBackToTheItemsCell_WhenTheGeneratorsIsUnknown()
        {
            var c = new AutoTestItemCandidate(AutoTestItemKind.Linked, 0x01AD0001, 1, 2, 3, 0, 15759, 99, 100);

            Assert.AreEqual(c.ToPosition().Cell, c.GeneratorPosition().Cell);
        }

        [TestMethod]
        public void Classify_ATreasureProfile_IsNeverAnAnswer()
        {
            var treasure = (uint)ACE.Entity.Enum.RegenLocationType.SpecificTreasure;
            var rows = new AutoTestItemRows
            {
                Profiles = new[] { new AutoTestProfileRow(9000, 0, 0, 0, 0, treasure), new AutoTestProfileRow(9001, 0, 0, 0, 0, (uint)ACE.Entity.Enum.RegenLocationType.Specific) },
                GeneratorPlacements = new Dictionary<uint, IReadOnlyList<WorldDatabase.InstancePlacement>>
                {
                    [9000] = new[] { Inst(500, 0x01AD0001) },
                    [9001] = new[] { Inst(501, 0x01AE0001) },
                },
            };

            var c = AutoTestItemLocator.Classify(rows).Single();

            Assert.AreEqual(9001u, c.GenWcid);
        }

        // ---- the regen profile selection (the production RegenOn runs exactly this over its generator's profiles)

        private static AutoTestProfileFacts F(uint id, uint wcid, bool placeholder = false, bool maxed = false, bool treasure = false) => new AutoTestProfileFacts(id, wcid, placeholder, maxed, treasure);

        [TestMethod]
        public void RegenPlan_Generator_TakesEveryNonPlaceholderProfileOfTheWcid()
        {
            var profiles = new[] { F(0, 3666, placeholder: true), F(1, 13239), F(2, 13240), F(3, 13239) };

            var pick = AutoTestRegenPlan.Select(profiles, AutoTestItemKind.Generator, 13239, 0, room: 10);

            CollectionAssert.AreEqual(new[] { 1, 3 }, pick.Spawn.ToArray());
            Assert.AreEqual(0, pick.Present);
            Assert.AreEqual(2, pick.Eligible);
        }

        [TestMethod]
        public void RegenPlan_APlaceholderProfile_IsSkipped_EvenWhenItNamesTheWcid()
        {
            // The linkable generator's template profile can carry the item's own wcid; it is a template, never a spawn source.
            var pick = AutoTestRegenPlan.Select(new[] { F(0, 13239, placeholder: true), F(1000, 13239) }, AutoTestItemKind.Generator, 13239, 0, room: 10);

            CollectionAssert.AreEqual(new[] { 1 }, pick.Spawn.ToArray());
            Assert.AreEqual(1, pick.Eligible);
        }

        [TestMethod]
        public void RegenPlan_Linked_TakesOnlyTheProfileOfThatLinkChild()
        {
            // Two link children of the same generator both create wcid 13239: each has its own profile id (its instance guid).
            var profiles = new[] { F(0, 3666, placeholder: true), F(1000, 13239), F(1001, 13239) };

            var pick = AutoTestRegenPlan.Select(profiles, AutoTestItemKind.Linked, 13239, profileId: 1001, room: 10);

            CollectionAssert.AreEqual(new[] { 2 }, pick.Spawn.ToArray());
            Assert.AreEqual(1, pick.Eligible);
        }

        [TestMethod]
        public void RegenPlan_Live_UsesTheWcidRule_NotTheLinkRule()
        {
            var profiles = new[] { F(1000, 13239), F(1001, 13239) };

            var pick = AutoTestRegenPlan.Select(profiles, AutoTestItemKind.Live, 13239, profileId: 1001, room: 10);

            CollectionAssert.AreEqual(new[] { 0, 1 }, pick.Spawn.ToArray());
        }

        [TestMethod]
        public void RegenPlan_AMaxedProfileIsPresent_NotSpawned()
        {
            var pick = AutoTestRegenPlan.Select(new[] { F(1, 13239, maxed: true), F(2, 13239) }, AutoTestItemKind.Generator, 13239, 0, room: 10);

            CollectionAssert.AreEqual(new[] { 1 }, pick.Spawn.ToArray());
            Assert.AreEqual(1, pick.Present);
        }

        [TestMethod]
        public void RegenPlan_ATreasureProfileIsSkipped_AndNoEligibleProfileIsReportedAsNone()
        {
            var pick = AutoTestRegenPlan.Select(new[] { F(1, 13239, treasure: true), F(2, 3666, placeholder: true) }, AutoTestItemKind.Generator, 13239, 0, room: 10);

            Assert.AreEqual(0, pick.Eligible);
            Assert.AreEqual(0, pick.Spawn.Count);
        }

        [TestMethod]
        public void RegenPlan_NeverSpawnsPastTheGeneratorsOwnRoom()
        {
            var profiles = new[] { F(1, 13239), F(2, 13239), F(3, 13239) };

            var full = AutoTestRegenPlan.Select(profiles, AutoTestItemKind.Generator, 13239, 0, room: 0);
            Assert.AreEqual(0, full.Spawn.Count, "a generator at its MaxCreate spawns nothing");
            Assert.AreEqual(3, full.Present, "and reports the item as present");

            var two = AutoTestRegenPlan.Select(profiles, AutoTestItemKind.Generator, 13239, 0, room: 2);
            CollectionAssert.AreEqual(new[] { 0, 1 }, two.Spawn.ToArray());
            Assert.AreEqual(0, two.Present);
        }

        // ---- Order and Pick

        [TestMethod]
        public void Order_IsKindThenRealmThenPlace_AndDoesNotDependOnInputOrder()
        {
            var a = new AutoTestItemCandidate(AutoTestItemKind.Generator, 0x01AD0001, 1, 1, 1, 0, 9, 1);
            var b = new AutoTestItemCandidate(AutoTestItemKind.Generator, 0x01AD0001, 2, 1, 1, 0, 9, 1);
            var c = new AutoTestItemCandidate(AutoTestItemKind.Generator, 0x01AD0001, 1, 1, 1, 3, 9, 1);
            var d = new AutoTestItemCandidate(AutoTestItemKind.Linked, 0x01AC0001, 0, 0, 0, 0, 9, 1);
            var e = new AutoTestItemCandidate(AutoTestItemKind.Plain, 0x01AB0001, 0, 0, 0, 0);

            var expected = new[] { a, b, c, d, e };

            CollectionAssert.AreEqual(expected, AutoTestItemLocator.Order(new[] { e, d, c, b, a }).ToArray());
            CollectionAssert.AreEqual(expected, AutoTestItemLocator.Order(new[] { c, a, e, b, d }).ToArray());
        }

        [TestMethod]
        public void Pick_AnIndexIsTheStableEntry_OutOfRangeIsMinusOne_AndNoPositionIsEntryZero()
        {
            var list = new[]
            {
                new AutoTestItemCandidate(AutoTestItemKind.Plain, 0x01AD0001, 0, 0, 0, 0),
                new AutoTestItemCandidate(AutoTestItemKind.Plain, 0x01AE0001, 0, 0, 0, 0),
            };

            Assert.AreEqual(1, AutoTestItemLocator.Pick(list, true, 1, null));
            Assert.AreEqual(-1, AutoTestItemLocator.Pick(list, true, 2, null));
            Assert.AreEqual(0, AutoTestItemLocator.Pick(list, false, 0, null));
            Assert.AreEqual(-1, AutoTestItemLocator.Pick(Array.Empty<AutoTestItemCandidate>(), false, 0, null));
        }

        [TestMethod]
        public void Pick_Nearest_TiesGoToTheEarlierStableEntry()
        {
            var here = new Position(0x01AD0001, 5, 5, 0, 0, 0, 0, 1, Position.InstanceIDFromVars(0, 0, false));
            var list = new[]
            {
                new AutoTestItemCandidate(AutoTestItemKind.Plain, 0x01AD0001, 5, 9, 0, 0),    // 4 away
                new AutoTestItemCandidate(AutoTestItemKind.Plain, 0x01AD0001, 9, 5, 0, 0),    // 4 away too
                new AutoTestItemCandidate(AutoTestItemKind.Plain, 0x01AD0001, 5, 50, 0, 0),
            };

            Assert.AreEqual(0, AutoTestItemLocator.Pick(AutoTestItemLocator.Order(list).ToList(), false, 0, here));
        }

        [TestMethod]
        public void KindNames_AreTheWireWords()
        {
            CollectionAssert.AreEqual(new[] { "live", "generator", "linked", "plain" },
                new[] { AutoTestItemKind.Live, AutoTestItemKind.Generator, AutoTestItemKind.Linked, AutoTestItemKind.Plain }.Select(AutoTestItemLocator.Name).ToArray());
        }

        [TestMethod]
        public void NoStamp_IsPlain_AndALiveObjectNoGeneratorSpawned_Only()
        {
            Assert.IsTrue(new AutoTestItemCandidate(AutoTestItemKind.Plain, 1, 0, 0, 0, 0).NoStamp);
            Assert.IsTrue(new AutoTestItemCandidate(AutoTestItemKind.Live, 1, 0, 0, 0, 0, 0, 0, 0, 5).NoStamp);
            Assert.IsFalse(new AutoTestItemCandidate(AutoTestItemKind.Live, 1, 0, 0, 0, 0, 9, 77, 0, 5).NoStamp);
            Assert.IsFalse(new AutoTestItemCandidate(AutoTestItemKind.Generator, 1, 0, 0, 0, 0, 9, 77).NoStamp);
            Assert.IsFalse(new AutoTestItemCandidate(AutoTestItemKind.Linked, 1, 0, 0, 0, 0, 9, 77, 3).NoStamp);
        }

        // ---- the nav override

        private static Position Pos(float x) => new Position(0x01AD0001, x, 2, 3, 0, 0, 0, 1, Position.InstanceIDFromVars(2, 0, false));

        [TestMethod]
        public void NavOverride_TargetKey_FollowsThePlace_AndTheRealm()
        {
            var a = AutoTestNavOverride.TargetFor(Pos(1), "X");
            var b = AutoTestNavOverride.TargetFor(Pos(1), "Y");
            var c = AutoTestNavOverride.TargetFor(Pos(2), "X");

            Assert.AreEqual(a.Position.PositionX, b.Position.PositionX, "the label does not move the target");
            Assert.AreEqual(a.Position.Cell, b.Position.Cell);
            Assert.AreEqual(Pos(2).Cell, c.Position.Cell, "a different place is a different target");
            Assert.AreEqual((ushort)2, a.Realm);
            Assert.AreEqual("Test target", AutoTestNavOverride.TargetFor(Pos(1), null).Label);
        }

        [TestMethod]
        public void NavOverride_TryLookup_AnswersFound_WhileTheGateIsOpen_AndDropsItWhenItIsNot()
        {
            var o = new AutoTestNavOverride();
            var open = true;

            Assert.IsFalse(o.TryLookup(() => open, out _), "nothing set: the quest answers");

            var target = AutoTestNavOverride.TargetFor(Pos(1), "X");
            o.Set(target);

            Assert.IsTrue(o.TryLookup(() => open, out var look));
            Assert.AreEqual(NavLookupState.Found, look.State);
            Assert.AreSame(target, look.Target);

            open = false;
            Assert.IsFalse(o.TryLookup(() => open, out _));
            Assert.IsFalse(o.Active);

            open = true;
            Assert.IsFalse(o.TryLookup(() => open, out _), "not re-trusted when the gate reopens");
        }

        // ---- the load cache behind the static answer

        [TestMethod]
        public void LoadCache_AnswersNotYetThenTheValue_KeepsItForTheTtl_AndLogsAFailureAsEmpty()
        {
            var now = 0L;
            var loads = 0;
            using var gate = new ManualResetEventSlim(false);
            var cache = new AutoTestLoadCache<uint, IReadOnlyList<int>>(k => { gate.Wait(5000); loads++; return new[] { (int)k }; }, Array.Empty<int>(), k => "k" + k, () => now);

            Assert.IsFalse(cache.TryGet(7, out _), "the first ask starts the load and is not yet");
            Assert.IsFalse(cache.TryGet(7, out _), "still loading: no second load");

            gate.Set();

            IReadOnlyList<int> value = null;
            var deadline = Environment.TickCount64 + 5000;

            while (!cache.TryGet(7, out value) && Environment.TickCount64 < deadline)
                Thread.Sleep(5);

            CollectionAssert.AreEqual(new[] { 7 }, value.ToArray());
            Assert.AreEqual(1, loads);

            now += AutoTestLoadCache<uint, IReadOnlyList<int>>.TtlMs + 1;
            Assert.IsFalse(cache.TryGet(7, out _), "expired: asked again");

            var failing = new AutoTestLoadCache<uint, IReadOnlyList<int>>(k => throw new InvalidOperationException("db down"), Array.Empty<int>(), k => "k" + k);
            failing.TryGet(1, out _);
            deadline = Environment.TickCount64 + 5000;
            IReadOnlyList<int> empty = null;

            while (!failing.TryGet(1, out empty) && Environment.TickCount64 < deadline)
                Thread.Sleep(5);

            Assert.AreEqual(0, empty.Count, "a failed load is no placements, not an exception on the player's queue");
        }
    }
}
