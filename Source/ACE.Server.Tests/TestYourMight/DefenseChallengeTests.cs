using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.TestYourMight;
using ACE.Server.TestYourMight.Challenges;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>
    /// The Defense challenge's rules against a fake world: a recording decorator over <see cref="FakeTymWorld"/> (which accepts every
    /// spawn and discards it) and seeded vitals. No PropertyManager key is read: the tuning is a private <see cref="TymTuning"/>.
    /// </summary>
    [TestClass]
    public class DefenseChallengeTests
    {
        private const uint A = 1, B = 2, C = 3, D = 4, E = 5;

        /// <summary>Records every spawn and queue call, runs queued work at once, and forwards the rest to the fake.</summary>
        private sealed class RecordingWorld : ITymWorld
        {
            public readonly FakeTymWorld Inner = new FakeTymWorld();
            public readonly List<(uint Wcid, Position At)> Spawns = new List<(uint, Position)>();
            public int Queued;

            /// <summary>When set, an enemy spawn (one with a beforeEnter) gets a real Creature from this factory: beforeEnter then afterEnter run on it, as on the landblock thread.</summary>
            public Func<Creature> Factory;

            public readonly List<Creature> Created = new List<Creature>();

            /// <summary>False: a spawn is accepted but its object does not enter until <see cref="ReleasePending"/> (the landblock thread is behind, or it never will).</summary>
            public bool AutoEnter = true;

            /// <summary>True for a wcid the world refuses outright (as a closing contest or an off-block point does).</summary>
            public Func<uint, bool> Refuse = _ => false;

            private readonly List<(uint Wcid, Action Enter)> pending = new List<(uint, Action)>();

            /// <summary>Enters the held spawns whose wcid passes <paramref name="which"/> (all when null).</summary>
            public void ReleasePending(Func<uint, bool> which = null)
            {
                foreach (var held in pending.Where(p => which == null || which(p.Wcid)).ToList())
                {
                    pending.Remove(held);
                    held.Enter();
                }
            }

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
            public void OnAnchorQueue(uint contestId, Action work) { Queued++; work(); }

            public bool Spawn(uint contestId, uint wcid, Position at, Action<WorldObject> beforeEnter, Action<WorldObject> afterEnter = null)
            {
                Spawns.Add((wcid, at));

                if (Refuse(wcid))
                    return false;

                Action enter = () =>
                {
                    if (Factory != null && beforeEnter != null)
                    {
                        var creature = Factory();
                        creature.Location = new Position(at);
                        beforeEnter(creature);
                        Created.Add(creature);
                        afterEnter?.Invoke(creature);
                    }
                    else
                        afterEnter?.Invoke(null);
                };

                if (AutoEnter)
                    enter();
                else
                    pending.Add((wcid, enter));

                return Inner.Spawn(contestId, wcid, at, beforeEnter, afterEnter);
            }

            public void DestroyAll(uint contestId) => Inner.DestroyAll(contestId);
            public void GrantCrate(uint guid, string profile, double multiplier) => Inner.GrantCrate(guid, profile, multiplier);
            public void PlayEffectFor(uint playerGuid, uint objectGuid, ACE.Entity.Enum.PlayScript script) => Inner.PlayEffectFor(playerGuid, objectGuid, script);
        }

        private static uint nextEnemyGuid = 0x7F5D0000;
        private static uint nextEnemyWcid = 995800;

        /// <summary>A bare creature (built as in TauntCastGateTests) with a Strength to scale and a health pool that makes it live.</summary>
        private static Creature NewEnemy()
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextEnemyWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Test Enemy" } },
                PropertiesAttribute = new Dictionary<PropertyAttribute, PropertiesAttribute>
                {
                    [PropertyAttribute.Strength] = new PropertiesAttribute { InitLevel = StartStrength },
                },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 },
                },
            };

            var c = new Creature(weenie, new ObjectGuid(nextEnemyGuid++));
            c.Health.Current = Math.Max(c.Health.MaxValue, 100u);
            return c;
        }

        private const uint StartStrength = 100;

        private static uint Strength(Creature c) => c.Attributes[PropertyAttribute.Strength].StartingValue;

        private static int Rating(Creature c) => c.DamageRating ?? 0;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();
            DefaultPropertyManager.LoadDefaultProperties();

            // Player.RaiseSurvivalCreaturePower is a static on Player, so calling it runs Player's type initializer, which reads portal
            // weenies from the World database. Seed them first (the shared remedy), or the initializer fails for the whole process.
            ACE.Server.Tests.ThornsCloseRangeTests.EnsurePlayerTypeInitializable();
        }

        private sealed class Rig
        {
            public readonly RecordingWorld World = new RecordingWorld();
            public readonly TymTuning Tuning = new TymTuning();
            public readonly TymContext Ctx;
            public readonly DefenseChallenge Ch = new DefenseChallenge();
            public readonly Dictionary<uint, DefenseVitals?> Vitals = new Dictionary<uint, DefenseVitals?>();
            public double Clock => World.Inner.Clock;

            /// <summary>The circle's centre, in metres east and north of the anchor: the contestants stand there, and Place is measured from it.</summary>
            public readonly float CentreEast, CentreNorth;

            /// <summary>The existing rules are tested with no enter window (enterSeconds 0); <see cref="WithEnter"/> turns it on.</summary>
            public Rig(params uint[] contestants) : this(0.0, false, true, contestants) { }

            public static Rig WithEnter(double enterSeconds, params uint[] contestants) => new Rig(enterSeconds, false, true, contestants);

            /// <summary>Every enemy spawn gets a real Creature, so the callbacks (tier replay, capture) and the ramp run for real.</summary>
            public static Rig WithCreatures(params uint[] contestants) => new Rig(0.0, true, true, contestants);

            /// <summary>Spawns are accepted but nothing enters the world until the test releases it: the circle is not formed.</summary>
            public static Rig Unformed(double enterSeconds, params uint[] contestants) => new Rig(enterSeconds, false, false, contestants);

            /// <summary>A rig whose world refuses some wcids, set before Start.</summary>
            public static Rig Refusing(Func<TymTuning, Func<uint, bool>> refuse, params uint[] contestants) => new Rig(0.0, false, true, contestants, refuse);

            /// <summary>A rig whose plan was told <paramref name="expected"/> contestants were coming, so the circle is sized for them (the run's estimate before the countdown).</summary>
            public static Rig Sized(int expected, bool creatures, params uint[] contestants) => new Rig(0.0, creatures, true, contestants, null, expected);

            private Rig(double enterSeconds, bool creatures, bool autoEnter, uint[] contestants, Func<TymTuning, Func<uint, bool>> refuse = null, int expected = 0)
            {
                Tuning.Defense.EnterSeconds = enterSeconds;
                World.Factory = creatures ? NewEnemy : (Func<Creature>)null;
                World.AutoEnter = autoEnter;

                if (refuse != null)
                    World.Refuse = refuse(Tuning);

                Ctx = new TymContext(77, TymChallengeKind.Defense, FakeTymWorld.Anchor(), 30f, Tuning) { ExpectedContestants = expected };
                Ch.Rng = new Random(1234);
                Ch.GroundZ = p => 42f;
                Ch.Probe = (wcid, at, exact) => null;
                Ch.ReadVitals = g => Vitals.TryGetValue(g, out var v) ? v : null;

                Assert.IsTrue(Ch.TryPlan(World, Ctx, out var failure), failure);

                CentreEast = Ch.Centre.PositionX - FakeTymWorld.Anchor().PositionX;
                CentreNorth = Ch.Centre.PositionY - FakeTymWorld.Anchor().PositionY;

                foreach (var g in contestants)
                {
                    World.Inner.Add(g, 0);
                    Place(g, 0);
                    Vitals[g] = new DefenseVitals(false, 100);
                }

                Ctx.Admit(contestants);
                Ctx.StartedAt = World.Now;
                Ch.Start(World, Ctx);
            }

            /// <summary>Puts a contestant <paramref name="east"/> metres east of the circle's centre.</summary>
            public void Place(uint g, float east) => World.Inner.Players[g].Location = FakeTymWorld.At(CentreEast + east, CentreNorth);

            /// <summary>A position <paramref name="east"/> metres east of the circle's centre.</summary>
            public Position AtCentre(float east) => FakeTymWorld.At(CentreEast + east, CentreNorth);

            public void Hurt(uint g, double health) => Vitals[g] = new DefenseVitals(false, health);

            public void Kill(uint g) => Vitals[g] = new DefenseVitals(true, 0);

            /// <summary>Advances the run clock by <paramref name="dt"/> and runs one tick.</summary>
            public TymTickResult Tick(double dt)
            {
                World.Inner.Clock += dt;
                return Ch.Tick(World, Ctx, World.Now);
            }

            public string Places(params uint[] online)
            {
                var set = new HashSet<uint>(online.Length == 0 ? Ctx.Contestants : online);
                return string.Join(",", Ch.Rank(Ctx, set.Contains).Select(p => $"{p.Guid}={p.Place}"));
            }

            public int EnemySpawns => World.Spawns.Count(s => Array.IndexOf(Tuning.Defense.EnemyWcids, s.Wcid) >= 0);
            public int WispSpawns => World.Spawns.Count(s => s.Wcid == Tuning.Defense.WispWcid);
        }

        // ---- Elimination rules ---------------------------------------------------------------------------------------------

        [TestMethod]
        public void OutsideGrace_Eliminates()
        {
            var r = new Rig(A, B, C);
            r.Place(A, 20);

            Assert.AreEqual(TymTickResult.Continue, r.Tick(0.5), "first tick outside starts the timer");
            Assert.AreEqual(TymTickResult.Continue, r.Tick(1.0), "1.0 s outside, grace is 2.0 s");
            Assert.IsTrue(r.Ctx.IsActiveContestant(A));

            r.Tick(1.0);

            Assert.IsFalse(r.Ctx.IsActiveContestant(A), "2.0 s outside is out");
            Assert.IsTrue(r.Ctx.Eliminated.Contains(A));
            Assert.IsTrue(r.Ctx.IsActiveContestant(B) && r.Ctx.IsActiveContestant(C), "control: the ones inside stay in");
            Assert.AreEqual(1, r.Ch.Outs.Count);
        }

        [TestMethod]
        public void BackInside_ResetsGrace()
        {
            var r = new Rig(A, B, C);

            r.Place(A, 20);
            r.Tick(0.5);
            r.Tick(1.5);   // outside for 1.5 s
            r.Place(A, 2);
            r.Tick(0.5);   // back inside: timer cleared
            r.Place(A, 20);
            r.Tick(0.5);   // outside again, timer restarts here
            r.Tick(1.5);

            Assert.IsTrue(r.Ctx.IsActiveContestant(A), "1.5 s into the second stint is still in");

            r.Tick(0.5);

            Assert.IsFalse(r.Ctx.IsActiveContestant(A), "2.0 s into the second stint is out");
        }

        [TestMethod]
        public void OnTheRim_IsInside()
        {
            var r = new Rig(A, B);
            r.Place(A, (float)r.Tuning.Defense.Radius);   // exactly on the rim: inside (<=)

            for (var i = 0; i < 10; i++)
                r.Tick(0.5);

            Assert.IsTrue(r.Ctx.IsActiveContestant(A));
        }

        [TestMethod]
        public void Death_Eliminates()
        {
            var r = new Rig(A, B, C);
            r.Kill(B);

            r.Tick(0.5);

            Assert.IsTrue(r.Ctx.Eliminated.Contains(B));
            Assert.AreEqual(1, r.Ch.Outs.Count);
            Assert.AreEqual(B, r.Ch.Outs[0].Guid);
            Assert.IsTrue(r.Ctx.IsActiveContestant(A) && r.Ctx.IsActiveContestant(C));
        }

        [TestMethod]
        public void EliminatedPlayer_NotReAdmitted()
        {
            var r = new Rig(A, B, C);
            r.Kill(A);
            r.Tick(0.5);

            r.Vitals[A] = new DefenseVitals(false, 100);   // revived and standing in the circle
            r.Place(A, 0);

            for (var i = 0; i < 5; i++)
                r.Tick(0.5);

            Assert.IsFalse(r.Ctx.IsActiveContestant(A));
            Assert.AreEqual(1, r.Ch.Outs.Count, "recorded once, never again");
        }

        [TestMethod]
        public void LastStanding_Wins_LastEliminated_IsSecond()
        {
            var r = new Rig(A, B, C);

            r.Kill(A);
            r.Tick(0.5);
            Assert.AreEqual(TymTickResult.Continue, r.Tick(0.5));

            r.Kill(B);
            Assert.AreEqual(TymTickResult.Finished, r.Tick(0.5), "one standing ends it");

            Assert.AreEqual($"{C}=1,{B}=2", r.Places());
        }

        [TestMethod]
        public void FinalTwoOutSameTick_OrderedByTickSeq()
        {
            var r = new Rig(A, B);

            r.Kill(A);
            r.Kill(B);

            Assert.AreEqual(TymTickResult.Finished, r.Tick(0.5));

            Assert.AreEqual(2, r.Ch.Outs.Count);
            Assert.AreEqual(r.Ch.Outs[0].At, r.Ch.Outs[1].At, "both carry the tick's shared timestamp");
            Assert.IsTrue(r.Ch.Outs[0].TickSeq < r.Ch.Outs[1].TickSeq, "the tick processed A first, then B");

            // The later-processed out ranks higher (TymRanking.RankDefense: At desc, then TickSeq desc).
            Assert.AreEqual($"{B}=1,{A}=2", r.Places());
        }

        [TestMethod]
        public void SameTickOut_ThenALaterOne_LaterTickAlwaysOutranksEarlier()
        {
            var r = new Rig(A, B, C, D);

            r.Kill(A);
            r.Kill(B);
            r.Tick(0.5);   // A, B out together
            r.Kill(C);
            r.Tick(0.5);   // C out alone, later; D remains

            Assert.AreEqual($"{D}=1,{C}=2", r.Places());
        }

        // ---- The enter window ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void EnterWindow_OutsideAtStart_InsideBeforeEnterSeconds_IsNotEliminated()
        {
            var r = Rig.WithEnter(10, A, B, C);
            r.Place(A, 20);

            r.Tick(4);
            r.Tick(4);   // 8 s in, well past the 2 s grace, still outside
            Assert.IsTrue(r.Ctx.IsActiveContestant(A), "the clock does not run during the window");

            r.Place(A, 1);   // steps in before 10 s
            for (var i = 0; i < 12; i++)
                r.Tick(1);

            Assert.IsTrue(r.Ctx.IsActiveContestant(A), "inside when the window closes: never out");
            Assert.AreEqual(0, r.Ch.Outs.Count);
        }

        [TestMethod]
        public void EnterWindow_StillOutsideAfterEnterPlusGrace_IsEliminated()
        {
            var r = Rig.WithEnter(10, A, B, C);
            r.Place(A, 20);

            r.Tick(9.5);
            Assert.IsTrue(r.Ctx.IsActiveContestant(A), "9.5 s in: still in the window");

            r.Tick(0.5);   // 10.0 s: the window is over, the clock starts here
            r.Tick(1.5);   // 11.5 s
            Assert.IsTrue(r.Ctx.IsActiveContestant(A), "1.5 s of the 2.0 s grace used");

            r.Tick(0.5);   // 12.0 s = enterSeconds + grace
            Assert.IsFalse(r.Ctx.IsActiveContestant(A));
            Assert.IsTrue(r.Ctx.Eliminated.Contains(A));
        }

        [TestMethod]
        public void EnterWindow_DeathStillEliminates()
        {
            var r = Rig.WithEnter(10, A, B, C);
            r.Kill(B);

            r.Tick(0.5);   // 0.5 s in, deep inside the window

            Assert.IsTrue(r.Ctx.Eliminated.Contains(B));
            Assert.AreEqual(1, r.Ch.Outs.Count);
        }

        [TestMethod]
        public void EnterWindow_AfterIt_TheNormalGraceStillResetsOnReentry()
        {
            var r = Rig.WithEnter(10, A, B, C);

            r.Tick(10);        // window over
            r.Place(A, 20);
            r.Tick(0.5);       // clock starts
            r.Tick(1.5);       // 1.5 s outside
            r.Place(A, 1);
            r.Tick(0.5);       // back in: cleared
            r.Place(A, 20);
            r.Tick(0.5);       // restarts
            r.Tick(1.5);       // 1.5 s into the second stint (3.5 s since the first)

            Assert.IsTrue(r.Ctx.IsActiveContestant(A), "a fresh 1.5 s outside is still within the grace");
        }

        [TestMethod]
        public void Start_SaysTheEnterWindowOnce_ToTheArea_NotAlsoToEachContestant()
        {
            var r = Rig.WithEnter(10, A, B);

            var lines = r.World.Inner.Locals.Where(l => l.Contains("step into the circle")).ToList();

            Assert.AreEqual(1, lines.Count, "one local line");
            Assert.IsTrue(lines[0].StartsWith("Defense: "), lines[0]);
            StringAssert.Contains(lines[0], "10 seconds");
            Assert.AreEqual(0, r.World.Inner.Tells.Count, "Local OR Tell, not both: nobody is told twice");
            Assert.IsTrue(r.World.Inner.Locals.All(l => l.All(c => c >= 0x20 && c < 0x7F)), "ASCII only");
        }

        [TestMethod]
        public void TheEnterWindowDuration_IsWholeSeconds_Invariant()
        {
            var r = Rig.WithEnter(7.4, A, B);

            Assert.IsTrue(r.World.Inner.Locals.Any(l => l.Contains("You have 7 seconds")), "whole seconds, not 7.4");
        }

        [TestMethod]
        public void NoText_SaysRing_TheCircleIsCalledACircleEverywhere()
        {
            var r = Rig.WithEnter(2, A, B, C);
            r.Place(A, 20);

            r.Tick(2);
            r.Tick(1);      // A outside: told to get back
            r.Tick(2);      // A out
            r.Kill(B);
            r.Tick(1);      // B out, announced locally

            var all = r.World.Inner.Locals.Concat(r.World.Inner.Tells.Select(t => t.Line)).Append(r.Ch.RuleLine).ToList();

            Assert.IsTrue(all.Any(l => l.Contains("get back inside the circle")), "control: the warning was said");
            Assert.IsFalse(all.Any(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"\bring\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)), string.Join(" | ", all));
        }

        [TestMethod]
        public void Announcements_UseTheZoneRadius()
        {
            var r = Rig.Unformed(0, A, B);
            r.Tuning.ZoneExtraRadius = 17;
            r.World.ReleasePending();
            r.Tick(0.5);   // the circle forms: the start line
            r.Kill(A);
            r.Tick(0.5);   // A is out: the out line

            Assert.IsTrue(r.World.Inner.LocalRadii.Count >= 2, "the start line and the out line");
            Assert.IsTrue(r.World.Inner.LocalRadii.All(x => x == 30f + 17f), "event radius + zoneExtraRadius for every local line");
        }

        // ---- Formation (I1): the circle must exist before it scores -----------------------------------------------------------

        [TestMethod]
        public void NotFormed_SaysNothingToStandIn_UntilEveryWispAndEnemyIsIn()
        {
            var r = Rig.Unformed(4, A, B);

            Assert.IsFalse(r.Ch.Formed);
            Assert.IsFalse(r.World.Inner.Locals.Any(l => l.Contains("step into the circle")), "no instruction for a circle that is not there");

            r.World.ReleasePending(w => w == r.Tuning.Defense.WispWcid);   // the wisps are in, the first enemies are not
            r.Tick(1);
            Assert.IsFalse(r.Ch.Formed, "every wisp AND every first-wave enemy");

            r.World.ReleasePending();
            r.Tick(1);

            Assert.IsTrue(r.Ch.Formed);
            Assert.AreEqual(1, r.World.Inner.Locals.Count(l => l.Contains("step into the circle")));
        }

        [TestMethod]
        public void NotFormed_NobodyIsScored_AndTheEnterWindowClockStartsWhenItForms()
        {
            var r = Rig.Unformed(4, A, B, C);
            r.Place(A, 20);   // outside the circle from the first tick

            r.Tick(6);        // 6 s after Start, still unformed: past the 4 s window had the clock run from Start
            Assert.IsTrue(r.Ctx.IsActiveContestant(A), "nothing scores while the circle is not there");

            r.World.ReleasePending();
            r.Tick(0.5);      // formed here: the window runs from now
            Assert.IsTrue(r.Ch.Formed);

            r.Tick(3.5);      // 3.5 s after forming, inside the 4 s window (10 s after Start: out already if the clock ran from Start)
            Assert.IsTrue(r.Ctx.IsActiveContestant(A), "the enter window runs from the formation, not from Start");

            r.Tick(0.5);      // 4.0 s after forming: the window is over, the grace starts
            r.Tick(2.0);      // 6.0 s after forming: out
            Assert.IsFalse(r.Ctx.IsActiveContestant(A));
        }

        [TestMethod]
        public void CircleNeverForms_IsCalledOffAfterFormSeconds_WithNoWinner()
        {
            var r = Rig.Unformed(0, A, B);
            r.Tuning.Defense.FormSeconds = 5;

            Assert.AreEqual(TymTickResult.Continue, r.Tick(5), "exactly formSeconds is still inside the window");
            Assert.AreEqual(0, r.World.Inner.Locals.Count);

            Assert.AreEqual(TymTickResult.Finished, r.Tick(0.5));
            Assert.AreEqual(1, r.World.Inner.Locals.Count);
            StringAssert.Contains(r.World.Inner.Locals[0], "called off");
            Assert.AreEqual("", r.Places(), "no winner, so no rewards");
            Assert.IsFalse(r.World.Inner.Locals.Any(l => l.Contains("step into the circle")));
        }

        [TestMethod]
        public void FormSeconds_IsReadFromTuning()
        {
            var r = Rig.Unformed(0, A, B);

            Assert.AreEqual(TymTickResult.Continue, r.Tick(9), "the default is 10 s");
            Assert.AreEqual(TymTickResult.Finished, r.Tick(1.5));
        }

        [TestMethod]
        public void RefusedWisp_CallsOffAtOnce_WithNoWinner()
        {
            var r = Rig.Refusing(t => w => w == t.Defense.WispWcid, A, B);

            Assert.IsTrue(r.Ch.Broken);
            Assert.AreEqual(1, r.World.Inner.Locals.Count);
            StringAssert.Contains(r.World.Inner.Locals[0], "called off");
            Assert.AreEqual(0, r.EnemySpawns, "nothing more is built on a circle that cannot exist");
            Assert.AreEqual(TymTickResult.Finished, r.Tick(0.5));
            Assert.AreEqual("", r.Places());
        }

        [TestMethod]
        public void RefusedFirstWaveEnemy_CallsOffAtOnce_WithNoWinner()
        {
            var r = Rig.Refusing(t => w => Array.IndexOf(t.Defense.EnemyWcids, w) >= 0, A, B);

            Assert.IsTrue(r.Ch.Broken);
            StringAssert.Contains(r.World.Inner.Locals.Single(), "called off");
            Assert.AreEqual(TymTickResult.Finished, r.Tick(0.5));
            Assert.AreEqual("", r.Places());
        }

        [TestMethod]
        public void FirstWaveEnemyThatNeverEnters_LeavesTheCircleUnformed_ThenCallsItOff()
        {
            var r = Rig.Unformed(0, A, B);
            r.World.ReleasePending(w => w == r.Tuning.Defense.WispWcid);

            Assert.AreEqual(TymTickResult.Continue, r.Tick(9));
            Assert.IsFalse(r.Ch.Formed);
            Assert.AreEqual(TymTickResult.Finished, r.Tick(2));
            StringAssert.Contains(r.World.Inner.Locals.Last(), "called off");
        }

        // ---- Earned places (F4) ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void NeverInside_GetsNoPlace_EvenAsTheLastOut()
        {
            var r = Rig.WithEnter(2, A, B);
            r.Place(B, 20);   // B never steps into the circle

            r.Tick(2);
            r.Tick(0.5);
            r.Tick(2.0);      // B has been outside past the grace and is out

            Assert.IsFalse(r.Ctx.IsActiveContestant(B));
            Assert.AreEqual($"{A}=1", r.Places(), "A (inside) wins; B, who never played, takes no second place");
        }

        [TestMethod]
        public void NobodyEverInside_NoOnePlaces()
        {
            var r = Rig.WithEnter(2, A, B);
            r.Place(A, 20);
            r.Place(B, 25);

            for (var i = 0; i < 8; i++)
                r.Tick(1);

            Assert.IsFalse(r.Ctx.IsActiveContestant(A) || r.Ctx.IsActiveContestant(B));
            Assert.AreEqual("", r.Places(), "no winner without playing");
        }

        [TestMethod]
        public void InsideOnce_ThenOut_StillPlaces()
        {
            var r = Rig.WithEnter(2, A, B, C);

            r.Tick(0.5);      // everyone is inside at the first tick
            r.Place(B, 20);   // B wanders off
            r.Tick(2);
            r.Tick(0.5);
            r.Tick(2.5);      // B out for leaving
            r.Kill(A);
            r.Tick(0.5);      // A out too; C stands

            Assert.AreEqual($"{C}=1,{A}=2", r.Places(), "A died after being inside; B left after being inside: A is the last out, B is 3rd");
        }

        [TestMethod]
        public void DiedOutsideNeverInside_GetsNoPlace()
        {
            var r = Rig.WithEnter(2, A, B, C);
            r.Place(B, 20);

            r.Kill(A);
            r.Tick(0.5);      // A dies inside the circle
            r.Kill(B);
            r.Tick(0.5);      // B dies outside it, later, never having entered: the last out, yet unplaced

            Assert.AreEqual($"{C}=1,{A}=2", r.Places(), "B was killed outside the circle without ever entering it: no place");
        }

        // ---- Confined enemies (F2) -------------------------------------------------------------------------------------------

        [TestMethod]
        public void EveryEnemy_IsConfinedToTheCircle_Tether_HomeRadius_NoSticky_HomeAtTheCentre()
        {
            var r = Rig.WithCreatures(A, B, C);
            var d = r.Tuning.Defense;

            var firstWave = r.World.Created.Count;

            r.Tick(d.IntervalSeconds);   // a second wave too

            Assert.IsTrue(firstWave > 0 && r.World.Created.Count > firstWave, "both waves exist");

            foreach (var c in r.World.Created)
            {
                Assert.AreEqual(d.Radius + 2.0, c.TetherRadius.Value, "targets only within the circle plus a margin of its home");
                Assert.AreEqual(2 * (d.Radius + 2.0), c.HomeRadius.Value, "the leash sits outside the tether");
                Assert.IsTrue(c.DisableSticky, "no sticky chase out of the circle");
                Assert.IsTrue(c.TymContestEnemy, "immune to taunt and never attacks a summon");
                Assert.AreEqual(r.Ch.Centre.PositionX, c.Home.PositionX, 0.001f, "home is the circle's centre, so every point in the circle is within the tether");
                Assert.AreEqual(r.Ch.Centre.PositionY, c.Home.PositionY, 0.001f);
            }
        }

        // ---- The cap -------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Cap_RanksSurvivorsByDamageTaken()
        {
            var r = new Rig(A, B, C);

            r.Hurt(B, 60);   // took 40
            r.Hurt(C, 90);   // took 10
            r.Tick(0.5);
            Assert.AreEqual(TymTickResult.Continue, r.Tick(100));

            var result = r.Tick(r.Tuning.Defense.CapSeconds);

            Assert.AreEqual(TymTickResult.Finished, result, "past capSeconds");
            Assert.AreEqual($"{A}=1,{C}=2", r.Places(), "A took 0, C took 10, B took 40");
        }

        [TestMethod]
        public void Cap_DamageTakenIsCumulative_NotTheFinalDip()
        {
            var r = new Rig(A, B);

            r.Hurt(A, 20);   // took 80, then healed back up
            r.Tick(0.5);
            r.Hurt(A, 100);
            r.Hurt(B, 70);   // took 30
            r.Tick(0.5);

            r.Tick(r.Tuning.Defense.CapSeconds);

            Assert.AreEqual($"{B}=1,{A}=2", r.Places(), "80 taken beats 30 taken even though A ends at full health");
        }

        [TestMethod]
        public void Cap_SurvivorsOutrankEveryoneWhoWasOut()
        {
            var r = new Rig(A, B, C);

            r.Kill(C);
            r.Tick(0.5);
            r.Tick(r.Tuning.Defense.CapSeconds);

            Assert.AreEqual($"{A}=1,{B}=2", r.Places());
        }

        // ---- Enemies -------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void EnemyCount_ScalesWithContestants()
        {
            var two = new Rig(A, B);
            var five = new Rig(A, B, C, D, E);
            var d = two.Tuning.Defense;

            Assert.AreEqual(TymDefenseRules.EnemyCount(2, d.BaseEnemies, d.EnemiesPerContestant, d.MaxEnemies), two.EnemySpawns);
            Assert.AreEqual(TymDefenseRules.EnemyCount(5, d.BaseEnemies, d.EnemiesPerContestant, d.MaxEnemies), five.EnemySpawns);
            Assert.IsTrue(five.EnemySpawns > two.EnemySpawns, "more contestants, more enemies");
        }

        [TestMethod]
        public void EnemyWave_UsesTheContestantsStillStanding()
        {
            var r = new Rig(A, B, C, D);
            var first = r.EnemySpawns;

            r.Kill(A);
            r.Kill(B);
            r.Tick(0.5);                       // two out, two stand
            r.Tick(r.Tuning.Defense.IntervalSeconds);

            var d = r.Tuning.Defense;
            Assert.AreEqual(TymDefenseRules.EnemyCount(2, d.BaseEnemies, d.EnemiesPerContestant, d.MaxEnemies), r.EnemySpawns - first);
        }

        [TestMethod]
        public void Waves_NeverTakeTheLiveCountPastMaxEnemies_WhileNoneDie()
        {
            var r = Rig.WithCreatures(A, B, C, D, E);
            var d = r.Tuning.Defense;

            for (var i = 0; i < 25; i++)
            {
                r.Tick(d.IntervalSeconds);
                Assert.IsTrue(r.Ch.LiveEnemies() <= d.MaxEnemies, $"interval {i}");
            }

            Assert.AreEqual(d.MaxEnemies, r.Ch.LiveEnemies(), "full, and nothing died to make room");
            Assert.AreEqual(d.MaxEnemies, r.EnemySpawns);
            Assert.AreEqual(d.MaxEnemies, r.Ch.EnemiesRequested);
        }

        [TestMethod]
        public void ADeadEnemy_FreesItsSlot_TheNextWaveRefillsExactlyThatMany()
        {
            // 5 contestants want 2 + 5 = 7 a wave: 7, then only the 5 free slots, then full.
            var r = Rig.WithCreatures(A, B, C, D, E);
            var d = r.Tuning.Defense;

            Assert.AreEqual(7, r.Ch.LiveEnemies());
            r.Tick(d.IntervalSeconds);
            Assert.AreEqual(12, r.Ch.LiveEnemies(), "second wave is capped at the 5 free slots");
            r.Tick(d.IntervalSeconds);
            Assert.AreEqual(12, r.Ch.LiveEnemies(), "full: a wave spawns nothing");

            foreach (var c in r.World.Created.Take(3))
                c.Health.Current = 0;

            Assert.AreEqual(9, r.Ch.LiveEnemies(), "three died");
            r.Tick(d.IntervalSeconds);

            Assert.AreEqual(12, r.Ch.LiveEnemies(), "the next wave refilled exactly the three freed slots");
            Assert.AreEqual(15, r.EnemySpawns, "7 + 5 + 3 spawned in all, more than maxEnemies: it caps the live count, not the total");
        }

        [TestMethod]
        public void EachInterval_RampsOnTheAnchorQueue_AndWaitsForTheInterval()
        {
            var r = new Rig(A, B, C);

            r.Tick(r.Tuning.Defense.IntervalSeconds / 2);
            Assert.AreEqual(0, r.World.Queued, "no ramp before the interval");
            Assert.AreEqual(0, r.Ch.Tier);

            r.Tick(r.Tuning.Defense.IntervalSeconds / 2);
            Assert.AreEqual(1, r.World.Queued);
            Assert.AreEqual(1, r.Ch.Tier);

            r.Tick(r.Tuning.Defense.IntervalSeconds);
            Assert.AreEqual(2, r.Ch.Tier);
        }

        [TestMethod]
        public void Spawns_AllOnTheAnchorLandblock_Enemies_InsideTheCircle_WispsOnTheRim()
        {
            var r = new Rig(A, B, C);
            var anchor = r.Ctx.Anchor;
            var centre = r.Ch.Centre;
            var radius = (float)r.Tuning.Defense.Radius;

            Assert.IsTrue(r.WispSpawns >= 12, "the ring has at least the world-event minimum");
            Assert.IsTrue(r.EnemySpawns > 0);
            Assert.AreEqual(r.World.Spawns.Count, r.WispSpawns + r.EnemySpawns, "every spawn is a wisp or an enemy wcid");

            foreach (var (wcid, at) in r.World.Spawns)
            {
                Assert.IsTrue(LiveTymWorld.OnAnchorBlock(anchor, at), $"wcid {wcid} must be on the anchor landblock and instance");

                var dist = centre.Distance2D(at);

                if (wcid == r.Tuning.Defense.WispWcid)
                    Assert.AreEqual(radius, dist, 0.05f, "a ring wisp sits on the rim");
                else
                    Assert.IsTrue(dist <= radius + 0.01f, "an enemy starts inside the circle");
            }
        }

        [TestMethod]
        public void Spawns_AreCopies_NotTheRingListItself()
        {
            var r = new Rig(A, B);

            foreach (var (wcid, at) in r.World.Spawns.Where(s => s.Wcid == r.Tuning.Defense.WispWcid))
                Assert.IsFalse(r.Ch.RingPositions.Any(p => ReferenceEquals(p, at)));
        }

        // ---- The ramp, tier replay and enemy capture (real creatures) -------------------------------------------------------

        [TestMethod]
        public void Interval_RampsExistingEnemies_OncePerTier()
        {
            var r = Rig.WithCreatures(A, B, C);
            var d = r.Tuning.Defense;
            var wave1 = r.World.Created.ToList();

            Assert.IsTrue(wave1.Count > 0);
            Assert.IsTrue(wave1.All(c => Rating(c) == 0 && Strength(c) == StartStrength), "control: wave 1 spawns at tier 0");

            r.Tick(d.IntervalSeconds);

            Assert.IsTrue(wave1.All(c => Rating(c) == d.RatingPerTier), "one interval, one tier of damage rating");
            Assert.IsTrue(wave1.All(c => Strength(c) == (uint)Math.Round(StartStrength * d.RampRate)), "attributes scaled by the ramp rate");

            r.Tick(d.IntervalSeconds);

            Assert.IsTrue(wave1.All(c => Rating(c) == 2 * d.RatingPerTier));
            Assert.IsTrue(wave1.All(c => Strength(c) == (uint)Math.Round(Math.Round(StartStrength * d.RampRate) * d.RampRate)));
        }

        [TestMethod]
        public void LateWave_IsReplayedToTheCurrentTier_OneMoreThanWaveOneAtSpawn()
        {
            var r = Rig.WithCreatures(A, B, C);
            var d = r.Tuning.Defense;
            var wave1 = r.World.Created.ToList();
            var wave1AtSpawn = (Rating(wave1[0]), Strength(wave1[0]));

            r.Tick(d.IntervalSeconds);   // tier 1: ramp, then wave 2 spawns

            var wave2 = r.World.Created.Skip(wave1.Count).ToList();

            Assert.IsTrue(wave2.Count > 0, "a second wave spawned");
            Assert.AreEqual((0, StartStrength), wave1AtSpawn);
            Assert.IsTrue(wave2.All(c => Rating(c) == d.RatingPerTier && Strength(c) == (uint)Math.Round(StartStrength * d.RampRate)),
                "wave 2 spawned at tier 1: scaled once more than wave 1 at spawn");
            Assert.IsTrue(wave2.All(c => Rating(c) == Rating(wave1[0]) && Strength(c) == Strength(wave1[0])), "and level with the enemies already in the circle");
        }

        [TestMethod]
        public void EveryLiveEnemy_IsAtTheSameTier_AfterSeveralIntervals()
        {
            var r = Rig.WithCreatures(A, B, C, D);
            var d = r.Tuning.Defense;

            for (var tier = 1; tier <= 4; tier++)
            {
                r.Tick(d.IntervalSeconds);
                Assert.IsTrue(r.World.Created.All(c => Rating(c) == tier * d.RatingPerTier), $"tier {tier}");
            }

            Assert.AreEqual(d.MaxEnemies, r.World.Created.Count);
        }

        [TestMethod]
        public void Ramp_SkipsADeadEnemy()
        {
            var r = Rig.WithCreatures(A, B, C);
            var d = r.Tuning.Defense;
            var wave1 = r.World.Created.ToList();

            wave1[0].Health.Current = 0;
            r.Tick(d.IntervalSeconds);

            Assert.AreEqual(0, Rating(wave1[0]), "a dead enemy is not strengthened");
            Assert.AreEqual(d.RatingPerTier, Rating(wave1[1]), "control: a live one is");
        }

        [TestMethod]
        public void WaveSchedule_DoesNotDrift_WhenATickRunsLate()
        {
            var r = Rig.WithCreatures(A, B, C);
            var d = r.Tuning.Defense;

            r.Tick(d.IntervalSeconds + 4);   // late by 4 s: tier 1; the next is still due at start + 2 * interval
            Assert.AreEqual(1, r.Ch.Tier);

            r.Tick(d.IntervalSeconds - 5);   // start + 2 * interval - 1: not yet
            Assert.AreEqual(1, r.Ch.Tier);

            r.Tick(1);                        // start + 2 * interval
            Assert.AreEqual(2, r.Ch.Tier);
        }

        // ---- Edge cases ----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void OneContestant_RunsUntilTheyAreOut_NotUntilOneStands()
        {
            var r = new Rig(A);

            Assert.AreEqual(TymTickResult.Continue, r.Tick(0.5));
            Assert.AreEqual(TymTickResult.Continue, r.Tick(0.5));

            r.Kill(A);

            Assert.AreEqual(TymTickResult.Finished, r.Tick(0.5));
            Assert.AreEqual($"{A}=1", r.Places(), "a lone contestant still places: Defense always places the final two");
        }

        [TestMethod]
        public void OfflineContestant_IsNotOut_UntilTheRunMarksThemLeft()
        {
            var r = new Rig(A, B, C);
            r.World.Inner.Players[A].Online = false;
            r.Vitals[A] = null;

            for (var i = 0; i < 6; i++)
                r.Tick(0.5);

            Assert.IsTrue(r.Ctx.IsActiveContestant(A), "inside the run's own leave grace, the circle rule has nothing to measure");

            r.Ctx.MarkLeft(A);
            r.Tick(0.5);

            Assert.IsTrue(r.Ctx.Eliminated.Contains(A), "a leaver is recorded out");
            Assert.AreEqual(1, r.Ch.Outs.Count);
        }

        [TestMethod]
        public void LeftAndDeadInOneTick_AreOrderedByTheTick()
        {
            var r = new Rig(A, B, C);

            r.Ctx.MarkLeft(A);
            r.Kill(B);
            r.Tick(0.5);   // A (left) and B (dead) out in the same tick; C stands

            Assert.AreEqual($"{C}=1,{B}=2", r.Places(), "B was processed after A in the same tick, so B outranks A; A is 3rd and unplaced");
        }

        [TestMethod]
        public void Rank_PicksUpALeaverTheLastTickMissed()
        {
            var r = new Rig(A, B);

            r.Tick(0.5);
            r.Ctx.MarkLeft(A);   // between the last tick and the resolve

            Assert.AreEqual($"{B}=1,{A}=2", r.Places());
        }

        [TestMethod]
        public void Rank_OfflinePlacedPlayer_PassesThePlaceDown()
        {
            var r = new Rig(A, B, C);

            r.Kill(A);
            r.Tick(0.5);
            r.Kill(B);
            r.Tick(0.5);

            Assert.AreEqual($"{C}=1,{B}=2", r.Places());
            Assert.AreEqual($"{C}=1,{A}=2", r.Places(A, C), "B offline: A takes the place down");
        }

        [TestMethod]
        public void OtherInstance_CountsAsOutside()
        {
            var r = new Rig(A, B, C);
            r.World.Inner.Players[A].Location = FakeTymWorld.At(0, 0, 0, FakeTymWorld.Instance + 1);

            r.Tick(0.5);
            r.Tick(2.0);

            Assert.IsTrue(r.Ctx.Eliminated.Contains(A));
        }

        [TestMethod]
        public void NonContestant_IsNeverScored()
        {
            var r = new Rig(A, B);
            r.World.Inner.Add(D, 50);
            r.Vitals[D] = new DefenseVitals(true, 0);   // a bystander dies and walks off

            r.Tick(0.5);
            r.Tick(5);

            Assert.IsFalse(r.Ctx.Eliminated.Contains(D));
            Assert.IsFalse(r.Ch.Outs.Any(o => o.Guid == D));
            Assert.IsFalse(r.Places().Contains($"{D}="));
        }

        [TestMethod]
        public void Cleanup_DestroysThroughTheWorld_AndIsIdempotent()
        {
            var r = new Rig(A, B);

            r.Ch.Cleanup(r.World, r.Ctx);
            r.Ch.Cleanup(r.World, r.Ctx);

            Assert.IsTrue(r.World.Inner.DestroyAlls.Count >= 1);
            Assert.IsTrue(r.World.Inner.DestroyAlls.All(id => id == 77));
        }

        // ---- Plan ----------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TryPlan_PlansARingOnTheAnchorBlock_AndSpawnsNothing()
        {
            var world = new RecordingWorld();
            var ctx = new TymContext(1, TymChallengeKind.Defense, FakeTymWorld.Anchor(), 30f, new TymTuning());
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => null };

            Assert.IsTrue(ch.TryPlan(world, ctx, out var failure), failure);

            Assert.IsTrue(ch.RingPositions.Count >= 12);
            Assert.IsTrue(DefenseChallenge.AllOnAnchorBlock(ctx.Anchor, ch.RingPositions));
            Assert.AreEqual(0, world.Spawns.Count, "invariant 7: planning enters nothing");
            Assert.AreEqual(0, world.Queued);
        }

        [TestMethod]
        public void TryPlan_CircleCrossingTheLandblockEdgeAtEveryCentre_IsRefused()
        {
            var tuning = new TymTuning();
            tuning.Defense.Radius = 100;   // wider than half the landblock: no centre on it keeps the circle inside
            var ctx = new TymContext(1, TymChallengeKind.Defense, FakeTymWorld.Anchor(), 30f, tuning);
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => null };

            Assert.IsFalse(ch.TryPlan(new RecordingWorld(), ctx, out var failure));
            StringAssert.Contains(failure, "edge");
        }

        [TestMethod]
        public void TryPlan_AnchorNearTheEdge_TakesTheFirstCentreWhoseWholeCircleFits()
        {
            var edge = new Position(FakeTymWorld.Cell, 190f, 96f, 42f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);
            var ctx = new TymContext(1, TymChallengeKind.Defense, edge, 30f, new TymTuning());
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => null };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);

            // East (202) and north-east are off the block; north (190, 108) has its circle across the edge (190 + 8 > 192); north-west fits.
            Assert.AreEqual(190f - 12f / (float)Math.Sqrt(2), ch.Centre.PositionX, 0.01f);
            Assert.AreEqual(96f + 12f / (float)Math.Sqrt(2), ch.Centre.PositionY, 0.01f);
            Assert.IsTrue(DefenseChallenge.AllOnAnchorBlock(edge, ch.RingPositions));
        }

        [TestMethod]
        public void TryPlan_CentresTheCircleOffTheAnchor_ByCentreOffset_RingAroundTheCentre()
        {
            var tuning = new TymTuning();
            var ctx = new TymContext(1, TymChallengeKind.Defense, FakeTymWorld.Anchor(), 30f, tuning);
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => null };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);

            Assert.AreEqual(12.0, ctx.Anchor.Distance2D(ch.Centre), 0.05, "centreOffset from the anchor");
            Assert.AreEqual(108f, ch.Centre.PositionX, 0.01f, "east first");
            Assert.IsTrue(ch.RingPositions.All(p => Math.Abs(ch.Centre.Distance2D(p) - tuning.Defense.Radius) < 0.05f), "the ring is around the centre, not the anchor");

            tuning.CentreOffset = 9;
            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out _));
            Assert.AreEqual(9.0, ctx.Anchor.Distance2D(ch.Centre), 0.05, "read from tuning");
        }

        [TestMethod]
        public void TryPlan_AWispProbeRefusal_MovesOnToTheNextCompassPoint()
        {
            var ctx = new TymContext(1, TymChallengeKind.Defense, FakeTymWorld.Anchor(), 30f, new TymTuning());

            // Anything east of x = 107 is blocked: the east circle (to x = 116) and the north-east one (centre x = 104.5, to 112.5) fail, north (x 88..104) fits.
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => p.PositionX > 107f ? "blocked" : null };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);

            Assert.AreEqual(96f, ch.Centre.PositionX, 0.01f);
            Assert.AreEqual(108f, ch.Centre.PositionY, 0.01f, "north");
        }

        // ---- Circle growth with the expected contestants -------------------------------------------------------------------------

        private static DefenseChallenge PlanFor(int expected, Action<TymTuning> tune = null, float eventRadius = 30f, Func<Position, bool> blocked = null, Position anchor = null)
        {
            var t = new TymTuning();
            tune?.Invoke(t);
            var ctx = new TymContext(1, TymChallengeKind.Defense, anchor ?? FakeTymWorld.Anchor(), eventRadius, t) { ExpectedContestants = expected };
            var ch = new DefenseChallenge { Rng = new Random(7), GroundZ = p => 42f, Probe = (w, p, exact) => blocked != null && blocked(p) ? "blocked" : null };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);
            return ch;
        }

        [TestMethod]
        public void CircleRadius_GrowsOneMetrePerContestantPastTwo_AndStopsAtMaxRadius()
        {
            Assert.AreEqual(8.0, PlanFor(0).CircleRadius);
            Assert.AreEqual(8.0, PlanFor(2).CircleRadius, "two contestants keep the base circle");
            Assert.AreEqual(11.0, PlanFor(5).CircleRadius);
            Assert.AreEqual(14.0, PlanFor(10).CircleRadius, "8 + 8 = 16 is capped at maxRadius");
            Assert.AreEqual(14.0, PlanFor(20).CircleRadius);
            Assert.AreEqual(8.0, PlanFor(20, t => t.Defense.RadiusPerContestant = 0).CircleRadius, "0 per contestant is the old fixed circle");
        }

        [TestMethod]
        public void TheWholePlan_FollowsTheEffectiveRadius_RingRespawnRing()
        {
            var ch = PlanFor(10);
            var d = new TymTuning().Defense;

            Assert.IsTrue(ch.RingPositions.All(p => Math.Abs(ch.Centre.Distance2D(p) - 14.0) < 0.05), "ring wisps sit on the grown rim");
            Assert.IsTrue(ch.RespawnPoints.Count > 0);
            Assert.IsTrue(ch.RespawnPoints.All(p => Math.Abs(ch.Centre.Distance2D(p) - (14.0 + d.RespawnRingOffset)) < 0.05), "the respawn ring is measured from the grown rim");
        }

        [TestMethod]
        public void RingWispCount_AtMaxRadius_StaysReasonable()
        {
            var ch = PlanFor(20);
            var ring = new ACE.Server.WorldEvents.Defs.ArenaDef();

            // The ring is ceil(2 pi r / spacing) wisps, floored at RingMin (12) and capped at RingMax (40): 6 at 8 m and 9 at 14 m both floor to 12,
            // so the circle keeps 12 wisps and they sit about 7.3 m apart on the 14 m rim (4.2 m apart at 8 m). The count never exceeds RingMax.
            Assert.AreEqual(ring.RingMin, PlanFor(2).RingPositions.Count);
            Assert.AreEqual(ring.RingMin, ch.RingPositions.Count);
            Assert.IsTrue(ch.RingPositions.Count <= ring.RingMax);
            Assert.IsTrue(2 * Math.PI * 14.0 / ch.RingPositions.Count < 2 * ring.RingSpacing, "adjacent wisps stay well inside two ring spacings");
        }

        [TestMethod]
        public void GrownCircle_TheCircleTheTetherAndEveryRespawnPoint_AreInsideTheProtectedZone()
        {
            // The shipped event radius (60) and the admin one (30), at the most contestants and the largest circle: death protection is the zone.
            foreach (var eventRadius in new[] { 60f, 30f })
            {
                var ctx = new TymContext(1, TymChallengeKind.Defense, FakeTymWorld.Anchor(), eventRadius, new TymTuning()) { ExpectedContestants = 20 };
                var ch = new DefenseChallenge { Rng = new Random(7), GroundZ = p => 42f, Probe = (w, p, exact) => null };

                Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);

                var zone = ZoneLimit(ctx);
                var d = ctx.Tuning.Defense;
                var centre = ctx.Anchor.Distance2D(ch.Centre);

                Assert.AreEqual(14.0, ch.CircleRadius, "event radius " + eventRadius);
                Assert.IsTrue(centre + ch.CircleRadius <= zone, "the whole circle");
                Assert.IsTrue(centre + ch.CircleRadius + DefenseChallenge.EnemyTetherMargin <= zone, "every enemy tether");
                Assert.AreEqual(DefenseChallenge.RespawnPointCount, ch.RespawnPoints.Count, "no respawn point is lost to the zone at the largest circle");
                Assert.IsTrue(ch.RespawnPoints.All(p => p.Distance2D(ctx.Anchor) <= zone - 1.0), "every respawn point, with the edge margin");
                Assert.IsTrue(ch.RingPositions.All(p => p.Distance2D(ctx.Anchor) <= zone));
                Assert.IsTrue(centre + ch.CircleRadius + d.RespawnRingOffset + 1.0 <= zone, "the planning bound, computed: 12 + 14 + 8 + 1 = 35 <= 40");
            }
        }

        [TestMethod]
        public void GrownCircle_NeverReachesPastTheZone_ASmallerEventRadiusCapsIt()
        {
            // Event radius 20 gives a 30 m zone. A grown circle needs centre (12) + radius + max(tether 2, respawn ring 8 + edge 1) <= 30, so 9 m at most.
            var ctx = new TymContext(1, TymChallengeKind.Defense, FakeTymWorld.Anchor(), 20f, new TymTuning()) { ExpectedContestants = 20 };
            var ch = new DefenseChallenge { Rng = new Random(7), GroundZ = p => 42f, Probe = (w, p, exact) => null };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);

            Assert.AreEqual(9.0, ch.CircleRadius, "stepped down 1 m at a time from 14 until the zone covers the respawn ring");
            Assert.AreEqual(12.0, ctx.Anchor.Distance2D(ch.Centre), 0.05, "still centred off the anchor: a smaller circle beats one sitting on the Weave Cache");
            Assert.AreEqual(DefenseChallenge.RespawnPointCount, ch.RespawnPoints.Count);
            Assert.IsTrue(ch.RespawnPoints.All(p => p.Distance2D(ctx.Anchor) <= ZoneLimit(ctx) - 1.0));
        }

        [TestMethod]
        public void GrownCircle_ThatDoesNotFit_StepsDownOneMetreAtATime_AndOnlyFailsWhenTheBaseFails()
        {
            // No wisp may stand more than 24 m from the anchor: the centre is 12 m out, so the circle may be 12 m wide at most.
            var ch = PlanFor(20, blocked: p => p.Distance2D(FakeTymWorld.Anchor()) > 24.0);
            Assert.AreEqual(12.0, ch.CircleRadius, "14 and 13 were refused, 12 fits");
            Assert.AreEqual(12.0, FakeTymWorld.Anchor().Distance2D(ch.Centre), 0.05, "an offset circle, not the anchor fallback");

            // Nothing past 5 m fits, which refuses even the base circle at the anchor fallback (8 m): the plan fails exactly as it always did.
            var ctx = new TymContext(1, TymChallengeKind.Defense, FakeTymWorld.Anchor(), 30f, new TymTuning()) { ExpectedContestants = 20 };
            var none = new DefenseChallenge { Rng = new Random(7), GroundZ = p => 42f, Probe = (w, p, exact) => p.Distance2D(FakeTymWorld.Anchor()) > 5.0 ? "blocked" : null };

            Assert.IsFalse(none.TryPlan(new RecordingWorld(), ctx, out var failure));
            StringAssert.Contains(failure, "blocked");
        }

        [TestMethod]
        public void GrownCircle_NearTheLandblockEdge_GrowsFirst_ThenShrinksUntilItFits()
        {
            // A wide-open tuning (zone 70, circle allowed up to 40 m) so only the landblock edge limits the circle.
            Action<TymTuning> wide = t => { t.Defense.RadiusPerContestant = 10; t.Defense.MaxRadius = 40; };

            Assert.AreEqual(40.0, PlanFor(20, wide, 60f).CircleRadius, "control: mid-block nothing is in the way, so it grows to the 40 m maximum");

            // Anchor 10 m from the north and east edges (x = y = 182 of 192). East, north-east, north, north-west and south-east centres are off the
            // block or have no room; west and south allow 10 m (182 + r <= 192); south-west (173.5, 173.5) allows 18 m (173.5 + r <= 192).
            var anchor = new Position(FakeTymWorld.Cell, 182f, 182f, 42f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);

            var small = PlanFor(2, wide, 60f, anchor: anchor);
            var grown = PlanFor(20, wide, 60f, anchor: anchor);
            var southWest = 182.0 - 12.0 / Math.Sqrt(2);

            Assert.AreEqual(8.0, small.CircleRadius, "two contestants: the base circle");
            Assert.AreEqual(18.0, grown.CircleRadius, "grew toward 40, then stepped down 1 m at a time until a centre had room: 18 fits south-west, 19 does not");
            Assert.AreEqual(southWest, grown.Centre.PositionX, 0.01, "on the south-west compass point, the first whose whole circle fits");
            Assert.AreEqual(southWest, grown.Centre.PositionY, 0.01);
            Assert.IsTrue(DefenseChallenge.AllOnAnchorBlock(anchor, grown.RingPositions));
        }

        [TestMethod, Timeout(10000)]
        public void AbsurdGrowthTuning_IsBoundedByTheZone_AndPlansFast()
        {
            // Event radius 30 -> zone 40; centre 12 + reach 9 leaves 19 m. Whatever the tuning says, the loop starts there, not at the target.
            foreach (var (per, max) in new[] { (1000.0, 100000.0), (1e18, 1e18), (double.MaxValue, double.MaxValue), (double.PositiveInfinity, double.PositiveInfinity) })
            {
                var groundCalls = 0;
                var t = new TymTuning();
                t.Defense.RadiusPerContestant = per;
                t.Defense.MaxRadius = max;
                var ctx = new TymContext(1, TymChallengeKind.Defense, FakeTymWorld.Anchor(), 30f, t) { ExpectedContestants = 20 };
                var ch = new DefenseChallenge { Rng = new Random(7), GroundZ = p => { groundCalls++; return 42f; }, Probe = (w, p, exact) => null };

                Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);
                Assert.AreEqual(19.0, ch.CircleRadius, $"per {per} max {max}");
                Assert.IsTrue(groundCalls < 200, $"{groundCalls} ground probes for per {per} max {max}");
            }

            // An infinite per-contestant times no extra contestants is NaN: the circle is the base.
            var none = PlanFor(2, t => { t.Defense.RadiusPerContestant = double.PositiveInfinity; t.Defense.MaxRadius = double.PositiveInfinity; });
            Assert.AreEqual(8.0, none.CircleRadius);
        }

        [TestMethod]
        public void LeashFloor_ShrinksTheGrownCircle_WhenTheZoneCannotHoldIt()
        {
            // Zone 30 (event radius 20), respawn ring 2 so the respawn ring is not what limits the circle. The leash floor (tether + 1) from a centre
            // 12 m out must end inside the zone less its 1 m margin: 12 + (r + 2 + 1) <= 29, so r <= 14. The circle may be tuned to 40 and still stops there.
            var t = new TymTuning();
            t.Defense.RespawnRingOffset = 2;
            t.Defense.RadiusPerContestant = 10;
            t.Defense.MaxRadius = 40;
            var ctx = new TymContext(1, TymChallengeKind.Defense, FakeTymWorld.Anchor(), 20f, t) { ExpectedContestants = 20 };
            var ch = new DefenseChallenge { Rng = new Random(7), GroundZ = p => 42f, Probe = (w, p, exact) => null };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);

            var centre = ctx.Anchor.Distance2D(ch.Centre);
            var tether = ch.CircleRadius + DefenseChallenge.EnemyTetherMargin;

            Assert.AreEqual(14.0, ch.CircleRadius);
            Assert.IsTrue(centre + TymDefenseRules.LeashRadius(tether, ZoneLimit(ctx), centre) <= ZoneLimit(ctx) - 1.0, "the leash, even at its floor, ends inside the zone");
        }

        [TestMethod]
        public void Leash_AtTheAdminZoneAndMaxRadius_EndsInsideTheZone()
        {
            var guids = Enumerable.Range(1, 20).Select(i => (uint)i).ToArray();
            var r = Rig.Sized(20, true, guids);   // event radius 30 -> zone 40, circle 14 m, centre 12 m out
            var zone = ZoneLimit(r.Ctx);
            var centre = r.Ctx.Anchor.Distance2D(r.Ch.Centre);

            Assert.AreEqual(14.0, r.Ch.CircleRadius);
            Assert.IsTrue(r.World.Created.Count > 0);

            foreach (var c in r.World.Created)
            {
                Assert.AreEqual(27.0, c.HomeRadius.Value, 0.01, "min(2 x tether = 32, zone 40 - centre 12 - 1 = 27)");
                Assert.IsTrue(c.HomeRadius.Value >= c.TetherRadius.Value + 1.0, "the leash stays outside the tether");
                Assert.IsTrue(centre + c.HomeRadius.Value <= zone, "a chase that reaches the leash is still inside the zone");
            }
        }

        [TestMethod]
        public void PendingSpawns_CountAgainstTheLiveCap_UntilTheyEnter()
        {
            var guids = Enumerable.Range(1, 20).Select(i => (uint)i).ToArray();
            var r = Rig.Sized(20, true, guids);
            var d = r.Tuning.Defense;

            foreach (var c in r.World.Created)
                c.Health.Current = 0;               // wave 1 all dead: nothing alive

            Assert.AreEqual(0, r.Ch.LiveEnemies());

            r.World.AutoEnter = false;              // the landblock thread is behind: accepted spawns do not enter yet
            r.Tick(d.IntervalSeconds);              // wave 2: the whole cap, queued

            Assert.AreEqual(2 * d.MaxEnemies, r.EnemySpawns);
            Assert.AreEqual(d.MaxEnemies, r.Ch.LiveEnemies(), "12 queued spawns are 12 live");

            r.Tick(d.IntervalSeconds);              // wave 3: still queued, so no room
            r.Tick(d.IntervalSeconds);

            Assert.AreEqual(2 * d.MaxEnemies, r.EnemySpawns, "no wave stacks on top of spawns that have not entered");

            r.World.ReleasePending();               // they enter now

            Assert.AreEqual(d.MaxEnemies, r.Ch.LiveEnemies(), "the same 12, now in the world");
            Assert.AreEqual(2 * d.MaxEnemies, r.World.Created.Count);
        }

        [TestMethod]
        public void TwentyContestants_AtMaxRadius_EnemiesTetherToTheGrownCircle_AndTheOutRuleUsesIt()
        {
            var guids = Enumerable.Range(1, 20).Select(i => (uint)i).ToArray();
            var r = Rig.Sized(20, true, guids);
            var d = r.Tuning.Defense;

            Assert.AreEqual(14.0, r.Ch.CircleRadius);
            Assert.IsTrue(r.World.Created.Count > 0);

            foreach (var c in r.World.Created)
            {
                Assert.AreEqual(14.0 + DefenseChallenge.EnemyTetherMargin, c.TetherRadius.Value, "the tether follows the grown circle");
                Assert.AreEqual(27.0, c.HomeRadius.Value, 0.01, "the leash is 2 x tether (32) pulled in to end inside the 40 m zone");
                Assert.IsTrue(r.Ch.Centre.Distance2D(c.Location) <= 14.0 + 0.01, "enemies start inside the GROWN circle");
                Assert.IsTrue(r.Ctx.Anchor.Distance2D(r.Ch.Centre) + c.TetherRadius.Value <= ZoneLimit(r.Ctx), "and their tether is inside the protected zone");
            }

            // 13 m out is inside the grown circle (it would be outside the 8 m base); 15 m out is outside it.
            r.Place(1, 13);
            r.Place(2, 15);

            for (var i = 0; i < 8; i++)
                r.Tick(0.5);

            Assert.IsTrue(r.Ctx.IsActiveContestant(1), "inside the grown rim");
            Assert.IsFalse(r.Ctx.IsActiveContestant(2), "outside it past the grace");
            Assert.IsTrue(d.Radius < 13.0, "control: 13 m is outside the base circle");
        }

        [TestMethod]
        public void TwentyContestants_EveryWaveRefillsToMaxEnemies_NeverMoreThanMaxAliveAtOnce()
        {
            var guids = Enumerable.Range(1, 20).Select(i => (uint)i).ToArray();
            var r = Rig.Sized(20, true, guids);
            var d = r.Tuning.Defense;

            Assert.AreEqual(12, d.MaxEnemies);
            Assert.AreEqual(d.MaxEnemies, r.EnemySpawns, "20 x 1 + 2 = 22 wanted, so the first wave is the whole cap, not 22 and not 6 per contestant");

            for (var wave = 1; wave <= 20; wave++)
            {
                foreach (var c in r.World.Created)
                    c.Health.Current = 0;   // everything alive dies between waves

                Assert.AreEqual(0, r.Ch.LiveEnemies(), "all dead before wave " + (wave + 1));

                r.Tick(d.IntervalSeconds);

                Assert.AreEqual(d.MaxEnemies, r.Ch.LiveEnemies(), "wave " + (wave + 1) + " refills the circle up to the cap");
                Assert.AreEqual(d.MaxEnemies * (wave + 1), r.EnemySpawns, "and spawned exactly the cap, not the 22 wanted");
            }
        }

        [TestMethod]
        public void TwentyContestants_StaggeredDeaths_NeverPushTheLiveCountPastMaxEnemies()
        {
            var guids = Enumerable.Range(1, 20).Select(i => (uint)i).ToArray();
            var r = Rig.Sized(20, true, guids);
            var d = r.Tuning.Defense;
            var killed = 0;

            for (var i = 0; i < 24; i++)
            {
                // Kill the oldest few still alive, then tick a wave: it tops the circle up and never past the cap.
                foreach (var c in r.World.Created.Where(c => !c.IsDead).Take(1 + i % 5))
                {
                    c.Health.Current = 0;
                    killed++;
                }

                r.Tick(d.IntervalSeconds);
                Assert.IsTrue(r.Ch.LiveEnemies() <= d.MaxEnemies, "interval " + i);
            }

            Assert.AreEqual(d.MaxEnemies, r.Ch.LiveEnemies());
            Assert.AreEqual(killed + d.MaxEnemies, r.World.Created.Count, "every kill was replaced");
        }

        // ---- Respawn points (planned at Pending, probed, never computed at death) -----------------------------------------------

        private static TymContext RespawnCtx(Action<TymTuning> tune = null)
        {
            var t = new TymTuning();
            tune?.Invoke(t);
            return new TymContext(1, TymChallengeKind.Defense, FakeTymWorld.Anchor(), 30f, t);
        }

        private static double ZoneLimit(TymContext ctx) => TymRun.ZoneRadius(TymChallengeKind.Defense, ctx.Radius, ctx.Tuning);

        [TestMethod]
        public void RespawnPoints_AllClear_TwelveOnARingOutsideTheTether_InsideTheZone_ProbedWithThePlayerSizedWcid()
        {
            var ctx = RespawnCtx();
            var d = ctx.Tuning.Defense;
            var probes = new List<(uint Wcid, Position At)>();
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => { probes.Add((w, p)); return null; } };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);

            Assert.AreEqual(DefenseChallenge.RespawnPointCount, ch.RespawnPoints.Count);
            Assert.AreEqual(DefenseChallenge.RespawnPointCount, probes.Count(p => p.Wcid == d.RespawnProbeWcid), "every candidate is probed with the respawn wcid");

            foreach (var p in ch.RespawnPoints)
            {
                Assert.AreEqual(d.Radius + d.RespawnRingOffset, p.Distance2D(ch.Centre), 0.05, "on the ring around the circle's centre");
                Assert.IsTrue(p.Distance2D(ch.Centre) > d.Radius + 2.0, "outside the enemies' tether (radius + 2)");
                Assert.IsTrue(p.Distance2D(ctx.Anchor) <= ZoneLimit(ctx), "inside the protected zone, so a death there keeps its protection");
                Assert.AreEqual(42f, p.PositionZ, 0.001f);
                Assert.AreEqual(ctx.Anchor.Instance, p.Instance);
            }
        }

        [TestMethod]
        public void RespawnPoints_NoGround_IsDropped_TheRestKept()
        {
            // Ground only east of the anchor: the circle (centre 12 m east) and its wisp ring have it; the respawn points west of x = 96 do not.
            var ctx = RespawnCtx();
            var ch = new DefenseChallenge { GroundZ = p => p.PositionX >= 96f ? 42f : (float?)null, Probe = (w, p, exact) => null };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);

            Assert.IsTrue(ch.RespawnPoints.Count > 0 && ch.RespawnPoints.Count < DefenseChallenge.RespawnPointCount);
            Assert.IsTrue(ch.RespawnPoints.All(p => p.PositionX >= 96f), "a point with no ground is never a respawn point");
        }

        [TestMethod]
        public void RespawnPoints_Obstructed_IsDropped_AndOnlyTheRespawnProbeDecidesIt()
        {
            var ctx = RespawnCtx();
            var respawnWcid = ctx.Tuning.Defense.RespawnProbeWcid;
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => w == respawnWcid && p.PositionY > 100f ? "collides with the environment" : null };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);

            Assert.IsTrue(ch.RespawnPoints.Count > 0 && ch.RespawnPoints.Count < DefenseChallenge.RespawnPointCount);
            Assert.IsTrue(ch.RespawnPoints.All(p => p.PositionY <= 100f), "an obstructed point is dropped");
            Assert.IsTrue(ch.RingPositions.Count > 0, "the circle itself still planned: a respawn refusal never fails the plan");
        }

        [TestMethod]
        public void RespawnPoints_OffTheAnchorLandblock_IsDropped()
        {
            // A zone as wide as the world and a ring 80 m out: the east points leave the landblock (x past 191.5), the rest are kept.
            var ctx = RespawnCtx(t => { t.ZoneExtraRadius = 500; t.Defense.RespawnRingOffset = 80; });
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => null };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);

            Assert.IsTrue(ch.RespawnPoints.Count > 0 && ch.RespawnPoints.Count < DefenseChallenge.RespawnPointCount, $"{ch.RespawnPoints.Count} kept");
            Assert.IsTrue(ch.RespawnPoints.All(p => p.PositionX >= 0.5f && p.PositionX <= 191.5f && p.PositionY >= 0.5f && p.PositionY <= 191.5f));
            Assert.IsTrue(ch.RespawnPoints.All(p => LiveTymWorld.OnAnchorBlock(ctx.Anchor, p)));
        }

        [TestMethod]
        public void RespawnPoints_OutsideTheProtectedZone_IsDropped_HorizontallyAndVertically()
        {
            // A 20 m ring puts the farthest east points 40 m from the anchor, past the 39 m zone limit (event radius 30 + 10, less the edge margin).
            var wide = RespawnCtx(t => t.Defense.RespawnRingOffset = 20);
            var chWide = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => null };

            Assert.IsTrue(chWide.TryPlan(new RecordingWorld(), wide, out var failure), failure);
            Assert.IsTrue(chWide.RespawnPoints.Count > 0 && chWide.RespawnPoints.Count < DefenseChallenge.RespawnPointCount);
            Assert.IsTrue(chWide.RespawnPoints.All(p => p.Distance2D(wide.Anchor) <= ZoneLimit(wide) - 1.0), "every kept point is inside the zone cylinder");

            // Ground 15 m above the anchor east of the circle's centre: past the 10 m band, so those points are dropped.
            var tall = RespawnCtx();
            var chTall = new DefenseChallenge { GroundZ = p => p.PositionX > 110f && p.PositionY > 120f ? 42f + 15f : 42f, Probe = (w, p, exact) => null };

            Assert.IsTrue(chTall.TryPlan(new RecordingWorld(), tall, out failure), failure);
            Assert.IsTrue(chTall.RespawnPoints.All(p => Math.Abs(p.PositionZ - tall.Anchor.PositionZ) <= tall.Tuning.ZoneExtraRadius), "inside the zone's height band");
        }

        [TestMethod]
        public void RespawnPoints_NoneClear_StillPlansTheContest_AndADeathFallsBackToTheLifestone()
        {
            var ctx = RespawnCtx();
            var respawnWcid = ctx.Tuning.Defense.RespawnProbeWcid;
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => w == respawnWcid ? "collides" : null };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);
            Assert.AreEqual(0, ch.RespawnPoints.Count);

            ctx.Admit(new uint[] { A });
            ch.Start(new RecordingWorld(), ctx);

            Assert.IsNull(ch.RespawnFor(A, ch.Centre), "no point, so the normal destination");
        }

        [TestMethod]
        public void RespawnFor_PicksThePlannedPointNearestTheDeath_OnlyForAContestantInTheZone_AndNotAfterCleanup()
        {
            var ctx = RespawnCtx();
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => null };
            var world = new RecordingWorld();

            Assert.IsTrue(ch.TryPlan(world, ctx, out var failure), failure);

            ctx.Admit(new uint[] { A, B });
            ch.Start(world, ctx);

            // Died east of the circle, and again west of it: each gets the planned point closest to where they fell.
            foreach (var death in new[] { ch.Centre.PositionX + 3, ch.Centre.PositionX - 3 })
            {
                var at = FakeTymWorld.At(death - FakeTymWorld.Anchor().PositionX, ch.Centre.PositionY - FakeTymWorld.Anchor().PositionY);
                var expected = ch.RespawnPoints.OrderBy(p => at.Distance2D(p)).First();
                var got = ch.RespawnFor(A, at);

                Assert.IsNotNull(got);
                Assert.AreEqual(expected.PositionX, got.PositionX, 0.001f);
                Assert.AreEqual(expected.PositionY, got.PositionY, 0.001f);
                Assert.IsTrue(got.Distance2D(ctx.Anchor) <= ZoneLimit(ctx), "the respawn is inside the zone");
            }

            var eastPoint = ch.RespawnFor(A, FakeTymWorld.At(30, 0));
            var westPoint = ch.RespawnFor(A, FakeTymWorld.At(-30, 0));
            Assert.IsTrue(eastPoint.PositionX > westPoint.PositionX, "a death on the east side picks a point east of the west side's");
            Assert.IsNull(ch.RespawnFor(99, ch.Centre), "a non-contestant keeps the lifestone");
            Assert.IsNull(ch.RespawnFor(A, FakeTymWorld.At(200, 0)), "a death outside the protected zone keeps the lifestone");
            Assert.IsNull(ch.RespawnFor(A, null));

            ch.Cleanup(world, ctx);

            Assert.IsNull(ch.RespawnFor(A, ch.Centre), "a finished contest no longer redirects deaths");
        }

        [TestMethod]
        public void TryPlan_TheProbeIsGivenTheWispWcid_AtEveryRingPoint_AndPlanningSpawnsNothing()
        {
            var probed = new List<(uint Wcid, Position At)>();
            var world = new RecordingWorld();
            var ctx = new TymContext(1, TymChallengeKind.Defense, FakeTymWorld.Anchor(), 30f, new TymTuning());
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => { probed.Add((w, p)); return null; } };

            Assert.IsTrue(ch.TryPlan(world, ctx, out _));

            var ringProbes = probed.Where(p => p.Wcid == ctx.Tuning.Defense.WispWcid).ToList();

            Assert.AreEqual(ch.RingPositions.Count, ringProbes.Count, "one wisp probe per ring point (the respawn points are probed with their own wcid)");
            Assert.IsTrue(probed.All(p => p.Wcid == ctx.Tuning.Defense.WispWcid || p.Wcid == ctx.Tuning.Defense.RespawnProbeWcid));
            Assert.AreEqual(0, world.Spawns.Count);
        }

        [TestMethod]
        public void TryPlan_NoCompassPointFits_FallsBackToTheAnchor()
        {
            var ctx = new TymContext(1, TymChallengeKind.Defense, FakeTymWorld.Anchor(), 30f, new TymTuning());

            // Only a circle on the anchor passes: a ring point more than the radius + 0.5 from the anchor is blocked.
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => ctx.Anchor.Distance2D(p) > 8.5f ? "blocked" : null };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);

            Assert.AreEqual(96f, ch.Centre.PositionX, 0.01f);
            Assert.AreEqual(96f, ch.Centre.PositionY, 0.01f);
        }

        [TestMethod]
        public void TryPlan_RingBlockedEverywhere_IsRefusedWithTheReason()
        {
            var ctx = new TymContext(1, TymChallengeKind.Defense, FakeTymWorld.Anchor(), 30f, new TymTuning());
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => "no landcell" };

            Assert.IsFalse(ch.TryPlan(new RecordingWorld(), ctx, out var failure));
            StringAssert.Contains(failure, "no landcell");
        }

        [TestMethod]
        public void Start_BuildsTheCircleAroundTheCentre_AndTheEnemiesInsideIt()
        {
            var r = new Rig(A, B);

            Assert.AreEqual(12f, r.CentreEast, 0.01f);
            Assert.IsTrue(r.World.Spawns.Where(s => s.Wcid == r.Tuning.Defense.WispWcid).All(s => Math.Abs(r.Ch.Centre.Distance2D(s.At) - r.Tuning.Defense.Radius) < 0.05f));
            Assert.IsTrue(r.World.Spawns.Where(s => s.Wcid != r.Tuning.Defense.WispWcid).All(s => r.Ch.Centre.Distance2D(s.At) <= r.Tuning.Defense.Radius + 0.01f), "enemies start inside the CENTRED circle");
        }

        [TestMethod]
        public void InsideIsMeasuredFromTheCentre_NotTheAnchor()
        {
            var r = Rig.WithEnter(0, A, B);

            r.World.Inner.Players[A].Location = FakeTymWorld.At(0);   // standing on the anchor: 12 m from the circle's centre
            r.Tick(0.5);
            r.Tick(2.5);

            Assert.IsTrue(r.Ctx.Eliminated.Contains(A), "the anchor is outside the circle that now stands off it");
            Assert.IsTrue(r.Ctx.IsActiveContestant(B), "control: the one in the circle stays in");
        }

        [TestMethod]
        public void TryPlan_IndoorAnchor_IsRefused()
        {
            var indoor = new Position(0x016C0105, 10f, 10f, 0f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);
            var ctx = new TymContext(1, TymChallengeKind.Defense, indoor, 30f, new TymTuning());
            var ch = new DefenseChallenge { GroundZ = p => 0f, Probe = (w, p, exact) => null };

            Assert.IsFalse(ch.TryPlan(new RecordingWorld(), ctx, out var failure));
            StringAssert.Contains(failure, "indoors");
        }

        [TestMethod]
        public void TryPlan_NoEnemyWcids_IsRefused()
        {
            var tuning = new TymTuning();
            tuning.Defense.EnemyWcids = Array.Empty<uint>();
            var ctx = new TymContext(1, TymChallengeKind.Defense, FakeTymWorld.Anchor(), 30f, tuning);

            Assert.IsFalse(new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => null }.TryPlan(new RecordingWorld(), ctx, out _));
        }

        [TestMethod]
        public void AllOnAnchorBlock_RejectsOneOffPoint()
        {
            var anchor = FakeTymWorld.Anchor();
            var off = new Position(0x016D0025, 5f, 5f, 42f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);

            Assert.IsTrue(DefenseChallenge.AllOnAnchorBlock(anchor, new[] { FakeTymWorld.At(3), FakeTymWorld.At(-3) }));
            Assert.IsFalse(DefenseChallenge.AllOnAnchorBlock(anchor, new[] { FakeTymWorld.At(3), off }));
        }

        // ---- Height: the zone is a band around the anchor, so the circle must sit inside it ----

        /// <summary>Plans a Defense contest over ground that is flat at the anchor's height except where <paramref name="rise"/> says otherwise.</summary>
        private static DefenseChallenge PlanOver(Func<Position, float> rise, out TymContext ctx, Action<TymTuning> tune = null)
        {
            ctx = RespawnCtx(tune);
            var ch = new DefenseChallenge { GroundZ = p => 42f + rise(p), Probe = (w, p, exact) => null };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);
            return ch;
        }

        private static bool Near(Position p, float x, float y) => Math.Abs(p.PositionX - x) < 0.5f && Math.Abs(p.PositionY - y) < 0.5f;

        [TestMethod]
        public void TryPlan_ACentreOnASlopePastTheZoneBandLessABodyMargin_IsRefused_TheNextCompassPointIsTaken()
        {
            // The east point (12 m east: the first compass point) has ground 12 m above the anchor: a death there is outside the +/- 10 m band.
            var control = PlanOver(p => 0f, out _);
            Assert.AreEqual(108f, control.Centre.PositionX, 0.01f, "control: flat ground keeps the first compass point (east)");

            var sloped = PlanOver(p => Near(p, 108f, 96f) ? 12f : 0f, out var ctx);

            Assert.IsTrue(Math.Abs(sloped.Centre.PositionX - 108f) > 1f || Math.Abs(sloped.Centre.PositionY - 96f) > 1f, "the east point was not taken");
            Assert.AreEqual(104.5f, sloped.Centre.PositionX, 0.05f, "north-east, the next compass point");
            Assert.IsTrue(Math.Abs(sloped.Centre.PositionZ - ctx.Anchor.PositionZ) <= TymRun.HeightLimit(ctx.Tuning));
        }

        [TestMethod]
        public void TryPlan_TheHeightLimitIsTheBandLessTwoMetres_NotTheBand()
        {
            // 7 m up is inside the limit (10 - 2), 9 m is inside the band but not the limit: the margin is what keeps a jump from leaving the band.
            Assert.AreEqual(8f, TymRun.HeightLimit(new TymTuning()), 0.001f);
            Assert.AreEqual(108f, PlanOver(p => Near(p, 108f, 96f) ? 7f : 0f, out _).Centre.PositionX, 0.01f, "7 m: kept");
            Assert.AreEqual(104.5f, PlanOver(p => Near(p, 108f, 96f) ? 9f : 0f, out _).Centre.PositionX, 0.05f, "9 m: refused");
        }

        [TestMethod]
        public void TryPlan_ARingPointOnASlopePastTheLimit_RefusesThatCircle()
        {
            // Only the east edge of the east circle climbs; its centre is level. The north-east circle never reaches x >= 114.5.
            var flat = PlanOver(p => 0f, out _);
            Assert.IsTrue(flat.RingPositions.Any(p => p.PositionX >= 114.5f), "control: the east circle has wisps on that edge, so the slope matters to it");

            var sloped = PlanOver(p => p.PositionX >= 114.5f ? 12f : 0f, out _);

            Assert.AreEqual(104.5f, sloped.Centre.PositionX, 0.05f, "the east circle was refused for its ring, the next point taken");
            Assert.IsTrue(sloped.RingPositions.All(p => Math.Abs(p.PositionZ - 42f) <= 8f));
        }

        [TestMethod]
        public void TryPlan_EveryCompassPointOnASlope_AndTheAnchorToo_FailsTheContestWithTheHeightReason()
        {
            var ctx = RespawnCtx();
            var ch = new DefenseChallenge { GroundZ = p => p.Distance2D(ctx.Anchor) > 1f ? 42f + 12f : 42f, Probe = (w, p, exact) => null };

            // The anchor itself is level but its ring is not: nothing fits, and the reason names the height.
            Assert.IsFalse(ch.TryPlan(new RecordingWorld(), ctx, out var failure));
            StringAssert.Contains(failure, "protected zone's height");
        }

        [TestMethod]
        public void RespawnPoints_OnASlopePastTheLimit_AreDropped_EvenInsideTheBand()
        {
            // Points 9 m up are inside the 10 m band but outside the limit; only the north ring of the respawn points climbs (the circle itself is level).
            var ch = PlanOver(p => p.PositionY > 106f ? 9f : 0f, out _);

            Assert.IsTrue(ch.RespawnPoints.Count > 0 && ch.RespawnPoints.Count < DefenseChallenge.RespawnPointCount, "some, not all, were dropped");
            Assert.IsTrue(ch.RespawnPoints.All(p => Math.Abs(p.PositionZ - 42f) <= 8f), "every kept point is within the height limit");
        }

        // ---- The respawn probe must test the exact point ----

        [TestMethod]
        public void TryPlan_RespawnPointsAreProbedForAnExactFit_WispsAreNot()
        {
            var ctx = RespawnCtx();
            var seen = new List<(uint Wcid, bool Exact)>();
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => { seen.Add((w, exact)); return null; } };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);

            var respawn = seen.Where(s => s.Wcid == ctx.Tuning.Defense.RespawnProbeWcid).ToList();
            var wisp = seen.Where(s => s.Wcid == ctx.Tuning.Defense.WispWcid).ToList();

            Assert.AreEqual(DefenseChallenge.RespawnPointCount, respawn.Count);
            Assert.IsTrue(respawn.All(s => s.Exact), "a respawn is a teleport to those coordinates: a slid placement is not a clear point");
            Assert.IsTrue(wisp.Count > 0 && wisp.All(s => !s.Exact), "a wisp enters wherever placement lands it");
        }

        [TestMethod]
        public void RespawnPoints_APointThatOnlyFitsAfterASlide_IsDropped()
        {
            // A probe standing in for physics: a point south of y = 100 is inside an obstruction a slide would clear, so only an exact test refuses it.
            var ctx = RespawnCtx();
            var ch = new DefenseChallenge
            {
                GroundZ = p => 42f,
                Probe = (w, p, exact) => exact && w == ctx.Tuning.Defense.RespawnProbeWcid && p.PositionY < 100f ? "does not land exactly" : null,
            };

            Assert.IsTrue(ch.TryPlan(new RecordingWorld(), ctx, out var failure), failure);

            Assert.IsTrue(ch.RespawnPoints.Count > 0 && ch.RespawnPoints.Count < DefenseChallenge.RespawnPointCount);
            Assert.IsTrue(ch.RespawnPoints.All(p => p.PositionY >= 100f));
        }

        // ---- A death just across the landblock edge, inside the zone ----

        [TestMethod]
        public void RespawnFor_ADeathOnTheNeighbouringLandblock_InsideTheZone_StillGetsAPoint_ADifferentInstanceDoesNot()
        {
            // The anchor is 22 m from the east edge of its landblock (landblock 0x016C; the next one east is 0x026C): the zone reaches it.
            var anchor = new Position(0x016C0025, 170f, 96f, 42f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);
            var ctx = new TymContext(1, TymChallengeKind.Defense, anchor, 30f, new TymTuning());
            var ch = new DefenseChallenge { GroundZ = p => 42f, Probe = (w, p, exact) => null };
            var world = new RecordingWorld();

            Assert.IsTrue(ch.TryPlan(world, ctx, out var failure), failure);
            Assert.IsTrue(ch.RespawnPoints.Count > 0);

            ctx.Admit(new uint[] { A });
            ch.Start(world, ctx);

            var across = new Position(0x026C0025, 2f, 96f, 42f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);
            Assert.IsTrue(across.Distance2D(anchor) <= ZoneLimit(ctx), "control: the death is inside the zone, on the next landblock");

            var got = ch.RespawnFor(A, across);
            Assert.IsNotNull(got);
            Assert.AreEqual(ch.RespawnPoints.OrderBy(p => across.Distance2D(p)).First().PositionX, got.PositionX, 0.001f, "the nearest point");

            var otherInstance = new Position(0x026C0025, 2f, 96f, 42f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance + 1);
            Assert.IsNull(ch.RespawnFor(A, otherInstance), "another instance is another world");
            Assert.IsNull(ch.RespawnFor(A, new Position(0x026C0025, 60f, 96f, 42f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance)), "past the zone, still the lifestone");
        }

        [TestMethod]
        public void RuleLine_IsAscii_AndSpoilerFree()
        {
            var line = new DefenseChallenge().RuleLine;

            Assert.IsTrue(line.All(c => c >= 0x20 && c < 0x7F), "ASCII only");
            Assert.AreEqual("Defense: get inside the circle when it appears and stay there. Enemies pour in and grow stronger. Leave the circle or fall and you are out. Last one standing wins.", line);
            Assert.AreEqual(TymChallengeKind.Defense, new DefenseChallenge().Kind);
        }

        [TestMethod]
        public void Registry_FindsTheDefenseChallenge()
        {
            var made = TymChallenges.Create(TymChallengeKind.Defense);

            Assert.IsNotNull(made);
            Assert.IsInstanceOfType(made, typeof(DefenseChallenge));
        }
    }
}
