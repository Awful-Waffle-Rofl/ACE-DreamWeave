using System;

using ACE.Server.Managers;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>
    /// Pins the claim-input gathering that Task 9 moved out of <c>WorldEventCacheHandler.Handle</c> into
    /// <c>GatherClaimInputs</c> / <c>ReadClaimSettings</c>. Every expected value is worked BY HAND from the pre-extraction inline code
    /// at origin/master 1f492ed8f, <c>WorldEventCacheHandler.cs:212-246</c>, never by calling the new method or its forwarder:
    ///
    ///   presenceKnown        = presenceOn  &amp;&amp; evt.Presence != null &amp;&amp; Presence.TryGetFraction(guid, out fraction)
    ///   creditEnabled/hasCredit only while presence is OFF: participation setting, HasCreditOrUnknown(ledger, guid); else false / true
    ///   presentSecondsKnown  = policy.Thresholds.PresenceOn    &amp;&amp; evt.Presence != null &amp;&amp; Presence.TryGetPresentSeconds(guid, out seconds)
    ///   damageShareKnown     = policy.Thresholds.ContributionOn &amp;&amp; evt.Participation != null &amp;&amp; TryComputeDamageShare(records, guid, out share)
    ///
    /// Run: A is inside the arena for all 10 sampled seconds and is credited 500 damage; D is credited 1500; B is neither sampled nor
    /// credited. So the presence ledger (total 10 s) has A at 10 s (fraction min(1, 10/10) = 1.0) and knows nothing of B (fraction
    /// known at 0, present seconds UNKNOWN: TryGetPresentSeconds is false for a guid never sampled), and the damage ledger totals 2000,
    /// so A's share is 500/2000 = 0.25 and B's is a KNOWN 0 (a positive total makes a missing record a known zero).
    ///
    /// <c>PaysSuccess</c>, <c>CoalWcid</c> and <c>Policy</c> are pass-throughs of the arguments. The expected value for each field of each
    /// row is a literal in this file.
    /// </summary>
    [TestClass]
    public class WorldEventClaimInputsGoldenTests
    {
        private const uint A = 0xA0000001;
        private const uint B = 0xB0000002;
        private const uint D = 0xD0000003;

        private static readonly WorldEventClaimPolicy Both = new WorldEventClaimPolicy(FailureRewardMode.Consolation, new ClaimThresholds(5.0, 0.1));

        private static readonly WorldEventClaimPolicy PresenceOnly = new WorldEventClaimPolicy(FailureRewardMode.Consolation, new ClaimThresholds(5.0, 0.0));
        private static readonly WorldEventClaimPolicy ContributionOnly = new WorldEventClaimPolicy(FailureRewardMode.Consolation, new ClaimThresholds(0.0, 0.1));

        private static RewardDef Reward(uint coal) => new RewardDef { Id = "golden", CoalWcid = coal };

        private static TymWorldEventFixture Run()
        {
            var h = TymWorldEventFixture.Build();
            h.GoActive();
            h.Samples.Add(new PresenceSample(A, "A", true));
            h.TickSeconds(10);

            h.Event.Participation.CreditDamageForTest(A, 500f);
            h.Event.Participation.CreditDamageForTest(D, 1500f);

            return h;
        }

        private sealed record Want(bool PresenceEnabled, bool PresenceKnown, double PresenceFraction, bool PresentSecondsKnown, double PresentSeconds,
            bool CreditEnabled, bool HasCredit, bool DamageShareKnown, double DamageShare);

        private static void Check(string label, ClaimInputs got, Want w, bool paysSuccess, uint coal, WorldEventClaimPolicy policy)
        {
            Assert.AreEqual(w.PresenceEnabled, got.PresenceEnabled, label + " PresenceEnabled");
            Assert.AreEqual(w.PresenceKnown, got.PresenceKnown, label + " PresenceKnown");
            Assert.AreEqual(w.PresenceFraction, got.PresenceFraction, 1e-9, label + " PresenceFraction");
            Assert.AreEqual(w.PresentSecondsKnown, got.PresentSecondsKnown, label + " PresentSecondsKnown");
            Assert.AreEqual(w.PresentSeconds, got.PresentSeconds, 1e-9, label + " PresentSeconds");
            Assert.AreEqual(w.CreditEnabled, got.CreditEnabled, label + " CreditEnabled");
            Assert.AreEqual(w.HasCredit, got.HasCredit, label + " HasCredit");
            Assert.AreEqual(w.DamageShareKnown, got.DamageShareKnown, label + " DamageShareKnown");
            Assert.AreEqual(w.DamageShare, got.DamageShare, 1e-9, label + " DamageShare");
            Assert.AreEqual(paysSuccess, got.PaysSuccess, label + " PaysSuccess");
            Assert.AreEqual(coal, got.CoalWcid, label + " CoalWcid");
            Assert.AreSame(policy, got.Policy, label + " Policy");
        }

        private static ClaimInputs Gather(WorldEvent evt, uint guid, uint coal, WorldEventClaimPolicy policy, bool paysSuccess, bool presenceOn, bool creditOn)
            => WorldEventCacheHandler.GatherClaimInputs(evt, guid, Reward(coal), policy, paysSuccess, new WorldEventCacheHandler.ClaimSettings(presenceOn, creditOn));

        [TestMethod]
        public void PresenceOn_A_KnownFull_ThresholdInputsRead()
        {
            var h = Run();
            Check("A presence-on", Gather(h.Event, A, 300, Both, true, true, false),
                new Want(true, true, 1.0, true, 10.0, false, true, true, 0.25), true, 300, Both);
        }

        [TestMethod]
        public void PresenceOn_B_KnownZero_SecondsUnknown_ShareKnownZero()
        {
            var h = Run();
            Check("B presence-on", Gather(h.Event, B, 300, Both, true, true, false),
                new Want(true, true, 0.0, false, 0.0, false, true, true, 0.0), true, 300, Both);
        }

        [TestMethod]
        public void OneThresholdOn_OnlyItsOwnInputIsRead()
        {
            var h = Run();

            // Presence threshold only: present seconds read (A 10), damage share NOT read.
            Check("A presence-threshold only", Gather(h.Event, A, 300, PresenceOnly, true, true, false),
                new Want(true, true, 1.0, true, 10.0, false, true, false, 0.0), true, 300, PresenceOnly);

            // Contribution threshold only: damage share read (A 500/2000 = 0.25, B known 0), present seconds NOT read.
            Check("A contribution-threshold only", Gather(h.Event, A, 300, ContributionOnly, true, true, false),
                new Want(true, true, 1.0, false, 0.0, false, true, true, 0.25), true, 300, ContributionOnly);
            Check("B contribution-threshold only", Gather(h.Event, B, 300, ContributionOnly, true, true, false),
                new Want(true, true, 0.0, false, 0.0, false, true, true, 0.0), true, 300, ContributionOnly);
        }

        [TestMethod]
        public void RecordsSnapshot_GivesTheSameInputsAsTheFreshRead()
        {
            var h = Run();
            var snapshot = h.Event.Participation.Records;
            var settings = new WorldEventCacheHandler.ClaimSettings(true, false);

            Check("A snapshot", WorldEventCacheHandler.GatherClaimInputs(h.Event, A, Reward(300), Both, true, settings, snapshot),
                new Want(true, true, 1.0, true, 10.0, false, true, true, 0.25), true, 300, Both);
            Check("B snapshot", WorldEventCacheHandler.GatherClaimInputs(h.Event, B, Reward(300), Both, true, settings, snapshot),
                new Want(true, true, 0.0, false, 0.0, false, true, true, 0.0), true, 300, Both);
        }

        [TestMethod]
        public void PresenceOn_IgnoresTheParticipationSwitch_CreditRuleInputsStayAtTheirDefaults()
        {
            var h = Run();
            Check("A presence-on credit-on", Gather(h.Event, A, 300, Both, true, true, true),
                new Want(true, true, 1.0, true, 10.0, false, true, true, 0.25), true, 300, Both);
            Check("B presence-on credit-on", Gather(h.Event, B, 300, Both, true, true, true),
                new Want(true, true, 0.0, false, 0.0, false, true, true, 0.0), true, 300, Both);
        }

        [TestMethod]
        public void PresenceOff_A_FractionNotRead_CreditRuleRuns()
        {
            var h = Run();
            Check("A presence-off credit-on", Gather(h.Event, A, 300, Both, true, false, true),
                new Want(false, false, 0.0, true, 10.0, true, true, true, 0.25), true, 300, Both);
        }

        [TestMethod]
        public void PresenceOff_B_HasNoCredit()
        {
            var h = Run();
            Check("B presence-off credit-on", Gather(h.Event, B, 300, Both, true, false, true),
                new Want(false, false, 0.0, false, 0.0, true, false, true, 0.0), true, 300, Both);
            Check("B presence-off credit-off", Gather(h.Event, B, 300, Both, true, false, false),
                new Want(false, false, 0.0, false, 0.0, false, false, true, 0.0), true, 300, Both);
        }

        [TestMethod]
        public void DefaultPolicy_ThresholdInputsAreNotRead_AndPassThroughsFlow()
        {
            var h = Run();
            var policy = WorldEventClaimPolicy.Default;

            Check("A default-policy failure outcome", Gather(h.Event, A, 0, policy, false, true, false),
                new Want(true, true, 1.0, false, 0.0, false, true, false, 0.0), false, 0, policy);
        }

        [TestMethod]
        public void BareRun_NoPresenceLedger_PresenceUnknown_NoRecords()
        {
            var evt = new WorldEvent(7, null, null, null);

            Check("bare presence-on", Gather(evt, A, 300, Both, true, true, false),
                new Want(true, false, 0.0, false, 0.0, false, true, false, 0.0), true, 300, Both);
            Check("bare presence-off credit-on", Gather(evt, A, 300, Both, true, false, true),
                new Want(false, false, 0.0, false, 0.0, true, false, false, 0.0), true, 300, Both);
        }

        [TestMethod]
        public void ReadClaimSettings_ReturnsTheTwoSwitches()
        {
            const string presence = "world_events_presence_payout_enabled";
            const string credit = "world_events_participation_payout_enabled";

            try
            {
                PropertyManager.ModifyBool(presence, true);
                PropertyManager.ModifyBool(credit, false);
                Assert.AreEqual(new WorldEventCacheHandler.ClaimSettings(true, false), WorldEventCacheHandler.ReadClaimSettings());

                PropertyManager.ModifyBool(presence, false);
                PropertyManager.ModifyBool(credit, true);
                Assert.AreEqual(new WorldEventCacheHandler.ClaimSettings(false, true), WorldEventCacheHandler.ReadClaimSettings());
            }
            finally
            {
                // Back to the shipped defaults (reading the prior value would hit the shard config DB for an unseeded key).
                PropertyManager.ModifyBool(presence, DefaultPropertyManager.DefaultBooleanProperties[presence].Item);
                PropertyManager.ModifyBool(credit, DefaultPropertyManager.DefaultBooleanProperties[credit].Item);
            }
        }
    }
}
