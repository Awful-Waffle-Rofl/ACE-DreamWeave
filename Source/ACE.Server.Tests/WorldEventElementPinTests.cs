using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.Command.Handlers;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// "--element": argument parsing, which sources host a pinned element, the decor style the pin selects, and the composer's refusal.
    /// All pure; the Active-edge wiring is pinned by a source scan of WorldEvent.cs.
    /// </summary>
    [TestClass]
    public class WorldEventElementPinTests
    {
        private static readonly string[] Quad = { "frost", "acid", "fire", "lightning" };

        private static SourceThemeDef SkyRift() => new SourceThemeDef
        {
            Id = "sky_rift",
            Hazard = new HazardDef { Kind = "wisps", StyleElements = Quad.ToList() },
            DecorStyles = Quad.Select((_, i) => new List<uint> { (uint)(100 + i) }).ToList()
        };

        private static SourceThemeDef Portal(string element) => new SourceThemeDef
        {
            Id = "element_portal_" + element,
            Hazard = new HazardDef { Kind = "wisps", Element = element }
        };

        private static SourceThemeDef Plain() => new SourceThemeDef { Id = "plain" };

        // ---- parsing ----

        [TestMethod]
        public void Args_ElementIsParsedAndLowercased()
        {
            Assert.IsTrue(WorldEventCommands.TryParseStartArgs(new[] { "--here", "--element", "FROST" }, out var parsed, out var error), error);
            Assert.AreEqual("frost", parsed.Element);
        }

        [TestMethod]
        public void Args_ElementDefaultsToNull()
        {
            Assert.IsTrue(WorldEventCommands.TryParseStartArgs(new[] { "--here" }, out var parsed, out var error), error);
            Assert.IsNull(parsed.Element);
        }

        [TestMethod]
        public void Args_UnknownElementIsRefusedNamingTheWords()
        {
            Assert.IsFalse(WorldEventCommands.TryParseStartArgs(new[] { "--here", "--element", "plasma" }, out _, out var error));
            StringAssert.Contains(error, "frost");
        }

        [TestMethod]
        public void Args_ElementWithoutValueIsRefused()
        {
            Assert.IsFalse(WorldEventCommands.TryParseStartArgs(new[] { "--here", "--element" }, out _, out _));
        }

        [TestMethod]
        public void Normalize_BlankIsNoPin()
        {
            Assert.IsTrue(WorldEventElementPin.TryNormalize("  ", out var n, out var e));
            Assert.IsNull(n);
            Assert.IsNull(e);
        }

        [TestMethod]
        public void Dry_LineShowsThePinnedElement()
        {
            var line = WorldEventCommands.DryRunLines(string.Empty, WorldEventTestComposition(), "frost").First();
            StringAssert.Contains(line, "element=frost");
            Assert.IsFalse(WorldEventCommands.DryRunLines(string.Empty, WorldEventTestComposition()).First().Contains("element="));
        }

        private static WorldEventComposition WorldEventTestComposition() =>
            new WorldEventComposition(SkyRift(), null, null, new GoalDef { Id = "kill_count" }, null, null, null, null);

        // ---- hosting and refusal ----

        [TestMethod]
        public void SkyRift_HostsEveryStyleElement()
        {
            CollectionAssert.AreEqual(Quad, WorldEventElementPin.HostedElements(SkyRift()).ToArray());
            Assert.IsNull(WorldEventElementPin.Refusal(SkyRift(), "frost"));
        }

        [TestMethod]
        public void SkyRift_RefusesElementWithNoStyle_ListingValidOnes()
        {
            var reason = WorldEventElementPin.Refusal(SkyRift(), "earth");
            StringAssert.Contains(reason, "sky_rift");
            StringAssert.Contains(reason, "frost, acid, fire, lightning");
        }

        [TestMethod]
        public void FixedElementSource_AcceptsOnlyItsOwn()
        {
            Assert.IsNull(WorldEventElementPin.Refusal(Portal("fire"), "fire"));
            StringAssert.Contains(WorldEventElementPin.Refusal(Portal("fire"), "frost"), "valid for it: fire");
        }

        [TestMethod]
        public void SourceWithoutElement_Refuses()
        {
            StringAssert.Contains(WorldEventElementPin.Refusal(Plain(), "frost"), "no element");
        }

        [TestMethod]
        public void NoPin_NeverRefuses()
        {
            Assert.IsNull(WorldEventElementPin.Refusal(Plain(), null));
            Assert.IsTrue(WorldEventElementPin.Hosts(Plain(), ""));
        }

        // ---- style pick ----

        [TestMethod]
        public void PickStyleIndex_ReturnsTheMatchingStyle_ForEverySeed()
        {
            for (var seed = 0; seed < 50; seed++)
            {
                for (var e = 0; e < Quad.Length; e++)
                    Assert.AreEqual(e, WorldEventElementPin.PickStyleIndex(Quad, 4, Quad[e], new Random(seed)));
            }
        }

        [TestMethod]
        public void PickStyleIndex_PicksAmongDuplicatesOnly()
        {
            var styles = new[] { "frost", "fire", "frost", "acid" };
            var seen = new HashSet<int>();

            for (var seed = 0; seed < 50; seed++)
                seen.Add(WorldEventElementPin.PickStyleIndex(styles, 4, "frost", new Random(seed)));

            CollectionAssert.AreEquivalent(new[] { 0, 2 }, seen.ToArray());
        }

        [TestMethod]
        public void PickStyleIndex_NoPinOrNoMatchIsMinusOne()
        {
            Assert.AreEqual(-1, WorldEventElementPin.PickStyleIndex(Quad, 4, null, new Random(1)));
            Assert.AreEqual(-1, WorldEventElementPin.PickStyleIndex(Quad, 4, "earth", new Random(1)));
        }

        [TestMethod]
        public void PickStyleIndex_IgnoresStyleElementsBeyondTheStyleCount()
        {
            Assert.AreEqual(-1, WorldEventElementPin.PickStyleIndex(Quad, 2, "fire", new Random(1)));
        }

        [TestMethod]
        public void PinnedStyleResolvesTheMatchingHazardElement()
        {
            var plan = new WorldEventHazardPlan { StyleElements = Quad.ToList() };
            var index = WorldEventElementPin.PickStyleIndex(Quad, 4, "frost", new Random(7));

            Assert.AreEqual(WorldEventHazardElement.Frost, WorldEventHazards.ResolveElement(plan, index, new Random(1)));
        }

        // ---- hazard element resolution ----

        [TestMethod]
        public void ResolveElement_PinWinsWhenNoStyleWasPicked()
        {
            var plan = new WorldEventHazardPlan { StyleElements = Quad.ToList() };

            for (var seed = 0; seed < 30; seed++)
                Assert.AreEqual(WorldEventHazardElement.Frost, WorldEventHazards.ResolveElement(plan, -1, new Random(seed), "frost"));
        }

        [TestMethod]
        public void ResolveElement_FixedElementBeatsThePin()
        {
            var plan = new WorldEventHazardPlan { FixedElement = WorldEventHazardElement.Fire };

            Assert.AreEqual(WorldEventHazardElement.Fire, WorldEventHazards.ResolveElement(plan, -1, new Random(1), "frost"));
        }

        [TestMethod]
        public void ResolveElement_WithoutAPinKeepsTheStyleThenTheRandomRoll()
        {
            var plan = new WorldEventHazardPlan { StyleElements = Quad.ToList() };
            var all = (WorldEventHazardElement[])Enum.GetValues(typeof(WorldEventHazardElement));

            Assert.AreEqual(WorldEventHazardElement.Fire, WorldEventHazards.ResolveElement(plan, 2, new Random(1)));

            for (var seed = 0; seed < 20; seed++)
                Assert.AreEqual(all[new Random(seed).Next(all.Length)], WorldEventHazards.ResolveElement(plan, -1, new Random(seed)));
        }

        [TestMethod]
        public void StartHazard_PassesTheRequestsPinToResolveElement()
        {
            var body = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEvent.cs");
            StringAssert.Contains(body, "hazardRng, Request?.Element)");
        }

        // ---- composer (real TryCompose) ----

        private static WorldEventAxisStore ComposerStoreWithElements(bool ambushHostsStyles)
        {
            var store = WorldEventInertObjectiveTests.ComposerStore();
            store.Sources["element_portal_fire"].Hazard = new HazardDef { Kind = "wisps", Element = "fire" };

            if (ambushHostsStyles)
            {
                store.Sources["ambush"].Hazard = new HazardDef { Kind = "wisps", StyleElements = Quad.ToList() };
                store.Sources["ambush"].DecorStyles = Quad.Select((_, i) => new List<uint> { (uint)(100 + i) }).ToList();
            }

            return store;
        }

        private static WorldEventRequest ComposeRequest(bool random, string source, string element, string goal = null)
        {
            return new WorldEventRequest
            {
                Random = random,
                SourceId = source,
                FamilyIds = random ? new List<string>() : new List<string> { "emberwrought" },
                GoalId = goal,
                Element = element,
                AnchorPosition = new ACE.Entity.Position(0x016C019E, 10f, 10f, 0f, 0f, 0f, 0f, 1f, 0),
                AnchorLabel = "the test anchor",
                Invoker = "test"
            };
        }

        [TestMethod]
        public void Compose_PinnedSourceWithTheWrongElement_RefusesListingTheValidOnes()
        {
            Assert.IsFalse(WorldEventComposer.TryCompose(ComposerStoreWithElements(false), WorldEventInertObjectiveTests.ComposerCatalog(),
                ComposeRequest(false, "element_portal_fire", "frost", "kill_count"), out _, out var error));
            StringAssert.Contains(error, "valid for it: fire");

            Assert.IsTrue(WorldEventComposer.TryCompose(ComposerStoreWithElements(false), WorldEventInertObjectiveTests.ComposerCatalog(),
                ComposeRequest(false, "element_portal_fire", "fire", "kill_count"), out _, out error), error);
        }

        [TestMethod]
        public void Compose_RandomWithAPinnedSourceThatCannotHostTheElement_GivesTheValidElementsRefusal()
        {
            Assert.IsFalse(WorldEventComposer.TryCompose(ComposerStoreWithElements(false), WorldEventInertObjectiveTests.ComposerCatalog(),
                ComposeRequest(true, "element_portal_fire", "frost"), out _, out var error, new Random(1)));
            StringAssert.Contains(error, "valid for it: fire");

            Assert.IsFalse(WorldEventComposer.TryCompose(ComposerStoreWithElements(false), WorldEventInertObjectiveTests.ComposerCatalog(),
                ComposeRequest(true, "ambush", "frost"), out _, out error, new Random(1)));
            StringAssert.Contains(error, "has no element");
        }

        [TestMethod]
        public void Compose_RandomWithAHostedPinnedSource_StillComposes()
        {
            Assert.IsTrue(WorldEventComposer.TryCompose(ComposerStoreWithElements(false), WorldEventInertObjectiveTests.ComposerCatalog(),
                ComposeRequest(true, "element_portal_fire", "fire"), out var composition, out var error, new Random(1)), error);
            Assert.AreEqual("element_portal_fire", composition.Source.Id);
        }

        [TestMethod]
        public void Compose_RandomWithAnElement_OnlyRollsSourcesThatHostIt()
        {
            var catalog = WorldEventInertObjectiveTests.ComposerCatalog();
            var frostSources = new HashSet<string>();
            var fireSources = new HashSet<string>();

            for (var seed = 0; seed < 60; seed++)
            {
                Assert.IsTrue(WorldEventComposer.TryCompose(ComposerStoreWithElements(true), catalog,
                    ComposeRequest(true, null, "frost"), out var frost, out var error, new Random(seed)), error);
                frostSources.Add(frost.Source.Id);

                Assert.IsTrue(WorldEventComposer.TryCompose(ComposerStoreWithElements(true), catalog,
                    ComposeRequest(true, null, "fire"), out var fire, out error, new Random(seed)), error);
                fireSources.Add(fire.Source.Id);
            }

            CollectionAssert.AreEquivalent(new[] { "ambush" }, frostSources.ToArray());
            CollectionAssert.AreEquivalent(new[] { "ambush", "element_portal_fire" }, fireSources.ToArray());
        }

        [TestMethod]
        public void Compose_RandomWhereNoSourceHostsTheElement_Refuses()
        {
            Assert.IsFalse(WorldEventComposer.TryCompose(ComposerStoreWithElements(false), WorldEventInertObjectiveTests.ComposerCatalog(),
                ComposeRequest(true, null, "frost"), out _, out var error, new Random(1)));
            Assert.IsFalse(string.IsNullOrEmpty(error));
        }

        /// <summary>
        /// Golden from origin/master (pre-change composer, captured by running this same loop there on the stock fixture):
        /// an unpinned random composition draws the same source, goal and family for seeds 0..19.
        /// </summary>
        private static readonly string[] UnpinnedGolden =
        {
            "0|True|element_portal_fire|kill_count|emberwrought",
            "1|True|ambush|kill_count|emberwrought",
            "2|True|element_portal_fire|destroy_source|emberwrought",
            "3|True|ambush|kill_count|emberwrought",
            "4|True|element_portal_fire|kill_boss|emberwrought",
            "5|True|ambush|kill_count|emberwrought",
            "6|True|element_portal_fire|kill_count|emberwrought",
            "7|True|ambush|kill_count|emberwrought",
            "8|True|element_portal_fire|kill_boss|emberwrought",
            "9|True|ambush|kill_count|emberwrought",
            "10|True|element_portal_fire|kill_count|emberwrought",
            "11|True|ambush|kill_count|emberwrought",
            "12|True|element_portal_fire|destroy_source|emberwrought",
            "13|True|element_portal_fire|kill_count|emberwrought",
            "14|True|ambush|kill_count|emberwrought",
            "15|True|element_portal_fire|destroy_source|emberwrought",
            "16|True|ambush|kill_count|emberwrought",
            "17|True|element_portal_fire|kill_boss|emberwrought",
            "18|True|ambush|kill_count|emberwrought",
            "19|True|element_portal_fire|destroy_source|emberwrought"
        };

        [TestMethod]
        public void Compose_UnpinnedRandom_MatchesOriginMasterGolden()
        {
            var lines = new List<string>();

            for (var seed = 0; seed < 20; seed++)
            {
                var ok = WorldEventComposer.TryCompose(WorldEventInertObjectiveTests.ComposerStore(), WorldEventInertObjectiveTests.ComposerCatalog(),
                    ComposeRequest(true, null, null), out var c, out var err, new Random(seed));
                lines.Add($"{seed}|{ok}|{(ok ? c.Source.Id + "|" + c.Goal.Id + "|" + string.Join("+", c.Families.Select(f => f.Id)) : err)}");
            }

            CollectionAssert.AreEqual(UnpinnedGolden, lines.ToArray());
        }

        // ---- wiring ----

        [TestMethod]
        public void ActiveEdge_UsesThePinBeforeTheRandomPick()
        {
            var body = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEvent.cs");
            StringAssert.Contains(body, "WorldEventElementPin.PickStyleIndex(");
            StringAssert.Contains(body, "Request?.Element");
        }

        [TestMethod]
        public void Admin_BodyElementReachesTheRequest()
        {
            var body = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventAdminService.cs");
            StringAssert.Contains(body, "Element = element,");
        }
    }
}
