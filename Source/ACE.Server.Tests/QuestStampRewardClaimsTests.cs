using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database;
using ACE.Database.Models.Shard;
using ACE.Entity.Enum;
using ACE.Server.Command.Handlers;
using ACE.Server.Entity;
using ACE.Server.Entity.RewardClaims;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;

using static ACE.Server.Tests.EmoteSqlParser;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The quest stamp reward crate / Drift Pack claim at Deed-Counter Watari Jun (EmoteType 9008): the pure planner, the executor against a fake
    /// IRewardClaimStore and a fake player host, the key family, the claimed-keys cache and the wiring pins.
    ///
    /// Statics this class touches, all seeded and restored here: PropertyManager quest_stamps_enabled, quest_stamp_milestones_enabled and quest_stamp_reward_claims_enabled,
    /// RewardClaimService (store and EnabledSource, via ResetForTesting) and QuestStampRewardClaimCache. Run it alone as well as in the full suite.
    /// </summary>
    [TestClass]
    public class QuestStampRewardClaimsTests
    {
        private const string MilestonesKey = "quest_stamp_milestones_enabled";
        private const uint CrateLow = 1000316, CrateMedium = 1000317, CrateHigh = 1000318, Pack = 1000319;
        private const uint Account = 7001;

        public TestContext TestContext { get; set; }

        private FakeRewardClaimStore store;
        private bool priorMilestones, priorClaims, priorParent;

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        [TestInitialize]
        public void Init()
        {
            priorMilestones = PropertyManager.GetBool(MilestonesKey).Item;
            priorClaims = PropertyManager.GetBool(QuestStampRewardClaims.EnabledKey).Item;
            priorParent = PropertyManager.GetBool(QuestStampRewardClaims.ParentKey).Item;

            Assert.IsTrue(PropertyManager.ModifyBool(QuestStampRewardClaims.ParentKey, true));
            Assert.IsTrue(PropertyManager.ModifyBool(MilestonesKey, true));
            Assert.IsTrue(PropertyManager.ModifyBool(QuestStampRewardClaims.EnabledKey, true));

            store = new FakeRewardClaimStore();
            RewardClaimService.ResetForTesting(store);
            RewardClaimService.EnabledSource = () => true;
            QuestStampRewardClaimCache.ResetForTesting();
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyBool(MilestonesKey, priorMilestones);
            PropertyManager.ModifyBool(QuestStampRewardClaims.EnabledKey, priorClaims);
            PropertyManager.ModifyBool(QuestStampRewardClaims.ParentKey, priorParent);
            RewardClaimService.ResetForTesting(null);
            QuestStampRewardClaimCache.ResetForTesting();
        }

        // ---- fixtures ---------------------------------------------------------------------------------------------------

        /// <summary>The shipped shape on a synthetic ladder: a crate every 250 (low to 1000, medium to 2000, high above), a pack every 1000, up to 5000.</summary>
        private static IReadOnlyList<MilestoneRow> Ladder(uint max = 5000)
        {
            var rows = new List<MilestoneRow>();

            for (uint t = 250; t <= max; t += 250)
            {
                var crate = t <= 1000 ? new MilestoneCrate("low", "stamp_crate_low", CrateLow)
                    : t <= 2000 ? new MilestoneCrate("medium", "stamp_crate_medium", CrateMedium)
                    : new MilestoneCrate("high", "stamp_crate_high", CrateHigh);

                rows.Add(new MilestoneRow(t, Array.Empty<MilestoneEffect>(), null, "", crate, t % 1000 == 0 ? new MilestonePack(Pack) : null));
            }

            return rows;
        }

        private sealed class FakeRoom : IClaimRoom
        {
            public int FreeInventory, FreeContainers;
            public readonly List<uint> Reserved = new List<uint>();

            public bool TryReserve(uint wcid)
            {
                if (wcid == Pack)
                {
                    if (FreeContainers < 1)
                        return false;

                    FreeContainers--;
                }
                else
                {
                    if (FreeInventory < 1)
                        return false;

                    FreeInventory--;
                }

                Reserved.Add(wcid);
                return true;
            }
        }

        private sealed class FakeItem : IClaimItem
        {
            public string Name { get; set; }
            public StampGrant Grant;
        }

        private sealed class FakeHost : IStampClaimHost
        {
            public uint AccountId { get; set; } = Account;
            public uint CharacterId { get; set; } = 0x50000001;
            public string Address { get; set; } = "203.0.113.9";
            public bool IsPvpTemplated { get; set; }
            public long HighWater { get; set; }

            public int FreeInventory = 100, FreeContainers = 100;

            public readonly HashSet<string> CreateFailsFor = new HashSet<string>();
            public readonly HashSet<string> GiveFailsFor = new HashSet<string>();
            public readonly HashSet<string> GiveThrowsFor = new HashSet<string>();
            public bool HoldsAfterThrow;
            public Action<StampGrant> OnCreate;

            public readonly List<string> Said = new List<string>();
            public readonly List<StampGrant> Given = new List<StampGrant>();
            public readonly List<FakeItem> Destroyed = new List<FakeItem>();
            public readonly List<StampGrant> Created = new List<StampGrant>();
            public int ClaimsChanged;

            private readonly object gate = new object();

            public IClaimRoom BeginRoom() => new FakeRoom { FreeInventory = FreeInventory, FreeContainers = FreeContainers };

            public IClaimItem CreateItem(StampGrant grant)
            {
                OnCreate?.Invoke(grant);

                if (CreateFailsFor.Contains(grant.Key))
                    return null;

                lock (gate)
                    Created.Add(grant);

                return new FakeItem
                {
                    Grant = grant,
                    Name = grant.Wcid == Pack ? "Drift Pack" : grant.Wcid == CrateLow ? "Low Quest Reward Crate" : grant.Wcid == CrateMedium ? "Medium Quest Reward Crate" : "High Quest Reward Crate",
                };
            }

            public bool TryGive(IClaimItem item)
            {
                var grant = ((FakeItem)item).Grant;

                if (GiveThrowsFor.Contains(grant.Key))
                    throw new InvalidOperationException("send failed after the add");

                if (GiveFailsFor.Contains(grant.Key))
                    return false;

                lock (gate)
                {
                    Given.Add(grant);

                    if (grant.Wcid == Pack)
                        FreeContainers--;
                    else
                        FreeInventory--;
                }

                return true;
            }

            public bool Holds(IClaimItem item)
            {
                if (!HoldsAfterThrow)
                    return false;

                lock (gate)
                    Given.Add(((FakeItem)item).Grant);

                return true;
            }

            public void Destroy(IClaimItem item)
            {
                lock (gate)
                    Destroyed.Add((FakeItem)item);
            }

            public void Say(string text)
            {
                lock (gate)
                    Said.Add(text);
            }

            public void OnClaimsChanged() => Interlocked.Increment(ref ClaimsChanged);
        }

        /// <summary>A lock around the fake store, for the tests that run two claims at once.</summary>
        private sealed class SyncStore : IRewardClaimStore
        {
            private readonly FakeRewardClaimStore inner;
            private readonly object gate = new object();

            public SyncStore(FakeRewardClaimStore inner) => this.inner = inner;

            public RewardClaimInsertResult TryInsert(RewardClaim row) { lock (gate) return inner.TryInsert(row); }
            public bool TryGetClaims(string claimKey, uint? accountId, string ipKey, out List<RewardClaim> rows) { lock (gate) return inner.TryGetClaims(claimKey, accountId, ipKey, out rows); }
            public bool TryGetRewardClaimKeysForAccount(uint accountId, IReadOnlyCollection<string> keys, out List<string> claimed) { lock (gate) return inner.TryGetRewardClaimKeysForAccount(accountId, keys, out claimed); }
            public bool Delete(string claimKey, uint? accountId, string ipKey, out int deleted) { lock (gate) return inner.Delete(claimKey, accountId, ipKey, out deleted); }
            public bool TryRekeyAccount(uint accountId, Func<RewardClaim, bool, string> decide, out RewardClaimRekeyResult result) { lock (gate) return inner.TryRekeyAccount(accountId, decide, out result); }
        }

        private static string Crate(uint t) => QuestStampRewardKeys.Crate(t);
        private static string PackKey(uint t) => QuestStampRewardKeys.Pack(t);

        private StampClaimResult Run(FakeHost host, IReadOnlyList<MilestoneRow> ladder = null) => QuestStampRewardClaims.Execute(host, ladder ?? Ladder());

        // ---- the planner ------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Plan_WalksRungsAtOrBelowTheLevelAscending_CrateBeforePack()
        {
            var plan = QuestStampRewardClaims.Plan(Ladder(), 1000, new HashSet<string>(), new FakeRoom { FreeInventory = 10, FreeContainers = 10 });

            CollectionAssert.AreEqual(
                new[] { Crate(250), Crate(500), Crate(750), Crate(1000), PackKey(1000) },
                plan.Grants.Select(g => g.Key).ToArray());
            Assert.AreEqual(0, plan.SkippedForRoom.Count);
            Assert.AreEqual("stamp_crate_low", plan.Grants[0].Profile);
            Assert.IsNull(plan.Grants[4].Profile);
        }

        [TestMethod]
        public void Plan_SkipsClaimedKeys_WithoutReservingRoomForThem()
        {
            var room = new FakeRoom { FreeInventory = 2, FreeContainers = 0 };
            var claimed = new HashSet<string> { Crate(250), Crate(500), PackKey(1000) };

            var plan = QuestStampRewardClaims.Plan(Ladder(), 1000, claimed, room);

            CollectionAssert.AreEqual(new[] { Crate(750), Crate(1000) }, plan.Grants.Select(g => g.Key).ToArray());
            Assert.AreEqual(0, plan.SkippedForRoom.Count, "claimed keys must cost no room");
            Assert.AreEqual(2, room.Reserved.Count);
        }

        [TestMethod]
        public void Plan_ReservesCumulatively_AndReportsWhatDidNotFit()
        {
            var plan = QuestStampRewardClaims.Plan(Ladder(), 2000, new HashSet<string>(), new FakeRoom { FreeInventory = 3, FreeContainers = 1 });

            // 8 crates and 2 packs are owed; 3 crate slots and 1 pack slot: the first three crates and the FIRST pack (1000) go
            CollectionAssert.AreEqual(new[] { Crate(250), Crate(500), Crate(750), PackKey(1000) }, plan.Grants.Select(g => g.Key).ToArray());
            Assert.AreEqual(5, plan.SkippedForRoom.Count(g => g.Kind == StampGrantKind.Crate));
            Assert.AreEqual(1, plan.SkippedForRoom.Count(g => g.Kind == StampGrantKind.Pack));
        }

        [TestMethod]
        public void Plan_NothingBelowTheFirstRung_AndAnEmptyLadder()
        {
            Assert.AreEqual(0, QuestStampRewardClaims.Plan(Ladder(), 249, new HashSet<string>(), new FakeRoom { FreeInventory = 9, FreeContainers = 9 }).Grants.Count);
            Assert.AreEqual(0, QuestStampRewardClaims.Plan(Ladder(), 0, new HashSet<string>(), new FakeRoom { FreeInventory = 9, FreeContainers = 9 }).Grants.Count);
            Assert.AreEqual(0, QuestStampRewardClaims.Plan(Array.Empty<MilestoneRow>(), 5000, new HashSet<string>(), new FakeRoom { FreeInventory = 9, FreeContainers = 9 }).Grants.Count);
        }

        [TestMethod]
        public void Plan_AtTheTopOfTheLadder_OwesTwentyCratesAndFivePacks()
        {
            var plan = QuestStampRewardClaims.Plan(Ladder(), 5000, new HashSet<string>(), new FakeRoom { FreeInventory = 99, FreeContainers = 99 });

            Assert.AreEqual(20, plan.Grants.Count(g => g.Kind == StampGrantKind.Crate));
            Assert.AreEqual(5, plan.Grants.Count(g => g.Kind == StampGrantKind.Pack));
            CollectionAssert.AreEqual(plan.Grants.Select(g => g.Threshold).OrderBy(t => t).ToArray(), plan.Grants.Select(g => g.Threshold).ToArray(), "ascending");
        }

        // ---- player text ------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Text_IsVerbatim_SingularPluralAndZeroPartsOmitted()
        {
            Assert.AreEqual("You receive a Low Quest Reward Crate for reaching 250 quest stamps.", QuestStampRewardClaims.ReceiveLine("Low Quest Reward Crate", 250));

            StampGrant C(uint t) => new StampGrant(t, StampGrantKind.Crate, Crate(t), CrateLow, "p");
            StampGrant P(uint t) => new StampGrant(t, StampGrantKind.Pack, PackKey(t), Pack, null);

            Assert.AreEqual("No room for: 1 reward crate. Make room and speak to me again.", QuestStampRewardClaims.NoRoomLine(new[] { C(250) }));
            Assert.AreEqual("No room for: 2 reward crates, 1 Drift Pack. Make room and speak to me again.", QuestStampRewardClaims.NoRoomLine(new[] { C(250), P(1000), C(500) }));
            Assert.AreEqual("No room for: 2 Drift Packs. Make room and speak to me again.", QuestStampRewardClaims.NoRoomLine(new[] { P(1000), P(2000) }));
            Assert.AreEqual("No room for: 3 reward crates, 1 Drift Pack. Make room and speak to me again.", QuestStampRewardClaims.NoRoomLine(new[] { C(1), C(2), C(3), P(4) }));
            Assert.IsNull(QuestStampRewardClaims.NoRoomLine(Array.Empty<StampGrant>()));

            Assert.AreEqual("The Deed-Counter's reward ledger is closed right now.", QuestStampRewardClaims.ClosedMessage);
            Assert.AreEqual("The reward ledger could not be reached. Nothing was given; please try again shortly.", QuestStampRewardClaims.StoreFailedMessage);

            foreach (var text in new[] { QuestStampRewardClaims.ClosedMessage, QuestStampRewardClaims.StoreFailedMessage, QuestStampRewardClaims.NoRoomLine(new[] { C(250), P(1000) }), QuestStampRewardClaims.ReceiveLine("X", 1) })
                Assert.IsTrue(text.All(c => c >= 0x20 && c < 0x7F), "ASCII only: " + text);
        }

        // ---- the claim --------------------------------------------------------------------------------------------------

        [TestMethod]
        public void FirstTalk_GrantsEveryReachedRung_OncePerAccount_AndASecondTalkGivesAndInsertsNothing()
        {
            var host = new FakeHost { HighWater = 1000 };

            var first = Run(host);

            Assert.AreEqual(StampClaimStatus.Processed, first.Status);
            CollectionAssert.AreEqual(new[] { Crate(250), Crate(500), Crate(750), Crate(1000), PackKey(1000) }, host.Given.Select(g => g.Key).ToArray());
            Assert.AreEqual(5, store.Rows.Count);
            Assert.AreEqual(5, store.InsertCalls);
            Assert.AreEqual("You receive a Low Quest Reward Crate for reaching 250 quest stamps.", host.Said[0]);
            Assert.AreEqual("You receive a Drift Pack for reaching 1000 quest stamps.", host.Said[4]);
            Assert.AreEqual(5, host.Said.Count);

            var said = host.Said.Count;
            var inserts = store.InsertCalls;
            host.Given.Clear();

            var second = Run(host);

            Assert.AreEqual(StampClaimStatus.NothingToClaim, second.Status);
            Assert.AreEqual(0, host.Given.Count, "a second talk gives nothing");
            Assert.AreEqual(inserts, store.InsertCalls, "a second talk inserts nothing");
            Assert.AreEqual(said, host.Said.Count, "and says nothing extra");
            Assert.AreEqual(5, store.Rows.Count);
        }

        [TestMethod]
        public void CratesAreStampedWithTheirProfile_ThroughTheSeam()
        {
            var host = new FakeHost { HighWater = 2250 };

            Run(host);

            Assert.AreEqual("stamp_crate_low", host.Created.First(g => g.Key == Crate(250)).Profile);
            Assert.AreEqual("stamp_crate_medium", host.Created.First(g => g.Key == Crate(1250)).Profile);
            Assert.AreEqual("stamp_crate_high", host.Created.First(g => g.Key == Crate(2250)).Profile);
            Assert.AreEqual(CrateHigh, host.Created.First(g => g.Key == Crate(2250)).Wcid);
        }

        [TestMethod]
        public void TheAuthoritativeLedgerDecides_NotTheCache()
        {
            // a cache claiming everything must not stop a claim the ledger still owes, and an empty cache must not re-grant
            QuestStampRewardClaimCache.Replace(Account, Ladder().SelectMany(r => new[] { Crate(r.Threshold), PackKey(r.Threshold) }));

            var host = new FakeHost { HighWater = 250 };
            Run(host);
            Assert.AreEqual(1, host.Given.Count, "the stale cache said claimed, the ledger said owed");
            Assert.IsTrue(QuestStampRewardClaimCache.IsClaimed(Account, Crate(250)));

            QuestStampRewardClaimCache.ResetForTesting();
            var again = new FakeHost { HighWater = 250 };
            Run(again);
            Assert.AreEqual(0, again.Given.Count, "the ledger holds it even though the cache is empty");
        }

        [TestMethod]
        public void ANoRoomRefusal_RecordsNothing_AndARetryAfterMakingRoomGrants()
        {
            var host = new FakeHost { HighWater = 1000, FreeInventory = 0, FreeContainers = 0 };

            var refused = Run(host);

            Assert.AreEqual(StampClaimStatus.Processed, refused.Status);
            Assert.AreEqual(0, store.InsertCalls, "nothing may be recorded for a refusal");
            Assert.AreEqual(0, store.Rows.Count);
            Assert.AreEqual(0, host.Created.Count, "no object is created for a refused grant");
            CollectionAssert.AreEqual(new[] { "No room for: 4 reward crates, 1 Drift Pack. Make room and speak to me again." }, host.Said);

            host.Said.Clear();
            host.FreeInventory = 10;
            host.FreeContainers = 1;

            Run(host);

            Assert.AreEqual(5, store.Rows.Count);
            Assert.AreEqual(5, host.Given.Count);
            Assert.IsFalse(host.Said.Any(s => s.StartsWith("No room")));
        }

        [TestMethod]
        public void PartialRoom_GrantsAscending_AndReportsTheRemainder()
        {
            var host = new FakeHost { HighWater = 2000, FreeInventory = 3, FreeContainers = 5 };

            Run(host);

            // 8 crates and 2 packs owed: 3 crate slots, 2 pack slots. Given in plan order: ascending, a rung's crate before its pack.
            CollectionAssert.AreEqual(new[] { Crate(250), Crate(500), Crate(750), PackKey(1000), PackKey(2000) }, host.Given.Select(g => g.Key).ToArray());
            Assert.AreEqual(5, store.Rows.Count);
            Assert.AreEqual("No room for: 5 reward crates. Make room and speak to me again.", host.Said.Last());

            host.Said.Clear();
            host.Given.Clear();
            host.FreeInventory = 10;
            Run(host);
            Assert.AreEqual(5, host.Given.Count, "the five skipped crates arrive once there is room");
            Assert.AreEqual(10, store.Rows.Count);
        }

        [TestMethod]
        public void APackRefusedForFullSidePackSlots_StillLetsTheCratesThrough()
        {
            var host = new FakeHost { HighWater = 1000, FreeInventory = 10, FreeContainers = 0 };

            Run(host);

            CollectionAssert.AreEqual(new[] { Crate(250), Crate(500), Crate(750), Crate(1000) }, host.Given.Select(g => g.Key).ToArray());
            CollectionAssert.DoesNotContain(store.Rows.Select(r => r.ClaimKey).ToList(), PackKey(1000));
            Assert.AreEqual("No room for: 1 Drift Pack. Make room and speak to me again.", host.Said.Last());
        }

        [TestMethod]
        public void InsertedRowsCarryANullIpKey_AndTwoAccountsFromOneHouseholdBothGrant()
        {
            var a = new FakeHost { AccountId = 7001, HighWater = 500, Address = "203.0.113.9" };
            var b = new FakeHost { AccountId = 7002, HighWater = 500, Address = "203.0.113.9" };

            Run(a);
            Run(b);

            Assert.AreEqual(2, a.Given.Count);
            Assert.AreEqual(2, b.Given.Count, "no household rule: the same address does not block the second account");
            Assert.AreEqual(4, store.Rows.Count);
            Assert.IsTrue(store.Rows.All(r => r.IpKey == null), "ip_Key must be NULL on every row");
            Assert.IsTrue(store.Rows.All(r => r.NpcWcid == 1000310));
            Assert.IsTrue(store.Rows.All(r => r.IpAddress == "203.0.113.9"), "the address is kept for audit only");
        }

        [TestMethod]
        public void AGiveFailureAfterTheGrant_DeletesTheClaimRow_DestroysTheObject_AndRetryWorks()
        {
            var host = new FakeHost { HighWater = 750 };
            host.GiveFailsFor.Add(Crate(500));

            Run(host);

            CollectionAssert.AreEqual(new[] { Crate(250), Crate(750) }, host.Given.Select(g => g.Key).ToArray(), "the failed one does not stop the later ones");
            CollectionAssert.DoesNotContain(store.Rows.Select(r => r.ClaimKey).ToList(), Crate(500), "the claim row must be taken back");
            Assert.AreEqual(1, store.DeleteCalls);
            Assert.AreEqual(1, host.Destroyed.Count);
            Assert.AreEqual(Crate(500), host.Destroyed[0].Grant.Key);
            Assert.IsFalse(QuestStampRewardClaimCache.IsClaimed(Account, Crate(500)));
            Assert.IsTrue(host.Said.Last().StartsWith("No room for: 1 reward crate"), "the player is told to make room");

            host.GiveFailsFor.Clear();
            host.Said.Clear();
            Run(host);

            Assert.AreEqual(Crate(500), host.Given.Last().Key, "the retry grants the reward the failed give left owed");
            Assert.AreEqual(3, store.Rows.Count);
        }

        [TestMethod]
        public void AGiveThatThrows_IsMeasured_NotGuessed()
        {
            var delivered = new FakeHost { HighWater = 250, HoldsAfterThrow = true };
            delivered.GiveThrowsFor.Add(Crate(250));
            Run(delivered);
            Assert.AreEqual(1, store.Rows.Count, "the object WAS added before the throw, so the claim stands");
            Assert.AreEqual(0, store.DeleteCalls);
            Assert.AreEqual(0, delivered.Destroyed.Count);

            store.Rows.Clear();
            QuestStampRewardClaimCache.ResetForTesting();

            var lost = new FakeHost { HighWater = 250, HoldsAfterThrow = false };
            lost.GiveThrowsFor.Add(Crate(250));
            Run(lost);
            Assert.AreEqual(0, store.Rows.Count, "the object was NOT added, so the claim is taken back");
            Assert.AreEqual(1, store.DeleteCalls);
            Assert.AreEqual(1, lost.Destroyed.Count);
        }

        [TestMethod]
        public void ACreateFailure_StopsBeforeRecordingAnything_AndTellsThePlayer()
        {
            var host = new FakeHost { HighWater = 1000 };
            host.CreateFailsFor.Add(Crate(500));

            var result = Run(host);

            Assert.AreEqual(StampClaimStatus.CreateFailed, result.Status, "a create failure is not a Processed claim");
            CollectionAssert.AreEqual(new[] { Crate(250) }, host.Given.Select(g => g.Key).ToArray());
            CollectionAssert.AreEqual(new[] { Crate(250) }, result.Given.Select(g => g.Key).ToArray());
            Assert.AreEqual(1, store.InsertCalls, "a create failure records nothing for it, and nothing after it");
            Assert.AreEqual(1, store.Rows.Count);
            Assert.IsTrue(QuestStampRewardClaimCache.IsClaimed(Account, Crate(250)));
            Assert.IsFalse(QuestStampRewardClaimCache.IsClaimed(Account, Crate(500)));
            CollectionAssert.AreEqual(new[]
            {
                "You receive a Low Quest Reward Crate for reaching 250 quest stamps.",
                "Something went wrong preparing your reward. Nothing more was given; please try again shortly.",
            }, host.Said);
        }

        [TestMethod]
        public void ACreateFailureOnTheFirstGrant_SaysSo_AndRecordsNothing()
        {
            var host = new FakeHost { HighWater = 250 };
            host.CreateFailsFor.Add(Crate(250));

            var result = Run(host);

            Assert.AreEqual(StampClaimStatus.CreateFailed, result.Status);
            Assert.AreEqual(0, store.InsertCalls);
            Assert.AreEqual(0, store.Rows.Count);
            Assert.AreEqual(0, host.Given.Count);
            CollectionAssert.AreEqual(new[] { "Something went wrong preparing your reward. Nothing more was given; please try again shortly." }, host.Said);
        }

        [TestMethod]
        public void ACreateFailure_StillReportsWhatWasSkippedForRoomBeforeIt()
        {
            var host = new FakeHost { HighWater = 1000, FreeInventory = 2, FreeContainers = 0 };
            host.CreateFailsFor.Add(Crate(500));

            var result = Run(host);

            Assert.AreEqual(StampClaimStatus.CreateFailed, result.Status);
            CollectionAssert.AreEqual(new[]
            {
                "You receive a Low Quest Reward Crate for reaching 250 quest stamps.",
                "No room for: 2 reward crates, 1 Drift Pack. Make room and speak to me again.",
                "Something went wrong preparing your reward. Nothing more was given; please try again shortly.",
            }, host.Said);
            Assert.AreEqual(1, store.Rows.Count);
        }

        [TestMethod]
        public void ALedgerFailureAfterEarlierGrants_DoesNotClaimNothingWasGiven()
        {
            // 2 crate slots and 1 pack slot: 250 and 500 are planned, 750 and 1000 are skipped for room, then the ledger fails on 500
            var host = new FakeHost { HighWater = 1000, FreeInventory = 2, FreeContainers = 1 };
            host.OnCreate = g => { if (g.Key == Crate(500)) store.ThrowOnInsert = true; };

            var result = Run(host);

            Assert.AreEqual(StampClaimStatus.StoreFailed, result.Status);
            CollectionAssert.AreEqual(new[] { Crate(250) }, host.Given.Select(g => g.Key).ToArray(), "the first grant landed");
            CollectionAssert.AreEqual(new[] { Crate(250) }, result.Given.Select(g => g.Key).ToArray());
            CollectionAssert.AreEqual(new[] { Crate(250) }, store.Rows.Select(r => r.ClaimKey).ToArray(), "and only it is recorded");
            Assert.AreEqual(1, host.Destroyed.Count, "the object of the refused insert is destroyed");
            Assert.IsTrue(QuestStampRewardClaimCache.IsClaimed(Account, Crate(250)));
            Assert.IsFalse(QuestStampRewardClaimCache.IsClaimed(Account, Crate(500)));
            CollectionAssert.AreEqual(new[]
            {
                "You receive a Low Quest Reward Crate for reaching 250 quest stamps.",
                "No room for: 2 reward crates. Make room and speak to me again.",
                "The reward ledger could not be reached. Your remaining rewards were not given; please try again shortly.",
            }, host.Said);
            Assert.IsFalse(host.Said.Contains(QuestStampRewardClaims.StoreFailedMessage), "\"Nothing was given\" would be false here");
            Assert.IsTrue(host.ClaimsChanged > 0, "the grant that landed still refreshes the ladder");
        }

        [TestMethod]
        public void ALedgerFailureBeforeAnyGrant_KeepsTheNothingWasGivenLine()
        {
            store.ThrowOnInsert = true;
            var host = new FakeHost { HighWater = 1000, FreeInventory = 1, FreeContainers = 0 };

            var result = Run(host);

            Assert.AreEqual(StampClaimStatus.StoreFailed, result.Status);
            Assert.AreEqual(0, host.Given.Count);
            Assert.AreEqual(0, store.Rows.Count);
            CollectionAssert.AreEqual(new[]
            {
                "No room for: 3 reward crates, 1 Drift Pack. Make room and speak to me again.",
                "The reward ledger could not be reached. Nothing was given; please try again shortly.",
            }, host.Said);
        }

        [TestMethod]
        public void TheFailureTexts_AreVerbatimAndAscii()
        {
            Assert.AreEqual("The reward ledger could not be reached. Nothing was given; please try again shortly.", QuestStampRewardClaims.StoreFailedMessage);
            Assert.AreEqual("The reward ledger could not be reached. Your remaining rewards were not given; please try again shortly.", QuestStampRewardClaims.StoreFailedPartialMessage);
            Assert.AreEqual("Something went wrong preparing your reward. Nothing more was given; please try again shortly.", QuestStampRewardClaims.CreateFailedMessage);

            foreach (var t in new[] { QuestStampRewardClaims.StoreFailedPartialMessage, QuestStampRewardClaims.CreateFailedMessage })
                Assert.IsTrue(t.All(c => c >= 0x20 && c < 0x7F), t);
        }

        [TestMethod]
        public void TheConcurrencyComments_NoLongerClaimTwoTalksCannotInterleave()
        {
            foreach (var file in new[] { "ACE.Server/Entity/QuestStampRewardClaims.cs", "ACE.Server/WorldObjects/Player_QuestStampClaims.cs" })
            {
                var src = ReadSource(file);

                Assert.IsFalse(src.Contains("cannot interleave"), file);
                Assert.IsFalse(src.Contains("player's own action thread"), file);
                StringAssert.Contains(src, "claim_Key, account_Id", file);
            }
        }

        [TestMethod]
        public void AStoreFailureOnTheRead_RefusesTheWholeClaim_WithOneMessage()
        {
            store.FailReads = true;
            var host = new FakeHost { HighWater = 1000 };

            var result = Run(host);

            Assert.AreEqual(StampClaimStatus.StoreFailed, result.Status);
            Assert.AreEqual(0, store.InsertCalls);
            CollectionAssert.AreEqual(new[] { QuestStampRewardClaims.StoreFailedMessage }, host.Said);
            Assert.AreEqual(0, host.Created.Count);
        }

        [TestMethod]
        public void AStoreFailureOnTheInsert_DestroysTheObject_SaysSo_AndStops()
        {
            store.ThrowOnInsert = true;
            var host = new FakeHost { HighWater = 1000 };

            var result = Run(host);

            Assert.AreEqual(StampClaimStatus.StoreFailed, result.Status);
            Assert.AreEqual(1, store.InsertCalls, "stops at the first failure");
            Assert.AreEqual(1, host.Destroyed.Count);
            Assert.AreEqual(0, host.Given.Count);
            CollectionAssert.AreEqual(new[] { QuestStampRewardClaims.StoreFailedMessage }, host.Said);
            Assert.IsFalse(QuestStampRewardClaimCache.IsClaimed(Account, Crate(250)));
        }

        [TestMethod]
        public void ADeniedAccount_DestroysTheObject_MarksTheCache_AndGivesNothing()
        {
            // another session wins the insert between our ledger read and our insert
            var host = new FakeHost { HighWater = 250 };
            host.OnCreate = g => store.Rows.Add(new RewardClaim { ClaimKey = g.Key, AccountId = Account, IpKey = null, CharacterId = 9, NpcWcid = 1000310, ClaimToken = "rival" });

            Run(host);

            Assert.AreEqual(0, host.Given.Count);
            Assert.AreEqual(1, host.Destroyed.Count);
            Assert.AreEqual(0, host.Said.Count, "already claimed is not an error and says nothing");
            Assert.IsTrue(QuestStampRewardClaimCache.IsClaimed(Account, Crate(250)));
            Assert.AreEqual(1, store.Rows.Count);
        }

        [TestMethod]
        [DataRow("parent")]
        [DataRow("milestones")]
        [DataRow("claims")]
        [DataRow("once")]
        [DataRow("templated")]
        [DataRow("emptyladder")]
        [DataRow("noaccount")]
        public void FailsClosed_RecordsNothing_AndSaysTheLedgerIsClosed(string closer)
        {
            var host = new FakeHost { HighWater = 5000 };
            var ladder = Ladder();

            // positive control: the same claimant on the same ladder DOES get paid when nothing is closed
            var control = new FakeHost { HighWater = 5000, AccountId = 9999 };
            Run(control);
            Assert.AreEqual(25, control.Given.Count, "control: all 25 grants when open");
            store.Rows.Clear();
            store.InsertCalls = 0;
            store.KeyReadCalls = 0;
            QuestStampRewardClaimCache.ResetForTesting();

            switch (closer)
            {
                case "parent": PropertyManager.ModifyBool(QuestStampRewardClaims.ParentKey, false); break;
                case "milestones": PropertyManager.ModifyBool(MilestonesKey, false); break;
                case "claims": PropertyManager.ModifyBool(QuestStampRewardClaims.EnabledKey, false); break;
                case "once": RewardClaimService.EnabledSource = () => false; break;
                case "templated": host.IsPvpTemplated = true; break;
                case "emptyladder": ladder = Array.Empty<MilestoneRow>(); break;
                case "noaccount": host.AccountId = 0; break;
            }

            var result = Run(host, ladder);

            Assert.AreEqual(StampClaimStatus.Closed, result.Status);
            Assert.AreEqual(0, store.InsertCalls, "zero inserts");
            Assert.AreEqual(0, store.KeyReadCalls, "no ledger read either");
            Assert.AreEqual(0, store.Rows.Count);
            Assert.AreEqual(0, host.Created.Count);
            Assert.AreEqual(0, host.Given.Count);
            // an empty ladder owes nobody anything, so that one closer is silent; every other closer tells a player who is owed
            CollectionAssert.AreEqual(closer == "emptyladder" ? new string[0] : new[] { "The Deed-Counter's reward ledger is closed right now." }, host.Said);
        }

        // ---- the switches agree: the claim, /quests and the wire read the same SwitchClosedReason ------------------------

        [TestMethod]
        public void TheParentSwitch_QuestStampsEnabled_ClosesTheClaim_EvenWithAStoredHighWaterMark()
        {
            // the real key, as PropertyManager and /quests spell it
            Assert.AreEqual("quest_stamps_enabled", QuestStampRewardClaims.ParentKey);
            Assert.IsTrue(PropertyManager.GetBool("quest_stamps_enabled").Item, "premise: the default is on");

            PropertyManager.ModifyBool("quest_stamps_enabled", false);
            var host = new FakeHost { HighWater = 5000 };

            var result = Run(host);

            Assert.AreEqual(StampClaimStatus.Closed, result.Status);
            Assert.AreEqual(0, store.InsertCalls);
            Assert.AreEqual(0, host.Given.Count);
            StringAssert.Contains(QuestStampRewardClaims.ClosedReason(host, Ladder()), "quest_stamps_enabled");
        }

        [TestMethod]
        public void ClaimsOpen_IsFalse_WhenAnyOneOfTheFourSwitchesIsOff_AndTrueWhenAllAreOn()
        {
            Assert.IsTrue(QuestStampRewardClaims.ClaimsOpen(), "control: all on");
            Assert.IsNull(QuestStampRewardClaims.SwitchClosedReason());

            PropertyManager.ModifyBool(QuestStampRewardClaims.ParentKey, false);
            Assert.IsFalse(QuestStampRewardClaims.ClaimsOpen(), "parent");
            PropertyManager.ModifyBool(QuestStampRewardClaims.ParentKey, true);

            PropertyManager.ModifyBool(MilestonesKey, false);
            Assert.IsFalse(QuestStampRewardClaims.ClaimsOpen(), "milestones");
            PropertyManager.ModifyBool(MilestonesKey, true);

            PropertyManager.ModifyBool(QuestStampRewardClaims.EnabledKey, false);
            Assert.IsFalse(QuestStampRewardClaims.ClaimsOpen(), "claims");
            PropertyManager.ModifyBool(QuestStampRewardClaims.EnabledKey, true);

            RewardClaimService.EnabledSource = () => false;
            Assert.IsFalse(QuestStampRewardClaims.ClaimsOpen(), "ledger");
            RewardClaimService.EnabledSource = () => true;

            Assert.IsTrue(QuestStampRewardClaims.ClaimsOpen(), "control again: restored");
        }

        [TestMethod]
        public void ClaimsOpen_IgnoresTheClaimantReasons_ThatClosedReasonAlsoChecks()
        {
            var templated = new FakeHost { HighWater = 5000, IsPvpTemplated = true };

            Assert.IsNotNull(QuestStampRewardClaims.ClosedReason(templated, Ladder()));
            Assert.IsTrue(QuestStampRewardClaims.ClaimsOpen(), "the ladder view must not change for one claimant's templated status");
        }

        [TestMethod]
        public void TheProductionView_AndTheCommand_AndTheSignature_AllReadClaimsOpen()
        {
            var player = ReadSource("ACE.Server/WorldObjects/Player_QuestStamps.cs");
            StringAssert.Contains(player, "QuestStampRewardClaimed, QuestStampRewardClaims.ClaimsOpen());");
            StringAssert.Contains(player, "QuestStampRewardClaimsVersion, QuestStampRewardClaims.ClaimsOpen());");
            StringAssert.Contains(player, "QuestStampMilestones.CrossingLine(row, QuestStampRewardClaims.ClaimsOpen())");

            StringAssert.Contains(ReadSource("ACE.Server/Command/Handlers/PlayerCommands.cs"), "player.QuestStampRewardClaimed, QuestStampRewardClaims.ClaimsOpen()))");
        }

        // ---- the closed line is said only to a player who is owed something (judged by the cache) -------------------------

        private int ClosedLinesFor(FakeHost host)
        {
            PropertyManager.ModifyBool(QuestStampRewardClaims.EnabledKey, false);
            var result = Run(host);
            Assert.AreEqual(StampClaimStatus.Closed, result.Status);
            Assert.AreEqual(0, store.InsertCalls, "closed records nothing");
            Assert.AreEqual(0, store.KeyReadCalls, "closed reads no ledger");
            return host.Said.Count(t => t == QuestStampRewardClaims.ClosedMessage);
        }

        [TestMethod]
        public void Closed_SaysNothing_ToAPlayerWithNoReachedReward()
        {
            Assert.AreEqual(0, ClosedLinesFor(new FakeHost { HighWater = 0 }));
        }

        [TestMethod]
        public void Closed_SaysNothing_BelowTheFirstRung()
        {
            Assert.AreEqual(0, ClosedLinesFor(new FakeHost { HighWater = 249 }));
        }

        [TestMethod]
        public void Closed_SaysNothing_WhenTheCacheShowsEveryReachedRewardClaimed()
        {
            QuestStampRewardClaimCache.Replace(Account, new[] { Crate(250), Crate(500) });

            Assert.AreEqual(0, ClosedLinesFor(new FakeHost { HighWater = 500 }));
        }

        [TestMethod]
        public void Closed_SaysTheLine_WhenOneReachedCrateIsUnclaimedInTheCache()
        {
            QuestStampRewardClaimCache.Replace(Account, new[] { Crate(250) });
            var host = new FakeHost { HighWater = 500 };

            Assert.AreEqual(1, ClosedLinesFor(host));
            CollectionAssert.AreEqual(new[] { QuestStampRewardClaims.ClosedMessage }, host.Said);
        }

        [TestMethod]
        public void Closed_SaysTheLine_WhenOnlyAReachedPackIsUnclaimed()
        {
            // 1000 reaches crates 250..1000 and the 1000 pack; every crate is claimed, the pack is not
            QuestStampRewardClaimCache.Replace(Account, new[] { Crate(250), Crate(500), Crate(750), Crate(1000) });

            Assert.AreEqual(1, ClosedLinesFor(new FakeHost { HighWater = 1000 }));
        }

        [TestMethod]
        public void Closed_SaysTheLine_WhenTheCacheIsNotLoaded_AndSomethingIsReached()
        {
            Assert.IsFalse(QuestStampRewardClaimCache.IsLoaded(Account));

            Assert.AreEqual(1, ClosedLinesFor(new FakeHost { HighWater = 250 }));
        }

        [TestMethod]
        public void Closed_ByTheLedgerSwitch_AlsoStaysSilent_ForAPlayerOwedNothing()
        {
            RewardClaimService.EnabledSource = () => false;
            var host = new FakeHost { HighWater = 0 };

            Assert.AreEqual(StampClaimStatus.Closed, Run(host).Status);
            Assert.AreEqual(0, host.Said.Count);
        }

        [TestMethod]
        public void TheClaimIsNeverUngated_WhenTheOnceSwitchIsOff_ThoughTheEmotePathWouldPay()
        {
            // the existing ClaimRewardOnce path passes straight to TestSuccess when reward_claim_once_enabled is off
            RewardClaimService.EnabledSource = () => false;
            var emote = RewardClaimService.Evaluate(new RewardClaimRequest { ClaimKey = RewardClaimAllowlist.TigerEyeHammer, EmoterWcid = RewardClaimAllowlist.MasterAtArmsOrdwinCray, AccountId = 5 });
            Assert.AreEqual(RewardClaimBranch.TestSuccess, emote.Branch, "premise: the emote path fails OPEN");

            var host = new FakeHost { HighWater = 5000 };
            Assert.AreEqual(StampClaimStatus.Closed, Run(host).Status, "the crate claim must fail CLOSED");
            Assert.AreEqual(0, host.Given.Count);
        }

        [TestMethod]
        public void NothingToClaim_BelowTheFirstRung_ReadsNoLedgerAndSaysNothing()
        {
            var host = new FakeHost { HighWater = 249 };

            var result = Run(host);

            Assert.AreEqual(StampClaimStatus.NothingToClaim, result.Status);
            Assert.AreEqual(0, store.KeyReadCalls);
            Assert.AreEqual(0, store.InsertCalls);
            Assert.AreEqual(0, host.Said.Count);
        }

        [TestMethod]
        public void TheLevelIsTheHighWaterMark_NeverTheLiveTotal()
        {
            // behaviour: the executor takes its level from the host's HighWater only
            var host = new FakeHost { HighWater = 500 };
            Run(host);
            CollectionAssert.AreEqual(new[] { Crate(250), Crate(500) }, host.Given.Select(g => g.Key).ToArray());

            // wiring: the production host reads the account HIGH-WATER mark and no live count
            var src = ReadSource("ACE.Server/WorldObjects/Player_QuestStampClaims.cs");
            StringAssert.Contains(src, "public long HighWater => player.GetAccountQuestStampHighWater();");
            Assert.IsFalse(Regex.IsMatch(src, @"\bAccountQuestStampCount\b|\bQuestStampCount\b"), "the claim must not read a live stamp total");

            var claims = ReadSource("ACE.Server/Entity/QuestStampRewardClaims.cs");
            Assert.IsFalse(Regex.IsMatch(claims, @"\bAccountQuestStampCount\b|\bQuestStampCount\b"));
        }

        [TestMethod]
        public void TwoConcurrentClaims_ForOneAccount_GrantEachKeyExactlyOnce()
        {
            for (var round = 0; round < 10; round++)
            {
                store = new FakeRewardClaimStore();
                RewardClaimService.ResetForTesting(new SyncStore(store));
                RewardClaimService.EnabledSource = () => true;
                QuestStampRewardClaimCache.ResetForTesting();

                var a = new FakeHost { HighWater = 5000 };
                var b = new FakeHost { HighWater = 5000 };
                using var barrier = new Barrier(2);

                Parallel.Invoke(
                    () => { barrier.SignalAndWait(); Run(a); },
                    () => { barrier.SignalAndWait(); Run(b); });

                var all = a.Given.Concat(b.Given).Select(g => g.Key).ToList();

                Assert.AreEqual(25, all.Count, $"round {round}: every key given exactly once across both sessions");
                Assert.AreEqual(25, all.Distinct().Count(), $"round {round}: no key given twice");
                Assert.AreEqual(25, store.Rows.Count, $"round {round}");
                Assert.AreEqual(a.Created.Count + b.Created.Count - all.Count, a.Destroyed.Count + b.Destroyed.Count, $"round {round}: every object that was not given was destroyed");
            }
        }

        [TestMethod]
        public void ClaimsChanged_IsSignalled_OnGrants()
        {
            var host = new FakeHost { HighWater = 250 };
            Run(host);
            Assert.IsTrue(host.ClaimsChanged > 0);
        }

        [TestMethod]
        public void SimulatedFirstTalkAtFiveThousandStamps_TimeOnTheCallingThread()
        {
            // The fake store has no network or disk, so this measures only OUR overhead on the calling thread. The database cost per insert is
            // additional and is not measurable here (see the PR notes).
            var host = new FakeHost { HighWater = 5000 };

            Run(new FakeHost { HighWater = 5000, AccountId = 1 });   // warm the JIT on another account
            var watch = Stopwatch.StartNew();
            var result = Run(host);
            watch.Stop();

            TestContext.WriteLine($"25-grant first talk with an in-memory store: {watch.Elapsed.TotalMilliseconds:F3} ms; inserts={store.InsertCalls - 25}, reads={store.KeyReadCalls - 1}");
            Assert.AreEqual(25, result.Given.Count);
            Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(1));
        }

        // ---- the claimed-keys cache -------------------------------------------------------------------------------------

        [TestMethod]
        public void Cache_UnloadedReadsUnclaimed_VersionChangesExactlyWhenTheSetDoes()
        {
            Assert.IsFalse(QuestStampRewardClaimCache.IsLoaded(5));
            Assert.IsFalse(QuestStampRewardClaimCache.IsClaimed(5, Crate(250)));
            Assert.AreEqual(0, QuestStampRewardClaimCache.Version(5));

            Assert.IsTrue(QuestStampRewardClaimCache.Replace(5, new[] { Crate(250) }));
            var v1 = QuestStampRewardClaimCache.Version(5);
            Assert.AreNotEqual(0, v1);
            Assert.IsTrue(QuestStampRewardClaimCache.IsClaimed(5, Crate(250)));
            Assert.IsFalse(QuestStampRewardClaimCache.IsClaimed(6, Crate(250)), "per account");

            Assert.IsFalse(QuestStampRewardClaimCache.Replace(5, new[] { Crate(250) }), "the same set is not a change");
            Assert.AreEqual(v1, QuestStampRewardClaimCache.Version(5));

            Assert.IsTrue(QuestStampRewardClaimCache.Add(5, PackKey(1000)));
            var v2 = QuestStampRewardClaimCache.Version(5);
            Assert.AreNotEqual(v1, v2);
            Assert.IsFalse(QuestStampRewardClaimCache.Add(5, PackKey(1000)));
            Assert.AreEqual(v2, QuestStampRewardClaimCache.Version(5));

            Assert.IsTrue(QuestStampRewardClaimCache.Replace(5, Array.Empty<string>()), "an admin clear shrinks the set");
            Assert.IsFalse(QuestStampRewardClaimCache.IsClaimed(5, Crate(250)));
        }

        [TestMethod]
        public void Cache_LoadAsksForExactlyTheLadderKeys_AndInstallsWhatTheAccountHolds()
        {
            var ladder = Ladder(1000);

            store.Rows.Add(new RewardClaim { ClaimKey = Crate(250), AccountId = Account, ClaimToken = "t1" });
            store.Rows.Add(new RewardClaim { ClaimKey = PackKey(1000), AccountId = Account, ClaimToken = "t2" });
            store.Rows.Add(new RewardClaim { ClaimKey = Crate(500), AccountId = Account + 1, ClaimToken = "t3" });
            store.Rows.Add(new RewardClaim { ClaimKey = "QuestStampSomethingElse", AccountId = Account, ClaimToken = "t4" });
            store.Rows.Add(new RewardClaim { ClaimKey = RewardClaimAllowlist.TigerEyeHammer, AccountId = Account, ClaimToken = "t5" });

            Assert.IsTrue(QuestStampRewardClaimCache.Load(Account, store, ladder, out var changed));
            Assert.IsTrue(changed);
            CollectionAssert.AreEquivalent(new[] { Crate(250), PackKey(1000) }, QuestStampRewardClaimCache.Keys(Account).ToList());

            // a point lookup by key: the request is the ladder's crate and pack keys, nothing broader
            Assert.AreEqual(1, store.KeyReadRequests.Count);
            CollectionAssert.AreEqual(new[] { Crate(250), Crate(500), Crate(750), Crate(1000), PackKey(1000) }, store.KeyReadRequests[0].ToList());

            store.FailReads = true;
            Assert.IsFalse(QuestStampRewardClaimCache.Load(Account, store, ladder, out _), "a failed read reports failure and leaves the cache");
            Assert.IsTrue(QuestStampRewardClaimCache.IsClaimed(Account, Crate(250)));
        }

        [TestMethod]
        public void Cache_LoadWithALadderThatHasNoCratesOrPacks_ReadsNothing()
        {
            var effectOnly = new[] { new MilestoneRow(100, new[] { new MilestoneEffect("mule", 100) }, null, "Mule +100") };

            Assert.IsTrue(QuestStampRewardClaimCache.Load(Account, store, effectOnly, out var changed));
            Assert.IsFalse(changed);
            Assert.IsTrue(QuestStampRewardClaimCache.Load(Account, store, Array.Empty<MilestoneRow>(), out _));
            Assert.AreEqual(0, store.KeyReadCalls, "no crate or pack rows: no query");
            Assert.IsFalse(QuestStampRewardClaimCache.IsLoaded(Account));
        }

        [TestMethod]
        public void TheClaim_ReadsTheLedgerByTheLiveLaddersKeys()
        {
            var host = new FakeHost { HighWater = 250 };

            Run(host);

            Assert.AreEqual(1, store.KeyReadRequests.Count);
            CollectionAssert.AreEqual(QuestStampRewardKeys.LadderKeys(Ladder()), store.KeyReadRequests[0].ToList());
            Assert.AreEqual(25, store.KeyReadRequests[0].Count);
        }

        [TestMethod]
        public void TheProductionHost_StampsEveryCrateWithItsProfileAndMultiplierOne_ThroughTheHooks()
        {
            var src = ReadSource("ACE.Server/WorldObjects/Player_QuestStampClaims.cs");

            var claims = ReadSource("ACE.Server/Entity/QuestStampRewardClaims.cs");

            // the host delegates creation to the one helper the tests call, and that helper stamps through the hooks
            StringAssert.Contains(src, "QuestStampRewardClaims.CreateGrantObject(grant, WorldObjectFactory.CreateNewWorldObject)");
            StringAssert.Contains(claims, "if (grant.Kind == StampGrantKind.Crate)");
            StringAssert.Contains(claims, "WorldEventHooks.StampRewardCrate(item, grant.Profile, CrateMultiplier);");
            Assert.AreEqual(1.0, QuestStampRewardClaims.CrateMultiplier, "a claimed crate pays exactly its profile's draws");

            // the stamp lands BEFORE the give (the object is saved with its properties): the helper runs inside CreateItem, ahead of TryGive
            Assert.IsTrue(src.IndexOf("CreateGrantObject", StringComparison.Ordinal) < src.IndexOf("TryCreateInInventoryWithNetworking", StringComparison.Ordinal));

            // and the hook forwards to the same Stamp the Gauntlet crate uses
            StringAssert.Contains(ReadSource("ACE.Server/WorldEvents/WorldEventHooks.cs"), "WorldEventRewardCrate.Stamp(crate, profile, multiplier);");
        }

        [TestMethod]
        public void TheClaimedSet_ReachesTheLadderView_AndTheTrackerSignature()
        {
            // the view: CrateClaimed / PackClaimed come from the accountClaimed callback the player passes
            var ladder = Ladder();
            QuestStampRewardClaimCache.Replace(Account, new[] { Crate(250), PackKey(1000) });

            var view = QuestStampMilestones.BuildView(ladder, true, 2000, 2000, 2000, _ => false, k => QuestStampRewardClaimCache.IsClaimed(Account, k));
            var r250 = view.Rows.First(r => r.Threshold == 250);
            var r500 = view.Rows.First(r => r.Threshold == 500);
            var r1000 = view.Rows.First(r => r.Threshold == 1000);

            Assert.IsTrue((r250.Flags & QuestStampRowFlags.CrateClaimed) != 0);
            Assert.IsTrue((r500.Flags & QuestStampRowFlags.CrateClaimed) == 0);
            Assert.IsTrue((r1000.Flags & QuestStampRowFlags.PackClaimed) != 0);

            // the signature: it must carry the claimed-set version so a claim on one character refreshes the account's others
            var src = ReadSource("ACE.Server/WorldObjects/Player_QuestStamps.cs");
            Assert.IsTrue(Regex.IsMatch(src, @"QuestStampsSignature\(\)\s*=>\s*\([^;]*QuestStampRewardClaimsVersion[,)]"), "QuestStampsSignature must include the claimed-set version");
            Assert.IsTrue(Regex.IsMatch(src, @"BuildView\([^;]*QuestStampRewardClaimed[,)]"), "BuildView must read the account claim cache");
            Assert.IsFalse(Regex.IsMatch(src, @"BuildView\([^;]*_ => false\)"));

            var cmd = ReadSource("ACE.Server/Command/Handlers/PlayerCommands.cs");
            Assert.IsTrue(Regex.IsMatch(cmd, @"CommandLines\([^;]*player\.QuestStampRewardClaimed[,)]"), "/quests must read the account claim cache");
            Assert.IsFalse(Regex.IsMatch(cmd, @"QuestStampMilestones\.CommandLines\([^;]*_ => false\)"));

            var player = ReadSource("ACE.Server/WorldObjects/Player_QuestStampClaims.cs");
            StringAssert.Contains(player, "Task.Run(() =>", "the login preload must run off the world thread");
            StringAssert.Contains(player, "QuestStampRewardClaimCache.Load(accountId, RewardClaimService.Store, ladder, out var changed)");
            StringAssert.Contains(ReadSource("ACE.Server/WorldObjects/Player_Networking.cs"), "PreloadQuestStampRewardClaims();");
        }

        // ---- the key family and /rewardclaim ----------------------------------------------------------------------------

        [TestMethod]
        public void TryParseStoredKey_RoundTripsTheFamily_AsAForeverEntryOwnedByWatariJun()
        {
            foreach (var key in new[] { Crate(250), Crate(5000), PackKey(1000), PackKey(5000), Crate(1), PackKey(4294967295) })
            {
                Assert.IsTrue(RewardClaimRules.TryParseStoredKey(key, out var entry), key);
                Assert.AreEqual(key, entry.Key);
                Assert.AreEqual(1000310u, entry.NpcWcid);
                Assert.AreEqual(ClaimPeriod.Forever, entry.Period);
                Assert.AreEqual(key, RewardClaimRules.StoredClaimKey(entry, null, DateTime.UtcNow), "the synthesized entry stores under its own key");
            }

            Assert.IsTrue(QuestStampRewardKeys.TryParse(PackKey(1000), out var isPack, out var threshold) && isPack && threshold == 1000);
            Assert.IsTrue(QuestStampRewardKeys.TryParse(Crate(250), out isPack, out threshold) && !isPack && threshold == 250);
        }

        [TestMethod]
        [DataRow("QuestStampCrate")]
        [DataRow("QuestStampPack")]
        [DataRow("QuestStampCrate0")]
        [DataRow("QuestStampCrate0250")]
        [DataRow("QuestStampCrate-5")]
        [DataRow("QuestStampCrate+5")]
        [DataRow("QuestStampCrate 5")]
        [DataRow("QuestStampCrate250x")]
        [DataRow("QuestStampCrate250#S4")]
        [DataRow("QuestStampCrate250#D20261002")]
        [DataRow("QuestStampCrate99999999999")]
        [DataRow("QuestStampCrate1.5")]
        [DataRow("questStampCrate250")]
        [DataRow("QuestStampTier1")]
        [DataRow("QuestStampSeen_x")]
        [DataRow("QuestStamp250")]
        [DataRow("NotAKey")]
        [DataRow("")]
        public void TryParseStoredKey_StillRejectsEverythingElse(string key)
        {
            Assert.IsFalse(RewardClaimRules.TryParseStoredKey(key, out var entry), key);
            Assert.IsNull(entry);
        }

        [TestMethod]
        public void TryParseStoredKey_StillAcceptsTheAllowlistAndItsPeriodicForms()
        {
            Assert.IsTrue(RewardClaimRules.TryParseStoredKey(RewardClaimAllowlist.TigerEyeHammer, out _));
            Assert.IsTrue(RewardClaimRules.TryParseStoredKey(RewardClaimAllowlist.ProvingGroundsSpeedTier1 + RewardClaimRules.SpeedSeasonSuffix + "4", out _));
            Assert.IsFalse(RewardClaimRules.TryParseStoredKey(RewardClaimAllowlist.ProvingGroundsSpeedTier1, out _), "a bare periodic key is still not a stored key");
        }

        [TestMethod]
        public void TheFamilyIsNotOnTheAllowlist_SoTheEmoteCanNeverGateIt()
        {
            Assert.IsFalse(RewardClaimAllowlist.Entries.Keys.Any(k => k.StartsWith("QuestStamp", StringComparison.Ordinal)));
            Assert.IsFalse(RewardClaimAllowlist.TryGet(Crate(250), out _));
            Assert.AreEqual(RewardClaimPrecheck.UngatedUnlistedKey, RewardClaimRules.Precheck(true, Crate(250), 1000310, 5), "ClaimRewardOnce still treats it as unlisted");
        }

        [TestMethod]
        public void RewardClaimCommand_ShowsAndClearsAFamilyKey_ForAnAccount()
        {
            var parsed = RewardClaimCommandText.Parse(new[] { "clear", PackKey(1000), "account", "bob" });
            Assert.AreEqual(RewardClaimCommandKind.Clear, parsed.Kind);
            Assert.IsNull(parsed.Error);
            Assert.AreEqual(PackKey(1000), parsed.Key);

            Assert.IsNull(RewardClaimCommandText.Parse(new[] { "show", Crate(250), "account", "bob" }).Error);
            Assert.IsNotNull(RewardClaimCommandText.Parse(new[] { "clear", "QuestStampCrate0", "account", "bob" }).Error);

            store.Rows.Add(new RewardClaim { ClaimKey = PackKey(1000), AccountId = 42, ClaimToken = "t", NpcWcid = 1000310 });

            var show = RewardClaimCommandText.Parse(new[] { "show", PackKey(1000), "account", "bob" });
            StringAssert.Contains(RewardClaimCommands.Execute(store, _ => 42, show, out _), "1 row(s)");

            RewardClaimCommands.Execute(store, _ => 42, parsed, out var cleared);
            Assert.IsTrue(cleared);
            Assert.AreEqual(0, store.Rows.Count, "the lost Drift Pack's claim is cleared, so the account can claim it again");

            StringAssert.Contains(RewardClaimCommandText.UsageText, "QuestStampPack");
            Assert.IsTrue(RewardClaimCommandText.UsageText.All(c => c == '\n' || (c >= 0x20 && c < 0x7F)));
        }

        // ---- wiring pins ------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheEmoteType_Is9008_TheNextFreeCustomId()
        {
            Assert.AreEqual(9008, (int)EmoteType.ClaimQuestStampRewards);

            var customs = Enum.GetValues<EmoteType>().Where(t => (int)t >= 9000).Select(t => (int)t).OrderBy(i => i).ToList();
            CollectionAssert.AreEqual(Enumerable.Range(9001, customs.Count).ToList(), customs, "custom ids stay contiguous from 9001");
        }

        [TestMethod]
        public void TheEmoteManager_DispatchesTheEmote_NextToTheClaimRewardOnceFamily_AndIsNotBranching()
        {
            var src = ReadSource("ACE.Server/WorldObjects/Managers/EmoteManager.cs");

            Assert.IsTrue(Regex.IsMatch(src, @"case\s+EmoteType\.ClaimQuestStampRewards\s*:[^}]*player\?\.ClaimQuestStampRewards\(player\.Session\?\.ClientAddress\?\.ToString\(\)\)\s*;\s*break\s*;"), "dispatch to Player.ClaimQuestStampRewards");

            // not a branching type: absent from the IsBranching-style list that holds ClaimRewardOnce
            var branching = Regex.Match(src, @"case\s+EmoteType\.InqContractsFull\s*:\s*case\s+EmoteType\.ClaimRewardOnce\s*:\s*return\s+true\s*;");
            Assert.IsTrue(branching.Success, "premise: the branching list is still there");
            Assert.IsFalse(src.Substring(Math.Max(0, branching.Index - 800), 1600).Contains("ClaimQuestStampRewards"));

            Assert.IsFalse(Regex.IsMatch(ReadSource("ACE.Server/QuestStatus/QuestStatusEvaluator.cs"), @"UndecidableBranchTypes[^;]*ClaimQuestStampRewards"));
        }

        [TestMethod]
        public void TheNewSwitch_DefaultsOn_InAllThreeRegistries()
        {
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties.TryGetValue(QuestStampRewardClaims.EnabledKey, out var p));
            Assert.IsTrue(p.Item, "new settings default ON");

            StringAssert.Contains(ReadRepoFile("Source/config-defaults.tsv").Replace("\r\n", "\n"), "\nquest_stamp_reward_claims_enabled\tbool\ttrue\ttrue\t\n");
            StringAssert.Contains(ReadRepoFile("Source/ACE.Server/config-metadata.tsv").Replace("\r\n", "\n"), "\nquest_stamp_reward_claims_enabled\t");
        }

        [TestMethod]
        public void TheStoreInterface_HasTheNewReadOnlyMethod_AndTheDaoHasNoTransaction()
        {
            var dao = ReadSource("ACE.Database/ShardDatabase_RewardClaim.cs");
            var start = dao.IndexOf("public bool TryGetRewardClaimKeysForAccount", StringComparison.Ordinal);
            Assert.IsTrue(start > 0);
            var end = dao.IndexOf("public bool DeleteRewardClaims", start, StringComparison.Ordinal);
            var body = dao.Substring(start, end - start);

            Assert.IsFalse(body.Contains("BeginTransaction"), "a read-only query: no explicit transaction");
            Assert.IsFalse(body.Contains("SerializedShardDatabase"), "the ledger bypasses the serialized queue like its siblings");
            StringAssert.Contains(body, "new ShardDbContext()");
            // point lookups on the primary key (claim_Key, account_Id): an IN list of exact keys, never a LIKE scan
            StringAssert.Contains(body, "`account_Id` = @accountId AND `claim_Key` IN (");
            Assert.IsFalse(body.Contains("LIKE"), "a prefix scan walks every claimant's rows");
            StringAssert.Contains(body, "IReadOnlyCollection<string> keys");

            StringAssert.Contains(ReadSource("ACE.Server/Entity/RewardClaims/IRewardClaimStore.cs"), "DatabaseManager.Shard.BaseDatabase.TryGetRewardClaimKeysForAccount");
        }

        // ---- content pin ------------------------------------------------------------------------------------------------

        [TestMethod]
        public void WatariJunsUseSet_HasExactlyOne9008Row_BeforeItsGoto()
        {
            var file = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "Content", "sql", "weenies"), "1000310 *.sql").Single();
            var sets = ParseEmoteSets(file);

            var use = sets.Where(s => s.Category == 7).ToList();
            Assert.AreEqual(1, use.Count, "one Use set");

            var types = use[0].Actions.Select(a => a.Type).ToList();

            Assert.AreEqual(1, types.Count(t => t == 9008), "exactly one 9008 row in the Use set");
            Assert.AreEqual(1, sets.SelectMany(s => s.Actions).Count(a => a.Type == 9008), "and none anywhere else in the file");

            var claim = types.IndexOf(9008);
            var go = types.IndexOf(67);
            Assert.IsTrue(go >= 0 && claim >= 0 && claim < go, "the claim runs before the Goto into the gem cascade; types=" + string.Join(",", types));
            Assert.AreEqual("QS_T1q", use[0].Actions[go].Message, "the Goto still starts the gem cascade");
            CollectionAssert.AreEqual(new[] { 12, 10, 9008, 67 }, types, "TurnToTarget, Tell, claim, Goto");

            // the claim is not a ClaimRewardOnce block and carries no message
            Assert.IsNull(use[0].Actions[claim].Message);
            Assert.AreEqual(0, sets.SelectMany(s => s.Actions).Count(a => a.Type == 9003));
        }

        // ---- helpers ----------------------------------------------------------------------------------------------------

        private static string RepoRoot()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
                if (Directory.Exists(Path.Combine(dir.FullName, "Content", "sql")) && Directory.Exists(Path.Combine(dir.FullName, "Source", "ACE.Server")))
                    return dir.FullName;

            throw new DirectoryNotFoundException("repo root not found walking up from " + AppContext.BaseDirectory);
        }

        private static string ReadRepoFile(string relative) => File.ReadAllText(Path.Combine(RepoRoot(), relative.Replace('/', Path.DirectorySeparatorChar)));

        private static string ReadSource(string relativeUnderSource) => ReadRepoFile("Source/" + relativeUnderSource).Replace("\r\n", "\n");
    }
}
