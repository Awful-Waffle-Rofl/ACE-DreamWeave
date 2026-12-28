using System;

using ACE.Server.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.ThreadDungeons
{
    [TestClass]
    public class LureTagTests
    {
        /// <summary>The canonical unbound v2 form with no optional field, so "|lure=" can be appended.</summary>
        private const string Base = "v2|dg=any|lvl=50|tier=3|fam=any|seed=0|mods=|press=0|lock=|load=";

        [TestMethod]
        public void A_lure_tag_round_trips()
        {
            foreach (var t in new[] { new LureTag(null, false, 1008700), new LureTag("jump", true, 1008710), new LureTag("gamble", false, 1008705) })
            {
                Assert.IsTrue(LureTag.TryParse(t.Format(), out var back, out var e), e);
                Assert.AreEqual(t, back);
            }
        }

        [TestMethod]
        public void Format_uses_the_spec_spellings()
        {
            Assert.AreEqual("jump:taut:1008710", new LureTag("jump", true, 1008710).Format());
            Assert.AreEqual("any:plain:1008700", new LureTag(null, false, 1008700).Format());
            Assert.IsTrue(new LureTag(null, false, 1008700).IsWayward);
            Assert.IsFalse(new LureTag("shrine", false, 1).IsWayward);
            Assert.AreEqual("any", LureTag.AnyKind);
        }

        [TestMethod]
        public void Every_lureable_kind_round_trips_at_both_strengths()
        {
            foreach (var kind in ThreadEncounterLure.LureableKinds)
                foreach (var taut in new[] { false, true })
                {
                    var tag = new LureTag(kind, taut, 1008701);
                    Assert.IsTrue(LureTag.TryParse(tag.Format(), out var back, out var e), e);
                    Assert.AreEqual(tag, back);
                    Assert.AreEqual(kind, back.Kind);
                    Assert.AreEqual(taut, back.Taut);
                }
        }

        [TestMethod]
        public void The_lureable_kinds_are_the_five_in_their_fixed_order()
        {
            // The order is load-bearing: the Wayward-free uniform draws index into this list.
            CollectionAssert.AreEqual(new[] { "shrine", "defense", "jump", "golem", "gamble" }, new System.Collections.Generic.List<string>(ThreadEncounterLure.LureableKinds));
            Assert.IsFalse(ThreadEncounterLure.IsLureable("peddler"));
            Assert.IsFalse(ThreadEncounterLure.IsLureable(null));
            Assert.IsFalse(ThreadEncounterLure.IsLureable("Jump"));
            Assert.IsTrue(ThreadEncounterLure.IsLureable("golem"));
        }

        [DataTestMethod]
        [DataRow("peddler:plain:5", "peddler")]
        [DataRow("any:taut:5", "taut")]
        [DataRow("jump:taut:0", "wcid")]
        [DataRow("jump:hard:5", "plain")]
        [DataRow("jump:taut", "kind:strength:wcid")]
        [DataRow("Jump:taut:5", "kind")]
        [DataRow("jump:taut:5:6", "kind:strength:wcid")]
        [DataRow("jump:taut:-5", "wcid")]
        [DataRow("jump:taut:+5", "wcid")]
        [DataRow("jump:taut:4294967296", "wcid")]
        [DataRow("jump:Taut:5", "plain")]
        [DataRow(":plain:5", "kind")]
        [DataRow("", "kind:strength:wcid")]
        public void Malformed_lure_values_are_refused(string text, string fragment)
        {
            Assert.IsFalse(LureTag.TryParse(text, out var tag, out var e));
            Assert.IsNull(tag);
            StringAssert.Contains(e, fragment);
            Assert.IsFalse(DungeonGemSpec.TryParse(Base + "|lure=" + text, out var spec, out _));
            Assert.IsNull(spec);
        }

        [TestMethod]
        public void The_constructor_refuses_what_TryParse_refuses()
        {
            Assert.ThrowsExactly<ArgumentException>(() => new LureTag("peddler", false, 5));
            Assert.ThrowsExactly<ArgumentException>(() => new LureTag(null, true, 5));
            Assert.ThrowsExactly<ArgumentException>(() => new LureTag("jump", true, 0));
            Assert.ThrowsExactly<ArgumentException>(() => new LureTag("Jump", false, 5));
            // "any" is the SPEC spelling; in code Wayward is a null kind, so there is one in-memory form.
            Assert.ThrowsExactly<ArgumentException>(() => new LureTag(LureTag.AnyKind, false, 5));
        }
    }
}
