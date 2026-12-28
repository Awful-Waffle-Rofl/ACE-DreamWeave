using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using ACE.Entity;
using ACE.Server.Entity;
using ACE.Server.TestYourMight;
using ACE.Server.TestYourMight.Challenges;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>
    /// The Speed challenge's rules against a fake world: a recording decorator over <see cref="FakeTymWorld"/> and a seeded layout on flat
    /// ground. No PropertyManager key is read: the tuning is a private <see cref="TymTuning"/>, so the class passes alone.
    /// </summary>
    [TestClass]
    public class SpeedChallengeTests
    {
        private const uint A = 1, B = 2, C = 3, X = 99;

        /// <summary>Records every spawn and runs the entered callback at once (as a landblock thread would); can refuse the Nth spawn.</summary>
        private sealed class RecordingWorld : ITymWorld
        {
            public readonly FakeTymWorld Inner = new FakeTymWorld();
            public readonly List<(uint Wcid, Position At, bool HasBeforeEnter)> Spawns = new List<(uint, Position, bool)>();
            public readonly List<Action> PendingEntered = new List<Action>();

            /// <summary>The stand-in object each marker spawn "entered" as, in spawn order (a marker's guid is read from it).</summary>
            public readonly List<(uint Wcid, WorldObject Wo)> Entered = new List<(uint, WorldObject)>();
            private uint nextGuid = 0x7FFF2000;

            /// <summary>The guid circle <paramref name="index0"/>'s marker entered with, or 0 when it has not entered.</summary>
            public uint MarkerGuid(uint markerWcid, int index0) => Entered.Where(e => e.Wcid == markerWcid).Select(e => e.Wo.Guid.Full).ElementAtOrDefault(index0);
            public int RefuseSpawnNumber = -1;
            public bool AutoEnter = true;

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
            public Landblock AnchorLandblock(Position anchor) => Inner.AnchorLandblock(anchor);
            public IReadOnlyList<uint> PlayersNear(Position at, float radius) => Inner.PlayersNear(at, radius);
            public TymGates RosterGates() => Inner.RosterGates();
            public TymCandidate? CandidateOf(uint guid) => Inner.CandidateOf(guid);
            public void OnAnchorQueue(uint contestId, Action work) => work();

            public bool Spawn(uint contestId, uint wcid, Position at, Action<WorldObject> beforeEnter, Action<WorldObject> afterEnter = null)
            {
                if (Spawns.Count + 1 == RefuseSpawnNumber)
                    return false;

                Spawns.Add((wcid, at, beforeEnter != null));

                var wo = new GenericObject(new ACE.Entity.Models.Weenie { WeenieClassId = wcid, ClassName = "tymspeedtest", WeenieType = ACE.Entity.Enum.WeenieType.Generic }, new ObjectGuid(nextGuid++));

                // As the live spawn does: beforeEnter runs on the object first (the name, the effect table), then the entered callback.
                if (AutoEnter)
                {
                    beforeEnter?.Invoke(wo);
                    Entered.Add((wcid, wo));
                    afterEnter?.Invoke(wo);
                }
                else if (afterEnter != null)
                {
                    PendingEntered.Add(() =>
                    {
                        beforeEnter?.Invoke(wo);
                        Entered.Add((wcid, wo));
                        afterEnter(wo);
                    });
                }

                return Inner.Spawn(contestId, wcid, at, beforeEnter, afterEnter);
            }

            public void DestroyAll(uint contestId) => Inner.DestroyAll(contestId);
            public void GrantCrate(uint guid, string profile, double multiplier) => Inner.GrantCrate(guid, profile, multiplier);
            public void PlayEffectFor(uint playerGuid, uint objectGuid, ACE.Entity.Enum.PlayScript script) => Inner.PlayEffectFor(playerGuid, objectGuid, script);
        }

        private sealed class Rig
        {
            public readonly RecordingWorld World = new RecordingWorld();
            public readonly TymTuning Tuning = new TymTuning();
            public readonly TymContext Ctx;
            public readonly SpeedChallenge Ch = new SpeedChallenge();
            public readonly List<(uint Wcid, Position At, bool Exact)> Probes = new List<(uint, Position, bool)>();
            public Func<uint, Position, string> ProbeAnswer = (w, a) => null;
            public float? GroundZ = 42f;
            public string PlanFailure;
            public bool Planned;
            public double Clock => World.Inner.Clock;

            public Rig(int[] contestants, bool start = true, Action<TymTuning> tune = null)
            {
                tune?.Invoke(Tuning);
                Ctx = new TymContext(77, TymChallengeKind.Speed, FakeTymWorld.Anchor(), 30f, Tuning);
                Ch.Rng = new Random(2468);
                Ch.GroundFor = anchor => (x, y) => GroundZ;
                Ch.Probe = (wcid, at) =>
                {
                    Probes.Add((wcid, at, false));
                    return ProbeAnswer(wcid, at);
                };

                foreach (var g in contestants)
                    World.Inner.Add((uint)g, 0);

                Planned = Ch.TryPlan(World, Ctx, out PlanFailure);

                if (!start)
                    return;

                Assert.IsTrue(Planned, PlanFailure);
                Ctx.Admit(contestants.Select(g => (uint)g));
                Ctx.StartedAt = World.Now;
                Ch.Start(World, Ctx);
            }

            public Rig(params uint[] contestants) : this(contestants.Select(g => (int)g).ToArray()) { }

            public Vector2 Circle(int i) => Ch.Circles[i];

            public void Place(uint g, Vector2 local, uint? instance = null)
            {
                var east = local.X - 96f;
                var north = local.Y - 96f;
                World.Inner.Players[g].Location = FakeTymWorld.At(east, north, 0, instance ?? FakeTymWorld.Instance);
            }

            /// <summary>Advances the clock and ticks once.</summary>
            public TymTickResult Tick(double dt = 0.5)
            {
                World.Inner.Clock += dt;
                return Ch.Tick(World, Ctx, World.Now);
            }

            /// <summary>
            /// Puts the contestant at <paramref name="to"/> and ticks once. <paramref name="reset"/> overrides the teleport-reset distance for this
            /// tick only (null = whatever the tuning says), so a test chooses between a point reading and a swept segment.
            /// </summary>
            public TymTickResult Move(uint g, Vector2 to, float? reset = null, double dt = 0.5)
            {
                var old = Tuning.Speed.TeleportResetMetres;

                if (reset.HasValue)
                    Tuning.Speed.TeleportResetMetres = reset.Value;

                try
                {
                    Place(g, to);
                    return Tick(dt);
                }
                finally
                {
                    Tuning.Speed.TeleportResetMetres = old;
                }
            }

            /// <summary>Runs the entered callbacks a not-yet-entering world held back (the landblock thread catching up).</summary>
            public void EnterMarkers()
            {
                foreach (var a in World.PendingEntered)
                    a();

                World.PendingEntered.Clear();
            }

            /// <summary>A pure point reading at <paramref name="to"/>: nothing is swept from wherever the contestant was.</summary>
            public TymTickResult Park(uint g, Vector2 to) => Move(g, to, 0.01f);

            /// <summary>Moves the contestant to the circle's centre as a point reading and ticks once.</summary>
            public TymTickResult Visit(uint g, int circle, double dt = 0.5) => Move(g, Circle(circle), 0.01f, dt);

            public string Places(params uint[] online)
            {
                var set = new HashSet<uint>(online.Length == 0 ? Ctx.Contestants : online);
                return string.Join(",", Ch.Rank(Ctx, set.Contains).Select(p => $"{p.Guid}={p.Place}"));
            }

            public IEnumerable<string> TellsTo(uint g) => World.Inner.Tells.Where(t => t.Guid == g).Select(t => t.Line);
        }

        /// <summary>A unit vector from circle <paramref name="a"/> to circle <paramref name="b"/>.</summary>
        private static Vector2 Dir(Rig r, int a, int b) => Vector2.Normalize(r.Circle(b) - r.Circle(a));

        // ---- Plan ---------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TryPlan_PlacesEveryCircleInsideTheRadius_AndEntersNothing()
        {
            var r = new Rig(new int[] { 1 }, start: false);

            Assert.IsTrue(r.Planned, r.PlanFailure);
            Assert.AreEqual(r.Tuning.Speed.Circles, r.Ch.Circles.Count);
            Assert.AreEqual(0, r.World.Spawns.Count, "invariant 7: probes only");

            foreach (var c in r.Ch.Circles)
                Assert.IsTrue(Vector2.Distance(c, new Vector2(96f, 96f)) + (float)r.Tuning.Speed.CircleRadius <= 30f + 0.01f, "the whole circle is inside the event radius");

            Assert.IsTrue(r.Probes.Any(p => p.Wcid == r.Tuning.Speed.MarkerWcid), "the marker is probed");
            Assert.IsTrue(r.Probes.Any(p => p.Wcid == r.Tuning.Speed.WispWcid), "the wisps are probed");
            Assert.AreEqual(r.Tuning.Speed.Circles * (1 + r.Tuning.Speed.WispsPerCircle), r.Probes.Count);
        }

        [TestMethod]
        public void TryPlan_RefusedMarker_Fails_WithTheReason()
        {
            var r = new Rig(new int[] { 1 }, start: false);
            var again = new SpeedChallenge { Rng = new Random(2468) };
            again.GroundFor = a => (x, y) => 42f;
            again.Probe = (wcid, at) => wcid == r.Tuning.Speed.MarkerWcid ? "blocked by a statue" : null;

            Assert.IsFalse(again.TryPlan(r.World, r.Ctx, out var failure));
            StringAssert.Contains(failure, "blocked by a statue");
            Assert.AreEqual(0, r.World.Spawns.Count);
        }

        [TestMethod]
        public void TryPlan_RefusedWisp_Fails()
        {
            var r = new Rig(new int[] { 1 }, start: false);
            var again = new SpeedChallenge { Rng = new Random(2468) };
            again.GroundFor = a => (x, y) => 42f;
            again.Probe = (wcid, at) => wcid == r.Tuning.Speed.WispWcid ? "no room" : null;

            Assert.IsFalse(again.TryPlan(r.World, r.Ctx, out var failure));
            StringAssert.Contains(failure, "wisp");
        }

        [TestMethod]
        public void TryPlan_NoGround_Fails()
        {
            var r = new Rig(new int[] { 1 }, start: false, tune: null);
            var again = new SpeedChallenge { Rng = new Random(2468) };
            again.GroundFor = a => (x, y) => null;
            again.Probe = (w, a) => null;

            Assert.IsFalse(again.TryPlan(r.World, r.Ctx, out var failure));
            StringAssert.Contains(failure, "circles");
        }

        [TestMethod]
        public void TryPlan_IndoorsAnchor_Fails()
        {
            var r = new Rig(new int[] { 1 }, start: false);
            var indoors = new TymContext(78, TymChallengeKind.Speed, new Position(0x016C0105, 10f, 10f, 0f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance), 30f, r.Tuning);

            Assert.IsFalse(new SpeedChallenge().TryPlan(r.World, indoors, out var failure));
            StringAssert.Contains(failure, "indoors");
        }

        // ---- Start --------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Start_SpawnsOneMarkerAndTheRingWispsPerCircle_AllOnTheAnchorBlock()
        {
            var r = new Rig(A, B);
            var s = r.Tuning.Speed;

            Assert.AreEqual(s.Circles, r.World.Spawns.Count(x => x.Wcid == s.MarkerWcid));
            Assert.AreEqual(s.Circles * s.WispsPerCircle, r.World.Spawns.Count(x => x.Wcid == s.WispWcid));
            Assert.IsTrue(r.World.Spawns.All(x => LiveTymWorld.OnAnchorBlock(r.Ctx.Anchor, x.At)), "invariant 1: Spawn refuses off-block, so none is asked for");

            // Each circle's wisps sit on the layout's own ring samples (the points that were probed), at circleRadius from the marker.
            for (var i = 0; i < s.Circles; i++)
            {
                var marker = r.World.Spawns.Where(x => x.Wcid == s.MarkerWcid).ElementAt(i).At;
                Assert.AreEqual(r.Circle(i).X, marker.PositionX, 0.01f);
                Assert.AreEqual(r.Circle(i).Y, marker.PositionY, 0.01f);
            }

            foreach (var w in r.World.Spawns.Where(x => x.Wcid == s.WispWcid))
            {
                var d = r.Ch.Circles.Min(c => Math.Abs(Vector2.Distance(c, new Vector2(w.At.PositionX, w.At.PositionY)) - (float)s.CircleRadius));
                Assert.AreEqual(0f, d, 0.01f, "a wisp is on some circle's ring");
            }
        }

        [TestMethod]
        public void Start_TellsEveryContestantTheirFirstCircle()
        {
            var r = new Rig(A, B);

            foreach (var g in new[] { A, B })
                Assert.IsTrue(r.TellsTo(g).Any(l => l.StartsWith($"Speed: head for Circle 1 of {r.Tuning.Speed.Circles} (0 passed)")), $"contestant {g}");
        }

        [TestMethod]
        public void FirstCircleLine_WaitsForTheMarkers_ThenIsSaidOnce_ToEveryActiveContestant()
        {
            var r = new Rig(new int[] { 1, 2, 3 }, start: false);
            r.World.AutoEnter = false;
            Assert.IsTrue(r.Planned, r.PlanFailure);
            r.Ctx.Admit(new uint[] { A, B, C });
            r.Ch.Start(r.World, r.Ctx);

            Assert.AreEqual(0, r.World.Inner.Tells.Count, "no 'head for Circle 1' while the markers are not in the world");

            r.Tick(2);
            Assert.AreEqual(0, r.World.Inner.Tells.Count, "still on their way");

            r.Ctx.Eliminate(C);   // put out before the markers landed: not told
            r.EnterMarkers();
            r.Tick();

            foreach (var g in new[] { A, B })
                Assert.AreEqual(1, r.TellsTo(g).Count(l => l.Contains("Circle 1 of")), $"contestant {g}: told once, at the flip");

            Assert.IsFalse(r.TellsTo(C).Any(), "an eliminated contestant is not told");

            r.Tick();
            r.Tick();
            Assert.AreEqual(1, r.TellsTo(A).Count(l => l.Contains("Circle 1")), "never repeated");
        }

        [TestMethod]
        public void Start_MarkersCarryABeforeEnterCallback_WispsDoNot()
        {
            var r = new Rig(A);
            var s = r.Tuning.Speed;

            Assert.IsTrue(r.World.Spawns.Where(x => x.Wcid == s.MarkerWcid).All(x => x.HasBeforeEnter), "the marker name is set before EnterWorld");
            Assert.IsTrue(r.World.Spawns.Where(x => x.Wcid == s.WispWcid).All(x => !x.HasBeforeEnter), "wisps need no callback");
            Assert.IsTrue(r.World.Spawns.Any(x => x.Wcid == s.WispWcid) && r.World.Spawns.Any(x => x.Wcid == s.MarkerWcid));
        }

        [TestMethod]
        public void WispSamples_AreEvenlySpread_AndNeverExceedTheProbedSamples()
        {
            var centre = new Vector2(100f, 100f);
            var all = TymSpeedLayout.RingSamples(centre, 2f);

            Assert.AreEqual(6, Wisps(centre, 6).Count);
            Assert.AreEqual(all.Count, Wisps(centre, 50).Count, "more than the probed samples is capped");
            Assert.AreEqual(0, Wisps(centre, 0).Count);
            CollectionAssert.AreEqual(all.ToList(), Wisps(centre, all.Count).ToList());
            Assert.IsTrue(Wisps(centre, 6).All(p => all.Contains(p)), "only probed points get a wisp");
        }

        private static IReadOnlyList<Vector2> Wisps(Vector2 centre, int wanted) => SpeedChallenge.WispSamples(centre, 2f, wanted);

        [TestMethod]
        public void RefusedSpawn_CallsTheContestOff_NothingScoresNobodyPlaces()
        {
            var r = new Rig(new int[] { 1 }, start: false);
            r.World.RefuseSpawnNumber = 5;
            Assert.IsTrue(r.Planned, r.PlanFailure);
            r.Ctx.Admit(new uint[] { A });
            r.Ch.Start(r.World, r.Ctx);

            Assert.IsTrue(r.Ch.Broken);
            Assert.AreEqual(4, r.World.Spawns.Count, "spawning stops at the refusal");
            Assert.IsTrue(r.World.Inner.Locals.Any(l => l.Contains("called off")));
            Assert.IsFalse(r.TellsTo(A).Any(), "nobody is sent to a circle that does not exist");

            r.Place(A, r.Circle(0));

            Assert.AreEqual(TymTickResult.Finished, r.Tick());
            Assert.AreEqual(0, r.Ch.PassedBy(A));
            Assert.AreEqual("", r.Places());

            r.Ch.Cleanup(r.World, r.Ctx);
            Assert.AreEqual(1, r.World.Inner.DestroyAlls.Count);
        }

        [TestMethod]
        public void MarkersNotYetInTheWorld_NothingScores()
        {
            var r = new Rig(new int[] { 1 }, start: false);
            r.World.AutoEnter = false;
            Assert.IsTrue(r.Planned, r.PlanFailure);
            r.Ctx.Admit(new uint[] { A });
            r.Ch.Start(r.World, r.Ctx);

            Assert.AreEqual(TymTickResult.Continue, r.Visit(A, 0));
            Assert.AreEqual(0, r.Ch.PassedBy(A), "control: the same visit scores once the markers are in (OrderedCircles_CountInOrder)");
        }

        [TestMethod]
        public void MarkerNeverEnters_CallsTheContestOffAfterTheEntryWindow_NoWinner()
        {
            var r = new Rig(new int[] { 1 }, start: false);
            r.World.AutoEnter = false;
            Assert.IsTrue(r.Planned, r.PlanFailure);
            r.Ctx.Admit(new uint[] { A });
            r.Ch.Start(r.World, r.Ctx);
            var window = r.Tuning.Speed.MarkerEntrySeconds;

            Assert.AreEqual(TymTickResult.Continue, r.Tick(window - 0.5), "inside the window it keeps waiting");
            Assert.AreEqual(TymTickResult.Continue, r.Tick(0.5), "exactly at the window is not past it");
            Assert.IsFalse(r.Ch.Broken);

            Assert.AreEqual(TymTickResult.Finished, r.Tick(0.5), "past the window with a marker missing: called off");
            Assert.IsTrue(r.Ch.Broken);
            Assert.IsTrue(r.World.Inner.Locals.Any(l => l.Contains("called off")));
            Assert.AreEqual("", r.Places(), "no winner, so no rewards");
        }

        [TestMethod]
        public void MarkersEnteringInTime_IsNotCalledOff()
        {
            var r = new Rig(new int[] { 1 }, start: false);
            r.World.AutoEnter = false;
            Assert.IsTrue(r.Planned, r.PlanFailure);
            r.Ctx.Admit(new uint[] { A });
            r.Ch.Start(r.World, r.Ctx);

            r.Tick(r.Tuning.Speed.MarkerEntrySeconds - 1);
            r.EnterMarkers();

            Assert.AreEqual(TymTickResult.Continue, r.Tick(5), "the markers are in, so the window no longer applies");
            Assert.IsFalse(r.Ch.Broken);
        }

        [TestMethod]
        public void MarkerEntryWindow_ComesFromTheTuning()
        {
            var r = new Rig(new int[] { 1 }, start: false, tune: t => t.Speed.MarkerEntrySeconds = 3);
            r.World.AutoEnter = false;
            Assert.IsTrue(r.Planned, r.PlanFailure);
            r.Ctx.Admit(new uint[] { A });
            r.Ch.Start(r.World, r.Ctx);

            Assert.AreEqual(TymTickResult.Finished, r.Tick(3.5));
        }

        [TestMethod]
        public void MarkersEnteringLate_DropTheSegmentFromBeforeTheyWere_Visible()
        {
            var r = new Rig(new int[] { 1 }, start: false);
            r.World.AutoEnter = false;
            Assert.IsTrue(r.Planned, r.PlanFailure);
            var d = Dir(r, 0, 1);
            r.Place(A, r.Circle(0) - d * 6f);           // where A stands when the contest starts
            r.Ctx.Admit(new uint[] { A });
            r.Ch.Start(r.World, r.Ctx);

            r.Tick();                                   // markers not in yet
            r.EnterMarkers();
            r.Move(A, r.Circle(0) + d * 6f, reset: 1000f);

            Assert.AreEqual(0, r.Ch.PassedBy(A), "A's walk through the spot before the marker existed is not a pass");

            // Positive control: with the markers already in at Start the same walk sweeps through Circle 1.
            var control = new Rig(new int[] { 1 }, start: false);
            control.Place(A, control.Circle(0) - Dir(control, 0, 1) * 6f);
            control.Ctx.Admit(new uint[] { A });
            control.Ch.Start(control.World, control.Ctx);
            control.Move(A, control.Circle(0) + Dir(control, 0, 1) * 6f, reset: 1000f);

            Assert.AreEqual(1, control.Ch.PassedBy(A), "control: nothing was cleared, so the segment counts");
        }

        // ---- Next-circle line --------------------------------------------------------------------------------------------

        [TestMethod]
        public void ProgressLine_GivesDistanceAndDirectionFromWhereTheRunnerIs()
        {
            var r = new Rig(A, B);

            r.Visit(A, 0);

            var expected = TymSpeedLayout.NextLine(2, r.Tuning.Speed.Circles, r.Circle(0), r.Circle(1));
            Assert.AreEqual(expected, r.TellsTo(A).Last());
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(expected, @"^Speed: head for Circle 2 of 8 \(1 passed\), \d+ m [a-z-]+\.$"), expected);
        }

        // ---- Highlight ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Highlight_OnlyTheRunnersOwnSessionGetsIt_ForTheirNextMarker()
        {
            var r = new Rig(A, B);
            var marker0 = r.World.MarkerGuid(r.Tuning.Speed.MarkerWcid, 0);
            Assert.AreNotEqual(0u, marker0, "test setup: the marker has a guid");

            var fx = r.World.Inner.Effects;
            CollectionAssert.AreEquivalent(new[] { (A, marker0, ACE.Entity.Enum.PlayScript.SkillUpGreen), (B, marker0, ACE.Entity.Enum.PlayScript.SkillUpGreen) }, fx.ToList(),
                "each runner is sent their own message at once, at Start");

            r.Visit(A, 0);
            var marker1 = r.World.MarkerGuid(r.Tuning.Speed.MarkerWcid, 1);

            Assert.AreEqual(1, fx.Count(e => e.Player == A && e.Object == marker1), "A advanced: their highlight switches to Circle 2 at once");
            Assert.IsFalse(fx.Any(e => e.Player == B && e.Object == marker1), "B has not passed Circle 1: they are never shown Circle 2");
            Assert.IsFalse(fx.Any(e => e.Player != A && e.Player != B), "no other session");
            Assert.AreEqual(1, fx.Count(e => e.Player == B), "B was not re-sent anything by A's progress");
        }

        [TestMethod]
        public void Highlight_RepeatsOnTheInterval_NotBefore()
        {
            var r = new Rig(new int[] { 1 }, tune: t => t.Speed.HighlightSeconds = 3);
            var fx = r.World.Inner.Effects;
            Assert.AreEqual(1, fx.Count, "sent at Start");

            r.Tick(1.0);
            r.Tick(1.0);
            Assert.AreEqual(1, fx.Count, "2 s in: not yet");

            r.Tick(1.5);
            Assert.AreEqual(2, fx.Count, "3.5 s in: repeated");
            Assert.AreEqual(fx[0].Object, fx[1].Object, "the same marker");

            r.Tick(1.0);
            Assert.AreEqual(2, fx.Count, "the interval restarts from the repeat");
        }

        [TestMethod]
        public void Highlight_ZeroSeconds_TurnsItOff_AndNothingElseChanges()
        {
            var r = new Rig(new int[] { 1 }, tune: t => t.Speed.HighlightSeconds = 0);

            r.Visit(A, 0);
            r.Tick(10);

            Assert.AreEqual(0, r.World.Inner.Effects.Count);
            StringAssert.StartsWith(r.TellsTo(A).Last(), "Speed: head for Circle 2 of");
        }

        [TestMethod]
        public void Highlight_NoneEffect_TurnsItOff()
        {
            var r = new Rig(new int[] { 1 }, tune: t => t.Speed.HighlightEffect = "none");

            r.Tick(10);

            Assert.AreEqual(0, r.World.Inner.Effects.Count);
        }

        [TestMethod]
        public void Highlight_WaitsForTheMarkersToEnter_ThenIsSentOnce()
        {
            var r = new Rig(new int[] { 1 }, start: false);
            r.World.AutoEnter = false;
            Assert.IsTrue(r.Planned, r.PlanFailure);
            r.Ctx.Admit(new uint[] { A });
            r.Ch.Start(r.World, r.Ctx);

            r.Tick();
            Assert.AreEqual(0, r.World.Inner.Effects.Count, "no highlight for a marker that is not in the world");

            r.EnterMarkers();
            r.Tick();

            Assert.AreEqual(1, r.World.Inner.Effects.Count);
            Assert.AreEqual(r.World.MarkerGuid(r.Tuning.Speed.MarkerWcid, 0), r.World.Inner.Effects[0].Object);
        }

        [TestMethod]
        public void Highlight_StopsForAFinisher_AndForSomeoneWhoLeft()
        {
            var r = new Rig(A, B);

            for (var i = 0; i < r.Ch.Circles.Count; i++)
                r.Visit(A, i);

            var before = r.World.Inner.Effects.Count(e => e.Player == A);
            r.Tick(10);
            Assert.AreEqual(before, r.World.Inner.Effects.Count(e => e.Player == A), "a finished runner is not shown anything more");

            r.Ctx.MarkLeft(B);
            var bBefore = r.World.Inner.Effects.Count(e => e.Player == B);
            r.Tick(10);
            Assert.AreEqual(bBefore, r.World.Inner.Effects.Count(e => e.Player == B), "someone who left is not shown anything more");
        }

        // ---- Highlight: what the marker and the live world receive -------------------------------------------------------

        /// <summary>Runs <paramref name="body"/> with the effect-table lookup stubbed (<paramref name="lists"/> says which tables list which script), then restores it.</summary>
        private static void WithTables(Func<uint, ACE.Entity.Enum.PlayScript, bool?> lists, Action body)
        {
            var saved = ACE.Server.WorldEvents.WorldEventEffectTables.TableHasLookup;

            try
            {
                ACE.Server.WorldEvents.WorldEventEffectTables.TableHasLookup = lists;
                ACE.Server.WorldEvents.WorldEventEffectTables.ClearCache();
                body();
            }
            finally
            {
                ACE.Server.WorldEvents.WorldEventEffectTables.TableHasLookup = saved;
                ACE.Server.WorldEvents.WorldEventEffectTables.ClearCache();
            }
        }

        private static bool? OnlyTheCreatureTableHasGreen(uint table, ACE.Entity.Enum.PlayScript script)
            => table == ACE.Server.WorldEvents.WorldEventEffectTables.CreatureTable && script == ACE.Entity.Enum.PlayScript.SkillUpGreen;

        [TestMethod]
        public void Highlight_EachMarkerTakesTheCreatureEffectTable_BeforeItEntersTheWorld()
        {
            WithTables(OnlyTheCreatureTableHasGreen, () =>
            {
                var r = new Rig(new int[] { 1 });
                var markers = r.World.Entered.Where(e => e.Wcid == r.Tuning.Speed.MarkerWcid).ToList();

                Assert.AreEqual(r.Tuning.Speed.Circles, markers.Count);

                foreach (var m in markers)
                {
                    Assert.AreEqual(ACE.Server.WorldEvents.WorldEventEffectTables.CreatureTable, m.Wo.PhysicsTableId, "the marker can play the highlight");
                    StringAssert.StartsWith(m.Wo.Name, "Circle ");
                }

                Assert.IsFalse(r.Ch.WarnedUnlistedEffect, "the effect is listed: no warning");
                Assert.IsTrue(r.World.Entered.Where(e => e.Wcid == r.Tuning.Speed.WispWcid).All(e => e.Wo.PhysicsTableId == 0), "control: wisps are left alone");
            });
        }

        [TestMethod]
        public void Highlight_Off_LeavesTheMarkerTableAlone()
        {
            WithTables(OnlyTheCreatureTableHasGreen, () =>
            {
                foreach (var tune in new Action<TymTuning>[] { t => t.Speed.HighlightSeconds = 0, t => t.Speed.HighlightEffect = "none" })
                {
                    var r = new Rig(new int[] { 1 }, tune: tune);

                    Assert.IsTrue(r.World.Entered.Where(e => e.Wcid == r.Tuning.Speed.MarkerWcid).All(e => e.Wo.PhysicsTableId == 0), "no highlight, no table change");
                    Assert.IsFalse(r.Ch.WarnedUnlistedEffect);
                }
            });
        }

        [TestMethod]
        public void Highlight_AnEffectNoTableLists_IsWarnedAbout_AndTheTableIsNotChanged()
        {
            WithTables((table, script) => false, () =>
            {
                var r = new Rig(new int[] { 1 }, tune: t => t.Speed.HighlightEffect = "ShieldUpBlue");

                Assert.IsTrue(r.Ch.WarnedUnlistedEffect, "the operator is told it will not show");
                Assert.IsTrue(r.World.Entered.Where(e => e.Wcid == r.Tuning.Speed.MarkerWcid).All(e => e.Wo.PhysicsTableId == 0), "no table lists it, so none is taken");
            });

            WithTables((table, script) => null, () =>
            {
                var r = new Rig(new int[] { 1 });
                Assert.IsFalse(r.Ch.WarnedUnlistedEffect, "dats not loaded: unknown, so no warning");
            });
        }

        [TestMethod]
        public void LiveTymWorld_PlayEffectFor_SendsToThePlayersOwnSession_NeverABroadcast()
        {
            var path = System.IO.Path.Combine(FindServerSource(), "TestYourMight", "TymWorld.cs");
            var text = System.IO.File.ReadAllText(path);
            var start = text.IndexOf("public void PlayEffectFor(", StringComparison.Ordinal);
            Assert.IsTrue(start >= 0, "LiveTymWorld.PlayEffectFor not found");

            var open = text.IndexOf('{', start);
            var depth = 0;
            var end = open;

            for (; end < text.Length; end++)
            {
                if (text[end] == '{') depth++;
                else if (text[end] == '}' && --depth == 0) break;
            }

            var body = text.Substring(open, end - open + 1);

            StringAssert.Contains(body, "GetOnlinePlayer(playerGuid)");
            StringAssert.Contains(body, ".Session");
            StringAssert.Contains(body, "EnqueueSend(");
            StringAssert.Contains(body, "GameMessageScript");
            Assert.IsFalse(body.Contains("EnqueueBroadcast"), "a broadcast would show every runner's highlight to everyone nearby");
            Assert.IsFalse(body.Contains("PlayParticleEffect"), "PlayParticleEffect broadcasts");
        }

        private static string FindServerSource()
        {
            for (var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = System.IO.Path.Combine(dir.FullName, "Source", "ACE.Server");
                if (System.IO.Directory.Exists(candidate))
                    return candidate;

                candidate = System.IO.Path.Combine(dir.FullName, "ACE.Server");
                if (System.IO.Directory.Exists(System.IO.Path.Combine(candidate, "ThreadDungeons")))
                    return candidate;
            }

            Assert.Fail($"Could not find Source/ACE.Server by walking up from {AppContext.BaseDirectory}");
            return null;
        }

        // ---- Plan: spacing -----------------------------------------------------------------------------------------------

        [TestMethod]
        public void TryPlan_DefaultSpacing_IsFourteenMetres_AndTheCirclesKeepIt()
        {
            var r = new Rig(new int[] { 1 }, start: false);

            Assert.AreEqual(14.0, r.Tuning.Speed.MinSpacing);
            Assert.IsTrue(r.Planned, r.PlanFailure);

            for (var i = 0; i < r.Ch.Circles.Count; i++)
                for (var j = i + 1; j < r.Ch.Circles.Count; j++)
                    Assert.IsTrue(Vector2.Distance(r.Ch.Circles[i], r.Ch.Circles[j]) >= 14f - 0.01f, $"circles {i + 1} and {j + 1}");
        }

        [TestMethod]
        public void TryPlan_ARadiusTooSmallForTheWideSpacing_FallsBackInsteadOfFailing()
        {
            // Radius 14: a 12 m reach holds 8 circles only when they sit well under 14 m apart.
            var tuning = new TymTuning();
            var ctx = new TymContext(79, TymChallengeKind.Speed, FakeTymWorld.Anchor(), 14f, tuning);
            var ch = new SpeedChallenge { Rng = new Random(2468), GroundFor = a => (x, y) => 42f, Probe = (w, a) => null };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);
            Assert.AreEqual(8, ch.Circles.Count);

            var closest = float.MaxValue;
            for (var i = 0; i < ch.Circles.Count; i++)
                for (var j = i + 1; j < ch.Circles.Count; j++)
                    closest = Math.Min(closest, Vector2.Distance(ch.Circles[i], ch.Circles[j]));

            Assert.IsTrue(closest < 14f, "control: the 14 m spacing could not hold here, so a narrower one was used");
            Assert.IsTrue(closest >= TymSpeedLayout.MinSpacingFloor - 0.01f, "and never below the floor");
        }

        // ---- Order --------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void OutOfOrderCircle_DoesNotCount()
        {
            var r = new Rig(A, B);

            r.Visit(A, 2);
            r.Visit(A, 3);

            Assert.AreEqual(0, r.Ch.PassedBy(A), "Circle 3 first does not count");
            Assert.IsFalse(r.TellsTo(A).Any(l => l.Contains("Circle 2")), "no progress line for a circle that did not count");

            r.Visit(A, 0);
            Assert.AreEqual(1, r.Ch.PassedBy(A), "control: the next circle in order does");
            r.Visit(A, 2);
            Assert.AreEqual(1, r.Ch.PassedBy(A), "skipping Circle 2 still does not count");
        }

        [TestMethod]
        public void OrderedCircles_CountInOrder_AndEachPassTellsTheNext()
        {
            var r = new Rig(A, B);

            r.Visit(A, 0);
            Assert.AreEqual(1, r.Ch.PassedBy(A));
            StringAssert.StartsWith(r.TellsTo(A).Last(), $"Speed: head for Circle 2 of {r.Tuning.Speed.Circles} (1 passed), ");

            r.Visit(A, 1);
            Assert.AreEqual(2, r.Ch.PassedBy(A));
            StringAssert.StartsWith(r.TellsTo(A).Last(), $"Speed: head for Circle 3 of {r.Tuning.Speed.Circles} (2 passed), ");
            Assert.AreEqual(0, r.Ch.PassedBy(B), "control: only the one who ran counts");
        }

        [TestMethod]
        public void OneSegment_ThroughTwoCirclesInOrder_CountsBoth()
        {
            var r = new Rig(A, B);
            var d = Dir(r, 0, 1);

            r.Park(A, r.Circle(0) - d * 4f);
            Assert.AreEqual(0, r.Ch.PassedBy(A));

            r.Move(A, r.Circle(1) + d * 4f, reset: 1000f);

            Assert.AreEqual(2, r.Ch.PassedBy(A), "Circle 1 then Circle 2 on one segment");
            StringAssert.Contains(r.TellsTo(A).Last(), "Circle 3");
        }

        [TestMethod]
        public void OneSegment_ThroughTwoCirclesInReverseOrder_CountsOnlyTheNext()
        {
            var r = new Rig(A, B);
            var d = Dir(r, 0, 1);

            r.Park(A, r.Circle(1) + d * 4f);
            r.Move(A, r.Circle(0) - d * 4f, reset: 1000f);

            Assert.AreEqual(1, r.Ch.PassedBy(A), "the segment meets Circle 2 before Circle 1: only Circle 1 counts");

            r.Move(A, r.Circle(1) + d * 4f, reset: 1000f);
            Assert.AreEqual(2, r.Ch.PassedBy(A), "control: running back the right way takes Circle 2 on the next segment");
        }

        [TestMethod]
        public void SweptSegment_CatchesACircleSteppedOverBetweenTicks()
        {
            var r = new Rig(A);
            var d = Dir(r, 0, 1);

            r.Park(A, r.Circle(0) - d * 6f);
            r.Move(A, r.Circle(0) + d * 6f, reset: 1000f);

            Assert.AreEqual(1, r.Ch.PassedBy(A), "neither sample is inside the 2.5 m radius, the segment between them is");
        }

        // ---- Teleport -----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Teleport_ResetsThePreviousPosition_SoTheSweepNeverSpansIt()
        {
            var r = new Rig(A, B);
            var d = Dir(r, 0, 1);
            var reset = (float)r.Tuning.Speed.TeleportResetMetres;
            var far = reset + 5f;

            // From far on one side of Circle 1 to far on the other: a straight line through it, but a jump longer than the reset limit.
            r.Park(A, r.Circle(0) - d * far);
            r.Move(A, r.Circle(0) + d * far);

            Assert.AreEqual(0, r.Ch.PassedBy(A), "the recall did not carry A through Circle 1");

            // Positive control: the very same two points with the reset limit lifted DO sweep through it.
            var control = new Rig(A, B);
            var cd = Dir(control, 0, 1);
            control.Park(A, control.Circle(0) - cd * far);
            control.Move(A, control.Circle(0) + cd * far, reset: 1000f);
            Assert.AreEqual(1, control.Ch.PassedBy(A), "control: without the reset the segment passes the circle");
        }

        [TestMethod]
        public void Teleport_ThatLandsInTheNextCircle_StillCountsThere()
        {
            var r = new Rig(A);
            var far = (float)r.Tuning.Speed.TeleportResetMetres + 20f;

            r.Park(A, r.Circle(0) + new Vector2(far, 0f));
            r.Move(A, r.Circle(0));

            Assert.AreEqual(1, r.Ch.PassedBy(A), "arriving inside the circle is a point inside it");
        }

        [TestMethod]
        public void LeavingTheAnchorBlock_DropsThePreviousPosition()
        {
            var r = new Rig(A);
            var d = Dir(r, 0, 1);

            r.Park(A, r.Circle(0) - d * 6f);
            r.Place(A, r.Circle(0) - d * 6f, instance: FakeTymWorld.Instance + 1);
            r.Tick();
            r.Move(A, r.Circle(0) + d * 6f, reset: 1000f);

            Assert.AreEqual(0, r.Ch.PassedBy(A), "a reading in another instance broke the segment; the next one starts fresh");
        }

        // ---- Finish and rank ----------------------------------------------------------------------------------------------

        private static void RunAll(Rig r, uint g)
        {
            for (var i = 0; i < r.Ch.Circles.Count; i++)
                r.Visit(g, i);
        }

        [TestMethod]
        public void SecondFinisher_EndsRun()
        {
            var r = new Rig(A, B, C);

            for (var i = 0; i < r.Ch.Circles.Count; i++)
            {
                Assert.AreEqual(TymTickResult.Continue, r.Visit(A, i));
            }

            Assert.AreEqual(1, r.Ch.Finishers.Count);
            Assert.AreEqual($"Speed: you passed Circle {r.Tuning.Speed.Circles} of {r.Tuning.Speed.Circles}. You finished number 1.", r.TellsTo(A).Last());

            // B is partway through: the run is still on.
            r.Visit(B, 0);
            Assert.AreEqual(TymTickResult.Continue, r.Tick());

            for (var i = 1; i < r.Ch.Circles.Count - 1; i++)
                Assert.AreEqual(TymTickResult.Continue, r.Visit(B, i));

            Assert.AreEqual(TymTickResult.Finished, r.Visit(B, r.Ch.Circles.Count - 1), "the second finisher ends the run");
            Assert.AreEqual("1=1,2=2", r.Places());
        }

        [TestMethod]
        public void FirstToFinish_Wins_EvenWhenTheOtherPassedMoreBeforeIt()
        {
            var r = new Rig(A, B);

            RunAll(r, B);
            Assert.AreEqual(1, r.Ch.Finishers.Count);
            r.Visit(A, 0);
            RunAll(r, A);

            Assert.AreEqual("2=1,1=2", r.Places(), "B finished first");
        }

        [TestMethod]
        public void Cap_RanksByPassed()
        {
            var r = new Rig(A, B, C);

            r.Visit(A, 0);
            r.Visit(A, 1);
            r.Visit(A, 2);
            r.Visit(B, 0);
            r.Visit(B, 1);
            r.Visit(B, 2);
            r.Visit(B, 3);
            r.Visit(C, 0);

            Assert.AreEqual(TymTickResult.Continue, r.Tick(1), "not at the cap yet");
            Assert.AreEqual(TymTickResult.Finished, r.Tick(r.Tuning.Speed.CapSeconds), "at the cap");
            Assert.AreEqual("2=1,1=2", r.Places(), "B passed 4, A passed 3, C passed 1");
        }

        [TestMethod]
        public void Cap_TieOnCircles_GoesToWhoGotThereFirst()
        {
            var r = new Rig(A, B);

            r.Visit(B, 0);
            r.Visit(B, 1);
            r.Visit(A, 0);
            r.Visit(A, 1);

            r.Tick(r.Tuning.Speed.CapSeconds);
            Assert.AreEqual("2=1,1=2", r.Places());
        }

        [TestMethod]
        public void Cap_NobodyPassedACircle_NoPlaces()
        {
            var r = new Rig(A, B);

            Assert.AreEqual(TymTickResult.Finished, r.Tick(r.Tuning.Speed.CapSeconds));
            Assert.AreEqual("", r.Places());
        }

        [TestMethod]
        public void RankedOffline_PassesThePlaceDown()
        {
            var r = new Rig(A, B, C);

            r.Visit(A, 0);
            r.Visit(A, 1);
            r.Visit(B, 0);
            r.Visit(C, 0);
            r.Tick(r.Tuning.Speed.CapSeconds);

            Assert.AreEqual("2=1,3=2", r.Places(B, C), "A is offline: the places pass down");
        }

        [TestMethod]
        public void LoneContestantFinishing_EndsTheRunWithoutWaitingForTheCap()
        {
            var r = new Rig(A);

            for (var i = 0; i < r.Ch.Circles.Count - 1; i++)
                Assert.AreEqual(TymTickResult.Continue, r.Visit(A, i));

            Assert.AreEqual(TymTickResult.Finished, r.Visit(A, r.Ch.Circles.Count - 1), "nobody left who can still race");
            Assert.AreEqual("1=1", r.Places());
        }

        // ---- Contestants only (invariant 4) ---------------------------------------------------------------------------------

        [TestMethod]
        public void NonContestant_Ignored()
        {
            var r = new Rig(A);
            r.World.Inner.Add(X, 0);

            for (var i = 0; i < 3; i++)
                r.Visit(X, i);

            Assert.AreEqual(0, r.Ch.PassedBy(X));
            Assert.IsFalse(r.TellsTo(X).Any(), "no private line for a bystander");
            Assert.AreEqual("", r.Places(A, X), "a bystander is never ranked");

            r.Visit(A, 0);
            Assert.AreEqual(1, r.Ch.PassedBy(A), "control: the contestant on the same circles scores");
            Assert.AreEqual("1=1", r.Places(A, X));
        }

        [TestMethod]
        public void LeftAndEliminatedContestants_StopScoring()
        {
            var r = new Rig(A, B, C);

            r.Visit(A, 0);
            r.Ctx.MarkLeft(A);
            r.Ctx.Eliminate(B);
            r.Visit(A, 1);
            r.Visit(B, 0);
            r.Visit(C, 0);

            Assert.AreEqual(1, r.Ch.PassedBy(A), "A left after one circle and did not pass a second");
            Assert.AreEqual(0, r.Ch.PassedBy(B));
            Assert.AreEqual(1, r.Ch.PassedBy(C), "control");
            Assert.AreEqual("3=1", r.Places(A, B, C), "only an active contestant is ranked");
        }

        [TestMethod]
        public void OfflineContestant_DoesNotScoreOrCrash()
        {
            var r = new Rig(A, B);
            r.World.Inner.Players[A].Online = false;

            r.Visit(A, 0);

            Assert.AreEqual(0, r.Ch.PassedBy(A));
        }

        // ---- Tuning (invariant 6) -----------------------------------------------------------------------------------------

        [TestMethod]
        public void PassRadius_ComesFromTheTuning()
        {
            var wide = new Rig(A);
            wide.Park(A, wide.Circle(0) + new Vector2(2.4f, 0f));
            Assert.AreEqual(1, wide.Ch.PassedBy(A), "2.4 m is inside the 2.5 m default");

            var narrow = new Rig(new int[] { 1 }, tune: t => t.Speed.PassRadius = 1.0);
            narrow.Park(A, narrow.Circle(0) + new Vector2(2.4f, 0f));
            Assert.AreEqual(0, narrow.Ch.PassedBy(A), "2.4 m is outside a 1.0 m radius");
        }

        [TestMethod]
        public void CapSeconds_ComesFromTheTuning()
        {
            var r = new Rig(new int[] { 1, 2 }, tune: t => t.Speed.CapSeconds = 20);

            Assert.AreEqual(TymTickResult.Continue, r.Tick(19));
            Assert.AreEqual(TymTickResult.Finished, r.Tick(1));
        }

        [TestMethod]
        public void Circles_AndWispCount_ComeFromTheTuning()
        {
            var r = new Rig(new int[] { 1 }, tune: t => { t.Speed.Circles = 3; t.Speed.WispsPerCircle = 4; });

            Assert.AreEqual(3, r.Ch.Circles.Count);
            Assert.AreEqual(3, r.World.Spawns.Count(x => x.Wcid == r.Tuning.Speed.MarkerWcid));
            Assert.AreEqual(12, r.World.Spawns.Count(x => x.Wcid == r.Tuning.Speed.WispWcid));
        }

        // ---- Cleanup and text ---------------------------------------------------------------------------------------------

        [TestMethod]
        public void Cleanup_DestroysThroughTheWorld_AndIsIdempotent()
        {
            var r = new Rig(A);

            r.Ch.Cleanup(r.World, r.Ctx);
            r.Ch.Cleanup(r.World, r.Ctx);

            CollectionAssert.AreEqual(new uint[] { 77, 77 }, r.World.Inner.DestroyAlls, "both calls go through DestroyAll (live: the second is a no-op)");
        }

        [TestMethod]
        public void MarkerName_IsCircleN()
        {
            Assert.AreEqual("Circle 1", SpeedChallenge.MarkerName(1));
            Assert.AreEqual("Circle 8", SpeedChallenge.MarkerName(8));
        }

        [TestMethod]
        public void NearestOnSegment_ClampsToTheEnds()
        {
            var a = new Vector2(0f, 0f);
            var b = new Vector2(10f, 0f);

            Assert.AreEqual(new Vector2(4f, 0f), SpeedChallenge.NearestOnSegment(a, b, new Vector2(4f, 3f)));
            Assert.AreEqual(a, SpeedChallenge.NearestOnSegment(a, b, new Vector2(-5f, 1f)));
            Assert.AreEqual(b, SpeedChallenge.NearestOnSegment(a, b, new Vector2(15f, 1f)));
            Assert.AreEqual(a, SpeedChallenge.NearestOnSegment(a, a, new Vector2(3f, 3f)));
        }

        [TestMethod]
        public void PlayerText_IsAscii()
        {
            var r = new Rig(A, B);
            RunAll(r, A);

            var lines = r.World.Inner.Tells.Select(t => t.Line).Concat(r.World.Inner.Locals).Append(r.Ch.RuleLine);

            foreach (var line in lines)
                Assert.IsTrue(line.All(c => c < 128), line);
        }

        [TestMethod]
        public void Kind_IsSpeed_AndTheRegistryFindsIt()
        {
            Assert.AreEqual(TymChallengeKind.Speed, new SpeedChallenge().Kind);
            Assert.IsInstanceOfType(TymChallenges.Create(TymChallengeKind.Speed), typeof(SpeedChallenge));
        }
    }
}
