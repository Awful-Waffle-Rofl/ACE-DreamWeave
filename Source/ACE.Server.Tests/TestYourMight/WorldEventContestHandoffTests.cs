using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.TestYourMight;
using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>
    /// The one hand-off from a finished world event to the Test Your Might inbox (<c>WorldEvent.BuildContestHandoff</c>, called from
    /// <c>Finish</c> right after the caches spawn). Every test replaces <c>WorldEvent.ContestHandoffSink</c> with a capturing lambda and
    /// restores it, plus every PropertyManager key and every announcer or Avatar seam it touches, in a finally block.
    ///
    /// Cast: A is inside the arena for the whole sampled window and has a participation record (account 77, ip 10.0.0.1) with 500 damage;
    /// B is inside too but has no record at all (a presence-only qualifier); C has a damage record but was only ever sampled outside the
    /// arena, so its presence is a known 0 and the reward axis's coal wcid pays it coal.
    /// </summary>
    [TestClass]
    public class WorldEventContestHandoffTests
    {
        private const uint A = 0xA0000001;
        private const uint B = 0xB0000002;
        private const uint C = 0xC0000003;

        private static readonly string[] Keys =
        {
            "test_your_might_enabled", "world_events_presence_payout_enabled", "world_events_participation_payout_enabled"
        };

        private sealed class Capture
        {
            private readonly object sync = new object();
            public readonly List<TymHandoff> Offers = new List<TymHandoff>();

            public void Add(TymHandoff h)
            {
                lock (sync)
                    Offers.Add(h);
            }
        }

        /// <summary>Seeds the keys, swaps in a capturing sink, runs the body, then restores everything.</summary>
        private static void With(bool tymEnabled, Action<Capture> body, bool presenceOn = true, bool creditOn = true)
        {
                        var oldSink = WorldEvent.ContestHandoffSink;
            var cap = new Capture();

            try
            {
                PropertyManager.ModifyBool("test_your_might_enabled", tymEnabled);
                PropertyManager.ModifyBool("world_events_presence_payout_enabled", presenceOn);
                PropertyManager.ModifyBool("world_events_participation_payout_enabled", creditOn);
                WorldEvent.ContestHandoffSink = cap.Add;

                body(cap);
            }
            finally
            {
                WorldEvent.ContestHandoffSink = oldSink;

                // Back to the shipped default (reading the prior value would hit the shard config DB for an unseeded key).
                foreach (var key in Keys)
                    PropertyManager.ModifyBool(key, DefaultPropertyManager.DefaultBooleanProperties[key].Item);
            }
        }

        /// <summary>An Active run with the cast in place, ready to Finish at T0+11.</summary>
        private static TymWorldEventFixture ActiveRun(uint? avatarId = null, uint monarch = 0, bool serverWide = true, uint consolationCrate = 1002601)
        {
            var h = TymWorldEventFixture.Build(consolationCrateWcid: consolationCrate, avatarId: avatarId, avatarMonarch: monarch, announceServerWide: serverWide);
            h.GoActive();

            h.Samples.Add(new PresenceSample(A, "A", true));
            h.Samples.Add(new PresenceSample(B, "B", true));
            h.Samples.Add(new PresenceSample(C, "C", false));
            h.TickSeconds(10);

            h.Event.Participation.CreditCombatContact(A, 77, "10.0.0.1", "A");
            h.Event.Participation.CreditDamageForTest(A, 500f);
            h.Event.Participation.CreditDamageForTest(C, 10f);

            h.Clock = TymWorldEventFixture.T0 + 11;
            return h;
        }

        [TestMethod]
        public void Success_HandsOffOnceWithQualifiersOnly()
        {
            With(true, cap =>
            {
                var h = ActiveRun();

                h.Event.Finish(WorldEventOutcome.Success);

                Assert.AreEqual(WorldEventState.Rewarding, h.Event.State, "fixture: the run reached the Rewarding branch");
                Assert.AreEqual(1, cap.Offers.Count, "exactly one offer");

                var offer = cap.Offers[0];

                CollectionAssert.AreEqual(new[] { A, B }, offer.Qualifiers.Select(q => q.Guid).ToArray(), "A and B qualify; C is paid coal so is not a qualifier");
                Assert.AreEqual(77u, offer.Qualifiers[0].AccountId, "account from A's participation record");
                Assert.AreEqual("10.0.0.1", offer.Qualifiers[0].Ip);
                Assert.AreEqual(0u, offer.Qualifiers[1].AccountId, "B has no record: account 0");
                Assert.IsNull(offer.Qualifiers[1].Ip, "B has no record: no ip");
                Assert.AreEqual(h.Event.EffectiveParticipantRadius, offer.Radius);
                Assert.IsTrue(offer.Radius > 0f, "fixture: a real radius");
                Assert.AreEqual(h.Anchor.LandblockId.Raw, offer.Anchor.LandblockId.Raw);
                Assert.AreEqual(h.Anchor.Pos, offer.Anchor.Pos);
                Assert.AreEqual(7u, h.Anchor.Instance, "fixture: a non-zero anchor instance");
                Assert.AreEqual(h.Anchor.Instance, offer.Anchor.Instance);
                Assert.AreNotSame(h.Anchor, offer.Anchor, "the snapshot owns its own copy of the anchor");
                Assert.AreEqual(h.Event.RunId, offer.RunId);
                Assert.IsTrue(offer.Rewards);

                h.Event.Finish(WorldEventOutcome.Success);

                Assert.AreEqual(1, cap.Offers.Count, "a second Finish makes no second offer");
            });
        }

        [TestMethod]
        public void FailedTimeout_HandsOff()
        {
            With(true, cap =>
            {
                var h = ActiveRun();

                h.Event.Finish(WorldEventOutcome.FailedTimeout);

                Assert.AreEqual(1, cap.Offers.Count, "a failed run pays the consolation crate, so its qualifiers still hand off");
                CollectionAssert.AreEqual(new[] { A, B }, cap.Offers[0].Qualifiers.Select(q => q.Guid).ToArray());
            });
        }

        [TestMethod]
        public void Aborted_NoHandoff()
        {
            foreach (var outcome in new[] { WorldEventOutcome.AbortedAdmin, WorldEventOutcome.AbortedShutdown, WorldEventOutcome.AbortedError })
            {
                With(true, cap =>
                {
                    var h = ActiveRun();

                    h.Event.Finish(outcome);

                    Assert.AreEqual(0, cap.Offers.Count, $"{outcome}: an aborted run never hands off");
                    Assert.IsNull(h.Event.BuildContestHandoff(outcome), $"{outcome}: and the builder refuses it too");
                });
            }
        }

        [TestMethod]
        public void FailedNoParticipants_NoHandoff()
        {
            With(true, cap =>
            {
                var h = ActiveRun();

                h.Event.Finish(WorldEventOutcome.FailedNoParticipants);

                Assert.AreEqual(WorldEventState.Rewarding, h.Event.State, "fixture: it DID reach Rewarding, so only the explicit exclusion stops the hand-off");
                Assert.AreEqual(0, cap.Offers.Count);
            });
        }

        [TestMethod]
        public void ZeroConsolationCrate_FailedTimeout_NoHandoff()
        {
            With(true, cap =>
            {
                var h = ActiveRun(consolationCrate: 0);

                h.Event.Finish(WorldEventOutcome.FailedTimeout);

                Assert.AreEqual(WorldEventState.Rewarding, h.Event.State, "fixture: it reached Rewarding");
                Assert.AreEqual(0, cap.Offers.Count, "the claim handler refuses a 0 crate wcid, so nobody is a qualifier");
            });

            With(true, cap =>
            {
                var h = ActiveRun(consolationCrate: 0);

                h.Event.Finish(WorldEventOutcome.Success);

                Assert.AreEqual(1, cap.Offers.Count, "control: a Success pays the success crate, which is set");
            });
        }

        [TestMethod]
        public void PresenceOffCreditOn_AGuidWithNoRecordDoesNotQualify()
        {
            With(true, cap =>
            {
                var h = ActiveRun();

                h.Event.Finish(WorldEventOutcome.Success);

                CollectionAssert.AreEqual(new[] { A, C }, cap.Offers[0].Qualifiers.Select(q => q.Guid).ToArray(),
                    "the credit rule: A and C have records; B stood in the ring but has none, so B is paid coal and is no qualifier");
            }, presenceOn: false, creditOn: true);
        }

        [TestMethod]
        public void SuccessThenAbort_ExactlyOneOffer()
        {
            With(true, cap =>
            {
                var h = ActiveRun();

                h.Event.Finish(WorldEventOutcome.Success);
                h.Event.Finish(WorldEventOutcome.AbortedShutdown);

                Assert.AreEqual(1, cap.Offers.Count, "the abort that cuts the claim window short never hands off again");
            });
        }

        [TestMethod]
        public void SettingOff_NoHandoff()
        {
            With(false, cap =>
            {
                var h = ActiveRun();

                h.Event.Finish(WorldEventOutcome.Success);

                Assert.AreEqual(WorldEventState.Rewarding, h.Event.State);
                Assert.AreEqual(0, cap.Offers.Count);
            });
        }

        [TestMethod]
        public void NoQualifiers_NoHandoff()
        {
            With(true, cap =>
            {
                var h = TymWorldEventFixture.Build();
                h.GoActive();
                h.Samples.Add(new PresenceSample(C, "C", false));
                h.TickSeconds(10);
                h.Event.Participation.CreditDamageForTest(C, 10f);
                h.Clock = TymWorldEventFixture.T0 + 11;

                h.Event.Finish(WorldEventOutcome.Success);

                Assert.AreEqual(0, cap.Offers.Count, "the only candidate is paid coal: nobody qualifies, so nothing is handed off");
            });
        }

        [TestMethod]
        public void QuietPrivateNonMember_NotAQualifier()
        {
            With(true, cap =>
            {
                const uint monarch = 1000;

                var oldMonarchOf = WorldEventHooks.CharacterMonarchSource;
                var oldMembers = WorldEventHooks.AllegianceMemberSource;
                var oldSettle = WorldEventHooks.AvatarFavorSettleSink;
                var oldHost = WorldEventHooks.AvatarEventHost;
                var oldAllegiance = WorldEventAnnouncer.AllegianceSink;
                var oldBroadcast = WorldEventAnnouncer.BroadcastSink;

                try
                {
                    WorldEventHooks.CharacterMonarchSource = g => g == A ? monarch : g;
                    WorldEventHooks.AllegianceMemberSource = m => Array.Empty<uint>();
                    WorldEventHooks.AvatarFavorSettleSink = (id, price, commit) => { };
                    WorldEventHooks.AvatarEventHost = null;
                    WorldEventAnnouncer.AllegianceSink = (m, t) => new HashSet<uint>();
                    WorldEventAnnouncer.BroadcastSink = t => { };

                    var h = ActiveRun(avatarId: 7, monarch: monarch, serverWide: false);

                    h.Event.Finish(WorldEventOutcome.Success);

                    Assert.AreEqual(1, cap.Offers.Count);
                    CollectionAssert.AreEqual(new[] { A }, cap.Offers[0].Qualifiers.Select(q => q.Guid).ToArray(),
                        "B stood in the ring but is not in the allegiance: a quiet private event withholds its reward, so B is no qualifier");
                }
                finally
                {
                    WorldEventHooks.CharacterMonarchSource = oldMonarchOf;
                    WorldEventHooks.AllegianceMemberSource = oldMembers;
                    WorldEventHooks.AvatarFavorSettleSink = oldSettle;
                    WorldEventHooks.AvatarEventHost = oldHost;
                    WorldEventAnnouncer.AllegianceSink = oldAllegiance;
                    WorldEventAnnouncer.BroadcastSink = oldBroadcast;
                }
            });
        }

        [TestMethod]
        public void SinkThrows_FinishStillReachesRewarding()
        {
            With(true, cap =>
            {
                WorldEvent.ContestHandoffSink = _ => throw new InvalidOperationException("sink down");

                var h = ActiveRun();

                h.Event.Finish(WorldEventOutcome.Success);

                Assert.AreEqual(WorldEventState.Rewarding, h.Event.State, "a throwing sink must not stop the run reaching Rewarding");
                Assert.IsTrue(h.Event.ClaimWindowEndsAt > 0, "and the claim window was armed");
            });
        }

        [TestMethod]
        public void Inbox_IsOneSlot_NewestWins_AndNeverBlocks()
        {
            TymInbox.ClearForTest();

            try
            {
                Assert.IsFalse(TymInbox.TryTake(out _), "empty");

                var anchor = new ACE.Entity.Position(0x016C019E, 1f, 2f, 3f, 0f, 0f, 0f, 1f, 0);
                var q = new List<TymQualifier> { new TymQualifier(A, 0, null) };

                TymInbox.Offer(new TymHandoff(1, anchor, 10f, q, true));
                TymInbox.Offer(new TymHandoff(2, anchor, 10f, q, true));

                Assert.IsTrue(TymInbox.TryTake(out var got));
                Assert.AreEqual(2u, got.RunId, "a newer offer replaces an untaken one");
                Assert.IsFalse(TymInbox.TryTake(out _), "taken once");
            }
            finally
            {
                TymInbox.ClearForTest();
            }
        }
    }
}
