using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.ThreadDungeons;
using ACE.Server.TestYourMight;
using ACE.Server.TestYourMight.Challenges;
using ACE.Server.WorldEvents;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Position = ACE.Entity.Position;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>
    /// The Jump challenge through a fake world: a recording world whose Spawn calls the enter callback with a stand-in object at the
    /// spawned position, a scripted clock, flat ground and an always-clear probe. The layout maths is TymJumpLayoutTests'; these pin the
    /// rules (who advances, when the contest ends, who counts, what is released). JumpFallGuard is a process static: cleared in setup
    /// and cleanup.
    /// </summary>
    [TestClass]
    public class JumpChallengeTests
    {
        private const float Radius = 80f;
        private static readonly DateTime Utc = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

        [TestInitialize]
        public void Setup()
        {
            JumpFallGuard.Clear();
            ProtectedZoneRegistry.ClearForTest();
            TestYourMightManager.ResetForTest();
        }

        [TestCleanup]
        public void Cleanup()
        {
            JumpFallGuard.Clear();
            ProtectedZoneRegistry.ClearForTest();
            TestYourMightManager.ResetForTest();
        }

        /// <summary>A recording <see cref="ITymWorld"/> over the shared fake: Spawn enters a stand-in object (or not), the queue runs inline.</summary>
        private sealed class JumpWorld : ITymWorld
        {
            public enum EnterMode { Exact, Moved, Silent }

            public readonly FakeTymWorld Inner = new FakeTymWorld();
            public readonly List<(uint Wcid, Position At, WorldObject Wo)> Spawns = new List<(uint, Position, WorldObject)>();
            public Func<int, bool> RefuseSpawn = _ => false;
            public EnterMode Mode = EnterMode.Exact;
            public int QueueRuns;
            private uint nextGuid = 0x7FFF1000;

            public double Now => Inner.Now;
            public void Bind(uint contestId, Position anchor, Func<bool> isLive) => Inner.Bind(contestId, anchor, isLive);
            public bool IsOnline(uint guid) => Inner.IsOnline(guid);
            public Position LocationOf(uint guid) => Inner.LocationOf(guid);
            public StoodReport StoodOf(uint guid) => Inner.StoodOf(guid);
            public string NameOf(uint guid) => Inner.NameOf(guid);
            public void Tell(uint guid, string line) => Inner.Tell(guid, line);
            public void Local(Position at, float radius, string line) => Inner.Local(at, radius, line);
            public void Global(string line) => Inner.Global(line);
            public bool AnchorLoaded(uint contestId, Position anchor) => Inner.AnchorLoaded(contestId, anchor);
            public Landblock AnchorLandblock(Position anchor) => null;
            public IReadOnlyList<uint> PlayersNear(Position at, float radius) => Inner.PlayersNear(at, radius);
            public TymGates RosterGates() => Inner.RosterGates();
            public TymCandidate? CandidateOf(uint guid) => Inner.CandidateOf(guid);
            public void GrantCrate(uint guid, string profile, double multiplier) => Inner.GrantCrate(guid, profile, multiplier);
            public void PlayEffectFor(uint playerGuid, uint objectGuid, ACE.Entity.Enum.PlayScript script) => Inner.PlayEffectFor(playerGuid, objectGuid, script);
            public void DestroyAll(uint contestId) => Inner.DestroyAll(contestId);

            public void OnAnchorQueue(uint contestId, Action work)
            {
                QueueRuns++;
                work();
            }

            public bool Spawn(uint contestId, uint wcid, Position at, Action<WorldObject> beforeEnter, Action<WorldObject> afterEnter = null)
            {
                var index = Spawns.Count;

                if (RefuseSpawn(index))
                    return false;

                var weenie = new ACE.Entity.Models.Weenie { WeenieClassId = wcid, ClassName = "tymjumptest", WeenieType = WeenieType.Generic };
                var wo = new GenericObject(weenie, new ObjectGuid(nextGuid++));
                Spawns.Add((wcid, new Position(at), wo));

                if (Mode == EnterMode.Silent)
                    return true;

                wo.Location = Mode == EnterMode.Moved
                    ? new Position(at.Cell, at.PositionX + 0.5f, at.PositionY, at.PositionZ, 0f, 0f, 0f, 1f, at.Instance)
                    : new Position(at);

                beforeEnter?.Invoke(wo);
                afterEnter?.Invoke(wo);
                return true;
            }
        }

        private sealed class Rig
        {
            public readonly JumpWorld W = new JumpWorld();
            public readonly TymTuning T;
            public readonly TymContext Ctx;
            public readonly JumpChallenge Ch = new JumpChallenge();
            public readonly List<WorldObject> Destroyed = new List<WorldObject>();
            public readonly List<(uint Wcid, bool Exact)> Probes = new List<(uint, bool)>();
            public readonly List<(uint Wcid, float Scale)> ProbeScales = new List<(uint, float)>();
            public Func<uint, Position, bool, string> ProbeAnswer = (w, p, e) => null;
            public Func<Position, Func<float, float, float?>> Ground = a => (x, y) => a.PositionZ;
            public double Now = 1000;
            public int NextSeed;

            public Rig(int contestants = 3, float radius = Radius, string tuning = "{}", int seed = 1)
            {
                T = TymTuning.Parse(tuning, out var errors);
                Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
                Ctx = new TymContext(1, TymChallengeKind.Jump, FakeTymWorld.Anchor(), radius, T);
                NextSeed = seed;

                for (uint g = 1; g <= contestants; g++)
                {
                    W.Inner.Add(g);
                    Ctx.Admit(new[] { g });
                }

                Ch.SeedSource = () => NextSeed++;
                Ch.UtcNow = () => Utc;
                Ch.GroundFor = a => Ground(a);
                Ch.Probe = (w, p, e, s) => { Probes.Add((w, e)); ProbeScales.Add((w, s)); return ProbeAnswer(w, p, e); };
                Ch.DestroyObject = wo => Destroyed.Add(wo);
            }

            public void PlanAndStart()
            {
                Assert.IsTrue(Ch.TryPlan(W, Ctx, out var why), why);
                W.Inner.Clock = Now;
                Ch.Start(W, Ctx);
            }

            public TymTickResult Tick(double seconds = 0)
            {
                Now += seconds;
                W.Inner.Clock = Now;
                return Ch.Tick(W, Ctx, Now);
            }

            /// <summary>How many panels one summit is tiled from.</summary>
            public int PanelCount => TymJumpLayout.PanelsPerSide((float)T.Jump.PlatformHalf) * TymJumpLayout.PanelsPerSide((float)T.Jump.PlatformHalf);

            /// <summary>The panels of the summit <paramref name="back"/> before the newest one.</summary>
            public List<(uint Wcid, Position At, WorldObject Wo)> SummitPanels(int back = 0)
            {
                var all = W.Spawns.Where(x => x.Wcid == T.Jump.SummitPanelWcid).ToList();
                Assert.IsTrue(all.Count >= PanelCount * (back + 1), $"there is no summit {back} before the newest one");
                return all.Skip(all.Count - PanelCount * (back + 1)).Take(PanelCount).ToList();
            }

            /// <summary>The newest summit spawned (or one before it): landblock-local centre and top face. A panel's origin is its top face.</summary>
            public (float X, float Y, float Top) Summit(int back = 0)
            {
                var panels = SummitPanels(back);
                return (panels.Average(p => p.At.PositionX), panels.Average(p => p.At.PositionY), panels[0].At.PositionZ);
            }

            public int SummitCount
            {
                get
                {
                    var panels = W.Spawns.Count(x => x.Wcid == T.Jump.SummitPanelWcid);
                    Assert.AreEqual(0, panels % PanelCount, "summits are spawned whole");
                    return panels / PanelCount;
                }
            }

            public void PutOnSummit(uint guid)
            {
                var s = Summit();
                W.Inner.Players[guid].Location = new Position(FakeTymWorld.Cell, s.X, s.Y, s.Top, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);
            }

            /// <summary>
            /// Each guid reaches the top on its own tick, in the order given. Returns the last tick's result: when the last one to top is the
            /// last active contestant the round ends on that very tick (the next round is spawned, or the contest finishes).
            /// </summary>
            public TymTickResult TopInOrder(params uint[] guids)
            {
                var result = TymTickResult.Continue;

                for (var i = 0; i < guids.Length; i++)
                {
                    PutOnSummit(guids[i]);
                    result = Tick();

                    if (i < guids.Length - 1)
                        Assert.AreEqual(TymTickResult.Continue, result, $"guid {guids[i]} topping must not end the round while others are still climbing");
                }

                return result;
            }

            /// <summary>The newest course's pads, lowest first, as (x, y, top face). A pad's origin is its underside.</summary>
            public List<(float X, float Y, float Top)> Pads()
            {
                var platforms = new JumpConfig().Platforms;
                var rounds = SummitCount;
                var thickness = JumpCourse.PadThickness * TymJumpLayout.DifficultyFor(new JumpConfig(), JumpChallenge.ProgressionOf(T), rounds).PadScale;
                var all = W.Spawns.Where(x => x.Wcid == T.Jump.PadWcid).ToList();
                Assert.AreEqual(platforms * rounds, all.Count, "one full course per round");
                return all.Skip(all.Count - platforms).Select(p => (p.At.PositionX, p.At.PositionY, p.At.PositionZ + thickness)).ToList();
            }

            public Position OnPad(int pad, float east = 0, float up = 0)
            {
                var p = Pads()[pad];
                return new Position(FakeTymWorld.Cell, p.X + east, p.Y, p.Top + up, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);
            }

            /// <summary>The client reports standing on pad <paramref name="pad"/> of the newest course, and the run ticks.</summary>
            public TymTickResult Stand(uint guid, int pad, double seconds = 1)
            {
                Report(guid, OnPad(pad), Now + seconds);
                return Tick(seconds);
            }

            /// <summary>The player is at <paramref name="at"/> and their client said it was standing there at <paramref name="time"/>. No tick.</summary>
            public void Report(uint guid, Position at, double time)
            {
                W.Inner.Players[guid].Location = at;
                W.Inner.Players[guid].Stood = new StoodReport(at, time);
            }

            public uint[] Ranked() => Rank().Select(p => p.Guid).ToArray();

            /// <summary>The round runs out its clock.</summary>
            public TymTickResult EndRound() => Tick(T.Jump.RoundSeconds + 1);

            public IReadOnlyList<TymPlace> Rank() => Ch.Rank(Ctx, g => W.IsOnline(g));
        }

        // ---- height (owner ruling 2026-12-27) --------------------------------------------------------------------------

        [TestMethod]
        public void NobodyTopsRound1_TheOneWhoStoodHigherWins()
        {
            // the owner's example: player 1 gets up 2 minor steps, player 2 gets up 4, neither reaches the summit
            var r = new Rig(3);
            r.PlanAndStart();
            r.Stand(1, 1);
            r.Stand(2, 3);

            Assert.AreEqual(TymTickResult.Finished, r.EndRound(), "nobody topped the round, so the contest is over");
            CollectionAssert.AreEqual(new[] { 2u, 1u }, r.Ranked());
        }

        [TestMethod]
        public void TheSamePad_GoesToWhoeverStoodThereFirst()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.Stand(2, 3);
            r.Stand(1, 3);
            r.EndRound();

            CollectionAssert.AreEqual(new[] { 2u, 1u }, r.Ranked());
        }

        [TestMethod]
        public void AFallAfterwards_DoesNotTakeTheBestPadAway()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.Stand(2, 2);
            r.Stand(1, 5);

            // 1 falls: reports standing on the ground, then on pad 0 again, later than 2 got to pad 2
            r.Report(1, FakeTymWorld.At(0), r.Now + 1);
            r.Tick(1);
            r.Stand(1, 0);
            r.EndRound();

            CollectionAssert.AreEqual(new[] { 1u, 2u }, r.Ranked());
        }

        [TestMethod]
        public void TheTopOfAJumpArc_IsNotAPadStoodOn()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.Stand(1, 0);

            // 2 is in the air over pad 6 (Location), but the last position it STOOD at is still the ground
            r.W.Inner.Players[2].Stood = new StoodReport(FakeTymWorld.At(0), r.Now);
            r.W.Inner.Players[2].Location = r.OnPad(6);
            r.Tick(1);
            r.EndRound();

            CollectionAssert.AreEqual(new[] { 1u }, r.Ranked(), "the ground is no pad, and an airborne body has stood nowhere");
        }

        [TestMethod]
        public void NobodyStoodOnAnyPad_NoWinner()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.W.Inner.Players[1].Stood = new StoodReport(FakeTymWorld.At(0), r.Now);
            r.W.Inner.Players[2].Stood = new StoodReport(FakeTymWorld.At(3), r.Now);
            r.Tick(1);

            Assert.AreEqual(TymTickResult.Finished, r.EndRound());
            Assert.AreEqual(0, r.Rank().Count);
        }

        [TestMethod]
        public void AStrangerOnAPad_CountsForNothing()
        {
            var r = new Rig(2);
            r.W.Inner.Add(99);
            r.PlanAndStart();
            r.Stand(99, 5);
            r.Stand(1, 1);
            r.EndRound();

            CollectionAssert.AreEqual(new[] { 1u }, r.Ranked(), "the contestant's pad counts; the stranger's higher one does not");
        }

        [TestMethod]
        public void TwoArrivalsInsideOneTick_GoToTheEarlierReport_NotTheEarlierAdmitted()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.Tick();

            // 2 (admitted second) lands on the pad first; 1 lands later, both before the next tick
            r.Report(2, r.OnPad(3), r.Now + 0.1);
            r.Report(1, r.OnPad(3), r.Now + 0.4);
            r.Tick(0.5);
            r.EndRound();

            CollectionAssert.AreEqual(new[] { 2u, 1u }, r.Ranked());
        }

        [TestMethod]
        public void AStoodReport_MeasuresFromTheArrival_SoASlopeCannotCarryAnOldTimeAlong()
        {
            var first = StoodReport.Next(null, FakeTymWorld.At(0, 0, 4f), 10);

            // up a gentle slope: each step is within 0.3 m of the one before, the second is 0.5 m above where it began
            var second = StoodReport.Next(first, FakeTymWorld.At(0.5f, 0, 4.25f), 11);
            var third = StoodReport.Next(second, FakeTymWorld.At(1f, 0, 4.5f), 12);
            Assert.AreEqual(10, second.At, "control: still within reach of the arrival");
            Assert.AreEqual(12, third.At, "0.5 m above the arrival: a new arrival");

            Assert.AreEqual(10, StoodReport.Next(first, FakeTymWorld.At(0, 0, 4f), 20).At, "standing still keeps the first time");

            var step = StoodReport.Next(first, FakeTymWorld.At(1.5f, 1f, 4.1f), 21);
            Assert.AreEqual(10, step.At, "a small step on the same pad keeps it");
            Assert.AreEqual(96f, step.Arrival.PositionX, 1e-4f, "the arrival position is carried forward unchanged");

            Assert.AreEqual(22, StoodReport.Next(first, FakeTymWorld.At(5f, 0, 4f), 22).At, "same height but 5 m away: another surface");
        }

        [TestMethod]
        public void AStoodReport_KeepsTheArrivalTimeOnOneSurface_AndItsOwnCopyOfThePosition()
        {
            var live = FakeTymWorld.At(0, 0, 4f);
            var first = StoodReport.Next(null, live, 10);
            Assert.AreEqual(10, first.At);

            // the live object is moved in place (SyncLocation does that to Location): the report does not follow it
            live.PositionZ += 7f;
            Assert.AreEqual(46f, first.Position.PositionZ, 1e-4f);

            var again = StoodReport.Next(first, FakeTymWorld.At(0.5f, 0, 4.1f), 11);
            Assert.AreEqual(10, again.At, "still on the same surface: the arrival time stands");
            Assert.AreEqual(96.5f, again.Position.PositionX, 1e-4f, "control: the position is the new one");

            Assert.AreEqual(12, StoodReport.Next(again, FakeTymWorld.At(0.5f, 0, 6.4f), 12).At, "another height: a new arrival");
        }

        [TestMethod]
        public void TwoRounds_TheRoundTwoClimberBeatsTheRoundOneOut_AndHeightDecidesInsideRoundTwo()
        {
            var r = new Rig(3);
            r.PlanAndStart();
            r.Stand(3, 7); // 3 gets to the top pad of round 1 but never the summit
            r.TopInOrder(1, 2);
            Assert.AreEqual(TymTickResult.Continue, r.EndRound(), "round 2 follows");
            Assert.AreEqual(2, r.SummitCount);
            r.Tick();

            r.Stand(1, 1);
            r.Stand(2, 4);
            Assert.AreEqual(TymTickResult.Finished, r.EndRound(), "nobody topped round 2: a winner all the same");

            CollectionAssert.AreEqual(new[] { 2u, 1u }, r.Ranked(), "round 2's higher climber, not round 1's finish order; 3 went out in round 1");
            CollectionAssert.AreEqual(new[] { 3u }, r.Ch.Rank(r.Ctx, g => g == 3).Select(p => p.Guid).ToArray(), "3 still holds a place to pass down to");
        }

        [TestMethod]
        public void RoundTwo_AFallToTheGroundKeepsThePadReachedBeforeIt()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.TopInOrder(1, 2);
            r.Tick();
            var start = r.Summit(1);

            // on one tick: 1's last report is from pad 3 and 1 is already past the ground line
            r.W.Inner.Players[1].Stood = new StoodReport(r.OnPad(3), r.Now);
            r.W.Inner.Players[1].Location = new Position(FakeTymWorld.Cell, start.X, start.Y, start.Top - 5f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);
            r.Tick(1);
            Assert.IsTrue(r.W.Inner.Tells.Any(t => t.Guid == 1 && t.Line.Contains("out of the climb")), "control: the fall was judged on that tick");

            r.Stand(2, 1);
            r.EndRound();

            CollectionAssert.AreEqual(new[] { 1u, 2u }, r.Ranked());
        }

        [TestMethod]
        public void TheRuleLineAndResultNote_SayThatHeightCounts()
        {
            ITymChallenge ch = new JumpChallenge();
            StringAssert.Contains(ch.RuleLine, "Height counts");
            StringAssert.Contains(ch.RuleLine, "reach it to climb again");
            StringAssert.Contains(ch.ResultNote, "Height counts");
            Assert.IsTrue(("Test Your Might! " + ch.RuleLine).Length <= 255);
        }

        [TestMethod]
        public void TheLiveStoodPosition_IsTheAcceptedReportWithContact()
        {
            var tick = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Tick.cs"),
                "public bool UpdatePlayerPosition(ACE.Entity.Position newPosition, bool forceUpdate = false)");
            var commit = tick.IndexOf("Location = newPosition;", StringComparison.Ordinal);
            var stood = tick.IndexOf("StoodReport.Next(LastStood, newPosition, Time.GetUnixTime());", StringComparison.Ordinal);
            Assert.IsTrue(commit > 0, "marker: the commit");
            Assert.IsTrue(stood > commit, "recorded only once the movement checks have passed");
            StringAssert.Matches(tick, new System.Text.RegularExpressions.Regex(@"if \(!forceUpdate && LastContact\)\s*LastStood = ACE\.Server\.TestYourMight\.StoodReport\.Next\(LastStood, newPosition, Time\.GetUnixTime\(\)\);"));

            StringAssert.Contains(PooledLootSourceText.Read("Source/ACE.Server/TestYourMight/TymWorld.cs"),
                "public StoodReport StoodOf(uint guid) => PlayerManager.GetOnlinePlayer(guid)?.LastStood;");
        }

        // ---- advancing ----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void RoundAdvances_OnlyFinishers()
        {
            var r = new Rig(3);
            r.PlanAndStart();
            Assert.AreEqual(1, r.SummitCount);

            r.TopInOrder(1, 2);
            Assert.AreEqual(TymTickResult.Continue, r.EndRound(), "two reached the top, so the contest goes on");

            Assert.AreEqual(2, r.SummitCount, "round 2 spawned its own summit");
            Assert.IsTrue(r.Ctx.IsActiveContestant(1));
            Assert.IsTrue(r.Ctx.IsActiveContestant(2));
            Assert.IsFalse(r.Ctx.IsActiveContestant(3), "the one who did not top is out");

            // The one who is out cannot score in round 2, even standing on its summit; only a finisher does.
            r.PutOnSummit(3);
            r.Tick();
            Assert.AreEqual(0, r.Ch.Rank(r.Ctx, g => true).Count(p => p.Guid == 3));
            r.TopInOrder(2);
            Assert.AreEqual(TymTickResult.Continue, r.EndRound(), "round 3 follows");
            Assert.AreEqual(3, r.SummitCount);

            var places = r.Rank();
            CollectionAssert.AreEqual(new[] { 2u, 1u }, places.Select(p => p.Guid).ToArray(), "round 2's only finisher is 1st; 2nd falls back to the earlier round");
            Assert.IsFalse(places.Any(p => p.Guid == 3));
        }

        [TestMethod]
        public void RoundOne_AllContestantsMayTop_AndAnEarlyFinishEndsTheRoundWhenAllHave()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.PutOnSummit(1);
            Assert.AreEqual(TymTickResult.Continue, r.Tick());
            Assert.AreEqual(1, r.SummitCount, "one still climbing: the round runs on");

            r.PutOnSummit(2);
            Assert.AreEqual(TymTickResult.Continue, r.Tick(), "everyone topped: the next round starts without waiting out the clock");
            Assert.AreEqual(2, r.SummitCount);
        }

        [TestMethod]
        public void NoFinisherRound_EndsTheContest_NobodyPlaces()
        {
            var r = new Rig(3);
            r.PlanAndStart();

            Assert.AreEqual(TymTickResult.Finished, r.EndRound());
            Assert.AreEqual(0, r.Rank().Count);
            Assert.AreEqual(1, r.SummitCount, "no round 2 was built");
        }

        [TestMethod]
        public void NoFinisherInALaterRound_EndsWithTheRoundBefore()
        {
            var r = new Rig(3);
            r.PlanAndStart();
            r.TopInOrder(2, 1);
            Assert.AreEqual(TymTickResult.Continue, r.EndRound());

            Assert.AreEqual(TymTickResult.Finished, r.EndRound(), "nobody topped round 2");
            CollectionAssert.AreEqual(new[] { 2u, 1u }, r.Rank().Select(p => p.Guid).ToArray(), "round 1's order stands");
        }

        [TestMethod]
        public void SixthRoundComplete_Ends()
        {
            var r = new Rig(2);
            r.PlanAndStart();

            for (var round = 1; round <= 6; round++)
            {
                Assert.AreEqual(round, r.SummitCount, $"round {round} is the one being played");
                var result = r.TopInOrder(round % 2 == 0 ? new uint[] { 2, 1 } : new uint[] { 1, 2 });
                Assert.AreEqual(round == 6 ? TymTickResult.Finished : TymTickResult.Continue, result, $"when everyone has topped round {round}");
            }

            Assert.AreEqual(6, r.SummitCount, "never a seventh round");
            CollectionAssert.AreEqual(new[] { 2u, 1u }, r.Rank().Select(p => p.Guid).ToArray(), "round 6's order decides: 2 topped first");
        }

        [TestMethod]
        public void MaxRounds_IsATuningValue()
        {
            var r = new Rig(2, tuning: "{\"jump\":{\"maxRounds\":2}}");
            r.PlanAndStart();
            Assert.AreEqual(TymTickResult.Continue, r.TopInOrder(1, 2));
            Assert.AreEqual(TymTickResult.Finished, r.TopInOrder(2, 1), "the second round is the last");
            Assert.AreEqual(2, r.SummitCount);
        }

        [TestMethod]
        public void FinishOrder_IsRecordedPerRound()
        {
            var r = new Rig(3);
            r.PlanAndStart();

            r.TopInOrder(3, 1);
            r.PutOnSummit(2);
            Assert.AreEqual(TymTickResult.Continue, r.Tick(), "all three topped: round 2 begins");

            Assert.AreEqual(2, r.SummitCount);
            r.TopInOrder(2);
            Assert.AreEqual(TymTickResult.Continue, r.EndRound());
            Assert.AreEqual(3, r.SummitCount, "round 2 had a finisher, so round 3 began");

            // Round 1: 3, 1, 2. Round 2: 2 only. The last round with a finisher is 2, so 2 is 1st; its absent runner-up is round 1's first.
            CollectionAssert.AreEqual(new[] { 2u, 3u }, r.Rank().Select(p => p.Guid).ToArray());
        }

        [TestMethod]
        public void SameTickFinish_InALaterRound_GoesInAdmitOrder()
        {
            var r = new Rig(3);
            r.PlanAndStart();
            Assert.AreEqual(TymTickResult.Continue, r.TopInOrder(3, 2, 1), "round 1 finishes 3, 2, 1");

            r.PutOnSummit(3);
            r.PutOnSummit(1);
            Assert.AreEqual(TymTickResult.Continue, r.Tick(), "3 and 1 top round 2 on one tick; 2 is still climbing");
            Assert.AreEqual(TymTickResult.Continue, r.EndRound(), "round 3 begins");

            CollectionAssert.AreEqual(new[] { 1u, 3u }, r.Rank().Select(p => p.Guid).ToArray(), "round 2's same-tick finish goes 1 then 3 (admit order), not round 1's order");
        }

        [TestMethod]
        public void SameTickFinish_GoesInAdmitOrder()
        {
            var r = new Rig(3);
            r.PlanAndStart();
            r.PutOnSummit(3);
            r.PutOnSummit(2);
            r.PutOnSummit(1);

            Assert.AreEqual(TymTickResult.Continue, r.Tick(), "all three topped on one tick");
            Assert.AreEqual(TymTickResult.Finished, r.EndRound(), "nobody topped round 2");
            CollectionAssert.AreEqual(new[] { 1u, 2u }, r.Rank().Select(p => p.Guid).ToArray(), "admit order breaks a same-tick finish");
        }

        // ---- who counts ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void NonContestantOnSummit_Ignored()
        {
            var r = new Rig(2);
            r.W.Inner.Add(99);
            r.PlanAndStart();

            r.PutOnSummit(99);
            Assert.AreEqual(TymTickResult.Continue, r.Tick());
            Assert.AreEqual(TymTickResult.Finished, r.EndRound(), "a stranger on the summit is no finisher");
            Assert.AreEqual(0, r.Rank().Count);
            Assert.AreEqual(0, r.W.Inner.Tells.Count(t => t.Guid == 99), "and is told nothing");
        }

        [TestMethod]
        public void LeftOrEliminatedContestantOnSummit_Ignored()
        {
            var r = new Rig(3);
            r.PlanAndStart();
            r.Ctx.MarkLeft(1);
            r.Ctx.Eliminate(2);

            r.TopInOrder(1, 2);
            r.PutOnSummit(3);
            Assert.AreEqual(TymTickResult.Continue, r.Tick(), "3 is the only active contestant and has topped");

            Assert.AreEqual(2, r.SummitCount);
            Assert.IsTrue(r.Ctx.IsActiveContestant(3));
            Assert.AreEqual(TymTickResult.Continue, r.TopInOrder(3), "and again in round 2");
            Assert.AreEqual(3, r.SummitCount);
            CollectionAssert.AreEqual(new[] { 3u }, r.Ch.Rank(r.Ctx, g => g == 3).Select(p => p.Guid).ToArray());
            Assert.IsFalse(r.W.Inner.Tells.Any(t => t.Guid == 1 || t.Guid == 2), "neither is told they topped");
        }

        [TestMethod]
        public void SummitOnAnotherInstanceOrLandblock_IsNotTheTop()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            var s = r.Summit();

            r.W.Inner.Players[1].Location = new Position(FakeTymWorld.Cell, s.X, s.Y, s.Top, 0f, 0f, 0f, 1f, FakeTymWorld.Instance + 1);
            r.W.Inner.Players[2].Location = new Position(FakeTymWorld.Cell + 0x10000, s.X, s.Y, s.Top, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);

            Assert.AreEqual(TymTickResult.Finished, r.EndRound());
            Assert.AreEqual(0, r.Rank().Count);
        }

        [TestMethod]
        public void Offline_NoLocation_IsNotOnTheSummit()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.PutOnSummit(1);
            r.W.Inner.Players[1].Online = false;

            Assert.AreEqual(TymTickResult.Finished, r.EndRound());
        }

        // ---- plan, spawn, rounds that cannot form -------------------------------------------------------------------------

        [TestMethod]
        public void NextRoundCannotPlan_EndsAndRanksSoFar()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.TopInOrder(2);

            r.Ground = a => (x, y) => null;

            Assert.AreEqual(TymTickResult.Finished, r.TopInOrder(1), "everyone topped, but round 2 has no ground");
            Assert.AreEqual(1, r.SummitCount, "nothing half-built");
            CollectionAssert.AreEqual(new[] { 2u, 1u }, r.Rank().Select(p => p.Guid).ToArray());
        }

        [TestMethod]
        public void NextRoundObstructed_EndsAndRanksSoFar_AndRemovesNothing()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.TopInOrder(1);

            r.ProbeAnswer = (w, p, e) => "blocked";

            Assert.AreEqual(TymTickResult.Finished, r.TopInOrder(2));
            Assert.AreEqual(0, r.Destroyed.Count, "the round 1 course stays under the finishers until cleanup");
            Assert.AreEqual(2, r.Rank().Count);
        }

        [TestMethod]
        public void RoundTwoSpawnRefused_EndsWithRoundOnesResults()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            var roundOneSpawns = r.W.Spawns.Count;
            r.W.RefuseSpawn = i => i == roundOneSpawns + 3;

            Assert.AreEqual(TymTickResult.Continue, r.TopInOrder(1, 2), "round 2 is spawned (and one spawn is refused)");
            Assert.AreEqual(TymTickResult.Finished, r.Tick(), "a half course ends the contest on the next tick");
            Assert.AreEqual("Jump: round 2 could not be set up, so the contest ends with the results so far.", r.W.Inner.Locals.Last());
            CollectionAssert.AreEqual(new[] { 1u, 2u }, r.Rank().Select(p => p.Guid).ToArray());
        }

        [TestMethod]
        public void OneSummitPanelRefused_EndsTheContestOnTheNextTick()
        {
            var r = new Rig(2);
            var calls = 0;
            r.W.RefuseSpawn = _ => calls++ == new JumpConfig().Platforms + 1;
            r.PlanAndStart();

            Assert.AreEqual(new JumpConfig().Platforms + r.PanelCount - 1, r.W.Spawns.Count, "the control: one panel of the four is missing");
            Assert.AreEqual(TymTickResult.Finished, r.Tick(), "a summit with a hole in it is not played, and nobody waits for the formation deadline");
            Assert.AreEqual("Jump: the course could not be set up, so this contest is called off.", r.W.Inner.Locals.Single());
        }

        [TestMethod]
        public void SummitPanels_AreSpawnedAtTheFourQuarters_LevelWithTheTopPad()
        {
            var r = new Rig(2);
            r.PlanAndStart();

            var (x, y, top) = r.Summit();
            var quarter = (float)r.T.Jump.PlatformHalf / 2f;
            var lastPad = r.W.Spawns.Last(s => s.Wcid == r.T.Jump.PadWcid).At;
            Assert.AreEqual(lastPad.PositionZ + JumpCourse.PadThickness, top, 1e-3f);

            foreach (var (sx, sy) in new[] { (-1, -1), (-1, 1), (1, -1), (1, 1) })
                Assert.AreEqual(1, r.SummitPanels().Count(p => Math.Abs(p.At.PositionX - (x + sx * quarter)) < 1e-3f && Math.Abs(p.At.PositionY - (y + sy * quarter)) < 1e-3f
                    && Math.Abs(p.At.PositionZ - top) < 1e-3f), $"one panel in quarter {sx},{sy} of the summit");
        }

        [TestMethod]
        public void RoundOneSpawnRefused_EndsWithNothing()
        {
            var r = new Rig(2);
            r.W.RefuseSpawn = i => i == 0;
            r.PlanAndStart();

            Assert.AreEqual(TymTickResult.Finished, r.Tick());
            Assert.AreEqual("Jump: the course could not be set up, so this contest is called off.", r.W.Inner.Locals.Single());
            Assert.AreEqual(0, r.Rank().Count);
        }

        [TestMethod]
        public void OrdinaryEnds_NobodyTopsARound_AreNotReportedAsAFailedCourse()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.Tick();   // the course is formed and announced

            Assert.AreEqual(TymTickResult.Finished, r.EndRound(), "nobody topped round 1: the contest ends normally");
            Assert.AreEqual(1, r.W.Inner.Locals.Count, "only the round 1 announcement");
            Assert.IsFalse(r.W.Inner.Locals.Any(l => l.Contains("could not be set up") || l.Contains("called off")));
        }

        [TestMethod]
        public void NoNextCourseFits_IsAnOrdinaryEnd_NotReportedAsAFailedCourse()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.ProbeAnswer = (w, p, e) => "blocked";   // round 2 cannot be planned

            Assert.AreEqual(TymTickResult.Finished, r.TopInOrder(1, 2));
            Assert.IsFalse(r.W.Inner.Locals.Any(l => l.Contains("could not be set up") || l.Contains("called off")));
        }

        [TestMethod]
        public void ObjectThatLandsElsewhere_EndsTheContest()
        {
            var r = new Rig(2);
            r.W.Mode = JumpWorld.EnterMode.Moved;
            r.PlanAndStart();
            r.PutOnSummit(1);

            Assert.AreEqual(TymTickResult.Finished, r.Tick(), "a pad moved past the placement tolerance: the course did not form");
            Assert.AreEqual("Jump: the course could not be set up, so this contest is called off.", r.W.Inner.Locals.Single());
            Assert.AreEqual(0, r.Rank().Count, "nothing counted on a course that never formed");
        }

        [TestMethod]
        public void ObjectThatNeverEnters_EndsAtTheRoundDeadline_NotNever()
        {
            var r = new Rig(2);
            r.W.Mode = JumpWorld.EnterMode.Silent;
            r.PlanAndStart();
            r.PutOnSummit(1);

            Assert.AreEqual(TymTickResult.Continue, r.Tick(), "an unformed course scores nothing");
            Assert.AreEqual(TymTickResult.Finished, r.EndRound());
            Assert.AreEqual(0, r.Rank().Count);
        }

        [TestMethod]
        public void EarlierPadsAreRemoved_TheNewStartSummitStays()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            var round1 = r.W.Spawns.ToList();
            var round1Pads = round1.Where(s => s.Wcid == r.T.Jump.PadWcid).Select(s => s.Wo).ToList();
            var round1Summit = r.SummitPanels().Select(s => s.Wo).ToList();
            Assert.AreEqual(4, round1Summit.Count, "the shipped 16 m summit is four panels");

            Assert.AreEqual(TymTickResult.Continue, r.TopInOrder(1, 2));

            CollectionAssert.AreEquivalent(round1Pads, r.Destroyed, "round 1's pads go; its summit is round 2's start and stays");
            Assert.IsFalse(r.Destroyed.Intersect(round1Summit).Any());
            Assert.AreEqual(1, r.W.QueueRuns, "removed on the anchor queue");

            var round2Summit = r.SummitPanels().Select(s => s.Wo).ToList();
            var round2Pads = r.W.Spawns.Skip(round1.Count).Where(s => s.Wcid == r.T.Jump.PadWcid).Select(s => s.Wo).ToList();
            r.Destroyed.Clear();

            r.TopInOrder(1);
            Assert.AreEqual(TymTickResult.Continue, r.EndRound());

            CollectionAssert.AreEquivalent(round2Pads.Concat(round1Summit).ToList(), r.Destroyed, "round 2's pads and every panel of round 1's summit go; round 2's summit is the new start");
            Assert.IsFalse(r.Destroyed.Intersect(round2Summit).Any());
        }

        // ---- the 60 s clock, early advance, ground falls, the difficulty ramp (owner playtest 2026-12-10) -----------------------

        private static void PutOnGround(Rig r, uint guid)
        {
            var anchor = FakeTymWorld.Anchor();
            r.W.Inner.Players[guid].Location = new Position(FakeTymWorld.Cell, anchor.PositionX, anchor.PositionY, anchor.PositionZ, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);
        }

        /// <summary>Puts a contestant over the summit the current round climbs from, <paramref name="dz"/> from its top face (the second newest summit).</summary>
        private static void PutOverStartSummit(Rig r, uint guid, float dz)
        {
            var s = r.Summit(1);
            r.W.Inner.Players[guid].Location = new Position(FakeTymWorld.Cell, s.X, s.Y, s.Top + dz, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);
        }

        [TestMethod]
        public void RoundClock_IsSixtySeconds()
        {
            Assert.AreEqual(60.0, TymTuning.Defaults.Jump.RoundSeconds, "the code default");
            Assert.AreEqual(60.0, new Rig(2).T.Jump.RoundSeconds);

            var r = new Rig(2);
            r.PlanAndStart();
            Assert.AreEqual(TymTickResult.Continue, r.Tick(59), "59 s in, the round is still on");
            Assert.AreEqual(TymTickResult.Finished, r.Tick(1.5), "past 60 s with nobody on top ends it");
        }

        [TestMethod]
        public void EarlyAdvance_FiveFinishers_NextRoundStartsTheMomentTheFifthIsOnTheSummit_NotBefore()
        {
            var r = new Rig(5);
            r.PlanAndStart();
            var startedAt = r.Now;

            Assert.AreEqual(TymTickResult.Continue, r.TopInOrder(1, 2, 3, 4, 5), "the fifth topping round 1 starts round 2 on that very tick");
            Assert.AreEqual(2, r.SummitCount);
            Assert.AreEqual(startedAt, r.Now, "no clock was spent waiting");

            for (uint g = 1; g <= 5; g++)
                Assert.IsTrue(r.Ctx.IsActiveContestant(g));

            Assert.AreEqual(TymTickResult.Continue, r.TopInOrder(3, 1, 5, 2), "four of the five are on the summit of round 2");
            Assert.AreEqual(2, r.SummitCount, "round 3 waits for the fifth");

            r.PutOnSummit(4);
            Assert.AreEqual(TymTickResult.Continue, r.Tick());
            Assert.AreEqual(3, r.SummitCount, "the fifth arrived: round 3 begins at once");
            Assert.AreEqual(startedAt, r.Now, "still no clock spent");
        }

        [TestMethod]
        public void EarlyAdvance_WaitsOnlyForThePlayersStillInTheRound()
        {
            var r = new Rig(5);
            r.PlanAndStart();
            r.TopInOrder(1, 2, 3);
            Assert.AreEqual(TymTickResult.Continue, r.EndRound(), "3 of 5 topped; the clock ended round 1");

            Assert.AreEqual(2, r.SummitCount);
            Assert.IsFalse(r.Ctx.IsActiveContestant(4));
            Assert.IsFalse(r.Ctx.IsActiveContestant(5));

            // Round 2's participants are the three finishers; one of them leaves, so round 3 waits for the remaining two only.
            r.Ctx.MarkLeft(2);
            var before = r.Now;
            Assert.AreEqual(TymTickResult.Continue, r.TopInOrder(1, 3));
            Assert.AreEqual(3, r.SummitCount, "round 3 began when the two remaining participants were up, before any deadline");
            Assert.AreEqual(before, r.Now);
        }

        [TestMethod]
        public void GroundFall_InRoundTwo_PutsThemOutAtOnce_AndTheRoundEndsWhenTheRestAreSettled()
        {
            var r = new Rig(3);
            r.PlanAndStart();
            r.TopInOrder(1, 2, 3);
            Assert.AreEqual(2, r.SummitCount);

            PutOnGround(r, 1);
            Assert.AreEqual(TymTickResult.Continue, r.Tick(), "one fell; two are still climbing, so the round runs on");
            Assert.AreEqual(2, r.SummitCount);
            Assert.IsTrue(r.W.Inner.Tells.Any(t => t.Guid == 1 && t.Line.Contains("fell to the ground")), "and the one who fell is told");
            Assert.AreEqual(1, r.W.Inner.Tells.Count(t => t.Guid == 1 && t.Line.Contains("fell to the ground")));
            r.Tick();
            Assert.AreEqual(1, r.W.Inner.Tells.Count(t => t.Guid == 1 && t.Line.Contains("fell to the ground")), "told once");

            r.PutOnSummit(2);
            Assert.AreEqual(TymTickResult.Continue, r.Tick());
            Assert.AreEqual(2, r.SummitCount, "3 is still climbing");

            var before = r.Now;
            r.PutOnSummit(3);
            Assert.AreEqual(TymTickResult.Continue, r.Tick());
            Assert.AreEqual(3, r.SummitCount, "everyone left is topped or fallen: round 3 starts without the clock");
            Assert.AreEqual(before, r.Now);
            Assert.IsFalse(r.Ctx.IsActiveContestant(1), "the faller is out of the contest");
            Assert.IsTrue(r.Ctx.IsActiveContestant(2));
            Assert.IsTrue(r.Ctx.IsActiveContestant(3));
        }

        [TestMethod]
        public void GroundFall_ATopperAndFallers_EndTheRoundAtOnce_AndTheTopperAdvancesAlone()
        {
            var r = new Rig(3);
            r.PlanAndStart();
            r.TopInOrder(1, 2, 3);

            r.PutOnSummit(2);
            PutOnGround(r, 1);
            PutOnGround(r, 3);

            Assert.AreEqual(TymTickResult.Continue, r.Tick(), "2 topped, 1 and 3 fell: nobody left to wait for");
            Assert.AreEqual(3, r.SummitCount);
            Assert.IsFalse(r.Ctx.IsActiveContestant(1));
            Assert.IsFalse(r.Ctx.IsActiveContestant(3));
            Assert.IsTrue(r.Ctx.IsActiveContestant(2));
        }

        [TestMethod]
        public void GroundFall_OfTheLastContender_EndsTheContestImmediately()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.TopInOrder(1, 2);
            var before = r.Now;

            PutOnGround(r, 1);
            Assert.AreEqual(TymTickResult.Continue, r.Tick(), "2 can still finish");
            PutOnGround(r, 2);
            Assert.AreEqual(TymTickResult.Finished, r.Tick(), "nobody can finish: the contest ends on this tick, not at the deadline");
            Assert.AreEqual(before, r.Now, "no clock was spent");
            Assert.AreEqual(2, r.SummitCount, "no round 3");
            Assert.IsFalse(r.W.Inner.Locals.Any(l => l.Contains("could not be set up") || l.Contains("called off")), "an ordinary end");
            CollectionAssert.AreEqual(new[] { 1u, 2u }, r.Rank().Select(p => p.Guid).ToArray(), "round 1's order stands");
        }

        [TestMethod]
        public void GroundFall_InRoundOne_IsRecoverable_AndNeverEndsTheRound()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            PutOnGround(r, 1);
            PutOnGround(r, 2);

            for (var i = 0; i < 5; i++)
                Assert.AreEqual(TymTickResult.Continue, r.Tick(), "on the ground in round 1 is where everyone starts");

            Assert.IsTrue(r.Ctx.IsActiveContestant(1) && r.Ctx.IsActiveContestant(2));
            Assert.AreEqual(1, r.SummitCount);
            Assert.IsFalse(r.W.Inner.Tells.Any(t => t.Line.Contains("fell to the ground")));

            r.TopInOrder(1, 2);
            Assert.AreEqual(2, r.SummitCount, "and they can still climb it");
        }

        [TestMethod]
        public void GroundFall_Boundary_IsTwoMetresBelowTheStartSummitTop_AndHeightAloneDecides()
        {
            var r = new Rig(3);
            r.PlanAndStart();
            r.TopInOrder(1, 2, 3);

            PutOverStartSummit(r, 1, -2.0f);
            PutOverStartSummit(r, 2, 3.0f);
            PutOverStartSummit(r, 3, -2.01f);
            Assert.AreEqual(TymTickResult.Continue, r.Tick());

            Assert.IsFalse(r.W.Inner.Tells.Any(t => t.Guid == 1 && t.Line.Contains("fell")), "exactly 2 m under the top face is not yet on the ground");
            Assert.IsFalse(r.W.Inner.Tells.Any(t => t.Guid == 2 && t.Line.Contains("fell")), "in the air above the summit is not a fall");
            Assert.IsTrue(r.W.Inner.Tells.Any(t => t.Guid == 3 && t.Line.Contains("fell")), "past 2 m under it is");
        }

        [TestMethod]
        public void GroundFall_ARoundTwoParticipantWhoAlreadyTopped_IsNotPutOutByThatRound_ButIsJudgedInTheNext()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.TopInOrder(1, 2);

            r.PutOnSummit(1);
            Assert.AreEqual(TymTickResult.Continue, r.Tick());
            PutOnGround(r, 1);   // topped, then dropped (a recall, a fall off the summit): the round already counted the finish
            Assert.AreEqual(TymTickResult.Continue, r.Tick());
            Assert.IsFalse(r.W.Inner.Tells.Any(t => t.Guid == 1 && t.Line.Contains("fell to the ground")), "a finisher is never put out by the round it finished");

            r.PutOnSummit(2);
            Assert.AreEqual(TymTickResult.Continue, r.Tick());
            Assert.AreEqual(2, r.SummitCount, "1 is no longer on the summit, so the round is not settled and runs on");

            Assert.AreEqual(TymTickResult.Continue, r.EndRound(), "the clock ends it; both finished, so both go on");
            Assert.AreEqual(3, r.SummitCount);
            Assert.IsTrue(r.Ctx.IsActiveContestant(1) && r.Ctx.IsActiveContestant(2));

            r.Tick();
            Assert.IsTrue(r.W.Inner.Tells.Any(t => t.Guid == 1 && t.Line.Contains("fell to the ground in round 3")), "on the ground when round 3 forms, 1 is out of that round");
        }

        [TestMethod]
        public void EarlyAdvance_NeedsEveryFinisherOnTheSummitNow_ANoLongerOnItIsNotSettled_ButStillRanks()
        {
            var r = new Rig(3);
            r.PlanAndStart();

            r.PutOnSummit(1);
            r.PutOnSummit(2);
            Assert.AreEqual(TymTickResult.Continue, r.Tick());
            PutOnGround(r, 1);   // 1 finished, then left the summit before 3 arrived
            r.PutOnSummit(3);
            Assert.AreEqual(TymTickResult.Continue, r.Tick(), "3 topped, but 1 is not on the summit now");
            Assert.AreEqual(1, r.SummitCount, "the round is not over");

            var before = r.Now;
            r.PutOnSummit(1);
            Assert.AreEqual(TymTickResult.Continue, r.Tick());
            Assert.AreEqual(2, r.SummitCount, "1 is back on the summit and all three are on it: round 2 begins at once");
            Assert.AreEqual(before, r.Now);

            // The finish itself is what ranks: 1 stays in round 1's order whatever it did in between.
            CollectionAssert.AreEqual(new[] { 1u, 2u }, r.Rank().Select(p => p.Guid).ToArray());
        }

        [TestMethod]
        public void EarlyAdvance_AFinisherWhoLeftTheSummit_StillAdvancesWhenTheClockEndsTheRound()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.TopInOrder(1);
            PutOnGround(r, 1);
            r.PutOnSummit(2);
            Assert.AreEqual(TymTickResult.Continue, r.Tick());
            Assert.AreEqual(1, r.SummitCount);

            Assert.AreEqual(TymTickResult.Continue, r.EndRound());
            Assert.AreEqual(2, r.SummitCount, "both finished round 1, so both are round 2 participants");
        }

        [TestMethod]
        public void RoundTwoThatCannotBePlanned_EndsTheContest_AndSaysWhyInTheLog()
        {
            var r = new Rig(2);
            var logged = new List<string>();
            r.Ch.PlanFailureLog = logged.Add;
            r.T.Jump.PlatformHalf = 3;   // a hand-built tuning past the loader's refusal: no room for round 2's course over a 6 m summit
            r.PlanAndStart();

            Assert.AreEqual(TymTickResult.Finished, r.TopInOrder(1, 2), "round 2 cannot be planned, so the contest ends after round 1");
            Assert.AreEqual(1, r.SummitCount);
            Assert.AreEqual(1, logged.Count, "and the operator is told once");
            StringAssert.Contains(logged[0], "jump round 2 could not be planned");
            StringAssert.Contains(logged[0], "no jump round fits");
            CollectionAssert.AreEqual(new[] { 1u, 2u }, r.Rank().Select(p => p.Guid).ToArray());
        }

        [TestMethod]
        public void OrdinaryEnds_DoNotLogAPlanFailure()
        {
            var r = new Rig(2, tuning: "{\"jump\":{\"maxRounds\":1}}");
            var logged = new List<string>();
            r.Ch.PlanFailureLog = logged.Add;
            r.PlanAndStart();

            Assert.AreEqual(TymTickResult.Finished, r.TopInOrder(1, 2), "the last round");
            Assert.AreEqual(0, logged.Count);
        }

        [TestMethod]
        public void RoundTwoAnnouncement_SaysAGroundFallIsOut_RoundOneDoesNot()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            r.Tick();
            var one = r.W.Inner.Locals.Single(l => l.StartsWith("Jump round 1"));
            Assert.IsFalse(one.Contains("ground"));
            StringAssert.Contains(one, "within 60 seconds");

            r.TopInOrder(1, 2);
            r.Tick();
            StringAssert.Contains(r.W.Inner.Locals.Single(l => l.StartsWith("Jump round 2")), "Fall to the ground and you are out.");
            StringAssert.Contains(r.Ch.RuleLine, "ground");
            StringAssert.Contains(r.Ch.RuleLine, "smaller");
        }

        [TestMethod]
        public void PadsAndSummit_SpawnAndProbeAtTheirRoundsScale()
        {
            Rig run = null;

            for (var seed = 1; seed <= 40 && run == null; seed++)
            {
                var r = new Rig(1, radius: 90f, seed: seed * 29);
                r.PlanAndStart();

                for (var round = 1; round <= 6; round++)
                {
                    r.PutOnSummit(1);

                    if (r.Tick() == TymTickResult.Finished)
                        break;
                }

                if (r.SummitCount == 6)
                    run = r;
            }

            Assert.IsNotNull(run, "the control: some seed plans all six rounds");
            var perRound = new JumpConfig().Platforms + run.PanelCount;
            var panelScale = TymJumpLayout.PanelScale((float)run.T.Jump.PlatformHalf);
            var progression = JumpChallenge.ProgressionOf(run.T);
            var expectedScales = new List<float>();

            for (var round = 1; round <= 6; round++)
            {
                var scale = TymJumpLayout.DifficultyFor(new JumpConfig(), progression, round).PadScale;
                expectedScales.Add(scale);

                var spawns = run.W.Spawns.Skip((round - 1) * perRound).Take(perRound).ToList();
                var pads = spawns.Where(s => s.Wcid == run.T.Jump.PadWcid).ToList();
                var summit = spawns.Where(s => s.Wcid == run.T.Jump.SummitPanelWcid).ToList();
                Assert.AreEqual(run.PanelCount, summit.Count);
                Assert.AreEqual(new JumpConfig().Platforms, pads.Count);
                Assert.IsTrue(pads.All(p => p.Wo.ObjScale == scale), $"round {round}: every pad spawns at scale {scale}");
                Assert.IsTrue(summit.All(p => p.Wo.ObjScale == panelScale), $"round {round}: every summit panel spawns at the panel scale {panelScale}");

                var probes = run.ProbeScales.Skip((round - 1) * perRound).Take(perRound).ToList();
                Assert.IsTrue(probes.Where(p => p.Wcid == run.T.Jump.PadWcid).All(p => p.Scale == scale), $"round {round}: the pads are probed at the scale they spawn at");
                Assert.IsTrue(probes.Where(p => p.Wcid == run.T.Jump.SummitPanelWcid).All(p => p.Scale == panelScale), $"round {round}: the summit panels are probed at their spawn scale");
                Assert.AreEqual(run.PanelCount, probes.Count(p => p.Wcid == run.T.Jump.SummitPanelWcid), $"round {round}: every panel is probed");
            }

            for (var i = 1; i < expectedScales.Count; i++)
                Assert.IsTrue(expectedScales[i] <= expectedScales[i - 1], "the pads never grow");

            Assert.IsTrue(expectedScales[0] > expectedScales[4], "and they do shrink");
        }

        // ---- layout bounds ------------------------------------------------------------------------------------------------

        [TestMethod]
        public void EveryObjectOfEveryRound_StaysOnTheAnchorBlock_InsideTheLeaveLimit_AndTheZoneHeight()
        {
            const float tight = 40f;
            var multiRound = 0;

            for (var seed = 1; seed <= 40; seed++)
            {
                var r = new Rig(1, radius: tight, seed: seed * 101);
                var limit = TymRun.ZoneRadius(TymChallengeKind.Jump, tight, r.T);
                var above = TymRun.ZoneAbove(TymChallengeKind.Jump, r.T);
                var anchor = FakeTymWorld.Anchor();

                if (!r.Ch.TryPlan(r.W, r.Ctx, out _))
                    continue;

                r.W.Inner.Clock = r.Now;
                r.Ch.Start(r.W, r.Ctx);

                for (var round = 1; round <= r.T.Jump.MaxRounds; round++)
                {
                    r.PutOnSummit(1);

                    if (r.Tick() == TymTickResult.Finished)
                        break;
                }

                if (r.SummitCount >= 2)
                    multiRound++;

                foreach (var (wcid, at, _) in r.W.Spawns)
                {
                    var half = wcid == r.T.Jump.SummitPanelWcid ? (float)r.T.Jump.PlatformHalf / TymJumpLayout.PanelsPerSide((float)r.T.Jump.PlatformHalf) : JumpCourse.PadHalf;
                    Assert.AreEqual(anchor.LandblockId.Landblock, at.LandblockId.Landblock, $"seed {seed}: an object off the anchor landblock");
                    Assert.AreEqual(anchor.Instance, at.Instance);

                    foreach (var (dx, dy) in new[] { (-half, -half), (half, -half), (-half, half), (half, half) })
                    {
                        var d = Math.Sqrt(Math.Pow(at.PositionX + dx - anchor.PositionX, 2) + Math.Pow(at.PositionY + dy - anchor.PositionY, 2));
                        Assert.IsTrue(d <= limit, $"seed {seed}: a corner is {d:F1} m from the anchor, past the leave limit {limit:F1}");
                    }

                    var topFace = at.PositionZ + (wcid == r.T.Jump.SummitPanelWcid ? 0f : JumpCourse.PadThickness);
                    Assert.IsTrue(topFace - anchor.PositionZ <= above, $"seed {seed}: height {topFace - anchor.PositionZ:F1} m is past the zone's {above:F1} m");
                }
            }

            Assert.IsTrue(multiRound > 0, "the control: some runs reached a second round, so the bound was exercised across rounds");
        }

        [TestMethod]
        public void SixRounds_NeverExceedTheProtectedZoneHeight()
        {
            var tallest = 0f;

            for (var seed = 1; seed <= 25; seed++)
            {
                var r = new Rig(1, seed: seed * 37);
                r.PlanAndStart();

                for (var round = 1; round <= 6; round++)
                {
                    r.PutOnSummit(1);

                    if (r.Tick() == TymTickResult.Finished)
                        break;
                }

                var anchorZ = FakeTymWorld.Anchor().PositionZ;
                var above = TymRun.ZoneAbove(TymChallengeKind.Jump, r.T);

                foreach (var (wcid, at, _) in r.W.Spawns)
                {
                    var top = at.PositionZ + (wcid == r.T.Jump.SummitPanelWcid ? 0f : JumpCourse.PadThickness) - anchorZ;
                    tallest = Math.Max(tallest, top);
                    Assert.IsTrue(top <= above, $"seed {seed}: {top:F1} m above the anchor, zone reaches {above:F1} m");
                }
            }

            Assert.IsTrue(tallest > 30f, $"the control: several rounds climb well past one round's height (tallest {tallest:F1} m)");
        }

        [TestMethod]
        public void WithinZoneHeight_RefusesAboveAndBelowTheCylinder()
        {
            var t = TymTuning.Parse("{}", out _);

            var round = TymJumpLayout.Plan(new JumpConfig(), JumpChallenge.ProgressionOf(t), 1, 5, 16, new Vector3(96f, 96f, 42f), null, 9f, 1f, (x, y) => 42f, (x, y) => true, out _);
            Assert.IsNotNull(round);
            Assert.IsTrue(JumpChallenge.WithinZoneHeight(round, 42f, t), "control");

            var above = TymRun.ZoneAbove(TymChallengeKind.Jump, t);
            Assert.IsFalse(JumpChallenge.WithinZoneHeight(round, round.Summit.Top - above - 0.5f, t), "the summit would be above the cylinder");
            Assert.IsFalse(JumpChallenge.WithinZoneHeight(round, 42f + (float)t.ZoneExtraRadius + 20f, t), "the first pad would be below the cylinder");
        }

        [TestMethod]
        public void IsOnSummit_AboveBound()
        {
            var s = new Summit(100f, 100f, 50f, 48.8f, 3f);
            const float margin = JumpEncounterType.TopPadXyMargin, below = JumpEncounterType.TopPadBelow, above = JumpEncounterType.TopPadAbove;

            Assert.IsTrue(TymJumpLayout.IsOnSummit(s, margin, below, above, 100, 100, 50f + above), "standing at the above bound counts");
            Assert.IsFalse(TymJumpLayout.IsOnSummit(s, margin, below, above, 100, 100, 50f + above + 0.01f), "past the above bound is not on the summit");
            Assert.IsFalse(TymJumpLayout.IsOnSummit(s, margin, below, above, 100, 100, 50f - below - 0.01f));
        }

        // ---- review fixes: fall time, summit edge, formation window, zone height ----------------------------------------------

        [TestMethod]
        public void FallGraceSeconds_OutlastsTheFall_NeverLessThanTheFixedGrace()
        {
            Assert.AreEqual(JumpFallGuard.GraceSeconds, JumpChallenge.FallGraceSeconds(0), 1e-9);
            Assert.AreEqual(JumpFallGuard.GraceSeconds, JumpChallenge.FallGraceSeconds(-3), 1e-9);
            Assert.AreEqual(Math.Sqrt(2 * 144.0 / 9.8) + 5.0, JumpChallenge.FallGraceSeconds(144), 1e-6);
            Assert.IsTrue(JumpChallenge.FallGraceSeconds(144) > Math.Sqrt(2 * 144.0 / 9.8) + 4.9, "a 144 m summit: the fall alone is over 5.4 s");
        }

        [TestMethod]
        public void FallGuard_CloseWithGrace_KeepsTheZoneForThatLong()
        {
            var zone = JumpFallGuard.Open(FakeTymWorld.Instance, 1000, 1000, 20f, Utc);

            JumpFallGuard.Close(zone, Utc, 12.0);
            Assert.IsTrue(JumpFallGuard.IsExempt(FakeTymWorld.Instance, 1000, 1000, Utc.AddSeconds(11)));
            Assert.IsFalse(JumpFallGuard.IsExempt(FakeTymWorld.Instance, 1000, 1000, Utc.AddSeconds(13)));

            JumpFallGuard.Close(zone, Utc, 12.0);
            Assert.IsTrue(JumpFallGuard.IsExempt(FakeTymWorld.Instance, 1000, 1000, Utc.AddSeconds(11)), "closing again with the same grace changes nothing");
        }

        [TestMethod]
        public void Cleanup_AfterADeepContest_KeepsTheFallZoneOpenForTheWholeFall()
        {
            Rig deep = null;
            var height = 0f;

            for (var seed = 1; seed <= 80 && height < 85f; seed++)
            {
                var r = new Rig(1, radius: 90f, seed: seed * 53);
                r.PlanAndStart();

                for (var round = 1; round <= r.T.Jump.MaxRounds; round++)
                {
                    r.PutOnSummit(1);

                    if (r.Tick() == TymTickResult.Finished)
                        break;
                }

                var h = r.W.Spawns.Max(x => x.At.PositionZ) - FakeTymWorld.Anchor().PositionZ;

                if (h >= 85f)
                {
                    deep = r;
                    height = h;
                }
                else
                {
                    r.Ch.Cleanup(r.W, r.Ctx);
                    JumpFallGuard.Clear();
                }
            }

            Assert.IsNotNull(deep, "the control: some six-round run climbs at least 85 m");
            var summitTop = deep.W.Spawns.Where(x => x.Wcid == deep.T.Jump.SummitPanelWcid).Max(x => x.At.PositionZ) - FakeTymWorld.Anchor().PositionZ;
            var fall = Math.Sqrt(2.0 * summitTop / 9.8);
            Assert.IsTrue(fall + 1 > JumpFallGuard.GraceSeconds, $"the control: the fixed 5 s grace would not cover a fall from {summitTop:F0} m ({fall:F1} s)");

            var anchor = FakeTymWorld.Anchor();
            var gx = OutdoorSiteGeometry.ToGlobalX(0x016C, anchor.PositionX);
            var gy = OutdoorSiteGeometry.ToGlobalY(0x016C, anchor.PositionY);

            deep.Ch.Cleanup(deep.W, deep.Ctx);

            Assert.IsTrue(JumpFallGuard.IsExempt(FakeTymWorld.Instance, gx, gy, Utc.AddSeconds(fall + 1)), "still waived when the finishers land after the summit is gone");
            Assert.IsFalse(JumpFallGuard.IsExempt(FakeTymWorld.Instance, gx, gy, Utc.AddSeconds(fall + JumpFallGuard.GraceSeconds + 1.5)), "and gone well after");
        }

        private void PutAt(Rig r, uint guid, float dx, float dy, float dz)
        {
            var s = r.Summit();
            r.W.Inner.Players[guid].Location = new Position(FakeTymWorld.Cell, s.X + dx, s.Y + dy, s.Top + dz, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);
        }

        [TestMethod]
        public void SummitEdge_JustOutside_IsNotTheTop_JustInside_Is()
        {
            var half = (float)TymTuning.Defaults.Jump.PlatformHalf;

            // 0.3 m past the edge: inside the old 0.6 m top-pad band, which must not count for the summit.
            var outside = new Rig(1);
            outside.PlanAndStart();
            PutAt(outside, 1, half + 0.3f, 0f, 0f);
            Assert.AreEqual(TymTickResult.Continue, outside.Tick());
            Assert.AreEqual(TymTickResult.Finished, outside.EndRound(), "nobody topped");
            Assert.AreEqual(0, outside.Rank().Count);

            var inside = new Rig(1);
            inside.PlanAndStart();
            PutAt(inside, 1, half - 0.1f, half - 0.1f, 0f);
            Assert.AreEqual(TymTickResult.Continue, inside.Tick(), "the control: a corner inside the edge is the top and advances the round");
            Assert.AreEqual(2, inside.SummitCount);
        }

        [TestMethod]
        public void AboveTheHeightBand_IsNotTheTop_WithinIt_Is()
        {
            var high = new Rig(1);
            high.PlanAndStart();
            PutAt(high, 1, 0f, 0f, JumpEncounterType.TopPadAbove + 0.1f);
            Assert.AreEqual(TymTickResult.Continue, high.Tick());
            Assert.AreEqual(TymTickResult.Finished, high.EndRound(), "well above the summit is a jump, not a finish");

            var within = new Rig(1);
            within.PlanAndStart();
            PutAt(within, 1, 0f, 0f, JumpEncounterType.TopPadAbove - 0.1f);
            Assert.AreEqual(TymTickResult.Continue, within.Tick());
            Assert.AreEqual(2, within.SummitCount, "the control: just inside the band is the top");

            var low = new Rig(1);
            low.PlanAndStart();
            PutAt(low, 1, 0f, 0f, -(JumpEncounterType.TopPadBelow + 0.1f));
            Assert.AreEqual(TymTickResult.Continue, low.Tick());
            Assert.AreEqual(TymTickResult.Finished, low.EndRound(), "below the slab is not on it");
        }

        [TestMethod]
        public void PlatformGap_AtOrInsideTheTopPadMargin_IsRefused_BothByTuningAndByPlan()
        {
            var t = TymTuning.Parse("{\"jump\":{\"platformGap\":0.6}}", out var errors);
            Assert.AreEqual(1, errors.Count, string.Join("; ", errors));
            StringAssert.Contains(errors[0], "jump.platformGap");
            Assert.AreEqual(1.0, t.Jump.PlatformGap, "a refused value keeps the default");

            TymTuning.Parse("{\"jump\":{\"platformGap\":0.61}}", out errors);
            Assert.AreEqual(0, errors.Count, "just above the margin is fine");

            var r = new Rig(2);
            r.T.Jump.PlatformGap = JumpEncounterType.TopPadXyMargin;
            Assert.IsFalse(r.Ch.TryPlan(r.W, r.Ctx, out var why), "a tuning object that bypassed the loader is still refused at plan time");
            StringAssert.Contains(why, "platformGap");
            Assert.AreEqual(0, r.Probes.Count, "refused before any probe");
        }

        [TestMethod]
        public void RoundFormSeconds_IsATuningKey_WithAPositiveRange()
        {
            Assert.AreEqual(10.0, TymTuning.Defaults.Jump.RoundFormSeconds);
            Assert.AreEqual(12.5, TymTuning.Parse("{\"jump\":{\"roundFormSeconds\":12.5}}", out var ok).Jump.RoundFormSeconds);
            Assert.AreEqual(0, ok.Count);

            var t = TymTuning.Parse("{\"jump\":{\"roundFormSeconds\":0}}", out var bad);
            Assert.AreEqual(1, bad.Count);
            Assert.AreEqual(10.0, t.Jump.RoundFormSeconds);
        }

        [TestMethod]
        public void RoundNeverForms_EndsWithinTheFormWindow_AndIsNeverAnnounced()
        {
            var r = new Rig(2);
            r.W.Mode = JumpWorld.EnterMode.Silent;
            r.PlanAndStart();

            Assert.AreEqual(TymTickResult.Continue, r.Tick(r.T.Jump.RoundFormSeconds - 0.1), "still inside the window");
            Assert.AreEqual(TymTickResult.Finished, r.Tick(0.2), "past it: the round is not coming");
            Assert.IsFalse(r.W.Inner.Locals.Any(l => l.Contains("climb")), "nobody was told to climb a course that does not exist");
            Assert.AreEqual("Jump: the course could not be set up, so this contest is called off.", r.W.Inner.Locals.Single(), "but they are told it is off");
            Assert.AreEqual(0, r.Rank().Count);
        }

        [TestMethod]
        public void LaterRoundNeverForms_EndsWithTheResultsSoFar()
        {
            var r = new Rig(2, tuning: "{\"jump\":{\"roundFormSeconds\":3}}");
            r.PlanAndStart();
            r.TopInOrder(1);
            r.W.Mode = JumpWorld.EnterMode.Silent;
            Assert.AreEqual(TymTickResult.Continue, r.TopInOrder(2), "round 2 is spawned but never enters");
            var announced = r.W.Inner.Locals.Count;

            Assert.AreEqual(TymTickResult.Continue, r.Tick(2.9));
            Assert.AreEqual(TymTickResult.Finished, r.Tick(0.2), "the tuned 3 s window, not the default");
            Assert.AreEqual(announced + 1, r.W.Inner.Locals.Count, "round 2 was never announced; the one new line says the contest ends");
            Assert.IsFalse(r.W.Inner.Locals.Any(l => l.StartsWith("Jump round 2")), "round 2 was never announced");
            Assert.AreEqual("Jump: round 2 could not be set up, so the contest ends with the results so far.", r.W.Inner.Locals.Last());
            CollectionAssert.AreEqual(new[] { 1u, 2u }, r.Rank().Select(p => p.Guid).ToArray());
        }

        [TestMethod]
        public void RoundIsAnnouncedOnce_OnlyWhenFormed()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            Assert.AreEqual(0, r.W.Inner.Locals.Count, "nothing is said before the first tick confirms the course");

            r.Tick();
            r.Tick();
            Assert.AreEqual(1, r.W.Inner.Locals.Count(l => l.Contains("round 1")), "once");
        }

        [TestMethod]
        public void ZoneHeight_GuardRefusesRoundsThatWouldPassTheZone()
        {
            const float zoneAbove = 50f;
            var tallestLimited = 0f;
            var tallestOpen = 0f;
            var anchorZ = FakeTymWorld.Anchor().PositionZ;

            for (var seed = 1; seed <= 25; seed++)
            {
                foreach (var limited in new[] { true, false })
                {
                    var r = new Rig(1, radius: 90f, seed: seed * 37);

                    if (limited)
                        r.Ch.ZoneAboveFor = t => zoneAbove;

                    r.PlanAndStart();

                    for (var round = 1; round <= 6; round++)
                    {
                        r.PutOnSummit(1);

                        if (r.Tick() == TymTickResult.Finished)
                            break;
                    }

                    var top = r.W.Spawns.Max(x => x.At.PositionZ + (x.Wcid == r.T.Jump.SummitPanelWcid ? 0f : JumpCourse.PadThickness)) - anchorZ;

                    if (limited)
                        tallestLimited = Math.Max(tallestLimited, top);
                    else
                        tallestOpen = Math.Max(tallestOpen, top);
                }
            }

            Assert.IsTrue(tallestOpen > zoneAbove + 10f, $"the control: unrestricted runs climb past {zoneAbove} m (tallest {tallestOpen:F1} m)");
            Assert.IsTrue(tallestLimited <= zoneAbove, $"a {zoneAbove} m zone: nothing planned above it (tallest {tallestLimited:F1} m)");
            Assert.IsTrue(tallestLimited > 15f, "and the limited runs still built something");
        }

        // ---- plan purity and tuning ---------------------------------------------------------------------------------------

        [TestMethod]
        public void TryPlan_EntersNothing_ProbesEveryPadAndTheSummitExactly()
        {
            var r = new Rig(2);

            Assert.IsTrue(r.Ch.TryPlan(r.W, r.Ctx, out var why), why);

            Assert.AreEqual(0, r.W.Spawns.Count, "invariant 7: probes only");
            Assert.AreEqual(0, JumpFallGuard.Zones.Count, "no fall zone before Start");
            Assert.AreEqual(0, r.W.Inner.Locals.Count + r.W.Inner.Tells.Count + r.W.Inner.Globals.Count, "and no announcement");
            Assert.AreEqual(new JumpConfig().Platforms + r.PanelCount, r.Probes.Count, "every pad plus every summit panel");
            Assert.IsTrue(r.Probes.All(p => p.Exact), "each must land exactly where intended");
            Assert.AreEqual(r.PanelCount, r.Probes.Count(p => p.Wcid == r.T.Jump.SummitPanelWcid));
            Assert.AreEqual(new JumpConfig().Platforms, r.Probes.Count(p => p.Wcid == r.T.Jump.PadWcid));
        }

        [TestMethod]
        public void TryPlan_ObstructedSummitOrPad_FailsWithTheReason()
        {
            var r = new Rig(2);
            r.ProbeAnswer = (w, p, e) => w == r.T.Jump.SummitPanelWcid ? "a tree" : null;
            Assert.IsFalse(r.Ch.TryPlan(r.W, r.Ctx, out var why));
            StringAssert.Contains(why, "summit");
            StringAssert.Contains(why, "a tree");

            var r2 = new Rig(2);
            r2.ProbeAnswer = (w, p, e) => w == r2.T.Jump.PadWcid ? "a wall" : null;
            Assert.IsFalse(r2.Ch.TryPlan(r2.W, r2.Ctx, out var why2));
            StringAssert.Contains(why2, "pad 1");
            Assert.AreEqual(0, r2.W.Spawns.Count);
        }

        [TestMethod]
        public void TryPlan_NoGround_Fails()
        {
            var r = new Rig(2);
            r.Ground = a => (x, y) => null;
            Assert.IsFalse(r.Ch.TryPlan(r.W, r.Ctx, out var why));
            Assert.IsFalse(string.IsNullOrEmpty(why));
        }

        [TestMethod]
        public void Start_WithoutAPlan_BuildsNothing_AndFinishes()
        {
            var r = new Rig(2);
            r.Ch.Start(r.W, r.Ctx);

            Assert.AreEqual(0, r.W.Spawns.Count);
            Assert.AreEqual(0, JumpFallGuard.Zones.Count);
            Assert.AreEqual(TymTickResult.Finished, r.Tick());
        }

        [TestMethod]
        public void Tunables_ComeFromTheContextTuning()
        {
            var r = new Rig(2, tuning: "{\"jump\":{\"roundSeconds\":45,\"maxRounds\":2,\"padWcid\":555001,\"summitPanelWcid\":555002,\"platformHalf\":7,\"platformGap\":1.5,\"layoutAttempts\":4}}");
            r.PlanAndStart();

            Assert.AreEqual(new JumpConfig().Platforms, r.W.Spawns.Count(s => s.Wcid == 555001u));
            Assert.AreEqual(4, r.W.Spawns.Count(s => s.Wcid == 555002u), "a 14 m summit is four panels at scale 0.7");
            Assert.IsTrue(r.W.Spawns.Where(s => s.Wcid == 555002u).All(s => Math.Abs(s.Wo.ObjScale.Value - 0.7f) < 1e-5f));
            Assert.AreEqual(555001u, r.Probes.First().Wcid);

            var lastPad = r.W.Spawns.Last(s => s.Wcid == 555001u).At;
            Assert.IsTrue(r.SummitPanels().All(p => Math.Abs(lastPad.PositionZ + JumpCourse.PadThickness - p.At.PositionZ) < 1e-3f), "every panel's origin, its top face, is level with the top pad's top");

            Assert.AreEqual(TymTickResult.Continue, r.Tick(44.9), "inside 45 s the round is still on");
            Assert.AreEqual(TymTickResult.Finished, r.Tick(0.2), "past 45 s with nobody on top ends it");
        }

        [TestMethod]
        public void AllPlayerText_IsAscii_AndChatSized()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            Assert.AreEqual(TymTickResult.Continue, r.TopInOrder(1, 2));
            r.Tick();

            var lines = r.W.Inner.Locals.Concat(r.W.Inner.Tells.Select(t => t.Line)).Append(r.Ch.RuleLine).ToList();
            Assert.IsTrue(lines.Count >= 5, "rule, rounds 1 and 2 announcements, two finish lines");
            Assert.IsTrue(lines.All(l => l.All(c => c >= ' ' && c < 127)), string.Join(" | ", lines));
            Assert.IsTrue(lines.All(l => l.Length <= 255));
        }

        // ---- fall guard release -------------------------------------------------------------------------------------------

        [TestMethod]
        public void Cleanup_ReleasesTheFallGuard()
        {
            var r = new Rig(2);
            r.PlanAndStart();
            var anchor = FakeTymWorld.Anchor();
            var gx = OutdoorSiteGeometry.ToGlobalX(0x016C, anchor.PositionX);
            var gy = OutdoorSiteGeometry.ToGlobalY(0x016C, anchor.PositionY);

            Assert.AreEqual(1, JumpFallGuard.Zones.Count);
            Assert.AreEqual(long.MaxValue, JumpFallGuard.Zones[0].ExpiresTicks, "open while the contest runs");
            Assert.IsTrue(JumpFallGuard.IsExempt(FakeTymWorld.Instance, gx + 30, gy, Utc), "a fall inside the course zone is waived");
            Assert.IsFalse(JumpFallGuard.IsExempt(FakeTymWorld.Instance + 1, gx, gy, Utc), "another instance is not");

            r.Ch.Cleanup(r.W, r.Ctx);

            Assert.AreNotEqual(long.MaxValue, JumpFallGuard.Zones.Single().ExpiresTicks, "closed: it now lapses");
            var grace = JumpChallenge.FallGraceSeconds(r.Summit().Top - anchor.PositionZ);
            Assert.IsTrue(grace > JumpFallGuard.GraceSeconds, "the control: one round already climbs past what the fixed grace covers");
            Assert.IsTrue(JumpFallGuard.IsExempt(FakeTymWorld.Instance, gx, gy, Utc), "the grace covers a player still landing");
            Assert.IsTrue(JumpFallGuard.IsExempt(FakeTymWorld.Instance, gx, gy, Utc.AddSeconds(grace - 0.5)), "and until the fall from the summit is over");
            Assert.IsFalse(JumpFallGuard.IsExempt(FakeTymWorld.Instance, gx, gy, Utc.AddSeconds(grace + 1)), "and then it is gone");
            Assert.AreEqual(1, r.W.Inner.DestroyAlls.Count(id => id == r.Ctx.ContestId), "destroyed through DestroyAll");

            var expiry = JumpFallGuard.Zones.Single().ExpiresTicks;
            r.Ch.Cleanup(r.W, r.Ctx);
            Assert.AreEqual(expiry, JumpFallGuard.Zones.Single().ExpiresTicks, "idempotent");
        }

        [TestMethod]
        public void Cleanup_BeforeStart_IsSafe()
        {
            var r = new Rig(2);
            r.Ch.Cleanup(r.W, r.Ctx);
            r.Ch.Cleanup(r.W, r.Ctx);
            Assert.AreEqual(0, JumpFallGuard.Zones.Count);
        }

        [TestMethod]
        public void CancelThroughTheRun_ReleasesTheFallGuard_AndTheZone()
        {
            var world = new JumpWorld();
            world.Inner.Add(1);
            world.Inner.Add(2);
            var tuning = TymTuning.Parse("{}", out _);
            var challenge = new JumpChallenge { UtcNow = () => Utc, SeedSource = () => 3, Probe = (w, p, e, s) => null, GroundFor = a => (x, y) => a.PositionZ };
            var handoff = new TymHandoff(1, FakeTymWorld.Anchor(), 20f, new[] { new TymQualifier(1, 0, null), new TymQualifier(2, 0, null) }, true);
            var run = new TymRun(handoff, tuning, world, ks => 0, false, 2, k => challenge, new[] { TymChallengeKind.Jump });

            run.Tick(world.Inner.Clock);
            world.Inner.Clock += tuning.CountdownSeconds;
            run.Tick(world.Inner.Clock);
            Assert.AreEqual(TymState.Running, run.State);
            Assert.AreEqual(1, JumpFallGuard.Zones.Count);
            Assert.AreEqual(long.MaxValue, JumpFallGuard.Zones[0].ExpiresTicks);

            run.Cancel("stopped");
            Assert.AreEqual(TymState.Cancelled, run.State);
            Assert.AreNotEqual(long.MaxValue, JumpFallGuard.Zones.Single().ExpiresTicks, "cancel released the fall guard");
            Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count, "and the protected zone");
        }
    }
}
