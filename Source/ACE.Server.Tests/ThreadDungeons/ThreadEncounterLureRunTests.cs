using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.Command.Handlers;
using ACE.Server.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.ThreadDungeons.ThreadEncounterTestFixtures;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// Encounter Lures at run level (Task 7): TryStart admission (ThreadEncounterLure.Admit and its kill switches), the
    /// item return through the success tail only (ThreadDungeonGemHandler.ApplyLureReturn), the run's Lure record, and
    /// loss reporting on every post-TryStart path. No world, no PropertyManager key: every setting is passed or stamped.
    /// </summary>
    [TestClass]
    public class ThreadEncounterLureRunTests
    {
        private const uint LureWcid = 1008701;
        private const string Shrine = "shrine";
        private const string Defense = "defense";
        private const string Jump = "jump";
        private const string Golem = "golem";
        private const string Gamble = "gamble";

        // ---- admission -------------------------------------------------------------------------------------------

        /// <summary>
        /// Every lureable kind's plain row, a Taut row for shrine and defense only, the jump row switched off, and one
        /// disabled dungeon ("enc_off").
        /// </summary>
        private static ThreadEncounterStore AdmitStore(bool withWeightedRows = true)
        {
            var w = withWeightedRows ? 1 : 0;
            var json = "{\"version\":1,\"types\":["
                       + $"{{\"id\":\"shrine\",\"kind\":\"shrine\",\"weight\":{w}}},"
                       + "{\"id\":\"shrine_taut\",\"kind\":\"shrine\",\"taut\":true,\"weight\":0},"
                       + $"{{\"id\":\"defense\",\"kind\":\"defense\",\"weight\":{w}}},"
                       + "{\"id\":\"defense_taut\",\"kind\":\"defense\",\"taut\":true,\"weight\":0},"
                       + $"{{\"id\":\"jump\",\"kind\":\"jump\",\"enabled\":false,\"weight\":{w}}},"
                       + $"{{\"id\":\"golem\",\"kind\":\"golem\",\"weight\":{w}}},"
                       + $"{{\"id\":\"gamble\",\"kind\":\"gamble\",\"weight\":{w}}}"
                       + "],\"dungeons\":{\"enc_off\":{\"disabled\":true,\"reason\":\"closed\"}}}";

            var diagnostics = new List<string>();
            var store = ThreadEncounterStore.Parse(json, null, diagnostics);
            Assert.AreEqual(7, store.Types.Count, string.Join("; ", diagnostics));
            return store;
        }

        private static LureTag Lure(string kind, bool taut = false) => new LureTag(kind, taut, LureWcid);

        private static LureAdmission AdmitDefaults(LureTag lure, bool enabled = true, int max = 5, bool prize = true, double cap = 1.25, string dungeon = "enc_test", ThreadEncounterStore store = null)
            => ThreadEncounterLure.Admit(lure, enabled, max, prize, cap, store ?? AdmitStore(), dungeon);

        [DataTestMethod]
        [DataRow("off")]
        [DataRow("max0")]
        [DataRow("disabled dungeon")]
        [DataRow("taut prize off")]
        [DataRow("gamble plain prize off")]
        [DataRow("no taut row")]
        [DataRow("disabled row")]
        [DataRow("shrine global cap 1.0")]
        [DataRow("wayward no weighted row")]
        public void Admit_refuses_each_kill_switch_with_its_line(string which)
        {
            LureAdmission refused, control;
            string line;

            switch (which)
            {
                case "off":
                    refused = AdmitDefaults(Lure(Defense), enabled: false);
                    control = AdmitDefaults(Lure(Defense));
                    line = ThreadEncounterLure.ReturnedOffLine;
                    break;
                case "max0":
                    refused = AdmitDefaults(Lure(Defense), max: 0);
                    control = AdmitDefaults(Lure(Defense), max: 1);
                    line = ThreadEncounterLure.ReturnedOffLine;
                    break;
                case "disabled dungeon":
                    refused = AdmitDefaults(Lure(Defense), dungeon: "enc_off");
                    control = AdmitDefaults(Lure(Defense));
                    line = ThreadEncounterLure.ReturnedOffLine;
                    break;
                case "taut prize off":
                    refused = AdmitDefaults(Lure(Defense, taut: true), prize: false);
                    control = AdmitDefaults(Lure(Defense, taut: true));
                    line = ThreadEncounterLure.ReturnedNoPrizeLine;
                    break;
                case "gamble plain prize off":
                    refused = AdmitDefaults(Lure(Gamble), prize: false);
                    control = AdmitDefaults(Lure(Gamble));
                    line = ThreadEncounterLure.ReturnedNoPrizeLine;
                    break;
                case "no taut row":
                    refused = AdmitDefaults(Lure(Golem, taut: true));
                    control = AdmitDefaults(Lure(Golem));
                    line = ThreadEncounterLure.ReturnedNoRowLine;
                    break;
                case "disabled row":
                    refused = AdmitDefaults(Lure(Jump));
                    control = AdmitDefaults(Lure(Golem));
                    line = ThreadEncounterLure.ReturnedNoRowLine;
                    break;
                case "shrine global cap 1.0":
                    refused = AdmitDefaults(Lure(Shrine), cap: 1.0);
                    control = AdmitDefaults(Lure(Shrine), cap: 1.01);
                    line = ThreadEncounterLure.ReturnedNoRowLine;
                    break;
                case "wayward no weighted row":
                    refused = AdmitDefaults(Lure(null), store: AdmitStore(withWeightedRows: false));
                    control = AdmitDefaults(Lure(null));
                    line = ThreadEncounterLure.ReturnedNoRowLine;
                    break;
                default:
                    Assert.Fail("unknown case " + which);
                    return;
            }

            Assert.IsFalse(refused.Honored, which);
            Assert.AreEqual(line, refused.ReturnLine, which);
            Assert.IsFalse(string.IsNullOrEmpty(refused.Reason), which);

            // Positive control: the same Lure with only the switch flipped is honoured, so the case is discriminating.
            Assert.IsTrue(control.Honored, which + " control: " + control.Reason);
            Assert.IsNull(control.ReturnLine, which + " control");
        }

        [TestMethod]
        public void Admit_checks_the_switches_in_the_briefs_order()
        {
            // Off beats everything below it; the prize beats a missing row.
            Assert.AreEqual(ThreadEncounterLure.ReturnedOffLine, AdmitDefaults(Lure(Golem, true), enabled: false, max: 0, prize: false, dungeon: "enc_off").ReturnLine);
            Assert.AreEqual(ThreadEncounterLure.ReturnedOffLine, AdmitDefaults(Lure(Golem, true), max: 0, prize: false, dungeon: "enc_off").ReturnLine);
            Assert.AreEqual(ThreadEncounterLure.ReturnedOffLine, AdmitDefaults(Lure(Golem, true), prize: false, dungeon: "enc_off").ReturnLine);
            Assert.AreEqual(ThreadEncounterLure.ReturnedNoPrizeLine, AdmitDefaults(Lure(Golem, true), prize: false).ReturnLine);
        }

        [TestMethod]
        public void Admit_honors_a_plain_shrine_lure_with_the_prize_off()
        {
            var plain = AdmitDefaults(Lure(Shrine), prize: false);
            Assert.IsTrue(plain.Honored, plain.Reason);
            Assert.IsNull(plain.ReturnLine);

            Assert.IsFalse(ThreadEncounterLure.NeedsPrize(Lure(Shrine)));
            Assert.IsTrue(ThreadEncounterLure.NeedsPrize(Lure(Shrine, true)));
            Assert.IsTrue(ThreadEncounterLure.NeedsPrize(Lure(Gamble)));
            Assert.IsFalse(ThreadEncounterLure.NeedsPrize(Lure(null)));

            // Control: the Taut shrine with the same prize switch is refused.
            Assert.IsFalse(AdmitDefaults(Lure(Shrine, true), prize: false).Honored);
        }

        [TestMethod]
        public void Admit_with_no_lure_honors_nothing_and_returns_nothing()
        {
            var none = AdmitDefaults(null, enabled: false);
            Assert.IsFalse(none.Honored);
            Assert.IsNull(none.ReturnLine);
        }

        // ---- the run's stamp and the return ----------------------------------------------------------------------

        private static DungeonGemSpec LuredSpec(LureTag lure) => new DungeonGemSpec("enc_test", 200, 6, "any", 11, new (string, double)[0], 0, 0).WithLure(lure);

        private static ThreadDungeonRun RunFor(DungeonGemSpec spec, bool honored, double chance = 0.0, int max = 2, IEnumerable<ACE.Server.ThreadDungeons.Defs.DungeonSpawnPointDef> points = null, bool context = true)
        {
            var run = DungeonRun(points ?? Enumerable.Range(0, 6).Select(i => Point(DungeonCell(), i * 30f, 0)), seed: spec.Seed, max: max, chance: chance, context: context);

            // The fixture's own spec has no Lure; the stamp is what TryStart's initializer writes.
            if (honored)
                run.Lure = spec.Lure;
            else
            {
                run.LureReturned = spec.Lure;
                run.LureReturnLine = ThreadEncounterLure.ReturnedOffLine;
            }

            return run;
        }

        [TestMethod]
        public void Lure_return_happens_only_through_the_success_tail_and_clears_the_field()
        {
            var spec = LuredSpec(Lure(Defense, true));
            var returnedRun = RunFor(spec, honored: false);
            var honoredRun = RunFor(spec, honored: true);

            var delivered = new List<uint>();
            var lines = new List<string>();
            var bound = ThreadDungeonGemHandler.ApplyLureReturn(spec, returnedRun, (w, l) => { delivered.Add(w); lines.Add(l); return LureDeliveryResult.Delivered; }, Nobody);
            CollectionAssert.AreEqual(new[] { LureWcid }, delivered);
            CollectionAssert.AreEqual(new[] { ThreadEncounterLure.ReturnedOffLine }, lines);
            Assert.IsNull(bound.Lure);
            Assert.AreEqual("returned", returnedRun.LureRecord.Outcome);

            // A second pass over the already-cleared spec (a retry, a re-entry) can never return it twice.
            delivered.Clear();
            var again = ThreadDungeonGemHandler.ApplyLureReturn(bound, returnedRun, (w, l) => { delivered.Add(w); return LureDeliveryResult.Delivered; }, Nobody);
            Assert.AreEqual(0, delivered.Count);
            Assert.IsNull(again.Lure);

            delivered.Clear();
            var kept = ThreadDungeonGemHandler.ApplyLureReturn(spec, honoredRun, (w, l) => { delivered.Add(w); return LureDeliveryResult.Delivered; }, Nobody);
            Assert.AreEqual(0, delivered.Count);
            Assert.AreEqual(spec.Lure, kept.Lure);
            Assert.AreEqual("pending", honoredRun.LureRecord.Outcome);

            // Secondary source pins: a refused TryStart returns before the success tail, the tail applies the return
            // before it writes the spec, and member keys never carry a returned Lure.
            const string handler = "Source/ACE.Server/ThreadDungeons/ThreadDungeonGemHandler.cs";
            var src = PooledLootSourceText.Read(handler);
            var solo = Squash(PooledLootSourceText.MethodBody(src, "private static bool StartSoloRun("));
            var refusal = solo.IndexOf("if(!ThreadDungeonManager.TryStart(player,gem,spec,dungeon,outvarrun,outvarreason)){Say(player,reason);returntrue;}", StringComparison.Ordinal);
            var tail = solo.IndexOf("BindOwnerGemAndEnter(gem,player,spec,dungeon,run);", StringComparison.Ordinal);
            Assert.IsTrue(refusal >= 0 && tail > refusal, "StartSoloRun returns before BindOwnerGemAndEnter on a refused TryStart");

            var bind = Squash(PooledLootSourceText.MethodBody(src, "private static void BindOwnerGemAndEnter("));
            var apply = bind.IndexOf("ApplyLureReturn(", StringComparison.Ordinal);
            var write = bind.IndexOf("bound.Serialize()", StringComparison.Ordinal);
            Assert.IsTrue(apply >= 0 && write > apply, "the return is applied before the bound spec is written");

            var group = Squash(PooledLootSourceText.MethodBody(src, "private static void StartGroupRun("));
            var groupRefusal = group.IndexOf("if(!ThreadDungeonManager.TryStart(", StringComparison.Ordinal);
            var groupTail = group.IndexOf("BindOwnerGemAndEnter(gem,player,spec,dungeon,run);", StringComparison.Ordinal);
            Assert.IsTrue(groupRefusal >= 0 && groupTail > groupRefusal && group.IndexOf("return;", groupRefusal, StringComparison.Ordinal) < groupTail);
            StringAssert.Contains(group, "run.LureReturned!=null?spec.WithLure(null):spec");
        }

        private static void Nobody(string line) => Assert.Fail("no line expected: " + line);

        private static string Squash(string s) => new string(s.Where(c => !char.IsWhiteSpace(c)).ToArray());

        [TestMethod]
        public void TryStart_stamps_the_admission_on_the_run()
        {
            var src = Squash(PooledLootSourceText.Read("Source/ACE.Server/ThreadDungeons/ThreadDungeonManager.cs"));
            StringAssert.Contains(src, "Lure=lureAdmission.Honored?spec.Lure:null,");
            StringAssert.Contains(src, "LureReturned=lureAdmission.Honored?null:spec.Lure,");
            StringAssert.Contains(src, "LureReturnLine=lureAdmission.ReturnLine,");
            StringAssert.Contains(src, "ThreadEncounterLure.Admit(spec.Lure,encountersEnabled,encountersMaxPerRun,encounterPrizeEnabled,shrineBoonCap,");
        }

        [TestMethod]
        public void BuildRequest_carries_the_runs_lure_and_none_when_unlured()
        {
            var lured = RunFor(LuredSpec(Lure(Golem, true)), honored: true);
            var request = ThreadEncounterPass.BuildRequest(lured, Store(Type("a")), new List<ThreadEncounterCandidate>());
            Assert.IsNotNull(request.Lure);
            Assert.AreEqual(Golem, request.Lure.Kind);
            Assert.IsTrue(request.Lure.Taut);

            var wayward = RunFor(LuredSpec(Lure(null)), honored: true);
            var w = ThreadEncounterPass.BuildRequest(wayward, Store(Type("a")), new List<ThreadEncounterCandidate>()).Lure;
            Assert.IsNotNull(w);
            Assert.IsNull(w.Kind);
            Assert.IsFalse(w.Taut);

            var unlured = DungeonRun(new[] { Point(DungeonCell(), 0, 0) });
            Assert.IsNull(ThreadEncounterPass.BuildRequest(unlured, Store(Type("a")), new List<ThreadEncounterCandidate>()).Lure);

            // A returned Lure is not honoured, so the picker never sees it.
            var returned = RunFor(LuredSpec(Lure(Golem)), honored: false);
            Assert.IsNull(ThreadEncounterPass.BuildRequest(returned, Store(Type("a")), new List<ThreadEncounterCandidate>()).Lure);
        }

        // ---- loss paths --------------------------------------------------------------------------------------------

        /// <summary>
        /// Installs a recorder over ThreadEncounterPass.TellOwner, and an online-owner <see cref="Bank"/> (every loss now
        /// refunds through it), and restores both on Dispose.
        /// </summary>
        private sealed class Told : IDisposable
        {
            private readonly Action<ThreadDungeonRun, string> saved = ThreadEncounterPass.TellOwner;

            public List<string> Lines { get; } = new List<string>();

            public Bank Bank { get; }

            public Told(Bank bank = null)
            {
                Bank = bank ?? new Bank(BankOwner.Online);
                ThreadEncounterPass.TellOwner = (run, line) => { lock (Lines) Lines.Add(line); };
            }

            public void Dispose()
            {
                ThreadEncounterPass.TellOwner = saved;
                Bank.Dispose();
            }
        }

        /// <summary>
        /// Online: the queued work runs inline. Offline: no owner queue, the offline credit succeeds. Nowhere: neither.
        /// Deferred: online, but the queued work is HELD in <see cref="Bank.Deferred"/> (not yet run), and the offline
        /// credit also succeeds, as it would once the owner logs off.
        /// </summary>
        private enum BankOwner { Online, Offline, Nowhere, Deferred }

        /// <summary>
        /// Stubs the refund's credit path at its consumers: the owner queue (ThreadLureReturn.EnqueueOnOwner; online runs the
        /// work inline, offline reports false), the online credit (ThreadLureRefund.CreditOnline) and the offline credit
        /// (ThreadLureRefund.CreditOffline). Records every credit the bank receives, and on which thread-route.
        /// </summary>
        private sealed class Bank : IDisposable
        {
            private readonly Func<ThreadDungeonRun, Action<ACE.Server.WorldObjects.Player>, bool> savedQueue = ThreadLureReturn.EnqueueOnOwner;
            private readonly Action<ACE.Server.WorldObjects.Player, long> savedOnline = ThreadLureRefund.CreditOnline;
            private readonly Func<uint, long, bool> savedOffline = ThreadLureRefund.CreditOffline;

            public List<(string Route, uint Guid, long Notes)> Credits { get; } = new List<(string, uint, long)>();

            /// <summary>Queued work held back in Deferred mode, to run (or never run) when the test says.</summary>
            public List<Action> Deferred { get; } = new List<Action>();

            public int Queued;

            /// <summary>How many more online credits throw (before the balance write); -1 = every one.</summary>
            public int OnlineThrows;

            /// <summary>Overrides whether the offline credit finds a record (null = the mode's default).</summary>
            public bool? OfflineAvailable;

            public Bank(BankOwner owner)
            {
                ThreadLureRefund.Pending.Clear();
                uint queuedFor = 0;

                ThreadLureReturn.EnqueueOnOwner = (run, work) =>
                {
                    if (owner != BankOwner.Online && owner != BankOwner.Deferred)
                        return false;

                    System.Threading.Interlocked.Increment(ref Queued);
                    System.Threading.Volatile.Write(ref queuedFor, run.OwnerGuid);

                    if (owner == BankOwner.Deferred)
                        Deferred.Add(() => work(null));
                    else
                        work(null);

                    return true;
                };

                ThreadLureRefund.CreditOnline = (player, notes) =>
                {
                    lock (Credits)
                    {
                        if (OnlineThrows != 0)
                        {
                            if (OnlineThrows > 0)
                                OnlineThrows--;
                            throw new InvalidOperationException("online credit failed before the balance write");
                        }

                        Credits.Add(("online", System.Threading.Volatile.Read(ref queuedFor), notes));
                    }
                };

                ThreadLureRefund.CreditOffline = (guid, notes) =>
                {
                    if (!(OfflineAvailable ?? (owner == BankOwner.Offline || owner == BankOwner.Deferred)))
                        return false;

                    lock (Credits)
                        Credits.Add(("offline", guid, notes));
                    return true;
                };
            }

            public long Total => Credits.Sum(c => c.Notes);

            public void Dispose()
            {
                ThreadLureRefund.Pending.Clear();
                ThreadLureReturn.EnqueueOnOwner = savedQueue;
                ThreadLureRefund.CreditOnline = savedOnline;
                ThreadLureRefund.CreditOffline = savedOffline;
            }
        }

        /// <summary>The price the fixture's Lure item (<see cref="LureWcid"/>, a typed Lure) refunds.</summary>
        private const int LurePrice = 4;

        private static string LostLine(string label) => string.Format(ThreadEncounterLure.LostLineFormat, label, LurePrice);

        /// <summary>Exactly one credit of the fixture Lure's price, to <paramref name="run"/>'s owner, on <paramref name="route"/>.</summary>
        private static void AssertOneCredit(Bank bank, ThreadDungeonRun run, string route = "online")
        {
            Assert.AreEqual(1, bank.Credits.Count, "exactly one credit: " + string.Join(", ", bank.Credits));
            Assert.AreEqual((route, run.OwnerGuid, (long)LurePrice), bank.Credits[0]);
            Assert.AreEqual(LurePrice, run.LureRecord.RefundedNotes);
        }

        /// <summary>A lured run still Starting (never MarkPopulated), with a populate context or not.</summary>
        private static ThreadDungeonRun StartingRun(LureTag lure, bool context)
        {
            var spec = LuredSpec(lure);
            var dungeon = new ACE.Server.ThreadDungeons.Defs.DungeonEntryDef
            {
                Id = "enc_test", Landblock = DungeonLb, ExitPortalWcid = 1003601, Entry = "0x0150018A 0 0 0 1 0 0 0",
                Points = new List<ACE.Server.ThreadDungeons.Defs.DungeonSpawnPointDef> { Point(DungeonCell(), 0, 0) },
            };
            var run = new ThreadDungeonRun(0x80005679u, 0x50000001u, "Tester", 7, 0x80000099u, spec, dungeon, DateTime.UtcNow, TimeSpan.FromMinutes(180))
            {
                EncountersEnabled = true, EncountersMaxPerRun = 1, EncounterSlotChance = 0.0, Lure = lure,
            };

            if (context)
                run.MarkEncounterContext(new ThreadEncounterRunContext(null, 0u, null, null, null));

            return run;
        }

        [TestMethod]
        public void A_skipped_pass_reports_the_lure_lost()
        {
            var fake = new FakeType(Defense);
            using var seams = new Seams(Store(Type(Defense, Defense)), fake);
            using var told = new Told();
            var lost = LostLine(ThreadEncounterLure.DisplayName(Defense));

            // Starting: a later populate call can still come, so the Lure stays pending (with or without a context).
            var starting = StartingRun(Lure(Defense), context: false);
            ThreadEncounterPass.OnRunPopulated(starting);
            Assert.AreEqual("pending", starting.LureRecord.Outcome);
            var startingWithContext = StartingRun(Lure(Defense), context: true);
            ThreadEncounterPass.OnRunPopulated(startingWithContext);
            Assert.AreEqual("pending", startingWithContext.LureRecord.Outcome);
            Assert.AreEqual(0, told.Lines.Count);

            // Active with no context, through OnRunPopulated: never gets a later call, so lost, one line.
            var run = RunFor(LuredSpec(Lure(Defense)), honored: true, context: false);
            ThreadEncounterPass.OnRunPopulated(run);
            Assert.AreEqual("lost", run.LureRecord.Outcome);
            StringAssert.Contains(run.LureRecord.Why, "no populate context");
            CollectionAssert.AreEqual(new[] { lost }, told.Lines);
            AssertOneCredit(told.Bank, run);

            // Once only: a second populate call, a direct pass, and the run end add nothing.
            ThreadEncounterPass.OnRunPopulated(run);
            Assert.AreEqual(0, ThreadEncounterPass.RunPass(run));
            Assert.IsFalse(run.MarkLureLost("again"));
            ThreadEncounterPass.OnRunEnded(run, "test");
            Assert.AreEqual(1, told.Lines.Count);
            Assert.AreEqual(1, told.Bank.Credits.Count, "refunded once");

            // Ended before the populate call: lost.
            told.Lines.Clear();
            var ended = RunFor(LuredSpec(Lure(Defense)), honored: true);
            ended.MarkEnded("test");
            ThreadEncounterPass.OnRunPopulated(ended);
            Assert.AreEqual("lost", ended.LureRecord.Outcome);
            StringAssert.Contains(ended.LureRecord.Why, "Ended");
            Assert.AreEqual(1, told.Lines.Count);
            Assert.AreEqual(2, told.Bank.Credits.Count);
            Assert.AreEqual(LurePrice, ended.LureRecord.RefundedNotes);

            // RunPass's own skip branch (switched off for this run) also loses it.
            told.Lines.Clear();
            var off = RunFor(LuredSpec(Lure(Defense)), honored: true);
            off.EncountersEnabled = false;
            Assert.AreEqual(0, ThreadEncounterPass.RunPass(off));
            Assert.AreEqual("lost", off.LureRecord.Outcome);
            StringAssert.Contains(off.LureRecord.Why, "switched off");
            Assert.AreEqual(1, told.Lines.Count);
            Assert.AreEqual(3, told.Bank.Credits.Count, "the skip branch refunds too");
            Assert.AreEqual((off.OwnerGuid, (long)LurePrice), (told.Bank.Credits[2].Guid, told.Bank.Credits[2].Notes));
        }

        [TestMethod]
        public void EndRun_settles_the_lure_before_the_telemetry_row()
        {
            var end = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/ThreadDungeons/ThreadDungeonManager.cs"),
                "public static void EndRun(ThreadDungeonRun run, string why)");
            var marked = end.IndexOf("run.MarkEnded(why, out var priorState)", StringComparison.Ordinal);
            var lost = end.IndexOf("ThreadEncounterPass.LureLost(run, ThreadEncounterPass.LureEndedWhy);", StringComparison.Ordinal);
            var telemetry = end.IndexOf("RecordRunTelemetry(run, priorState, why);", StringComparison.Ordinal);
            var swept = end.IndexOf("ThreadEncounterPass.OnRunEnded(run, why);", StringComparison.Ordinal);

            Assert.IsTrue(marked >= 0 && lost > marked, "the Lure is settled after the MarkEnded guard");
            Assert.IsTrue(telemetry > lost, "and before the telemetry row is written");

            Assert.IsTrue(swept > telemetry, "the encounter sweep still runs (idempotent)");
            Assert.IsFalse(end.Contains("RetryAtEnd"), "the owed-return retry is gone: a refused Lure is settled at start");
        }

        [TestMethod]
        public void EndRun_before_placement_refunds_the_bank_before_the_telemetry_row()
        {
            using var told = new Told();
            var run = RunFor(LuredSpec(Lure(Defense)), honored: true);
            Assert.AreEqual("pending", run.LureRecord.Outcome);

            // The telemetry row, captured at the moment EndRun hands it off, with the credits the bank had by then.
            var savedSink = ThreadDungeonManager.RunTelemetrySink;
            ACE.Server.Managers.Analytics.AnalyticsDatabase.DungeonRunRow sunk = null;
            var creditsAtTelemetry = -1;
            ThreadDungeonManager.RunTelemetrySink = r => { sunk = r; creditsAtTelemetry = told.Bank.Credits.Count; };

            try
            {
                ThreadDungeonManager.EndRun(run, "test");
            }
            finally
            {
                ThreadDungeonManager.RunTelemetrySink = savedSink;
            }

            Assert.IsNotNull(sunk, "EndRun wrote its telemetry row");
            Assert.AreEqual(1, creditsAtTelemetry, "the bank was credited BEFORE the telemetry row was handed off");
            Assert.AreEqual("lost", sunk.Lure.Outcome);
            Assert.AreEqual(LurePrice, sunk.Lure.RefundedNotes, "the row EndRun wrote carries the refund");
            AssertOneCredit(told.Bank, run);
            Assert.AreEqual("lost", run.LureRecord.Outcome);
            Assert.AreEqual(ThreadEncounterPass.LureEndedWhy, run.LureRecord.Why);
            CollectionAssert.AreEqual(new[] { LostLine(ThreadEncounterLure.DisplayName(Defense)) }, told.Lines);

            var row = DungeonRunTelemetry.BuildLureRow(run);
            Assert.AreEqual("lost", row.Outcome);
            Assert.AreEqual(LurePrice, row.RefundedNotes);

            // Ending again is a no-op: still one credit.
            ThreadDungeonManager.EndRun(run, "again");
            Assert.AreEqual(1, told.Bank.Credits.Count);
        }

        [TestMethod]
        public void A_plan_after_the_lure_was_lost_says_nothing_more()
        {
            using var told = new Told();
            var run = RunFor(LuredSpec(Lure(Jump)), honored: true);
            Assert.IsTrue(run.MarkLureLost("first"));

            var converted = new ThreadEncounterLureOutcome(LureResult.Converted, Type(Shrine, Shrine), 2, "converted");
            Assert.IsFalse(run.MarkLurePlanned(converted));
            Assert.AreEqual("lost", run.LureRecord.Outcome);

            // Through the pass: the plan converts, but the Lure is already lost, so no line at all.
            var jumpRow = Type(Jump, Jump, placement: p => p.RunKinds = new List<string> { "outdoor" });
            using var seams = new Seams(Store(jumpRow, Type(Shrine, Shrine)), new FakeType(Jump), new FakeType(Shrine));
            ThreadEncounterPass.OnRunPopulated(run);
            Assert.AreEqual(LureResult.Converted, run.EncounterPlan.Lure.Result);
            Assert.AreEqual(0, told.Lines.Count);
            Assert.AreEqual("lost", run.LureRecord.Outcome);
        }

        // ---- delivery ----------------------------------------------------------------------------------------------

        private static uint nextGuid = 0x80100000u;

        private static ACE.Server.WorldObjects.WorldObject LureItem(uint wcid, int stack)
        {
            var weenie = new ACE.Entity.Models.Weenie { WeenieClassId = wcid, WeenieType = ACE.Entity.Enum.WeenieType.Stackable };
            var item = new ACE.Server.WorldObjects.Stackable(weenie, new ACE.Entity.ObjectGuid(nextGuid++));
            item.StackSize = stack;
            return item;
        }

        private sealed class Factory : IDisposable
        {
            private readonly Func<uint, ACE.Server.WorldObjects.WorldObject> saved = ThreadLureReturn.CreateObject;

            public Factory(Func<uint, ACE.Server.WorldObjects.WorldObject> create) { ThreadLureReturn.CreateObject = create; }

            public void Dispose() => ThreadLureReturn.CreateObject = saved;
        }

        [TestMethod]
        public void A_full_pack_at_start_refunds_the_price_to_the_bank_and_drops_nothing()
        {
            using var factory = new Factory(w => LureItem(w, 1));
            using var bank = new Bank(BankOwner.Online);
            var said = new List<string>();
            ACE.Server.WorldObjects.WorldObject offered = null;

            // The start: the pack refuses. lure= is cleared, the price goes to the bank, and the refund line is told once.
            var spec = LuredSpec(Lure(Defense));
            var run = RunFor(spec, honored: false);
            var calls = 0;
            var bound = ThreadDungeonGemHandler.ApplyLureReturn(spec, run, (w, l) =>
            {
                calls++;
                return ThreadLureReturn.DeliverCore("Tester", w, l, null, item => { offered = item; return false; }, said.Add);
            }, said.Add);

            Assert.AreEqual(1, calls);
            Assert.IsNull(bound.Lure, "lure= is cleared even when the pack refused");
            Assert.IsFalse(bound.Serialize().Contains("lure="));
            AssertOneCredit(bank, run);
            CollectionAssert.AreEqual(new[] { string.Format(ThreadEncounterLure.RefundedToBankLine, LurePrice) }, said, "the refund line once, never the returned line");
            Assert.AreEqual("Your pack has no room for the Lure, so 4 Promissory Notes are returned to your bank instead.", said[0], "the owner's verbatim text");
            Assert.IsNotNull(offered);
            Assert.IsNull(offered.Location, "never placed on the ground");
            Assert.IsNull(offered.CurrentLandblock);
            Assert.AreEqual("returned", run.LureRecord.Outcome);
            StringAssert.Contains(run.LureRecord.Why, "refunded to bank: pack full at start");

            // The same start tail again (a re-entry over an uncleared spec) can never refund twice.
            ThreadDungeonGemHandler.ApplyLureReturn(spec, run, (w, l) => LureDeliveryResult.PackRefused, said.Add);
            Assert.AreEqual(1, bank.Credits.Count);

            // Control: a pack that takes it hears the returned line only, and the bank receives nothing.
            said.Clear();
            var ok = RunFor(spec, honored: false);
            ThreadDungeonGemHandler.ApplyLureReturn(spec, ok, (w, l) => ThreadLureReturn.DeliverCore("Tester", w, l, null, item => true, said.Add), said.Add);
            CollectionAssert.AreEqual(new[] { ThreadEncounterLure.ReturnedOffLine }, said);
            Assert.AreEqual(1, bank.Credits.Count, "no credit when the item reached the pack");
            Assert.IsNull(ok.LureRecord.RefundedNotes);

            // No ground-drop path is left in the delivery code.
            var src = PooledLootSourceText.Read("Source/ACE.Server/ThreadDungeons/ThreadLureReturn.cs");
            Assert.IsFalse(src.Contains("DropLootInWorld"), "no ground drop");
        }

        [TestMethod]
        public void An_item_that_cannot_be_created_at_start_refunds_the_price_to_the_bank()
        {
            using var factory = new Factory(w => null);
            using var bank = new Bank(BankOwner.Online);
            var spec = LuredSpec(Lure(Defense));
            var run = RunFor(spec, honored: false);
            var said = new List<string>();

            var bound = ThreadDungeonGemHandler.ApplyLureReturn(spec, run, (w, l) => ThreadLureReturn.DeliverCore("Tester", w, l, null, item => true, said.Add), said.Add);

            Assert.IsNull(bound.Lure);
            AssertOneCredit(bank, run);
            CollectionAssert.AreEqual(new[] { string.Format(ThreadEncounterLure.RefundedToBankLine, LurePrice) }, said, "the same refund line as a full pack");
            StringAssert.Contains(run.LureRecord.Why, "refunded to bank: item not created at start");
            Assert.AreEqual("returned", run.LureRecord.Outcome);

            // A delivery that throws outright is refunded the same way.
            using var bank2 = new Bank(BankOwner.Online);
            var threw = RunFor(spec, honored: false);
            ThreadDungeonGemHandler.ApplyLureReturn(spec, threw, (w, l) => throw new InvalidOperationException("boom"), _ => { });
            AssertOneCredit(bank2, threw);
        }

        [TestMethod]
        public void A_refused_start_on_an_already_ended_run_still_refunds_to_the_bank()
        {
            using var bank = new Bank(BankOwner.Online);
            var spec = LuredSpec(Lure(Defense));
            var run = RunFor(spec, honored: false);
            run.MarkEnded("ended in the gap before the start tail");
            var said = new List<string>();

            var bound = ThreadDungeonGemHandler.ApplyLureReturn(spec, run, (w, l) => LureDeliveryResult.PackRefused, said.Add);
            Assert.IsNull(bound.Lure);
            AssertOneCredit(bank, run);
            CollectionAssert.AreEqual(new[] { string.Format(ThreadEncounterLure.RefundedToBankLine, LurePrice) }, said);
        }

        [TestMethod]
        public void An_offline_owner_is_refunded_through_the_offline_bank_path()
        {
            // Lost after the owner logged off: the owner queue reports offline, so the offline credit receives it.
            using var told = new Told(new Bank(BankOwner.Offline));
            var run = RunFor(LuredSpec(Lure(Defense)), honored: true);
            run.MarkEnded("ttl");
            ThreadEncounterPass.OnRunEnded(run, "ttl");

            AssertOneCredit(told.Bank, run, "offline");
            Assert.AreEqual(0, told.Bank.Queued, "nothing ran on an owner queue");
            CollectionAssert.AreEqual(new[] { LostLine(ThreadEncounterLure.DisplayName(Defense)) }, told.Lines);

            // A kill-switch return at start with the owner offline (pack refused): the offline path again.
            using var bank = new Bank(BankOwner.Offline);
            var spec = LuredSpec(Lure(Golem));
            var returned = RunFor(spec, honored: false);
            ThreadDungeonGemHandler.ApplyLureReturn(spec, returned, (w, l) => LureDeliveryResult.PackRefused, _ => { });
            AssertOneCredit(bank, returned, "offline");
        }

        [TestMethod]
        public void A_refund_that_finds_no_character_records_none_and_says_no_refund_line()
        {
            using var told = new Told(new Bank(BankOwner.Nowhere));
            var run = RunFor(LuredSpec(Lure(Defense)), honored: true);
            run.MarkEnded("test");
            ThreadEncounterPass.OnRunEnded(run, "test");

            Assert.AreEqual("lost", run.LureRecord.Outcome);
            Assert.AreEqual(0, told.Bank.Credits.Count);
            Assert.IsNull(run.LureRecord.RefundedNotes, "the record never claims a refund the bank did not receive");
            StringAssert.EndsWith(run.LureRecord.Why, "refund failed");
            Assert.AreEqual(0, told.Lines.Count, "no line promising notes that were not credited");
        }

        [TestMethod]
        public void A_queued_refund_runs_on_the_owner_queue_and_the_logout_drain_adds_nothing()
        {
            using var bank = new Bank(BankOwner.Deferred);
            var run = RunFor(LuredSpec(Lure(Defense)), honored: true);
            Assert.AreEqual(LurePrice, ThreadLureRefund.Refund(run, run.Lure, "test"));
            Assert.AreEqual(1, bank.Deferred.Count);
            Assert.AreEqual(0, bank.Credits.Count, "nothing credited until the queued action runs");

            bank.Deferred[0]();
            Assert.AreEqual(0, ThreadLureRefund.OnOwnerWentOffline(run.OwnerGuid), "the drain finds nothing left");
            AssertOneCredit(bank, run, "online");
            Assert.AreEqual(0, ThreadLureRefund.Pending.Count);
        }

        [TestMethod]
        public void An_owner_who_logs_off_before_the_queued_refund_runs_is_credited_once_offline()
        {
            using var bank = new Bank(BankOwner.Deferred);
            var run = RunFor(LuredSpec(Lure(Defense)), honored: true);
            ThreadLureRefund.Refund(run, run.Lure, "test");

            // The owner detaches: the Player's queue (and the held action) is discarded, and the offline switch drains.
            Assert.AreEqual(1, ThreadLureRefund.OnOwnerWentOffline(run.OwnerGuid));
            AssertOneCredit(bank, run, "offline");

            // A drain for another character touches nothing; the held action, if it ever ran, adds nothing either.
            Assert.AreEqual(0, ThreadLureRefund.OnOwnerWentOffline(run.OwnerGuid + 1));
            bank.Deferred[0]();
            AssertOneCredit(bank, run, "offline");
        }

        [TestMethod]
        public void A_queued_refund_racing_the_logout_drain_credits_exactly_once()
        {
            for (var i = 0; i < 200; i++)
            {
                using var bank = new Bank(BankOwner.Deferred);
                var run = RunFor(LuredSpec(Lure(Defense)), honored: true);
                ThreadLureRefund.Refund(run, run.Lure, "race");

                using var barrier = new System.Threading.Barrier(2);
                var queue = new System.Threading.Thread(() => { barrier.SignalAndWait(); bank.Deferred[0](); });
                queue.Start();
                barrier.SignalAndWait();
                ThreadLureRefund.OnOwnerWentOffline(run.OwnerGuid);
                queue.Join();

                lock (bank.Credits)
                    Assert.AreEqual(1, bank.Credits.Count, $"iteration {i}: " + string.Join(", ", bank.Credits));
                Assert.AreEqual(0, ThreadLureRefund.Pending.Count);
            }
        }

        [TestMethod]
        public void The_logout_drain_is_wired_into_the_offline_switch_after_registration_before_lookup()
        {
            var pm = PooledLootSourceText.Read("Source/ACE.Server/Managers/PlayerManager.cs");
            var sw = Squash(PooledLootSourceText.MethodBody(pm, "public static bool SwitchPlayerFromOnlineToOffline(Player player)"));
            var core = sw.IndexOf("returnSwitchPlayerFromOnlineToOfflineCore(player);", StringComparison.Ordinal);
            var fin = sw.IndexOf("finally", StringComparison.Ordinal);
            var drain = sw.IndexOf("ACE.Server.ThreadDungeons.ThreadLureRefund.OnOwnerWentOffline(player.Guid.Full);", StringComparison.Ordinal);
            Assert.IsTrue(core >= 0 && fin > core && drain > fin, "drained in a finally after the switch, so every return path (early false included) drains, outside the players lock");
            Assert.IsFalse(Squash(PooledLootSourceText.MethodBody(pm, "private static bool SwitchPlayerFromOnlineToOfflineCore(Player player)")).Contains("OnOwnerWentOffline"), "drained once, in the wrapper");

            var refund = Squash(PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/ThreadDungeons/ThreadLureRefund.cs"),
                "public static int? Refund(ThreadDungeonRun run, LureTag lure, string why)"));
            var register = refund.IndexOf("Pending[pending.Id]=pending;", StringComparison.Ordinal);
            var lookup = refund.IndexOf("ThreadLureReturn.EnqueueOnOwner(", StringComparison.Ordinal);
            Assert.IsTrue(register >= 0 && lookup > register, "registered before the online lookup, so no logout can slip between them");
        }

        [TestMethod]
        public void A_lure_slot_lost_before_its_queued_placement_never_places()
        {
            var fake = new FakeType(Defense);
            using var seams = new Seams(Store(Type(Defense, Defense)), fake);
            using var told = new Told();
            var run = RunFor(LuredSpec(Lure(Defense)), honored: true, chance: 0.0, max: 2);

            ThreadEncounterPass.OnRunPopulated(run);
            Assert.IsTrue(run.LureSlot >= 0 && seams.Queued.Count > 0, "the Lure slot's placement is queued");

            // Lost (and refunded) while its placement is still queued, as after a pass that threw after planning.
            ThreadEncounterPass.LureLost(run, "lost before placement");
            AssertOneCredit(told.Bank, run);

            for (var i = 0; i < 10 && seams.Queued.Count > 0; i++)
                seams.Drain();

            Assert.AreEqual(0, fake.Placed.Count, "nothing placed for a refunded Lure slot");
            Assert.AreEqual(0, run.PlacedEncounters.Count);
            Assert.AreEqual("lost", run.LureRecord.Outcome);
            AssertOneCredit(told.Bank, run);
            Assert.AreEqual(1, told.Lines.Count, "no line beyond the refund");

            // Control: the same run shape without the loss places the slot.
            using var seams2 = new Seams(Store(Type(Defense, Defense)), fake);
            var ok = RunFor(LuredSpec(Lure(Defense)), honored: true, chance: 0.0, max: 2);
            ThreadEncounterPass.OnRunPopulated(ok);
            seams2.Drain();
            Assert.AreEqual(1, fake.Placed.Count);
            Assert.AreEqual("placed", ok.LureRecord.Outcome);
        }

        [TestMethod]
        public void A_refund_landing_while_place_runs_ends_the_placed_lure_instance()
        {
            // Deterministic stand-in for a pass that throws after planning while the Lure slot's Place is running: the
            // Lure is lost (and refunded) from INSIDE Place, which then succeeds.
            ThreadDungeonRun run = null;
            var fake = new FakeType(Defense);
            fake.OnPlace = r =>
            {
                ThreadEncounterPass.LureLost(r.Run, "encounter pass threw after planning: X");
                return (true, null);
            };
            using var seams = new Seams(Store(Type(Defense, Defense)), fake);
            using var told = new Told();
            run = RunFor(LuredSpec(Lure(Defense)), honored: true, chance: 0.0, max: 2);

            ThreadEncounterPass.OnRunPopulated(run);
            seams.Drain();

            Assert.AreEqual(1, fake.Placed.Count, "Place ran and succeeded");
            Assert.AreEqual(1, fake.Ended.Count, "the placed instance was ended at once");
            Assert.AreEqual("Lure already refunded", fake.Ended[0].Why);
            Assert.AreEqual(0, run.PlacedEncounters.Count, "never recorded as a live encounter");
            Assert.AreEqual("lost", run.LureRecord.Outcome);
            Assert.IsFalse(run.LureRecord.Placed);
            AssertOneCredit(told.Bank, run);

            // The run end neither ends it again nor refunds again.
            run.MarkEnded("test");
            ThreadEncounterPass.OnRunEnded(run, "test");
            Assert.AreEqual(1, fake.Ended.Count);
            AssertOneCredit(told.Bank, run);
        }

        [TestMethod]
        public void A_placement_that_wins_the_race_keeps_the_lure_and_refunds_nothing()
        {
            // Control for the arbiter: once the Lure slot is marked placed, a later loss (EndRun) is a no-op.
            var fake = new FakeType(Defense);
            using var seams = new Seams(Store(Type(Defense, Defense)), fake);
            using var told = new Told();
            var run = RunFor(LuredSpec(Lure(Defense)), honored: true, chance: 0.0, max: 2);
            ThreadEncounterPass.OnRunPopulated(run);
            seams.Drain();

            Assert.AreEqual("placed", run.LureRecord.Outcome);
            Assert.IsFalse(ThreadEncounterPass.LureLost(run, "late"));
            Assert.AreEqual(0, told.Bank.Credits.Count);
            Assert.AreEqual(1, run.PlacedEncounters.Count);
            Assert.AreEqual(0, fake.Ended.Count);
        }

        [TestMethod]
        public void Shutdown_refunds_every_unresolved_lure_before_logoff_and_nothing_else()
        {
            var fake = new FakeType(Defense);
            using var seams = new Seams(Store(Type(Defense, Defense)), fake);
            using var told = new Told(new Bank(BankOwner.Deferred));

            var pending = RunFor(LuredSpec(Lure(Defense)), honored: true);
            var placed = RunFor(LuredSpec(Lure(Defense)), honored: true, chance: 0.0, max: 2);
            ThreadEncounterPass.OnRunPopulated(placed);
            seams.Drain();
            Assert.AreEqual("placed", placed.LureRecord.Outcome);
            var returned = RunFor(LuredSpec(Lure(Golem)), honored: false);
            var unlured = DungeonRun(new[] { Point(DungeonCell(), 0, 0) });

            var savedSource = ThreadDungeonManager.ShutdownRunSource;
            try
            {
                ThreadDungeonManager.ShutdownRunSource = () => new[] { pending, placed, returned, unlured, null };
                Assert.AreEqual(1, ThreadDungeonManager.SettleLuresForShutdown());
                Assert.AreEqual(0, ThreadDungeonManager.SettleLuresForShutdown(), "a second settle refunds nothing");
            }
            finally
            {
                ThreadDungeonManager.ShutdownRunSource = savedSource;
            }

            Assert.AreEqual("lost", pending.LureRecord.Outcome);
            Assert.AreEqual(ThreadEncounterPass.LureShutdownWhy, pending.LureRecord.Why);
            Assert.AreEqual(ThreadDungeonRunState.Active, pending.State, "the run is not ended by the settle");
            Assert.AreEqual("placed", placed.LureRecord.Outcome);
            Assert.AreEqual("returned", returned.LureRecord.Outcome);

            // The owner is logged off next: the queued credit is discarded, and the logout drain pays it.
            Assert.AreEqual(1, told.Bank.Deferred.Count);
            Assert.AreEqual(1, ThreadLureRefund.OnOwnerWentOffline(pending.OwnerGuid));
            AssertOneCredit(told.Bank, pending, "offline");

            // Wired into the shutdown's world-thread logoff action, before any player is logged off.
            var src = PooledLootSourceText.Read("Source/ACE.Server/Managers/ServerManager.cs");
            var body = Squash(PooledLootSourceText.MethodBody(src, "private static void ShutdownServer()"));
            var settle = body.IndexOf("ACE.Server.ThreadDungeons.ThreadDungeonManager.SettleLuresForShutdown();", StringComparison.Ordinal);
            var logoff = body.IndexOf("player.Session.LogOffPlayer(true);", StringComparison.Ordinal);
            var waitLogoff = body.IndexOf("PlayerManager.GetOnlineCount()", StringComparison.Ordinal);
            Assert.IsTrue(settle >= 0 && logoff > settle && waitLogoff > logoff, "settled before the logoff loop");
        }

        [TestMethod]
        public void A_logout_drain_that_finds_no_offline_record_leaves_the_credit_pending()
        {
            using var bank = new Bank(BankOwner.Deferred) { OfflineAvailable = false };
            var run = RunFor(LuredSpec(Lure(Defense)), honored: true);
            ThreadLureRefund.Refund(run, run.Lure, "test");

            Assert.AreEqual(0, ThreadLureRefund.OnOwnerWentOffline(run.OwnerGuid), "nothing to credit offline");
            Assert.AreEqual(1, ThreadLureRefund.Pending.Count, "still pending, not dropped");

            bank.Deferred[0]();
            AssertOneCredit(bank, run, "online");
            Assert.AreEqual(0, ThreadLureRefund.Pending.Count);
        }

        [TestMethod]
        public void An_online_credit_that_throws_is_retried_then_falls_back_offline_then_marked_failed()
        {
            // Throws once: the retry lands it online.
            using (var bank = new Bank(BankOwner.Online) { OnlineThrows = 1 })
            {
                var run = RunFor(LuredSpec(Lure(Defense)), honored: true);
                ThreadLureRefund.Refund(run, run.Lure, "test");
                AssertOneCredit(bank, run, "online");
            }

            // Always throws, the owner has an offline record: the offline path lands it.
            using (var bank = new Bank(BankOwner.Online) { OnlineThrows = -1, OfflineAvailable = true })
            {
                var run = RunFor(LuredSpec(Lure(Defense)), honored: true);
                ThreadLureRefund.Refund(run, run.Lure, "test");
                AssertOneCredit(bank, run, "offline");
            }

            // Every route fails: no credit, and the record (so telemetry's refunded_notes) shows none.
            using (var bank = new Bank(BankOwner.Online) { OnlineThrows = -1 })
            {
                var run = RunFor(LuredSpec(Lure(Defense)), honored: true);
                ThreadLureRefund.Refund(run, run.Lure, "test");
                Assert.AreEqual(0, bank.Credits.Count);
                Assert.IsNull(run.LureRecord.RefundedNotes);
                StringAssert.EndsWith(run.LureRecord.Why, "refund failed");
                Assert.IsNull(DungeonRunTelemetry.BuildLureRow(run).RefundedNotes);
            }
        }

        [TestMethod]
        public void An_unclaim_racing_a_claim_never_leaves_a_stale_pending_entry()
        {
            using var bank = new Bank(BankOwner.Deferred);
            var pending = new ThreadLureRefund.PendingCredit(null, 0x50000001u, LurePrice, LureWcid, "race");
            ThreadLureRefund.Pending[pending.Id] = pending;
            Assert.IsTrue(pending.TryClaim());

            // The worst interleaving, deterministically: another claimant wins in the gap inside Unclaim.
            var won = false;
            ThreadLureRefund.PendingCredit.UnclaimGap = p => won = p.TryClaim();
            try
            {
                pending.Unclaim();
            }
            finally
            {
                ThreadLureRefund.PendingCredit.UnclaimGap = null;
            }

            Assert.IsTrue(won, "the gap claimant won");
            Assert.AreEqual(0, ThreadLureRefund.Pending.Count, "a claimed entry never stays registered");

            // Control: with no claimant in the gap the entry is back and claimable exactly once.
            pending = new ThreadLureRefund.PendingCredit(null, 0x50000001u, LurePrice, LureWcid, "control");
            ThreadLureRefund.Pending[pending.Id] = pending;
            Assert.IsTrue(pending.TryClaim());
            pending.Unclaim();
            Assert.AreEqual(1, ThreadLureRefund.Pending.Count);
            Assert.IsTrue(pending.TryClaim());
            Assert.IsFalse(pending.TryClaim());
            Assert.AreEqual(0, ThreadLureRefund.Pending.Count);
        }

        [TestMethod]
        public void A_lure_with_no_price_is_not_refunded()
        {
            using var bank = new Bank(BankOwner.Online);
            var run = RunFor(LuredSpec(new LureTag(Defense, false, 999u)), honored: true);
            Assert.IsNull(ThreadLureRefund.Refund(run, run.Lure, "test"));
            Assert.AreEqual(0, bank.Credits.Count);

            // Control: the catalog wcid on the same run shape is refunded.
            var priced = RunFor(LuredSpec(Lure(Defense)), honored: true);
            Assert.AreEqual(LurePrice, ThreadLureRefund.Refund(priced, priced.Lure, "test"));
            Assert.AreEqual(1, bank.Credits.Count);
        }

        [TestMethod]
        public void Two_loss_paths_racing_credit_the_bank_exactly_once()
        {
            var fake = new FakeType(Defense) { OnPlace = r => (false, "refused by stub") };
            using var seams = new Seams(Store(Type(Defense, Defense)), fake);
            using var told = new Told();
            var run = RunFor(LuredSpec(Lure(Defense)), honored: true, chance: 0.0, max: 2);
            ThreadEncounterPass.OnRunPopulated(run);

            // Released together: the place-exhausted drop (landblock thread) and EndRun's settle (world thread), many times.
            using var barrier = new System.Threading.Barrier(2);
            var drop = new System.Threading.Thread(() =>
            {
                barrier.SignalAndWait();
                for (var i = 0; i < 10 && seams.Queued.Count > 0; i++)
                    seams.Drain();
            });
            drop.Start();
            barrier.SignalAndWait();
            run.MarkEnded("race");
            ThreadEncounterPass.LureLost(run, ThreadEncounterPass.LureEndedWhy);
            drop.Join();
            ThreadEncounterPass.OnRunEnded(run, "race");

            lock (told.Bank.Credits)
                AssertOneCredit(told.Bank, run);
            Assert.AreEqual(1, told.Lines.Count);

            // And the run-level latch alone: a second claim on any path credits nothing.
            Assert.IsNull(ThreadLureRefund.Refund(run, run.Lure, "again"));
            Assert.AreEqual(1, told.Bank.Credits.Count);
        }

        [TestMethod]
        public void A_failed_creation_says_no_returned_line()
        {
            var said = new List<string>();
            var packCalls = 0;

            using (new Factory(w => null))
                Assert.AreEqual(LureDeliveryResult.NotCreated, ThreadLureReturn.DeliverCore("Tester", LureWcid, ThreadEncounterLure.ReturnedOffLine, null, item => { packCalls++; return true; }, said.Add));

            Assert.AreEqual(0, packCalls);
            Assert.AreEqual(0, said.Count, "no returned line when nothing was created");

            using (new Factory(w => throw new InvalidOperationException("boom")))
                Assert.AreEqual(LureDeliveryResult.NotCreated, ThreadLureReturn.DeliverCore("Tester", LureWcid, ThreadEncounterLure.ReturnedOffLine, null, item => true, said.Add));

            Assert.AreEqual(0, said.Count);
        }

        [TestMethod]
        public void A_returned_lure_is_one_item_whatever_the_weenie_stack()
        {
            using var factory = new Factory(w => LureItem(w, 5));
            ACE.Server.WorldObjects.WorldObject packed = null;

            Assert.AreEqual(LureDeliveryResult.Delivered, ThreadLureReturn.DeliverCore("Tester", LureWcid, null, null, item => { packed = item; return true; }, _ => { }));
            Assert.AreEqual(1, packed.StackSize);
            Assert.AreEqual(LureWcid, packed.WeenieClassId);
        }

        [TestMethod]
        public void A_throwing_pass_reports_the_lure_lost()
        {
            using var seams = new Seams(Store(Type(Defense, Defense)), new FakeType(Defense));
            using var told = new Told();
            var run = RunFor(LuredSpec(Lure(null)), honored: true);

            ThreadEncounterPass.TypeSource = kind => throw new InvalidOperationException("boom");
            ThreadEncounterPass.OnRunPopulated(run);

            Assert.AreEqual("lost", run.LureRecord.Outcome);
            AssertOneCredit(told.Bank, run);
            CollectionAssert.AreEqual(new[] { LostLine(ThreadEncounterLure.WaywardLabel) }, told.Lines);
        }

        [TestMethod]
        public void A_lure_slot_whose_every_attempt_fails_is_lost_once()
        {
            var fake = new FakeType(Defense) { OnPlace = r => (false, "refused by stub") };
            using var seams = new Seams(Store(Type(Defense, Defense)), fake);
            using var told = new Told();

            var run = RunFor(LuredSpec(Lure(Defense)), honored: true, chance: 0.0, max: 2);

            ThreadEncounterPass.OnRunPopulated(run);

            var plan = run.EncounterPlan;
            Assert.AreEqual(LureResult.Picked, plan.Lure.Result);
            Assert.AreEqual(ThreadEncounterPicker.LureSlotIndex(2), run.LureSlot);
            Assert.IsTrue(plan.Fallbacks.TryGetValue(run.LureSlot, out var alternates) && alternates.Count > 0, "the forced slot has alternates to exhaust");
            Assert.AreEqual("pending", run.LureRecord.Outcome);
            Assert.AreEqual(0, told.Lines.Count, "a Picked Lure says nothing at plan time");

            // Drain until every attempt (the pick and each alternate) has been tried.
            for (var i = 0; i < 10 && seams.Queued.Count > 0; i++)
                seams.Drain();

            Assert.AreEqual(1 + alternates.Count, fake.Placed.Count, "the pick and every alternate were tried");
            Assert.AreEqual("lost", run.LureRecord.Outcome);
            StringAssert.Contains(run.LureRecord.Why, "refused by stub");
            CollectionAssert.AreEqual(new[] { LostLine(ThreadEncounterLure.DisplayName(Defense)) }, told.Lines);
            Assert.IsFalse(run.MarkLureLost("again"), "first transition only");
            AssertOneCredit(told.Bank, run);

            // The run ending afterwards (EndRun's settle and the sweep) neither reports nor refunds it a second time.
            run.MarkEnded("test");
            ThreadEncounterPass.LureLost(run, ThreadEncounterPass.LureEndedWhy);
            ThreadEncounterPass.OnRunEnded(run, "test");
            Assert.AreEqual(1, told.Lines.Count);
            AssertOneCredit(told.Bank, run);
        }

        [TestMethod]
        public void A_throw_outside_place_loses_the_lure_at_once_naming_the_exception()
        {
            // The forced pick's Place refuses; queueing its alternate then throws (the kind lookup), outside the guarded
            // Place call. The slot must settle now as lost and refunded, not sit pending until the run end.
            var fake = new FakeType(Defense) { OnPlace = r => (false, "refused by stub") };
            using var seams = new Seams(Store(Type(Defense, Defense)), fake);
            using var told = new Told();
            var run = RunFor(LuredSpec(Lure(Defense)), honored: true, chance: 0.0, max: 2);

            ThreadEncounterPass.OnRunPopulated(run);
            Assert.IsTrue(run.EncounterPlan.Fallbacks.TryGetValue(run.LureSlot, out var alternates) && alternates.Count > 0, "alternates exist to try");

            ThreadEncounterPass.TypeSource = kind => fake.Placed.Count > 0 ? throw new InvalidOperationException("lookup boom") : fake;
            seams.Drain();

            Assert.AreEqual(1, fake.Placed.Count, "only the forced pick was tried");
            Assert.AreEqual("lost", run.LureRecord.Outcome, "settled at once, not left pending for the run end");
            StringAssert.Contains(run.LureRecord.Why, "placement threw InvalidOperationException");
            Assert.IsFalse(run.LureRecord.Why.Contains(ThreadEncounterPass.LureEndedWhy));
            AssertOneCredit(told.Bank, run);
            CollectionAssert.AreEqual(new[] { LostLine(ThreadEncounterLure.DisplayName(Defense)) }, told.Lines);

            // The run end adds nothing.
            run.MarkEnded("test");
            ThreadEncounterPass.OnRunEnded(run, "test");
            Assert.AreEqual(1, told.Bank.Credits.Count);
        }

        [TestMethod]
        public void A_throw_outside_place_still_tries_the_remaining_alternates()
        {
            // The forced pick refuses; the first alternate's queueing throws once; the retry from the throw moves on and the
            // next alternate places. Control for the test above: the throw path does not skip alternates it can still try.
            var defense = new FakeType(Defense) { OnPlace = r => (false, "no") };
            var golem = new FakeType(Golem);
            using var seams = new Seams(Store(Type(Defense, Defense), Type(Golem, Golem)), defense, golem);
            using var told = new Told();
            var run = RunFor(LuredSpec(Lure(Defense)), honored: true, chance: 0.0);
            ThreadEncounterPass.OnRunPopulated(run);

            var threw = 0;
            ThreadEncounterPass.TypeSource = kind =>
            {
                if (defense.Placed.Count > 0 && threw == 0) { threw++; throw new InvalidOperationException("once"); }
                return kind == Golem ? golem : (IThreadEncounterType)defense;
            };

            for (var i = 0; i < 10 && seams.Queued.Count > 0; i++)
                seams.Drain();

            Assert.AreEqual(1, threw);
            Assert.AreEqual(1, golem.Placed.Count, "an alternate placed after the throw");
            Assert.AreEqual("fellback", run.LureRecord.Outcome);
            Assert.AreEqual(0, told.Bank.Credits.Count, "a placed Lure is not refunded");
        }

        [TestMethod]
        public void A_picker_lost_lure_is_refunded_to_the_bank()
        {
            // The only golem row is off and no other lure-able row exists: the picker answers Lost.
            using var seams = new Seams(Store(Type(Golem, Golem, enabled: false)), new FakeType(Golem));
            using var told = new Told();
            var run = RunFor(LuredSpec(Lure(Golem)), honored: true);

            ThreadEncounterPass.OnRunPopulated(run);

            Assert.AreEqual(LureResult.Lost, run.EncounterPlan.Lure.Result);
            Assert.AreEqual("lost", run.LureRecord.Outcome);
            AssertOneCredit(told.Bank, run);
            CollectionAssert.AreEqual(new[] { LostLine(ThreadEncounterLure.DisplayName(Golem)) }, told.Lines);
            Assert.AreEqual("Nothing in this thread could answer the Lure of the Craftwork Golem. 4 Promissory Notes are returned to your bank.", told.Lines[0], "the owner's verbatim text");

            seams.Drain();
            ThreadEncounterPass.OnRunEnded(run, "test");
            Assert.AreEqual(1, told.Bank.Credits.Count);
        }

        [TestMethod]
        public void A_lure_slot_that_cannot_even_be_queued_is_lost()
        {
            using var seams = new Seams(Store(Type(Defense, Defense)), new FakeType(Defense));
            using var told = new Told();
            ThreadEncounterPass.EnqueueOnLandblock = (r, id, action) => false;

            var run = RunFor(LuredSpec(Lure(Defense)), honored: true);
            ThreadEncounterPass.OnRunPopulated(run);

            Assert.AreEqual("lost", run.LureRecord.Outcome);
            Assert.AreEqual(1, told.Lines.Count);
            AssertOneCredit(told.Bank, run);
        }

        [TestMethod]
        public void A_placed_lure_slot_is_recorded_placed_and_a_random_slot_is_not()
        {
            var fake = new FakeType(Defense);
            var other = new FakeType("fake");
            using var seams = new Seams(Store(Type(Defense, Defense, weight: 0), Type("a", "fake")), fake, other);
            using var told = new Told();

            var run = RunFor(LuredSpec(Lure(Defense)), honored: true, chance: 1.0, max: 2);
            ThreadEncounterPass.OnRunPopulated(run);

            Assert.AreEqual(3, run.EncounterPlan.Picks.Count, "two random slots plus the Lure slot");
            seams.Drain();

            var placed = run.PlacedEncounters;
            Assert.AreEqual(3, placed.Count);

            var lureInstance = placed.Single(i => i.Pick.Slot == run.LureSlot);
            var randomInstance = placed.First(i => i.Pick.Slot != run.LureSlot);

            var record = run.LureRecord;
            Assert.AreEqual("placed", record.Outcome);
            Assert.AreEqual(Defense, record.Row);
            Assert.IsTrue(record.Placed);
            Assert.AreEqual(0, told.Lines.Count, "a placed Lure says nothing");
            Assert.AreEqual(0, told.Bank.Credits.Count, "and is never refunded");
            Assert.IsNull(record.RefundedNotes);

            // Prize rolls count only for the Lure slot's instance.
            run.AddLurePrizes(randomInstance, 3);
            Assert.AreEqual(0, run.LureRecord.PrizeRollsPaid);
            run.AddLurePrizes(lureInstance, 2);
            Assert.AreEqual(2, run.LureRecord.PrizeRollsPaid);

            // A random instance can never mark the Lure placed or lost.
            var fresh = RunFor(LuredSpec(Lure(Defense)), honored: true);
            fresh.LureSlot = 5;
            fresh.MarkLurePlaced(randomInstance);
            Assert.AreEqual("pending", fresh.LureRecord.Outcome);

            // The run ending after placement leaves it placed.
            run.MarkEnded("test");
            ThreadEncounterPass.OnRunEnded(run, "test");
            Assert.AreEqual("placed", run.LureRecord.Outcome);

            // /dd encounter list carries the line.
            var text = ThreadDungeonCommands.EncounterListText(run, new[] { Defense });
            StringAssert.Contains(text, $"Lure: {run.Lure.Format()} placed {Defense} (");
            StringAssert.Contains(text, "; prize rolls paid 2");
        }

        [TestMethod]
        public void An_alternate_of_another_kind_counts_as_fellback()
        {
            // The forced defense pick refuses every defense point; the forced slot's alternates then include the same-
            // strength row of another lureable kind (golem), which places.
            var defense = new FakeType(Defense) { OnPlace = r => (false, "no") };
            var golem = new FakeType(Golem);
            using var seams = new Seams(Store(Type(Defense, Defense), Type(Golem, Golem)), defense, golem);
            using var told = new Told();

            var run = RunFor(LuredSpec(Lure(Defense)), honored: true, chance: 0.0);
            ThreadEncounterPass.OnRunPopulated(run);
            Assert.AreEqual(Defense, run.EncounterPlan.Lure.Row.Kind);

            for (var i = 0; i < 10 && seams.Queued.Count > 0; i++)
                seams.Drain();

            Assert.AreEqual(1, golem.Placed.Count, "the golem alternate placed");
            Assert.AreEqual("fellback", run.LureRecord.Outcome);
            Assert.AreEqual(Golem, run.LureRecord.Row);
            CollectionAssert.AreEqual(new[] { string.Format(ThreadEncounterLure.FellBackLineFormat, ThreadEncounterLure.DisplayName(Defense), ThreadEncounterLure.DisplayName(Golem)) }, told.Lines);
        }

        [TestMethod]
        public void A_converted_or_fellback_plan_tells_the_owner_once()
        {
            // Jump is not allowed in dungeon runs: the plain Jump Lure converts.
            var jumpRow = Type(Jump, Jump, placement: p => p.RunKinds = new List<string> { "outdoor" });
            using var seams = new Seams(Store(jumpRow, Type(Shrine, Shrine)), new FakeType(Jump), new FakeType(Shrine));
            using var told = new Told();

            var run = RunFor(LuredSpec(Lure(Jump)), honored: true);
            ThreadEncounterPass.OnRunPopulated(run);

            Assert.AreEqual(LureResult.Converted, run.EncounterPlan.Lure.Result);
            Assert.AreEqual("converted", run.LureRecord.Outcome);
            CollectionAssert.AreEqual(new[] { ThreadEncounterLure.ConvertedJumpLine }, told.Lines);

            seams.Drain();
            Assert.AreEqual("converted", run.LureRecord.Outcome, "placing a converted slot keeps its outcome");
            Assert.IsTrue(run.LureRecord.Placed);
            Assert.AreEqual(1, told.Lines.Count);

            // A typed row that is switched off falls back.
            using var seams2 = new Seams(Store(Type(Golem, Golem, enabled: false), Type(Shrine, Shrine)), new FakeType(Golem), new FakeType(Shrine));
            told.Lines.Clear();
            var run2 = RunFor(LuredSpec(Lure(Golem)), honored: true);
            ThreadEncounterPass.OnRunPopulated(run2);
            Assert.AreEqual("fellback", run2.LureRecord.Outcome);
            CollectionAssert.AreEqual(new[] { string.Format(ThreadEncounterLure.FellBackLineFormat, ThreadEncounterLure.DisplayName(Golem), ThreadEncounterLure.DisplayName(Shrine)) }, told.Lines);
        }

        [TestMethod]
        public void A_run_ending_with_the_lure_pending_records_it_lost()
        {
            using var seams = new Seams(Store(Type(Defense, Defense)), new FakeType(Defense));
            using var told = new Told();

            var run = RunFor(LuredSpec(Lure(Defense, true)), honored: true);
            Assert.AreEqual("pending", run.LureRecord.Outcome);

            run.MarkEnded("test");
            ThreadEncounterPass.OnRunEnded(run, "test");

            Assert.AreEqual("lost", run.LureRecord.Outcome);
            Assert.AreEqual("run ended before placement", run.LureRecord.Why);
            AssertOneCredit(told.Bank, run);
            CollectionAssert.AreEqual(new[] { LostLine(ThreadEncounterLure.DisplayName(Defense)) }, told.Lines);

            // A returned Lure and an unlured run are never reported lost at the end.
            told.Lines.Clear();
            var returned = RunFor(LuredSpec(Lure(Defense)), honored: false);
            returned.MarkEnded("test");
            ThreadEncounterPass.OnRunEnded(returned, "test");
            Assert.AreEqual("returned", returned.LureRecord.Outcome);

            var unlured = DungeonRun(new[] { Point(DungeonCell(), 0, 0) });
            unlured.MarkEnded("test");
            ThreadEncounterPass.OnRunEnded(unlured, "test");
            Assert.IsNull(unlured.LureRecord);
            Assert.AreEqual(0, told.Lines.Count);
            Assert.AreEqual(1, told.Bank.Credits.Count, "a returned Lure and an unlured run are never refunded at the end");
        }

        [TestMethod]
        public void The_production_refund_credits_on_the_owners_action_queue_or_the_offline_bank_path()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/ThreadDungeons/ThreadLureReturn.cs");
            var queue = Squash(PooledLootSourceText.MethodBody(src, "private static bool ProductionEnqueueOnOwner("));
            StringAssert.Contains(queue, "owner.EnqueueAction(newActionEventDelegate(()=>work(owner)));");

            var refundSrc = PooledLootSourceText.Read("Source/ACE.Server/ThreadDungeons/ThreadLureRefund.cs");
            var refund = Squash(PooledLootSourceText.MethodBody(refundSrc, "public static int? Refund(ThreadDungeonRun run, LureTag lure, string why)"));
            StringAssert.Contains(refund, "ThreadLureReturn.EnqueueOnOwner(run,owner=>CreditOnOwner(pending,owner,who))");
            Assert.IsFalse(refund.Contains("CreditOnline("), "no online bank write on the caller's thread");
            Assert.IsFalse(refund.Contains("CreditBankedPromissoryNotes("), "no online bank write on the caller's thread");
            StringAssert.Contains(Squash(PooledLootSourceText.MethodBody(refundSrc, "private static bool ProductionCreditOffline(")), "Player.CreditBankedPromissoryNotesOffline(offline,notes);");

            // The offline credit is the bank's existing offline-transfer write: the offline lock, the OfflinePlayer, the save.
            var bankSrc = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Bank.cs");
            var offline = Squash(PooledLootSourceText.MethodBody(bankSrc, "internal static long CreditBankedPromissoryNotesOffline(OfflinePlayer target, long notes)"));
            StringAssert.Contains(offline, "lock(offlineBankTransferLock)");
            StringAssert.Contains(offline, "target.SetProperty(PropertyInt64.BankedPromissoryNotes,updated);target.SaveBiotaToDatabase();");
            var online = Squash(PooledLootSourceText.MethodBody(bankSrc, "internal long CreditBankedPromissoryNotes(long notes)"));
            StringAssert.Contains(online, "ModifyBankBalance(PropertyInt64.BankedPromissoryNotes,notes)");
            StringAssert.Contains(online, "SaveBiotaToDatabase();");
        }

        [TestMethod]
        public void A_cleared_run_loses_an_unplanned_lure_but_not_a_planned_one()
        {
            using var seams = new Seams(Store(Type(Defense, Defense)), new FakeType(Defense));
            using var told = new Told();

            var unplanned = RunFor(LuredSpec(Lure(Defense)), honored: true);
            unplanned.RecordKill(isBoss: false);
            Assert.AreEqual(ThreadDungeonRunState.Cleared, unplanned.State);
            ThreadEncounterPass.OnRunPopulated(unplanned);
            Assert.AreEqual("lost", unplanned.LureRecord.Outcome);
            Assert.AreEqual(1, told.Lines.Count);

            told.Lines.Clear();
            var planned = RunFor(LuredSpec(Lure(Defense)), honored: true);
            planned.LureSlot = 0;
            planned.RecordKill(isBoss: false);
            Assert.AreEqual(ThreadDungeonRunState.Cleared, planned.State);
            ThreadEncounterPass.OnRunPopulated(planned);
            Assert.AreEqual("pending", planned.LureRecord.Outcome, "PlaceOne or the run end settles a planned slot");
            Assert.AreEqual(0, told.Lines.Count);
        }

        [TestMethod]
        public void A_pass_that_throws_after_planning_loses_the_lure()
        {
            var fake = new FakeType(Defense);
            using var seams = new Seams(Store(Type(Defense, Defense)), fake);
            using var told = new Told();
            var run = RunFor(LuredSpec(Lure(Defense)), honored: true);

            // Planning resolves kinds through TypeSource; once the Lure slot is planned (LureSlot set), the dispatch's
            // TypeSource call throws out of RunPass into OnRunPopulated's catch, which may have queued nothing.
            ThreadEncounterPass.TypeSource = kind => run.LureSlot >= 0 ? throw new InvalidOperationException("boom after planning") : fake;
            ThreadEncounterPass.OnRunPopulated(run);

            Assert.IsTrue(run.LureSlot >= 0, "the throw came after planning");
            Assert.AreEqual("lost", run.LureRecord.Outcome);
            Assert.AreEqual("encounter pass threw after planning: InvalidOperationException", run.LureRecord.Why);
            AssertOneCredit(told.Bank, run);
            CollectionAssert.AreEqual(new[] { LostLine(ThreadEncounterLure.DisplayName(Defense)) }, told.Lines);

            // Anything queued before the throw then finds the Lure already lost: nothing more is said.
            ThreadEncounterPass.TypeSource = kind => fake;
            seams.Drain();
            ThreadEncounterPass.OnRunEnded(run, "test");
            Assert.AreEqual(1, told.Lines.Count);

            // A placed Lure is kept by a later throw (first transition only, placed is terminal for loss).
            var placed = RunFor(LuredSpec(Lure(Defense)), honored: true);
            using (var inner = new Seams(Store(Type(Defense, Defense)), fake))
            {
                ThreadEncounterPass.OnRunPopulated(placed);
                inner.Drain();
            }

            Assert.AreEqual("placed", placed.LureRecord.Outcome);
            Assert.IsFalse(placed.MarkLureLost("encounter pass threw after planning: X"));
            ThreadEncounterPass.LureLost(placed, "encounter pass threw after planning: X");
            Assert.AreEqual(1, told.Bank.Credits.Count, "a placed Lure is never refunded");
            Assert.IsNull(placed.LureRecord.RefundedNotes);
        }

        // ---- final fix wave: admin picks never touch the Lure (item 4) -------------------------------------------------

        [TestMethod]
        public void An_admin_pick_that_refuses_never_touches_an_unplanned_lure()
        {
            var refusing = new FakeType(Defense) { OnPlace = r => (false, "refused by stub") };
            using var seams = new Seams(Store(Type(Defense, Defense)), refusing);
            using var told = new Told();

            var run = RunFor(LuredSpec(Lure(Defense)), honored: true);
            Assert.AreEqual(-1, run.LureSlot, "the Lure is not planned");

            // /dd encounter place builds a Slot -1 pick.
            var adminPick = new ThreadEncounterPick(-1, Type(Defense, Defense), Candidate(Point(DungeonCell(), 0, 0)), 7);
            Assert.IsNull(ThreadEncounterPass.PlaceOne(run, null, adminPick, refusing));
            Assert.AreEqual(1, refusing.Placed.Count, "the admin pick was tried");
            Assert.AreEqual("pending", run.LureRecord.Outcome);
            Assert.IsFalse(run.LureRecord.Placed);
            Assert.AreEqual(0, told.Lines.Count);

            // And one that places neither marks it placed nor says anything.
            var accepting = new FakeType(Defense);
            Assert.IsNotNull(ThreadEncounterPass.PlaceOne(run, null, adminPick, accepting));
            Assert.AreEqual("pending", run.LureRecord.Outcome);
            Assert.IsFalse(run.LureRecord.Placed);
            Assert.AreEqual(0, told.Lines.Count);
            Assert.IsFalse(run.EncounterOutcomes.Any(l => l.StartsWith("Lure ", StringComparison.Ordinal)), "no Lure line in /dd encounter list");
        }

        // ---- final fix wave: Taut strength in the player lines (item 5) ---------------------------------------------

        private static ACE.Server.ThreadDungeons.Defs.ThreadEncounterTypeDef TautRow(string kind)
        {
            var t = Type(kind + "_taut", kind, weight: 0);
            t.Taut = true;
            return t;
        }

        [TestMethod]
        public void Plan_lines_name_the_strength_and_say_when_a_taut_lure_loses_it()
        {
            string Name(string kind, bool taut) => ThreadEncounterLure.DisplayName(kind) + (taut ? ThreadEncounterLure.TautSuffix : "");

            Assert.AreEqual(" (Taut)", ThreadEncounterLure.TautSuffix);
            Assert.AreEqual(" The Lure loses its tautness.", ThreadEncounterLure.TautLostSentence);

            var tautDefense = Lure(Defense, true);
            var plainDefense = Lure(Defense);

            // Taut -> Taut: both names carry the suffix, nothing is lost.
            Assert.AreEqual(string.Format(ThreadEncounterLure.ConvertedLineFormat, Name(Defense, true), Name(Golem, true)),
                ThreadEncounterLure.OutcomeLine(tautDefense, new ThreadEncounterLureOutcome(LureResult.Converted, TautRow(Golem), 2, "c")));
            Assert.AreEqual(string.Format(ThreadEncounterLure.FellBackLineFormat, Name(Defense, true), Name(Golem, true)),
                ThreadEncounterLure.OutcomeLine(tautDefense, new ThreadEncounterLureOutcome(LureResult.FellBack, TautRow(Golem), 2, "f")));

            // Taut -> plain: the plain row has no suffix, and the tautness is lost.
            Assert.AreEqual(string.Format(ThreadEncounterLure.ConvertedLineFormat, Name(Defense, true), Name(Golem, false)) + ThreadEncounterLure.TautLostSentence,
                ThreadEncounterLure.OutcomeLine(tautDefense, new ThreadEncounterLureOutcome(LureResult.Converted, Type(Golem, Golem), 2, "c")));
            Assert.AreEqual(string.Format(ThreadEncounterLure.FellBackLineFormat, Name(Defense, true), Name(Defense, false)) + ThreadEncounterLure.TautLostSentence,
                ThreadEncounterLure.OutcomeLine(tautDefense, new ThreadEncounterLureOutcome(LureResult.FellBack, Type(Defense, Defense), 2, "f")));

            // The fixed jump conversion literal keeps its text; a Taut Jump landing plain still hears the loss.
            Assert.AreEqual(ThreadEncounterLure.ConvertedJumpLine + ThreadEncounterLure.TautLostSentence,
                ThreadEncounterLure.OutcomeLine(Lure(Jump, true), new ThreadEncounterLureOutcome(LureResult.Converted, Type(Shrine, Shrine), 2, "c")));
            Assert.AreEqual(ThreadEncounterLure.ConvertedJumpLine,
                ThreadEncounterLure.OutcomeLine(Lure(Jump, true), new ThreadEncounterLureOutcome(LureResult.Converted, TautRow(Shrine), 2, "c")));

            // Plain -> plain: unchanged, no suffix, no loss.
            Assert.AreEqual(string.Format(ThreadEncounterLure.FellBackLineFormat, Name(Defense, false), Name(Golem, false)),
                ThreadEncounterLure.OutcomeLine(plainDefense, new ThreadEncounterLureOutcome(LureResult.FellBack, Type(Golem, Golem), 2, "f")));

            // Wayward never prints the suffix (a LureTag cannot even be a Taut Wayward; the label refuses it anyway).
            Assert.AreEqual(ThreadEncounterLure.WaywardLabel, ThreadEncounterLure.LabelFor(null, true));
            Assert.AreEqual(string.Format(ThreadEncounterLure.FellBackLineFormat, ThreadEncounterLure.WaywardLabel, Name(Golem, true)),
                ThreadEncounterLure.FellBackLine(Lure(null), TautRow(Golem)));
            // A Lost slot has no plan line: LureLost tells it, with the notes its refund credited.
            Assert.IsNull(ThreadEncounterLure.OutcomeLine(Lure(null), new ThreadEncounterLureOutcome(LureResult.Lost, null, 2, "l")));
        }

        [TestMethod]
        public void A_taut_alternate_of_another_kind_at_placement_names_both_strengths()
        {
            // The forced Taut defense pick refuses every point; its same-strength alternate (the Taut golem) places.
            var defense = new FakeType(Defense) { OnPlace = r => (false, "no") };
            var golem = new FakeType(Golem);
            using var seams = new Seams(Store(Type(Defense, Defense), TautRow(Defense), Type(Golem, Golem), TautRow(Golem)), defense, golem);
            using var told = new Told();

            var run = RunFor(LuredSpec(Lure(Defense, true)), honored: true, chance: 0.0);
            ThreadEncounterPass.OnRunPopulated(run);
            Assert.AreEqual("defense_taut", run.EncounterPlan.Lure.Row.Id);
            Assert.AreEqual(0, told.Lines.Count, "a Picked Lure says nothing at plan time");

            for (var i = 0; i < 10 && seams.Queued.Count > 0; i++)
                seams.Drain();

            Assert.AreEqual(1, golem.Placed.Count, "the Taut golem alternate placed");
            Assert.AreEqual("fellback", run.LureRecord.Outcome);
            Assert.AreEqual("golem_taut", run.LureRecord.Row);
            CollectionAssert.AreEqual(new[]
            {
                string.Format(ThreadEncounterLure.FellBackLineFormat,
                    ThreadEncounterLure.DisplayName(Defense) + ThreadEncounterLure.TautSuffix, ThreadEncounterLure.DisplayName(Golem) + ThreadEncounterLure.TautSuffix),
            }, told.Lines);
        }

        // ---- final fix wave: prize_rolls_paid counts every roll the Lure caused (item 3) -------------------------------

        [TestMethod]
        public void Prize_rolls_paid_sums_the_lure_slot_and_the_taut_upgraded_slots_only()
        {
            var run = RunFor(LuredSpec(Lure(Defense, true)), honored: true, max: 2);
            var lureSlot = ThreadEncounterPicker.LureSlotIndex(2);
            var tautDefense = TautRow(Defense);
            Assert.IsTrue(run.MarkLurePlanned(new ThreadEncounterLureOutcome(LureResult.Picked, tautDefense, lureSlot, "picked")));

            var at = Candidate(Point(DungeonCell(), 0, 0));
            var impl = new FakeType(Defense);
            var forced = run.NewEncounterInstance(new ThreadEncounterPick(lureSlot, tautDefense, at, 7), impl);
            var upgraded = run.NewEncounterInstance(new ThreadEncounterPick(0, tautDefense, at, 8), impl);
            var plainOtherKind = run.NewEncounterInstance(new ThreadEncounterPick(1, Type(Golem, Golem), at, 9), new FakeType(Golem));
            var plainSameKind = run.NewEncounterInstance(new ThreadEncounterPick(1, Type(Defense, Defense), at, 10), impl);
            var tautOtherKind = run.NewEncounterInstance(new ThreadEncounterPick(1, TautRow(Golem), at, 11), new FakeType(Golem));
            var adminPick = run.NewEncounterInstance(new ThreadEncounterPick(-1, tautDefense, at, 12), impl);
            run.MarkLurePlaced(forced);
            Assert.AreEqual("placed", run.LureRecord.Outcome);

            Assert.AreEqual(4, ThreadEncounterPrize.GrantRolls(forced, new[] { "a", "b" }, 2, w => true));
            Assert.AreEqual(4, run.LureRecord.PrizeRollsPaid, "the Lure slot's rolls");

            Assert.AreEqual(2, ThreadEncounterPrize.GrantRolls(upgraded, new[] { "a" }, 2, w => true));
            Assert.AreEqual(6, run.LureRecord.PrizeRollsPaid, "plus the upgraded random slot's rolls, base roll included");

            ThreadEncounterPrize.GrantRolls(plainOtherKind, new[] { "a", "b", "c" }, 1, w => true);
            ThreadEncounterPrize.GrantRolls(plainSameKind, new[] { "a", "b", "c" }, 1, w => true);
            ThreadEncounterPrize.GrantRolls(tautOtherKind, new[] { "a", "b", "c" }, 1, w => true);
            ThreadEncounterPrize.GrantRolls(adminPick, new[] { "a", "b", "c" }, 1, w => true);
            Assert.AreEqual(6, run.LureRecord.PrizeRollsPaid, "a plain slot of either kind, a Taut row of another kind, and an admin pick do not count");

            // A Taut Lure whose forced slot landed on a plain row upgraded nothing: only its own slot counts.
            var fellPlain = RunFor(LuredSpec(Lure(Defense, true)), honored: true, max: 2);
            Assert.IsTrue(fellPlain.MarkLurePlanned(new ThreadEncounterLureOutcome(LureResult.FellBack, Type(Golem, Golem), lureSlot, "fellback")));
            var fpForced = fellPlain.NewEncounterInstance(new ThreadEncounterPick(lureSlot, Type(Golem, Golem), at, 7), new FakeType(Golem));
            var fpTaut = fellPlain.NewEncounterInstance(new ThreadEncounterPick(0, tautDefense, at, 8), impl);
            ThreadEncounterPrize.GrantRolls(fpForced, new[] { "a" }, 1, w => true);
            ThreadEncounterPrize.GrantRolls(fpTaut, new[] { "a" }, 1, w => true);
            Assert.AreEqual(1, fellPlain.LureRecord.PrizeRollsPaid);

            // A plain Lure never upgrades either.
            var plain = RunFor(LuredSpec(Lure(Defense)), honored: true, max: 2);
            Assert.IsTrue(plain.MarkLurePlanned(new ThreadEncounterLureOutcome(LureResult.Picked, Type(Defense, Defense), lureSlot, "picked")));
            ThreadEncounterPrize.GrantRolls(plain.NewEncounterInstance(new ThreadEncounterPick(0, tautDefense, at, 8), impl), new[] { "a" }, 1, w => true);
            Assert.AreEqual(0, plain.LureRecord.PrizeRollsPaid);
        }

        [TestMethod]
        public void Prize_rolls_paid_through_the_pass_counts_every_upgraded_slot()
        {
            var fake = new FakeType(Defense);
            using var seams = new Seams(Store(Type(Defense, Defense), TautRow(Defense)), fake);
            using var told = new Told();

            var run = RunFor(LuredSpec(Lure(Defense, true)), honored: true, chance: 1.0, max: 2);
            ThreadEncounterPass.OnRunPopulated(run);

            var plan = run.EncounterPlan;
            Assert.AreEqual(LureResult.Picked, plan.Lure.Result);
            CollectionAssert.AreEqual(new[] { 0, 1 }, plan.UpgradedSlots.ToList(), "both random slots were upgraded");

            seams.Drain();
            Assert.AreEqual(3, run.PlacedEncounters.Count);

            foreach (var instance in run.PlacedEncounters)
                Assert.AreEqual(2, ThreadEncounterPrize.GrantRolls(instance, new[] { "a" }, 2, w => true));

            Assert.AreEqual(6, run.LureRecord.PrizeRollsPaid, "the Lure slot's 2 plus 2 for each upgraded slot");
            Assert.AreEqual(0, told.Lines.Count);
        }

        [TestMethod]
        public void The_encounter_list_shows_a_returned_lure()
        {
            var run = RunFor(LuredSpec(Lure(Gamble)), honored: false);
            var text = ThreadDungeonCommands.EncounterListText(run, new[] { Gamble });
            StringAssert.Contains(text, $"Lure: gamble:plain:{LureWcid} returned - (");
            StringAssert.Contains(text, "; prize rolls paid 0");

            Assert.IsFalse(ThreadDungeonCommands.EncounterListText(DungeonRun(new[] { Point(DungeonCell(), 0, 0) }), new[] { Gamble }).Contains("Lure:"));
        }
    }
}
