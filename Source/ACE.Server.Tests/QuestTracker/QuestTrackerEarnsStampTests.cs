using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.QuestStatus;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The EarnsStamp step flag (quest-tracker-v1.md, additive step flag bit6): set on a step that is not Done and not Hidden whose condition is, or
    /// holds, a stamp the character would still be PAID a quest stamp for. The payout predicate is QuestStamps.WouldPay, shared with
    /// Player.HandleQuestStampRowCreated.
    /// </summary>
    [TestClass]
    public class QuestTrackerEarnsStampTests
    {
        private const uint Now = QuestTrackerWireTests.Now;

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static QuestStepFlags Flags(QuestEvaluation ev, int i) => ev.Steps[i].Flags;

        private static bool Earns(QuestEvaluation ev, int i) => (ev.Steps[i].Flags & QuestStepFlags.EarnsStamp) != 0;

        // ------------------------------------------------------------------ the shared predicate

        [TestMethod]
        public void WouldPay_IsEligibleAndNotLedgered()
        {
            Assert.IsTrue(QuestStamps.WouldPay("ArcanePedestalTalk", () => false), "eligible and not yet paid");
            Assert.IsFalse(QuestStamps.WouldPay("ArcanePedestalTalk", () => true), "already paid");
            Assert.IsFalse(QuestStamps.WouldPay("QuestTracker:G:enter", () => false), "an excluded prefix is never worth a stamp");
            Assert.IsFalse(QuestStamps.WouldPay("ClassAbility_Thing", () => false));
            Assert.IsFalse(QuestStamps.WouldPay("", () => false));
            Assert.IsFalse(QuestStamps.WouldPay(new string('x', 250), () => false), "a name too long to ledger is refused");
        }

        [TestMethod]
        public void WouldPay_JudgesTheNameFirst_ThenRunsTheHook_ThenReadsTheLedgerLast()
        {
            var order = new List<string>();

            Assert.IsFalse(QuestStamps.WouldPay("ClassAbility_Thing", () => { order.Add("ledger"); return false; }, () => order.Add("hook")));
            CollectionAssert.AreEqual(new string[0], order, "an ineligible name touches neither the hook nor the ledger");

            Assert.IsTrue(QuestStamps.WouldPay("Fine", () => { order.Add("ledger"); return false; }, () => order.Add("hook")));
            CollectionAssert.AreEqual(new[] { "hook", "ledger" }, order, "the account state is settled before the ledger is read");
        }

        [TestMethod]
        public void TheAwardPath_AndTheIcon_AskTheSameDecision_ByTheSourceText()
        {
            var src = PooledLootSourceText.ReadRaw("Source/ACE.Server/WorldObjects/Player_QuestStamps.cs").Replace("\r\n", "\n");
            var m = Regex.Match(src, @"public void HandleQuestStampRowCreated\(.*?TryWriteQuestStampLedgerEntry", RegexOptions.Singleline);

            Assert.IsTrue(m.Success);
            StringAssert.Contains(m.Value, "CanEarnQuestStamp(questName, rowJustCreated: true)");
            Assert.IsFalse(m.Value.Contains("quest_stamps_enabled"), "the gate is read inside the shared decision only");

            var facts = PooledLootSourceText.ReadRaw("Source/ACE.Server/QuestStatus/PlayerQuestStatusFacts.cs");
            StringAssert.Contains(facts, "player.QuestStampNamePayable(questName, rowJustCreated: false)");
            StringAssert.Contains(facts, "player.QuestStampsActive()");
        }

        // ------------------------------------------------------------------ the payout path, driven

        private static Player StampPlayer()
        {
            var p = QuestStatusPlayerKit.BarePlayer();
            QuestStatusPlayerKit.GiveBiota(p);
            return p;
        }

        private static long Paid(Player p) => p.QuestStampCount;

        private static bool Ledgered(Player p, string name) => p.QuestManager.GetQuest(QuestStamps.LedgerName(name)) != null;

        /// <summary>Runs body with quest_stamps_enabled set to <paramref name="enabled"/>, then restores it.</summary>
        private static void WithGate(bool enabled, Action body)
        {
            DefaultPropertyManager.LoadDefaultProperties();
            var prior = PropertyManager.GetBool("quest_stamps_enabled").Item;

            try
            {
                PropertyManager.ModifyBool("quest_stamps_enabled", enabled);
                body();
            }
            finally
            {
                PropertyManager.ModifyBool("quest_stamps_enabled", prior);
            }
        }

        [TestMethod]
        public void Handle_PaysOnce_ThenRefusesTheRepeat_AndWritesTheLedger()
        {
            WithGate(true, () =>
            {
                var p = StampPlayer();

                p.HandleQuestStampRowCreated("ArcanePedestalTalk", notify: false);
                Assert.AreEqual(1L, Paid(p));
                Assert.IsTrue(Ledgered(p, "ArcanePedestalTalk"));
                Assert.AreEqual(1L, p.AccountQuestStampCount, "the account-wide count is paid once too");

                p.HandleQuestStampRowCreated("ArcanePedestalTalk", notify: false);
                Assert.AreEqual(1L, Paid(p), "erase and restamp pays nothing the second time");
                Assert.AreEqual(1L, p.AccountQuestStampCount, "the account-wide count does not move on the repeat");
            });
        }

        [TestMethod]
        public void Handle_Refuses_Ledgered_Ineligible_GateOff_Mule_AndPvpTemplate()
        {
            WithGate(true, () =>
            {
                var ledgered = StampPlayer();
                QuestStatusPlayerKit.AddRow(ledgered, QuestStamps.LedgerName("PaidBefore"), 1, 1_000_000);
                ledgered.HandleQuestStampRowCreated("PaidBefore", notify: false);
                Assert.AreEqual(0L, Paid(ledgered), "already ledgered");

                var ineligible = StampPlayer();
                ineligible.HandleQuestStampRowCreated("ClassAbility_Thing", notify: false);
                ineligible.HandleQuestStampRowCreated("QuestTracker:G:enter", notify: false);
                Assert.AreEqual(0L, Paid(ineligible), "excluded prefixes");
                Assert.IsFalse(Ledgered(ineligible, "ClassAbility_Thing"));

                var mule = StampPlayer();
                mule.IsMule = true;
                mule.HandleQuestStampRowCreated("Fresh", notify: false);
                Assert.AreEqual(0L, Paid(mule), "a mule makes no quest progress");
                Assert.IsFalse(Ledgered(mule, "Fresh"));

                var templated = StampPlayer();
                templated.SetProperty(ACE.Entity.Enum.Properties.PropertyString.PvpTemplateRestore, "x");
                templated.HandleQuestStampRowCreated("Fresh", notify: false);
                Assert.AreEqual(0L, Paid(templated), "a PvP template makes no quest progress");
            });

            WithGate(false, () =>
            {
                var p = StampPlayer();
                p.HandleQuestStampRowCreated("Fresh", notify: false);
                Assert.AreEqual(0L, Paid(p), "the stamp system is off");
                Assert.IsFalse(Ledgered(p, "Fresh"));
            });
        }

        [TestMethod]
        public void TheIcon_AndThePayout_AgreeOnEveryCase()
        {
            string[] names = { "Fresh", "PaidBefore", "ClassAbility_Thing", "QuestTracker:G:enter", "HeldQuest" };

            foreach (var gate in new[] { true, false })
            foreach (var mule in new[] { false, true })
            foreach (var name in names)
            {
                WithGate(gate, () =>
                {
                    var p = StampPlayer();
                    p.IsMule = mule;
                    QuestStatusPlayerKit.AddRow(p, QuestStamps.LedgerName("PaidBefore"), 1, 1_000_000);
                    QuestStatusPlayerKit.AddRow(p, "HeldQuest", 1, 1_000_000);

                    var facts = new PlayerQuestStatusFacts(p, null);
                    var icon = facts.QuestStampsActive && facts.QuestStampWouldPay(name);

                    // HeldQuest has a row already: QuestManager would take its update path and never call Handle, so it pays nothing by construction.
                    var before = Paid(p);
                    if (name != "HeldQuest")
                        p.HandleQuestStampRowCreated(name, notify: false);

                    Assert.AreEqual(Paid(p) > before, icon, $"gate={gate} mule={mule} name={name}");
                });
            }
        }

        // ------------------------------------------------------------------ the batch view

        [TestMethod]
        public void TheBatchView_AnswersWouldPayFromItsIndex_AsTheLiveFactsDo()
        {
            var p = StampPlayer();
            var tooLong = new string('q', QuestStamps.MaxQuestNameLength);

            QuestStatusPlayerKit.AddRow(p, "HeldQuest", 1, 1_000_000);
            QuestStatusPlayerKit.AddRow(p, "HeldAndPaid", 1, 1_000_000);
            QuestStatusPlayerKit.AddRow(p, QuestStamps.LedgerName("HeldAndPaid"), 1, 1_000_000);
            QuestStatusPlayerKit.AddRow(p, QuestStamps.LedgerName("PaidBefore"), 1, 1_000_000);

            var live = new PlayerQuestStatusFacts(p, null);
            var batch = ((IQuestTrackerFacts)live).BatchView();

            foreach (var (name, pays) in new[]
            {
                ("HeldQuest", false), ("heldquest", false), ("HeldAndPaid", false), ("PaidBefore", false), ("PAIDBEFORE", false),
                ("ClassAbility_Thing", false), ("QuestTracker:G:enter", false), (QuestStamps.LedgerName("Fresh"), false), (tooLong, false), ("", false),
                ((string)null, false), ("Fresh", true),
            })
            {
                Assert.AreEqual(pays, live.QuestStampWouldPay(name), $"live: {name}");
                Assert.AreEqual(pays, batch.QuestStampWouldPay(name), $"batch: {name}");
            }

            // Answered from the index, not by scanning the registry: a ledger row added after the view was built is not seen by it.
            QuestStatusPlayerKit.AddRow(p, QuestStamps.LedgerName("Fresh"), 1, 1_000_000);
            Assert.IsFalse(live.QuestStampWouldPay("Fresh"));
            Assert.IsTrue(batch.QuestStampWouldPay("Fresh"));
        }

        // ------------------------------------------------------------------ the evaluator

        [TestMethod]
        public void AStampStepThatWouldPay_CarriesTheFlag_AndAStepThatWouldNot_DoesNot()
        {
            var g = Guide("G", new[]
            {
                Step("talk", Stamp("OpeningTalk"), optional: true),
                Step("paid", Stamp("PaidQuest")),
                Step("ledgered", Stamp("LedgeredQuest")),
                Step("kills", Count("Kills", 3)),
                Step("item", Item(5)),
            });
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Pays("OpeningTalk", "PaidQuest", "Kills"));

            Assert.IsTrue(Earns(ev, 0), "an optional stamp step that would pay");
            Assert.AreEqual(QuestStepFlags.Optional | QuestStepFlags.Markable | QuestStepFlags.EarnsStamp, Flags(ev, 0), "the stamp bit sits next to the mark bits, it replaces none (and the guide, not the stamp, decides Guided)");
            Assert.IsTrue(Earns(ev, 1));
            Assert.IsFalse(Earns(ev, 2), "already paid or ineligible: no flag");
            Assert.IsFalse(Earns(ev, 3), "only a stamp leaf counts, not a stampCount");
            Assert.IsFalse(Earns(ev, 4));
            Assert.AreEqual(64, (byte)QuestStepFlags.EarnsStamp);
        }

        [TestMethod]
        public void AStampLeafInsideAllOfOrAnyOf_CountsToo()
        {
            var g = Guide("G", new[]
            {
                Step("all", All(Item(5), Stamp("PaidQuest"))),
                Step("any", Any(Stamp("LedgeredQuest"), Stamp("PaidQuest"))),
                Step("none", All(Item(5), Stamp("LedgeredQuest"))),
            });
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Pays("PaidQuest"));

            Assert.IsTrue(Earns(ev, 0));
            Assert.IsTrue(Earns(ev, 1));
            Assert.IsFalse(Earns(ev, 2));
        }

        [TestMethod]
        public void ADoneStep_NeverCarriesTheFlag()
        {
            var g = Guide("G", new[] { Step("a", Stamp("PaidQuest")), Step("b", Stamp("B")) });
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Pays("PaidQuest").Stamp("B"));

            Assert.AreEqual(QuestStepState.Done, ev.Steps[0].State, "carried done by the later step");
            Assert.IsFalse(Earns(ev, 0));
        }

        [TestMethod]
        public void AHiddenStep_NeverCarriesTheFlag()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Step("b", Stamp("PaidQuest")) }, spoilers: QuestGuideSpoilers.HideFuture);
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Pays("PaidQuest"));

            Assert.AreEqual(QuestStepState.Hidden, ev.Steps[1].State);
            Assert.IsFalse(Earns(ev, 1), "no spoiler");
        }

        [TestMethod]
        public void TheFlagFollowsThePayout_PaidThenUnpaid()
        {
            var g = Guide("G", new[] { Step("a", Stamp("PaidQuest")) });

            Assert.IsTrue(Earns(QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Pays("PaidQuest")), 0));
            Assert.IsFalse(Earns(QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts()), 0), "the character has been paid for it now");
        }

        // ------------------------------------------------------------------ the cost: only the feed and /quest next pay for the icon

        /// <summary>A kill-detector guide with two plain stamp steps and a latchable stamp step, so every planner path has stamp leaves to look at.</summary>
        private static QuestGuide StampsAndAKill()
            => Guide("G", new[]
            {
                Step("a", Stamp("PaidQuest")),
                Step("k", KillDet(2, 100)),
                Step("b", Stamp("OtherPaid")),
                Step("c", Stamp("Third")),
            }, complete: Stamp("AllDone"));

        [TestMethod]
        public void TheDetectorPlanner_TheLatches_TheRetrackErase_TheDesktopLatch_AndTheLog_NeverAskForTheIcon()
        {
            var g = StampsAndAKill();
            var facts = new FakeTrackerFacts().Pays("PaidQuest", "OtherPaid", "Third").Stamp("PaidQuest");

            QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Kill(100));
            QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Observe());
            QuestTrackerDetectors.RetrackErase("v1|G|done", "v1|G", Catalog(g), facts);
            QuestTrackerDesktopLatch.Latched("v1|G", Catalog(g), facts);
            QuestTrackerLog.BuildPage(new[] { g }, facts, "G", 0);

            Assert.AreEqual(0, facts.ActiveCalls, "the player-wide half is never read on these paths");
            Assert.AreEqual(0, facts.WouldPayCalls, "and neither is any per-name registry scan");
        }

        [TestMethod]
        public void TheEvaluatorDefault_AsTheFeedAndNextUseIt_DoesAskForTheIcon()
        {
            var facts = new FakeTrackerFacts().Pays("PaidQuest");
            var ev = QuestTrackerEvaluator.Evaluate(StampsAndAKill(), facts);

            Assert.IsTrue(Earns(ev, 0));
            Assert.IsTrue(facts.WouldPayCalls > 0);
        }

        [TestMethod]
        public void IncludeEarnsStampFalse_ClearsTheFlagAndAsksNothing()
        {
            var facts = new FakeTrackerFacts().Pays("PaidQuest");
            var ev = QuestTrackerEvaluator.Evaluate(StampsAndAKill(), facts, includeEarnsStamp: false);

            Assert.IsFalse(Earns(ev, 0));
            Assert.AreEqual(0, facts.ActiveCalls);
            Assert.AreEqual(0, facts.WouldPayCalls);
        }

        [TestMethod]
        public void ThePlayerWideHalf_IsAskedOncePerEvaluation_AndOnlyWhenAStepHoldsAStampLeaf()
        {
            var facts = new FakeTrackerFacts().Pays("PaidQuest", "OtherPaid", "Third");
            QuestTrackerEvaluator.Evaluate(StampsAndAKill(), facts);

            Assert.AreEqual(1, facts.ActiveCalls, "three stamp steps, one player-wide read");
            Assert.IsTrue(facts.WouldPayCalls >= 3);

            var none = new FakeTrackerFacts();
            QuestTrackerEvaluator.Evaluate(Guide("N", new[] { Step("a", Count("Kills", 2)), Step("b", Item(5)), Step("c", Manual()) }), none);
            Assert.AreEqual(0, none.ActiveCalls, "no stamp leaf, nothing to ask");
        }

        [TestMethod]
        public void WhenTheStampSystemIsInactive_NoStepCarriesTheFlag_AndNoNameIsLookedUp()
        {
            var facts = new FakeTrackerFacts().Pays("PaidQuest", "OtherPaid");
            facts.StampsActive = false;
            var ev = QuestTrackerEvaluator.Evaluate(StampsAndAKill(), facts);

            Assert.IsFalse(Enumerable.Range(0, ev.Steps.Count).Any(i => Earns(ev, i)), "gate off, or a mule, or a PvP template");
            Assert.AreEqual(0, facts.WouldPayCalls);
        }

        // ------------------------------------------------------------------ the real facts over a Player

        [TestMethod]
        public void PlayerFacts_PaysForAnEligibleQuestWithNoLedgerRow_AndNotOtherwise()
        {
            DefaultPropertyManager.LoadDefaultProperties();
            var p = QuestStatusPlayerKit.BarePlayer();
            var facts = new PlayerQuestStatusFacts(p, null);
            var enabled = PropertyManager.GetBool("quest_stamps_enabled").Item;

            try
            {
                PropertyManager.ModifyBool("quest_stamps_enabled", true);

                Assert.IsTrue(facts.QuestStampsActive);
                Assert.IsTrue(facts.QuestStampWouldPay("ArcanePedestalTalk"), "eligible, no ledger row, no registry row");
                Assert.IsFalse(facts.QuestStampWouldPay("QuestTracker:G:enter"), "excluded prefix");

                QuestStatusPlayerKit.AddRow(p, QuestStamps.LedgerName("ArcanePedestalTalk"), 1, 1_000_000);
                Assert.IsFalse(facts.QuestStampWouldPay("ArcanePedestalTalk"), "the ledger row says it was paid");

                QuestStatusPlayerKit.AddRow(p, "HeldQuest", 1, 1_000_000);
                Assert.IsFalse(facts.QuestStampWouldPay("HeldQuest"), "an existing row takes the update path, which pays nothing");

                PropertyManager.ModifyBool("quest_stamps_enabled", false);
                Assert.IsFalse(facts.QuestStampsActive, "the stamp system is off");
            }
            finally
            {
                PropertyManager.ModifyBool("quest_stamps_enabled", enabled);
            }
        }

        // ------------------------------------------------------------------ the wire

        internal const string GoldenTrackerEarnsStampHex = "0100000000000200c086fd6a520001010000000000000f00417263616e655f506564657374616c0f00417263616e6520506564657374616c240068747470733a2f2f77696b692e6578616d706c652f417263616e655f506564657374616c000018000140140054616c6b20746f2074686520506564657374616c160000421200546f7563682074686520506564657374616c0000";

        /// <summary>
        /// Quest "Arcane_Pedestal" (tier A, flags HasQuest, current step 0), two steps, no pin. Step 1: a required step, Current, EarnsStamp (0x40),
        /// "Talk to the Pedestal". Step 2: an optional step behind it, Todo, Optional and EarnsStamp (0x42: not Markable, because an optional step is
        /// markable only once no undone required step stands before it, and step 1 is still current), "Touch the Pedestal".
        /// </summary>
        internal static QuestTrackerView EarnsStampView() => new QuestTrackerView(
            QuestBlockFlags.HasQuest, QuestTier.A, 0, 0,
            "Arcane_Pedestal", "Arcane Pedestal", "https://wiki.example/Arcane_Pedestal", "",
            new[]
            {
                new QuestTrackerStepView(QuestStepState.Current, QuestStepFlags.EarnsStamp, 0, 0, 0, "Talk to the Pedestal"),
                new QuestTrackerStepView(QuestStepState.Todo, QuestStepFlags.Optional | QuestStepFlags.EarnsStamp, 0, 0, 0, "Touch the Pedestal"),
            },
            null);

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        [TestMethod]
        public void Tracker_WithTheEarnsStampBit_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenTrackerEarnsStampHex, Hex(QuestTrackerWire.EncodeTracker(Now, EarnsStampView())));

        [TestMethod]
        public void TheGolden_CarriesBit64_OnBothSteps_NextToTheMarkBit_AndRoundTrips()
        {
            var bytes = QuestTrackerWire.EncodeTracker(Now, EarnsStampView());
            var d = Decoded.Parse(bytes);

            Assert.AreEqual(QuestStepFlags.EarnsStamp, d.Steps[0].Flags);
            Assert.AreEqual((byte)0x40, (byte)d.Steps[0].Flags);
            Assert.AreEqual(QuestStepFlags.Optional | QuestStepFlags.EarnsStamp, d.Steps[1].Flags);
            Assert.AreEqual((byte)0x42, (byte)d.Steps[1].Flags);
        }

        [TestMethod]
        public void AHiddenStep_DropsTheEarnsStampBit_OnTheWire()
        {
            var view = EarnsStampView() with
            {
                Steps = new[] { new QuestTrackerStepView(QuestStepState.Hidden, QuestStepFlags.Optional | QuestStepFlags.EarnsStamp, 0, 0, 0, "secret") },
            };

            var d = Decoded.Parse(QuestTrackerWire.EncodeTracker(Now, view));

            Assert.AreEqual(QuestStepFlags.Optional, d.Steps[0].Flags);
        }

        [TestMethod]
        public void TheEncoder_AcceptsBit6_AndBit7()
        {
            QuestTrackerWire.EncodeTracker(Now, EarnsStampView());

            // Bit7 is Guided: every bit of the step flags byte is defined now, so none is refused.
            var view = EarnsStampView() with { Steps = new[] { new QuestTrackerStepView(QuestStepState.Todo, (QuestStepFlags)0x80, 0, 0, 0, "x") } };
            QuestTrackerWire.EncodeTracker(Now, view);
        }

        [TestMethod]
        public void ContractDoc_CarriesTheGolden_AndTheVocabulary()
        {
            var doc = PooledLootSourceText.ReadRaw("Docs/WebClient/quest-tracker-v1.md").Replace("\r\n", "\n");
            var fenced = new HashSet<string>();
            var inFence = false;

            foreach (var raw in doc.Split('\n'))
            {
                var line = raw.Trim();

                if (line.StartsWith("```", StringComparison.Ordinal)) { inFence = !inFence; continue; }
                if (inFence) fenced.Add(line);
            }

            Assert.IsTrue(fenced.Contains(GoldenTrackerEarnsStampHex), "the golden is a whole line of a fenced block");
            StringAssert.Contains(doc, "bit6 EarnsStamp");
            StringAssert.Contains(doc, "EarnsStamp (bit6)");
        }
    }
}
