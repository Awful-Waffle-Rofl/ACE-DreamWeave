using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.ThreadDungeons;
using ACE.Server.ThreadDungeons.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// The press's Lure slot (Encounter Lures, Task 3): a seventh component type "lure" that sits OUTSIDE the
    /// nine-slot RNG board. A loaded Lure is copied into the pressed spec's lure= field with ZERO random draws,
    /// an empty Lure slot resolves to nothing, and nothing ever auto-fills it.
    ///
    /// Shipped attunement rows for the Lures land in a later task, so these tests add a hand-built Lure
    /// component (the reserved Taut Skyward wcid) to the SHIPPED components: the board around it is the real one.
    /// Pure: no world, no database, no PropertyManager read (ComposeLimits is the tunable-free half of BuildLimits).
    /// </summary>
    [TestClass]
    public class LurePressTests
    {
        private const uint LureWcid = 1008710;          // Taut Lure of the Skyward Trial (reserved id)
        private const uint WaywardLureWcid = 1008700;   // Lure of the Wayward Path (reserved id)

        private const string BaseSpec = "v2|dg=any|lvl=325|tier=8|fam=any|seed=0|mods=|press=0|lock=|load=";

        private static readonly IReadOnlyList<(uint Wcid, int Doses)> NonLureLoad =
            new List<(uint, int)> { (1650, 2), (746, 1), (687, 1) };

        private static ComponentDef LureComponent(uint wcid, string name, string kind, bool taut)
            => new ComponentDef
            {
                Wcid = wcid,
                Name = name,
                Type = RawFragmentRules.LureType,
                Dose = 1,
                Limit = RawFragmentRules.LureSlots,
                Ops = new List<OpDef> { new OpDef { Op = AttunementOps.Lure, Kind = kind, Taut = taut } },
            };

        /// <summary>The shipped components plus two hand-built Lures (Taut Skyward, Wayward).</summary>
        private static AttunementDef DefsWithLures(ThreadDungeonStore store)
        {
            var all = store.Attunement.Components.Values.ToDictionary(c => c.Wcid);
            all[LureWcid] = LureComponent(LureWcid, "Taut Lure of the Skyward Trial", JumpEncounterType.KindName, true);
            all[WaywardLureWcid] = LureComponent(WaywardLureWcid, "Lure of the Wayward Path", null, false);
            return new AttunementDef(all, new Dictionary<string, string>(store.Attunement.ColorModifier));
        }

        private static DungeonGemSpec Base()
        {
            Assert.IsTrue(DungeonGemSpec.TryParse(BaseSpec, out var spec, out var error), error);
            return spec;
        }

        private static PressState Press(ThreadDungeonStore store, AttunementDef defs, DungeonGemSpec spec, int seed,
            out IReadOnlyList<DoseLogEntry> log)
            => RawFragmentRules.Resolve(new PressState(spec, 3), defs, store.Modifiers,
                FragmentPressStation.ComposeLimits(4, 0.5), new Random(seed), out log);

        // ---- the slot takes no draw ------------------------------------------------------------------

        [TestMethod]
        public void A_lure_takes_no_draw_and_the_rest_of_the_board_is_unchanged()
        {
            var store = ThreadDungeonStoreTests.LoadShipped();
            var defs = DefsWithLures(store);

            foreach (var seed in new[] { 1, 7, 42, 1234, 99991 })
            {
                var a = Press(store, defs, Base().WithLoad(NonLureLoad), seed, out var logA);
                var b = Press(store, defs, Base().WithLoad(NonLureLoad.Append((LureWcid, 1)).ToList()), seed, out var logB);

                // seed= is the LAST draw of Resolve, so an identical serialization (seed included) proves the
                // lure consumed no Random call anywhere before it.
                Assert.AreEqual(a.Spec.WithLure(null).Serialize(), b.Spec.WithLure(null).Serialize(), $"seed {seed}");
                Assert.AreEqual(a.Entries, b.Entries, $"seed {seed}");
                CollectionAssert.AreEqual(logA.Select(d => d.Slot + ":" + d.Wcid).ToArray(),
                    logB.Select(d => d.Slot + ":" + d.Wcid).ToArray(), "no dose log entry for the lure");

                Assert.AreEqual(new LureTag(JumpEncounterType.KindName, true, LureWcid), b.Spec.Lure);
                Assert.IsNull(a.Spec.Lure);
            }
        }

        [TestMethod]
        public void A_lure_loaded_first_still_takes_no_draw()
        {
            var store = ThreadDungeonStoreTests.LoadShipped();
            var defs = DefsWithLures(store);

            var a = Press(store, defs, Base().WithLoad(NonLureLoad), 42, out _);
            var b = Press(store, defs, Base().WithLoad(new[] { (WaywardLureWcid, 1) }.Concat(NonLureLoad).ToList()), 42, out _);

            Assert.AreEqual(a.Spec.Serialize(), b.Spec.WithLure(null).Serialize());
            Assert.AreEqual(new LureTag(null, false, WaywardLureWcid), b.Spec.Lure);
        }

        [TestMethod]
        public void An_empty_lure_slot_resolves_to_nothing()
        {
            var store = ThreadDungeonStoreTests.LoadShipped();
            var defs = DefsWithLures(store);

            for (var seed = 0; seed < 200; seed++)
            {
                var pressed = Press(store, defs, Base().WithLoad(NonLureLoad), seed, out _);
                Assert.IsNull(pressed.Spec.Lure, $"seed {seed}");

                var bare = Press(store, defs, Base(), seed, out _);
                Assert.IsNull(bare.Spec.Lure, $"bare, seed {seed}");
            }
        }

        [TestMethod]
        public void ResolveSlots_never_offers_a_lure_type_slot()
        {
            var store = ThreadDungeonStoreTests.LoadShipped();
            var defs = DefsWithLures(store);
            var withLure = NonLureLoad.Append((LureWcid, 1)).ToList();

            for (var seed = 0; seed < 200; seed++)
            {
                var empty = RawFragmentRules.ResolveSlots(new List<(uint, int)>(), defs, store.Modifiers, new Random(seed));
                var loaded = RawFragmentRules.ResolveSlots(withLure, defs, store.Modifiers, new Random(seed));

                Assert.IsFalse(empty.Any(s => s.Type == RawFragmentRules.LureType), $"empty load, seed {seed}");
                Assert.IsFalse(loaded.Any(s => s.Type == RawFragmentRules.LureType), $"lure load, seed {seed}");
                Assert.AreEqual(RawFragmentRules.SlotOrder.Count, empty.Count);
                Assert.AreEqual(RawFragmentRules.SlotOrder.Count, loaded.Count);
            }
        }

        [TestMethod]
        public void ResolveLure_reads_the_first_lure_in_load_order_and_ignores_everything_else()
        {
            var store = ThreadDungeonStoreTests.LoadShipped();
            var defs = DefsWithLures(store);

            Assert.IsNull(RawFragmentRules.ResolveLure(NonLureLoad, defs));
            Assert.IsNull(RawFragmentRules.ResolveLure(new List<(uint, int)>(), defs));
            Assert.IsNull(RawFragmentRules.ResolveLure(null, defs));
            Assert.IsNull(RawFragmentRules.ResolveLure(new List<(uint, int)> { (LureWcid, 1) }, null));

            var load = new List<(uint, int)> { (1650, 1), (WaywardLureWcid, 1), (LureWcid, 1) };
            Assert.AreEqual(new LureTag(null, false, WaywardLureWcid), RawFragmentRules.ResolveLure(load, defs));
        }

        [TestMethod]
        public void The_board_slot_counts_add_one_lure_slot_and_leave_the_rng_board_alone()
        {
            Assert.AreEqual(1, RawFragmentRules.LureSlots);
            Assert.AreEqual(RawFragmentRules.LureSlots, RawFragmentRules.BoardSlotCounts[RawFragmentRules.LureType]);
            Assert.IsFalse(RawFragmentRules.SlotCounts.ContainsKey(RawFragmentRules.LureType));
            Assert.IsFalse(RawFragmentRules.SlotOrder.Contains(RawFragmentRules.LureType));
            Assert.AreEqual(RawFragmentRules.SlotCounts.Count + 1, RawFragmentRules.BoardSlotCounts.Count);
            foreach (var kv in RawFragmentRules.SlotCounts)
                Assert.AreEqual(kv.Value, RawFragmentRules.BoardSlotCounts[kv.Key], kv.Key);
        }

        // ---- loading ---------------------------------------------------------------------------------

        [TestMethod]
        public void A_second_lure_is_refused_over_limit()
        {
            var store = ThreadDungeonStoreTests.LoadShipped();
            var defs = DefsWithLures(store);

            Assert.AreEqual(LoadRefusal.None, RawFragmentRules.CanLoad(Base(), defs, LureWcid, 1, out var lure, out _));
            var loaded = RawFragmentRules.Load(Base(), lure);

            Assert.AreEqual(LoadRefusal.OverLimit, RawFragmentRules.CanLoad(loaded, defs, WaywardLureWcid, 1, out _, out var refusal));
            Assert.AreEqual(RawFragmentRules.RefuseOverLimit, refusal);
            Assert.AreEqual(LoadRefusal.OverLimit, RawFragmentRules.CanLoad(loaded, defs, LureWcid, 1, out _, out _));
        }

        [TestMethod]
        public void A_guide_fragment_refuses_a_lure_at_load()
        {
            var store = ThreadDungeonStoreTests.LoadShipped();
            var defs = DefsWithLures(store);
            var guideSpec = Base().WithGuide(new GuideTag(400, 1, 0x50000001));

            Assert.AreEqual(LoadRefusal.GuideRefusesLure, RawFragmentRules.CanLoad(guideSpec, defs, LureWcid, 1, out _, out var r));
            Assert.AreEqual(RawFragmentRules.RefuseGuideTakesNoLure, r);

            // Checked right after NotAComponent: a short stack on a guide fragment still says the guide refusal.
            Assert.AreEqual(LoadRefusal.GuideRefusesLure, RawFragmentRules.CanLoad(guideSpec, defs, LureWcid, 0, out _, out _));

            // Positive controls: the same guide fragment still takes an ordinary taper, and a plain fragment takes the lure.
            Assert.AreEqual(LoadRefusal.None, RawFragmentRules.CanLoad(guideSpec, defs, 1650, 1, out _, out _));
            Assert.AreEqual(LoadRefusal.None, RawFragmentRules.CanLoad(Base(), defs, LureWcid, 1, out _, out _));

            // Unmapped still wins over the guide refusal.
            Assert.AreEqual(LoadRefusal.NotAComponent, RawFragmentRules.CanLoad(guideSpec, defs, 9999999, 1, out _, out _));
        }

        [TestMethod]
        public void A_mold_imprint_with_a_lure_needs_a_held_lure()
        {
            var store = ThreadDungeonStoreTests.LoadShipped();
            var defs = DefsWithLures(store);
            var imprint = new List<(uint, int)> { (1650, 1), (LureWcid, 1) };

            var shortPlan = FragmentMoldRules.PlanImprint(Base(), imprint, defs, w => w == 1650 ? 5 : 0);
            Assert.AreEqual(ImprintOutcome.Shortage, shortPlan.Outcome);
            CollectionAssert.AreEqual(new[] { (LureWcid, 1) }, shortPlan.Shortages.ToArray());

            var ready = FragmentMoldRules.PlanImprint(Base(), imprint, defs, w => 5);
            Assert.AreEqual(ImprintOutcome.Ready, ready.Outcome);
            CollectionAssert.Contains(ready.Needs.ToArray(), (LureWcid, 1));

            // A guide fragment cannot take the imprint at all.
            var guide = FragmentMoldRules.PlanImprint(Base().WithGuide(new GuideTag(400, 1, 0x50000001)), imprint, defs, w => 5);
            Assert.AreEqual(ImprintOutcome.Refused, guide.Outcome);
            Assert.AreEqual(RawFragmentRules.RefuseGuideTakesNoLure, guide.Refusal);
        }

        // ---- lint rules 25-27 --------------------------------------------------------------------------

        private const string EmptyIndex = "{\"dungeons\":[]}";
        private const string EmptyBosses = "{\"bosses\":[]}";

        private const string OneModifier =
            "{\"modifiers\":[{\"id\":\"savage\",\"display\":\"Savage\",\"rarity\":\"common\",\"target\":\"monster\"," +
            "\"minMagnitude\":1,\"maxMagnitude\":2,\"monsterEffectKind\":\"damage_rating\",\"rewardXpKind\":\"constant\",\"rewardXpBase\":1.0}],\"xpLadder\":[]}";

        private static ThreadDungeonStore ParseOne(string componentJson)
            => ThreadDungeonStore.Parse(EmptyIndex, EmptyBosses, OneModifier, new Dictionary<string, string>(),
                attunementJson: "{\"version\":1,\"colors\":[],\"components\":[" + componentJson + "]}");

        [DataTestMethod]
        // Rule 25: a lure component carries exactly one op, and that op is "lure".
        [DataRow("{\"wcid\":1008710,\"name\":\"L\",\"type\":\"lure\",\"dose\":1,\"limit\":1,\"ops\":[{\"op\":\"lure\",\"kind\":\"jump\",\"weight\":1},{\"op\":\"lure\",\"kind\":\"golem\",\"weight\":1}]}", "exactly one op")]
        [DataRow("{\"wcid\":1008710,\"name\":\"L\",\"type\":\"lure\",\"dose\":1,\"limit\":1,\"ops\":[{\"op\":\"nothing\",\"weight\":1}]}", "exactly one op")]
        [DataRow("{\"wcid\":1008710,\"name\":\"L\",\"type\":\"lure\",\"dose\":1,\"limit\":1,\"ops\":[{\"op\":\"lure\",\"kind\":\"jump\",\"weight\":1},{\"op\":\"nothing\",\"weight\":0}]}", "exactly one op")]
        // Rule 26: an op "lure" on any other type.
        [DataRow("{\"wcid\":1650,\"name\":\"Red Taper\",\"type\":\"taper\",\"dose\":1,\"limit\":4,\"ops\":[{\"op\":\"lure\",\"kind\":\"jump\",\"weight\":1}]}", "only a 'lure' component")]
        [DataRow("{\"wcid\":1650,\"name\":\"Red Taper\",\"type\":\"taper\",\"dose\":1,\"limit\":4,\"ops\":[{\"op\":\"add_or_raise\",\"modifier\":\"savage\",\"weight\":1},{\"op\":\"lure\",\"weight\":1}]}", "only a 'lure' component")]
        // Rule 27: a kind that is not absent and not lureable, or taut with no kind.
        [DataRow("{\"wcid\":1008710,\"name\":\"L\",\"type\":\"lure\",\"dose\":1,\"limit\":1,\"ops\":[{\"op\":\"lure\",\"kind\":\"peddler\",\"weight\":1}]}", "lure kind")]
        [DataRow("{\"wcid\":1008710,\"name\":\"L\",\"type\":\"lure\",\"dose\":1,\"limit\":1,\"ops\":[{\"op\":\"lure\",\"kind\":\"any\",\"weight\":1}]}", "lure kind")]
        [DataRow("{\"wcid\":1008710,\"name\":\"L\",\"type\":\"lure\",\"dose\":1,\"limit\":1,\"ops\":[{\"op\":\"lure\",\"kind\":\"Jump\",\"weight\":1}]}", "lure kind")]
        [DataRow("{\"wcid\":1008710,\"name\":\"L\",\"type\":\"lure\",\"dose\":1,\"limit\":1,\"ops\":[{\"op\":\"lure\",\"kind\":\"\",\"weight\":1}]}", "lure kind")]
        [DataRow("{\"wcid\":1008710,\"name\":\"L\",\"type\":\"lure\",\"dose\":1,\"limit\":1,\"ops\":[{\"op\":\"lure\",\"taut\":true,\"weight\":1}]}", "taut lure")]
        public void Malformed_lure_components_are_dropped(string componentJson, string fragment)
        {
            var store = ParseOne(componentJson);

            Assert.AreEqual(0, store.Attunement.Components.Count, string.Join(" | ", store.Diagnostics));
            Assert.IsTrue(store.Diagnostics.Any(d => d.Contains(fragment)),
                $"expected a diagnostic containing '{fragment}', got: {string.Join(" | ", store.Diagnostics)}");
        }

        [DataTestMethod]
        [DataRow("{\"wcid\":1008700,\"name\":\"Lure of the Wayward Path\",\"type\":\"lure\",\"dose\":1,\"limit\":1,\"ops\":[{\"op\":\"lure\",\"weight\":1}]}", null, false)]
        [DataRow("{\"wcid\":1008703,\"name\":\"Lure of the Skyward Trial\",\"type\":\"lure\",\"dose\":1,\"limit\":1,\"ops\":[{\"op\":\"lure\",\"kind\":\"jump\",\"weight\":1}]}", "jump", false)]
        [DataRow("{\"wcid\":1008710,\"name\":\"Taut Lure of the Skyward Trial\",\"type\":\"lure\",\"dose\":1,\"limit\":1,\"ops\":[{\"op\":\"lure\",\"kind\":\"jump\",\"taut\":true,\"weight\":1}]}", "jump", true)]
        [DataRow("{\"wcid\":1008706,\"name\":\"Taut Lure of the Wayfarer's Shrine\",\"type\":\"lure\",\"dose\":1,\"limit\":1,\"ops\":[{\"op\":\"lure\",\"kind\":\"shrine\",\"taut\":true,\"weight\":1}]}", "shrine", true)]
        public void Well_formed_lure_components_load(string componentJson, string kind, bool taut)
        {
            var store = ParseOne(componentJson);

            Assert.AreEqual(0, store.Diagnostics.Count, string.Join(" | ", store.Diagnostics));
            var component = store.Attunement.Components.Values.Single();
            Assert.AreEqual(RawFragmentRules.LureType, component.Type);
            Assert.AreEqual(kind, component.Ops.Single().Kind);
            Assert.AreEqual(taut, component.Ops.Single().Taut);
        }

        [TestMethod]
        public void A_lure_limit_above_one_is_corrected_to_the_one_lure_slot()
        {
            var store = ParseOne("{\"wcid\":1008700,\"name\":\"L\",\"type\":\"lure\",\"dose\":1,\"limit\":3,\"ops\":[{\"op\":\"lure\",\"weight\":1}]}");

            Assert.AreEqual(1, store.Attunement.Components[1008700].Limit);
            Assert.IsTrue(store.Diagnostics.Any(d => d.Contains("'lure' slot")), string.Join(" | ", store.Diagnostics));
        }

        // ---- text ------------------------------------------------------------------------------------

        [TestMethod]
        public void The_load_line_names_the_lure_exactly()
        {
            foreach (var kind in ThreadEncounterLure.LureableKinds)
            {
                var plain = LureComponent(1008701, "Lure", kind, false);
                var taut = LureComponent(1008706, "Taut Lure", kind, true);

                Assert.AreEqual("It is " + string.Format(DungeonGemNarrator.LurePlainPhraseFormat, ThreadEncounterLure.DisplayName(kind)) + ".",
                    DungeonGemNarrator.ComposeIntentSentence(plain, null, null), kind);
                Assert.AreEqual("It is " + string.Format(DungeonGemNarrator.LureTautPhraseFormat, ThreadEncounterLure.DisplayName(kind)) + ".",
                    DungeonGemNarrator.ComposeIntentSentence(taut, null, null), kind + " taut");
            }

            var wayward = LureComponent(WaywardLureWcid, "Lure of the Wayward Path", null, false);
            Assert.AreEqual("It is " + DungeonGemNarrator.LureWaywardPhrase + ".", DungeonGemNarrator.ComposeIntentSentence(wayward, null, null));
        }

        [TestMethod]
        public void Display_names_cover_every_lureable_kind_and_nothing_else()
        {
            foreach (var kind in ThreadEncounterLure.LureableKinds)
                Assert.IsFalse(string.IsNullOrEmpty(ThreadEncounterLure.DisplayName(kind)), kind);

            Assert.IsNull(ThreadEncounterLure.DisplayName(PeddlerEncounterType.KindName));
            Assert.IsNull(ThreadEncounterLure.DisplayName(null));
            Assert.IsFalse(string.IsNullOrEmpty(ThreadEncounterLure.WaywardLabel));
        }

        [TestMethod]
        public void The_press_logs_the_lure_it_copied()
        {
            Assert.AreEqual("[DYNDUNGEON] press Tester lure=jump:taut:1008710",
                FragmentPressStation.ComposeLureLog("Tester", new LureTag(JumpEncounterType.KindName, true, LureWcid)));
            Assert.IsNull(FragmentPressStation.ComposeLureLog("Tester", null));
        }
    }
}
