using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.DriftTiers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The tome escrow (DriftTierRefund): the pure decisions, the escrow driven through fake character seams, and the manager's calls
    /// into it. Seams run inline (RunOnPlayer invokes at once), so every write a test sees is the write the player's queue would run.
    /// </summary>
    [TestClass]
    public class DriftTierRefundTests
    {
        private const uint Me = 0x50000001;
        private const string Pending = "DriftTier_testtier_Pending";
        private static readonly uint[] AllThree = { 1008755, 1008756, 1008757 };

        // ---- pure rules -------------------------------------------------------------------------------------------

        [TestMethod]
        public void AtLogin_DecisionTable()
        {
            Assert.AreEqual(DriftLoginRefundAction.None, DriftTierRefundRules.AtLogin(hasPending: false, liveRunIsMine: false, settled: false));
            Assert.AreEqual(DriftLoginRefundAction.None, DriftTierRefundRules.AtLogin(false, false, true), "no stamp: nothing to settle");
            Assert.AreEqual(DriftLoginRefundAction.None, DriftTierRefundRules.AtLogin(true, true, false), "a live run of mine keeps its stamp");
            Assert.AreEqual(DriftLoginRefundAction.None, DriftTierRefundRules.AtLogin(true, true, true));
            Assert.AreEqual(DriftLoginRefundAction.ErasePending, DriftTierRefundRules.AtLogin(true, false, true), "settled while away: erase, no refund");
            Assert.AreEqual(DriftLoginRefundAction.RefundAndErase, DriftTierRefundRules.AtLogin(true, false, false), "an orphaned stamp is refunded");
        }

        [TestMethod]
        public void LiveRunIsMine_OnlyTheStarter()
        {
            var run = new DriftTierRun { Starter = new DriftTierStarter(Me, "Me") };
            Assert.IsTrue(DriftTierRefundRules.LiveRunIsMine(run, Me));
            Assert.IsFalse(DriftTierRefundRules.LiveRunIsMine(run, Me + 1));
            Assert.IsFalse(DriftTierRefundRules.LiveRunIsMine(null, Me));
            Assert.IsFalse(DriftTierRefundRules.LiveRunIsMine(new DriftTierRun(), Me), "an admin arm with no starter is nobody's");
        }

        [TestMethod]
        public void Deliver_PackFirst_ThenGround_ThenLost()
        {
            var calls = new List<string>();
            Func<bool> pack(bool ok) => () => { calls.Add("pack"); return ok; };
            Func<bool> ground(bool ok) => () => { calls.Add("ground"); return ok; };

            Assert.AreEqual(DriftTomeDelivery.Pack, DriftTierRefundRules.Deliver(0, 1, pack(true), ground(true)));
            CollectionAssert.AreEqual(new[] { "pack" }, calls, "a pack that takes it never touches the ground");

            calls.Clear();
            Assert.AreEqual(DriftTomeDelivery.Ground, DriftTierRefundRules.Deliver(0, 1, pack(false), ground(true)));
            CollectionAssert.AreEqual(new[] { "pack", "ground" }, calls);

            calls.Clear();
            Assert.AreEqual(DriftTomeDelivery.Lost, DriftTierRefundRules.Deliver(0, null, pack(false), ground(false)));
        }

        [TestMethod]
        public void Deliver_RespectsTheUniqueLimit()
        {
            var made = 0;
            Func<bool> pack = () => { made++; return true; };

            Assert.AreEqual(DriftTomeDelivery.GroundAlreadyHeld, DriftTierRefundRules.Deliver(1, 1, pack, () => true), "one held, Unique 1: the copy goes to the ground, never the pack");
            Assert.AreEqual(0, made);
            Assert.AreEqual(DriftTomeDelivery.Lost, DriftTierRefundRules.Deliver(1, 1, pack, () => false), "and no ground: lost (logged for a reissue)");
            Assert.AreEqual(0, made);
            Assert.AreEqual(DriftTomeDelivery.Pack, DriftTierRefundRules.Deliver(5, null, pack, () => true), "no Unique: any count");
            Assert.AreEqual(DriftTomeDelivery.Pack, DriftTierRefundRules.Deliver(5, 0, pack, () => true), "Unique 0 is no limit");
            Assert.AreEqual(DriftTomeDelivery.Pack, DriftTierRefundRules.Deliver(1, 2, pack, () => true));
        }

        [TestMethod]
        public void Lines_SayWhatHappened()
        {
            Assert.AreEqual(0, DriftTierRefundRules.Lines(new List<DriftTomeDelivery>()).Count);
            CollectionAssert.AreEqual(new[] { DriftTierRefundRules.ReturnedText },
                DriftTierRefundRules.Lines(new[] { DriftTomeDelivery.Pack, DriftTomeDelivery.Pack }).ToArray());
            CollectionAssert.AreEqual(new[] { DriftTierRefundRules.ReturnedText, string.Format(DriftTierRefundRules.GroundText, 2) },
                DriftTierRefundRules.Lines(new[] { DriftTomeDelivery.Pack, DriftTomeDelivery.Ground, DriftTomeDelivery.Ground }).ToArray());
            CollectionAssert.AreEqual(new[] { DriftTierRefundRules.ReturnedText, string.Format(DriftTierRefundRules.AlreadyHeldText, 1), string.Format(DriftTierRefundRules.LostText, 1) },
                DriftTierRefundRules.Lines(new[] { DriftTomeDelivery.GroundAlreadyHeld, DriftTomeDelivery.Lost }).ToArray());
            CollectionAssert.AreEqual(new[] { string.Format(DriftTierRefundRules.LostText, 1) },
                DriftTierRefundRules.Lines(new[] { DriftTomeDelivery.Lost }).ToArray(), "nothing returned: no 'returned' line");

            foreach (var t in new[] { DriftTierRefundRules.ReturnedText, DriftTierRefundRules.GroundText, DriftTierRefundRules.AlreadyHeldText, DriftTierRefundRules.LostText })
            {
                Assert.IsTrue(t.Length <= 255, t);
                Assert.IsTrue(t.All(c => c < 128), "ASCII only: " + t);
            }
        }

        [TestMethod]
        public void LoginTomes_AreEveryAssignedTome()
        {
            CollectionAssert.AreEqual(AllThree, DriftTierRefundRules.LoginTomes(Tier()).ToArray());

            var draft = Tier();
            draft.TurnIn.TomeWcids = new List<uint> { 0, 1008756, 0 };
            CollectionAssert.AreEqual(new uint[] { 1008756 }, DriftTierRefundRules.LoginTomes(draft).ToArray(), "unassigned (0) tomes are skipped");
        }

        [TestMethod]
        public void Store_RequiresTheDriftTierStampPrefix()
        {
            var o = DriftTierTestData.Good();
            o["stamps"]["pending"] = "Testtier_Pending";
            var store = DriftTierStore.Parse(new[] { ("testtier.json", o.ToJsonString()) });

            Assert.AreEqual(0, store.Tiers.Count, "a stamp outside the DriftTier_ prefix would pay a quest stamp");
            StringAssert.Contains(string.Join("\n", store.Diagnostics), DriftTierStore.StampPrefix);
            Assert.IsTrue(ACE.Server.Entity.QuestStamps.ExcludedPrefixes.Contains(DriftTierStore.StampPrefix), "the prefix the store requires is the one quest stamps exclude");
            Assert.IsFalse(ACE.Server.Entity.QuestStamps.IsEligible("DriftTier_summoning_RewardOwed"));
            Assert.IsTrue(ACE.Server.Entity.QuestStamps.IsEligible("DriftSummoningReward"), "the claim's own timer row is a quest and stays eligible");
        }

        // ---- the escrow, through fake seams ------------------------------------------------------------------------

        private sealed class FakeChar
        {
            public bool Online = true;
            public readonly HashSet<string> Quests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<uint, int> Held = new Dictionary<uint, int>();
            public int? Unique = 1;
            public bool PackFull;
            public bool NoGround;
            public string Marker;
            public readonly List<string> Log = new List<string>();

            public DriftRefundPlayer Player() => new DriftRefundPlayer
            {
                CharacterId = Me,
                Name = "Me",
                Held = w => Held.TryGetValue(w, out var n) ? n : 0,
                UniqueOf = _ => Unique,
                ToPack = w => { if (PackFull) return false; Held[w] = (Held.TryGetValue(w, out var n) ? n : 0) + 1; Log.Add($"pack {w}"); return true; },
                ToGround = w => { if (NoGround) return false; Log.Add($"ground {w}"); return true; },
                Tell = t => Log.Add("tell " + t),
                HasQuest = q => Quests.Contains(q),
                Stamp = q => { Quests.Add(q); Log.Add("stamp " + q); },
                Erase = q => { Quests.Remove(q); Log.Add("erase " + q); },
                SettledMarker = () => Marker,
                SetSettledMarker = v => { Marker = v; Log.Add("marker " + (v ?? "null")); },
            };
        }

        private static DriftTierDef Tier() => DriftTierStore.Parse(new[] { ("testtier.json", DriftTierTestData.GoodJson) }).Get("testtier");

        private static DriftTierRefund Escrow(FakeChar c, Func<DriftTierRun> run = null) => new DriftTierRefund
        {
            Online = id => id == Me && c.Online ? c.Player() : null,
            RunOnPlayer = (id, action) => { if (id == Me) action(); },
            RunOf = _ => run?.Invoke(),
            MarkSettledDurable = (id, tier) => { if (id != Me) return false; c.Marker = DriftTierRefundRules.AddSettled(c.Marker, tier); return true; },
        };

        private static readonly DriftTierStarter Starter = new DriftTierStarter(Me, "Me");

        [TestMethod]
        public void OnTomesTaken_StampsPendingOnce_OnAnOnlineStarter()
        {
            var c = new FakeChar();
            var e = Escrow(c);

            e.OnTomesTaken(Tier(), Starter);
            e.OnTomesTaken(Tier(), Starter);

            Assert.IsTrue(c.Quests.Contains(Pending));
            Assert.AreEqual(1, c.Log.Count(l => l == "stamp " + Pending), "the second recorded tome does not restamp");
        }

        [TestMethod]
        public void OnTomesTaken_Offline_WritesNothing()
        {
            var c = new FakeChar { Online = false };
            Escrow(c).OnTomesTaken(Tier(), Starter);
            Assert.AreEqual(0, c.Log.Count);
        }

        [TestMethod]
        public void Refund_Online_ReturnsTheTomes_AndErasesPending()
        {
            var c = new FakeChar();
            c.Quests.Add(Pending);

            Escrow(c).Refund(Tier(), Starter, AllThree, "test");

            CollectionAssert.AreEqual(AllThree.Select(w => $"pack {w}").ToArray(), c.Log.Where(l => l.StartsWith("pack")).ToArray());
            Assert.IsFalse(c.Quests.Contains(Pending));
            CollectionAssert.Contains(c.Log, "tell " + DriftTierRefundRules.ReturnedText);
        }

        [TestMethod]
        public void Refund_OnlyTheTomesTheRunTook()
        {
            var c = new FakeChar();
            Escrow(c).Refund(Tier(), Starter, new uint[] { AllThree[0] }, "test");
            CollectionAssert.AreEqual(new[] { $"pack {AllThree[0]}" }, c.Log.Where(l => l.StartsWith("pack")).ToArray());
        }

        [TestMethod]
        public void Refund_Offline_WritesNothing_TheStampWaitsForLogin()
        {
            var c = new FakeChar { Online = false };
            c.Quests.Add(Pending);

            Escrow(c).Refund(Tier(), Starter, AllThree, "test");

            Assert.AreEqual(0, c.Log.Count, "no write to an offline character");
            Assert.IsTrue(c.Quests.Contains(Pending));
        }

        [TestMethod]
        public void Refund_FullPack_DropsAtFeet()
        {
            var c = new FakeChar { PackFull = true };
            c.Quests.Add(Pending);

            Escrow(c).Refund(Tier(), Starter, AllThree, "test");

            CollectionAssert.AreEqual(AllThree.Select(w => $"ground {w}").ToArray(), c.Log.Where(l => l.StartsWith("ground")).ToArray());
            CollectionAssert.Contains(c.Log, "tell " + string.Format(DriftTierRefundRules.GroundText, 3));
            Assert.IsFalse(c.Quests.Contains(Pending));
        }

        [TestMethod]
        public void Refund_OneHeldAlready_GoesToTheGround_NothingLost()
        {
            var c = new FakeChar();
            c.Held[AllThree[1]] = 1;

            Escrow(c).Refund(Tier(), Starter, AllThree, "test");

            CollectionAssert.AreEqual(new[] { $"pack {AllThree[0]}", $"pack {AllThree[2]}" }, c.Log.Where(l => l.StartsWith("pack")).ToArray());
            CollectionAssert.AreEqual(new[] { $"ground {AllThree[1]}" }, c.Log.Where(l => l.StartsWith("ground")).ToArray(), "the duplicate lies at their feet");
            Assert.AreEqual(1, c.Held[AllThree[1]], "the pack never holds a second copy");
            CollectionAssert.Contains(c.Log, "tell " + string.Format(DriftTierRefundRules.AlreadyHeldText, 1));
        }

        [TestMethod]
        public void Refund_KeepsPending_WhenANewRunOfMineIsLive()
        {
            var c = new FakeChar();
            c.Quests.Add(Pending);

            Escrow(c, () => new DriftTierRun { Starter = Starter }).Refund(Tier(), Starter, new uint[] { AllThree[0] }, "orphan tome");

            Assert.IsTrue(c.Quests.Contains(Pending), "the live run's own escrow stays");
        }

        [TestMethod]
        public void OnSettled_Online_ErasesWithoutRefund()
        {
            var c = new FakeChar();
            c.Quests.Add(Pending);
            var e = Escrow(c);

            e.OnSettled(Tier(), Starter, DriftTierEndReason.Fail);

            Assert.IsFalse(c.Quests.Contains(Pending));
            Assert.IsFalse(c.Log.Any(l => l.StartsWith("pack") || l.StartsWith("ground")), "spent tomes are not returned");
            Assert.IsFalse(e.IsSettled("testtier", Me), "applied at once, nothing left for login");
        }

        [TestMethod]
        public void OnSettled_Offline_IsRemembered_AndLoginErasesWithoutRefund()
        {
            var c = new FakeChar { Online = false };
            c.Quests.Add(Pending);
            var e = Escrow(c);

            e.OnSettled(Tier(), Starter, DriftTierEndReason.Success);

            Assert.AreEqual(0, c.Log.Count);
            Assert.IsTrue(e.IsSettled("testtier", Me));

            c.Online = true;
            var done = e.ApplyAtLogin(Store(), c.Player());

            Assert.AreEqual(DriftLoginRefundAction.ErasePending, done["testtier"]);
            Assert.IsFalse(c.Quests.Contains(Pending));
            Assert.IsFalse(c.Log.Any(l => l.StartsWith("pack")));
            Assert.IsFalse(e.IsSettled("testtier", Me));
        }

        private static DriftTierStore Store() => DriftTierStore.Parse(new[] { ("testtier.json", DriftTierTestData.GoodJson) });

        [TestMethod]
        public void Login_PendingWithNoLiveRun_RefundsEveryTome_AndErases()
        {
            var c = new FakeChar();
            c.Quests.Add(Pending);

            var done = Escrow(c).ApplyAtLogin(Store(), c.Player());

            Assert.AreEqual(DriftLoginRefundAction.RefundAndErase, done["testtier"]);
            CollectionAssert.AreEqual(AllThree.Select(w => $"pack {w}").ToArray(), c.Log.Where(l => l.StartsWith("pack")).ToArray());
            Assert.IsFalse(c.Quests.Contains(Pending));

            // a second login finds nothing
            c.Log.Clear();
            Assert.AreEqual(0, Escrow(c).ApplyAtLogin(Store(), c.Player()).Count);
            Assert.AreEqual(0, c.Log.Count);
        }

        [TestMethod]
        public void Login_PendingWithALiveRunOfMine_DoesNothing()
        {
            var c = new FakeChar();
            c.Quests.Add(Pending);

            var done = Escrow(c, () => new DriftTierRun { Starter = Starter }).ApplyAtLogin(Store(), c.Player());

            Assert.AreEqual(DriftLoginRefundAction.None, done["testtier"]);
            Assert.IsTrue(c.Quests.Contains(Pending));
            Assert.AreEqual(0, c.Log.Count);
        }

        [TestMethod]
        public void Login_PendingWhileSomeoneElsesRunIsLive_Refunds()
        {
            var c = new FakeChar();
            c.Quests.Add(Pending);

            var done = Escrow(c, () => new DriftTierRun { Starter = new DriftTierStarter(Me + 7, "Other") }).ApplyAtLogin(Store(), c.Player());

            Assert.AreEqual(DriftLoginRefundAction.RefundAndErase, done["testtier"]);
        }

        [TestMethod]
        public void Login_NoPending_DoesNothing()
        {
            var c = new FakeChar();
            Assert.AreEqual(0, Escrow(c).ApplyAtLogin(Store(), c.Player()).Count);
            Assert.AreEqual(0, c.Log.Count);
        }

        [TestMethod]
        public void NewTurnIn_ClearsAnOldSettlement()
        {
            var c = new FakeChar { Online = false };
            var e = Escrow(c);
            e.OnSettled(Tier(), Starter, DriftTierEndReason.Success);

            c.Online = true;
            e.OnTomesTaken(Tier(), Starter);

            Assert.IsFalse(e.IsSettled("testtier", Me), "the new run's stamp must not be erased by the old run's settlement");
        }

        [TestMethod]
        public void SettledMarker_AddRemove_AreSetOperations()
        {
            Assert.AreEqual("summoning", DriftTierRefundRules.AddSettled(null, "summoning"));
            Assert.AreEqual("summoning", DriftTierRefundRules.AddSettled("summoning", "SUMMONING"), "once, case-insensitive");
            Assert.AreEqual("summoning,other", DriftTierRefundRules.AddSettled("summoning", "other"));
            Assert.AreEqual("other", DriftTierRefundRules.RemoveSettled("summoning,other", "summoning"));
            Assert.IsNull(DriftTierRefundRules.RemoveSettled("summoning", "summoning"), "empty removes the property");
            CollectionAssert.AreEqual(new[] { "a", "b" }, DriftTierRefundRules.ParseSettled(" a, ,b,A ").ToArray());
        }

        [TestMethod]
        public void OnSettled_Offline_IsDurable_AcrossARestart()
        {
            var c = new FakeChar { Online = false };
            c.Quests.Add(Pending);

            Escrow(c).OnSettled(Tier(), Starter, DriftTierEndReason.Success);
            Assert.AreEqual("testtier", c.Marker, "the settlement is written to the stored character");

            // A restart: a fresh escrow with an empty in-memory set.
            c.Online = true;
            var fresh = Escrow(c);
            Assert.IsFalse(fresh.IsSettled("testtier", Me));

            var done = fresh.ApplyAtLogin(Store(), c.Player());

            Assert.AreEqual(DriftLoginRefundAction.ErasePending, done["testtier"], "spent tomes are not refunded after a restart");
            Assert.IsFalse(c.Quests.Contains(Pending));
            Assert.IsFalse(c.Log.Any(l => l.StartsWith("pack") || l.StartsWith("ground")));
            Assert.IsNull(c.Marker, "the marker is cleared");
        }

        [TestMethod]
        public void OnSettled_GoneBeforeTheQueueRan_WritesTheDurableMarker()
        {
            var c = new FakeChar();
            c.Quests.Add(Pending);
            var e = new DriftTierRefund
            {
                Online = id => id == Me && c.Online ? c.Player() : null,
                RunOnPlayer = (id, action) => { c.Online = false; action(); },
                RunOf = _ => null,
                MarkSettledDurable = (id, tier) => { c.Marker = DriftTierRefundRules.AddSettled(c.Marker, tier); return true; },
            };

            e.OnSettled(Tier(), Starter, DriftTierEndReason.Fail);

            Assert.AreEqual("testtier", c.Marker);
            Assert.IsTrue(c.Quests.Contains(Pending), "left for the login, which now knows it settled");
        }

        [TestMethod]
        public void OnSettled_Online_ClearsAStaleMarker()
        {
            var c = new FakeChar { Marker = "testtier" };
            c.Quests.Add(Pending);

            Escrow(c).OnSettled(Tier(), Starter, DriftTierEndReason.Success);

            Assert.IsNull(c.Marker);
            Assert.IsFalse(c.Quests.Contains(Pending));
        }

        [TestMethod]
        public void NewTurnIn_ClearsAnOldDurableMarker()
        {
            var c = new FakeChar { Marker = "testtier" };
            Escrow(c).OnTomesTaken(Tier(), Starter);

            Assert.IsNull(c.Marker, "a crash during the new run must refund its tomes, not read the old settlement");
            Assert.IsTrue(c.Quests.Contains(Pending));
        }

        [TestMethod]
        public void Login_MarkerWithALiveRunOfMine_KeepsBoth()
        {
            var c = new FakeChar { Marker = "testtier" };
            c.Quests.Add(Pending);

            var done = Escrow(c, () => new DriftTierRun { Starter = Starter }).ApplyAtLogin(Store(), c.Player());

            Assert.AreEqual(DriftLoginRefundAction.None, done["testtier"]);
            Assert.IsTrue(c.Quests.Contains(Pending));
        }

        // ---- the manager's calls into the escrow --------------------------------------------------------------------

        private sealed class EscrowLog : IDriftTierRefund
        {
            public readonly List<string> Calls = new List<string>();

            public void Refund(DriftTierDef tier, DriftTierStarter starter, IReadOnlyList<uint> tomeWcids, string reason)
                => Calls.Add($"refund [{string.Join(",", tomeWcids)}]");

            public void OnTomesTaken(DriftTierDef tier, DriftTierStarter starter) => Calls.Add($"taken {starter?.Name}");

            public void OnSettled(DriftTierDef tier, DriftTierStarter starter, DriftTierEndReason reason) => Calls.Add($"settled {reason}");
        }

        private static (DriftTierManager, EscrowLog, DriftTierRun) Armed()
        {
            var log = new EscrowLog();
            var m = new DriftTierManager(new DriftTierEnvironment { Refund = log }, Store());
            Assert.AreEqual(DriftTierArmRefusal.None, m.Arm("testtier", new DriftTierArmRequest { Starter = Starter }, out var run));
            return (m, log, run);
        }

        [TestMethod]
        public void Manager_NoteTomesTaken_StampsPending_ForTheCurrentRunOnly()
        {
            var (m, log, run) = Armed();

            Assert.IsTrue(m.NoteTomesTaken("testtier", run.RunId, new uint[] { AllThree[0] }));
            CollectionAssert.AreEqual(new[] { "taken Me" }, log.Calls);

            Assert.IsFalse(m.NoteTomesTaken("testtier", run.RunId + 1, AllThree), "a stale run");
            Assert.IsTrue(m.NoteTomesTaken("testtier", run.RunId, Array.Empty<uint>()), "nothing taken");
            CollectionAssert.AreEqual(new[] { "taken Me" }, log.Calls, "neither stamps");
        }

        [TestMethod]
        public void Manager_SuccessAndFail_Settle_AbortRefunds()
        {
            foreach (var (reason, expected) in new[] { (DriftTierEndReason.Success, "settled Success"), (DriftTierEndReason.Fail, "settled Fail"), (DriftTierEndReason.Abort, "refund [1008755,1008756,1008757]") })
            {
                var (m, log, run) = Armed();
                m.NoteTomesTaken("testtier", run.RunId, AllThree);
                log.Calls.Clear();

                Assert.IsTrue(m.End("testtier", reason, "test"));

                CollectionAssert.AreEqual(new[] { expected }, log.Calls, reason.ToString());
            }
        }

        [TestMethod]
        public void Manager_TurnInAfterAnEnd_NeverStamps()
        {
            var (m, log, run) = Armed();
            m.End("testtier", DriftTierEndReason.Abort, "test");
            log.Calls.Clear();

            Assert.IsFalse(m.NoteTomesTaken("testtier", run.RunId, AllThree));
            Assert.AreEqual(0, log.Calls.Count, "a stamp written after the End's refund would refund twice at login");
        }
    }
}
