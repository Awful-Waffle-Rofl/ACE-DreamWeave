using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.TestYourMight;
using ACE.Server.TestYourMight.Challenges;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>
    /// The Power challenge against a scripted world: what it spawns and when, whose damage it reads off the drudge's real DamageHistory
    /// (pets credited to their owners, strangers and leavers ignored), and how ties and the timer resolve. The live landblock queue, the
    /// physics probe and the client are not reachable here; they are the PR's how-to-test line.
    /// </summary>
    [TestClass]
    public class PowerChallengeTests
    {
        private static uint nextGuid = 0x7F6E0000;
        private static uint nextWcid = 996100;
        private static uint nextPlayerGuid = 0x50000900;

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Guid>k__BackingField")]
        private static extern ref ObjectGuid GuidField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Biota>k__BackingField")]
        private static extern ref ACE.Entity.Models.Biota BiotaField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "BiotaDatabaseLock")]
        private static extern ref ReaderWriterLockSlim BiotaLockField(WorldObject wo);

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();

            // A bare Player is created below, and DamageHistory.Add reaches Player statics (OnPvpDamageRecorded).
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();
        }

        // ---- fixtures ------------------------------------------------------------------------------------------------------

        /// <summary>A Player that was never constructed (its constructor needs the auth database), with a guid and a name.</summary>
        private static Player BarePlayer(string name)
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            GuidField(player) = new ObjectGuid(nextPlayerGuid++);
            BiotaField(player) = new ACE.Entity.Models.Biota
            {
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, name } },
            };
            BiotaLockField(player) = new ReaderWriterLockSlim();
            return player;
        }

        private static CombatPet Pet(Player owner)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.CombatPet,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, owner.Name + "'s Pet" } },
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesAttribute2nd = Vitals(),
            };

            var pet = new CombatPet(weenie, new ObjectGuid(nextGuid++));
            pet.P_PetOwner = owner;
            return pet;
        }

        // The real drudge holds 1,000,000,000 health (content row 1008950); this fixture uses 100,000,000, still big enough that no hit in a test is clamped.
        private static Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> Vitals() =>
            new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100_000_000 } };

        private static Creature Drudge()
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Colossal Target Drudge" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesAttribute2nd = Vitals(),
            };

            var creature = new Creature(weenie, new ObjectGuid(nextGuid++));
            creature.Health.Current = creature.Health.MaxValue;
            return creature;
        }

        /// <summary>A direct hit in the order every damage sink uses: write the vital, then record the applied figure.</summary>
        private static void Hit(Creature victim, WorldObject attacker, uint amount)
        {
            var applied = (uint)-victim.UpdateVitalDelta(victim.Health, -(int)amount);
            victim.DamageHistory.Add(attacker, DamageType.Pierce, applied);
        }

        /// <summary>
        /// The scripted world: <see cref="FakeTymWorld"/> for everything a challenge reads, with the two members the challenge acts through
        /// made live. The anchor queue runs its work inline (and counts it), and Spawn builds a real drudge Creature and calls the hooks in the
        /// order the live Spawn does (beforeEnter, then afterEnter), so the scale-before-enter ordering and the entry time are observable.
        /// </summary>
        private sealed class Queued : ITymWorld
        {
            public readonly FakeTymWorld Inner = new FakeTymWorld();
            public readonly List<(uint Wcid, Position At)> Spawns = new List<(uint, Position)>();
            public readonly List<string> Events = new List<string>();
            public readonly List<uint> Destroyed = new List<uint>();
            public Creature Drudge;
            public int QueueRuns;
            public int QueueOffers;

            /// <summary>False: Spawn refuses (as a dead contest or an off-block anchor does).</summary>
            public bool SpawnAccepted = true;

            /// <summary>False: the queue drops what it is given (the contest is closing, or the landblock is gone).</summary>
            public bool QueueAccepts = true;

            /// <summary>True: the drudge enters at once. False: the hooks are held until <see cref="EnterNow"/>.</summary>
            public bool AutoEnter = true;

            /// <summary>True: the queue keeps what it is given until <see cref="RunHeld"/> (a landblock thread running behind).</summary>
            public bool HoldQueue;

            private readonly List<Action> held = new List<Action>();
            private Action pendingEnter;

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
            public ACE.Server.Entity.Landblock AnchorLandblock(Position anchor) => null;
            public IReadOnlyList<uint> PlayersNear(Position at, float radius) => Inner.PlayersNear(at, radius);
            public TymGates RosterGates() => Inner.RosterGates();
            public TymCandidate? CandidateOf(uint guid) => Inner.CandidateOf(guid);
            public void GrantCrate(uint guid, string profile, double multiplier) => Inner.GrantCrate(guid, profile, multiplier);
            public void PlayEffectFor(uint playerGuid, uint objectGuid, ACE.Entity.Enum.PlayScript script) => Inner.PlayEffectFor(playerGuid, objectGuid, script);

            public void OnAnchorQueue(uint contestId, Action work)
            {
                QueueOffers++;

                if (!QueueAccepts)
                    return;

                if (HoldQueue)
                {
                    held.Add(work);
                    return;
                }

                QueueRuns++;
                work();
            }

            public void RunHeld()
            {
                var work = held.ToList();
                held.Clear();

                foreach (var w in work)
                {
                    QueueRuns++;
                    w();
                }
            }

            public bool Spawn(uint contestId, uint wcid, Position at, Action<WorldObject> beforeEnter, Action<WorldObject> afterEnter = null)
            {
                Spawns.Add((wcid, at));

                if (!SpawnAccepted)
                    return false;

                var drudge = PowerChallengeTests.Drudge();

                void Enter()
                {
                    beforeEnter?.Invoke(drudge);
                    Events.Add($"before-enter scale={drudge.ObjScale}");
                    Events.Add("enter");
                    Drudge = drudge;
                    afterEnter?.Invoke(drudge);
                }

                if (AutoEnter)
                    Enter();
                else
                    pendingEnter = Enter;

                return true;
            }

            public void EnterNow()
            {
                var enter = pendingEnter;
                pendingEnter = null;
                enter();
            }

            public void DestroyAll(uint contestId)
            {
                Destroyed.Add(contestId);
                Inner.DestroyAll(contestId);
            }
        }

        private sealed class Rig
        {
            public readonly Queued World = new Queued();
            public readonly TymTuning Tuning = TymTuning.Parse("{}", out _);
            public readonly PowerChallenge Challenge;
            public readonly TymContext Ctx;
            public readonly List<Player> Players = new List<Player>();

            public Rig(int contestants = 3, Func<Func<uint, WorldObject>, uint, Position, string> probe = null)
            {
                Challenge = probe == null ? new PowerChallenge() : new PowerChallenge(probe, _ => PowerChallengeTests.Drudge());
                Challenge.GroundFor = _ => (x, y) => 42f;   // flat ground: the production ground needs a real landblock
                Ctx = new TymContext(1, TymChallengeKind.Power, FakeTymWorld.Anchor(), 25f, Tuning);

                for (var i = 0; i < contestants; i++)
                    Players.Add(BarePlayer("Contender" + i));

                Ctx.Admit(Players.Select(p => p.Guid.Full));
            }

            public Creature Drudge => World.Drudge;

            public void Start()
            {
                Ctx.StartedAt = World.Inner.Clock;
                Challenge.Start(World, Ctx);
            }

            /// <summary>Advances the clock and runs one challenge tick.</summary>
            public TymTickResult Tick(double seconds = 1)
            {
                World.Inner.Clock += seconds;
                return Challenge.Tick(World, Ctx, World.Inner.Clock);
            }

            public IReadOnlyList<TymPlace> Rank(Func<uint, bool> online = null) => Challenge.Rank(Ctx, online ?? (_ => true));

            /// <summary>Ticks one second at a time until the challenge finishes, up to a bound. Returns the ticks it took.</summary>
            public int RunToFinish(int bound = 200)
            {
                for (var i = 1; i <= bound; i++)
                    if (Tick() == TymTickResult.Finished)
                        return i;

                Assert.Fail("the challenge never finished");
                return -1;
            }
        }

        // ---- pure aggregation ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void PetDamage_CreditedToOwner_NonContestantIgnored()
        {
            var contestants = new HashSet<uint> { 1, 2 };
            var damage = new List<(uint attacker, uint? petOwner, double dmg)>
            {
                (1, null, 100),    // contestant 1, direct
                (50, 1, 40),       // a pet of contestant 1: credited to 1
                (2, null, 70),     // contestant 2
                (3, null, 9999),   // a stranger: ignored
                (51, 3, 9999),     // a pet of a stranger: ignored
                (52, 2, 5),        // a pet of contestant 2
            };

            var totals = PowerChallenge.Aggregate(damage, contestants);

            Assert.AreEqual(2, totals.Count);
            Assert.AreEqual(140.0, totals[1]);
            Assert.AreEqual(75.0, totals[2]);
            Assert.IsFalse(totals.ContainsKey(3));
            Assert.IsFalse(totals.ContainsKey(50), "the pet itself is never a score holder");
        }

        [TestMethod]
        public void Aggregate_PetOfAContestant_IsNotCountedAsItsOwnAttacker()
        {
            // The pet's guid being in the roster by accident must not double-credit: credit goes to the owner alone.
            var totals = PowerChallenge.Aggregate(new[] { ((uint)1, (uint?)2, 10.0) }, new HashSet<uint> { 1, 2 });

            Assert.AreEqual(1, totals.Count);
            Assert.AreEqual(10.0, totals[2]);
        }

        [TestMethod]
        public void Aggregate_ZeroAndNegativeDamage_AreDropped()
        {
            var totals = PowerChallenge.Aggregate(new[] { ((uint)1, (uint?)null, 0.0), ((uint)2, (uint?)null, -4.0) }, new HashSet<uint> { 1, 2 });

            Assert.AreEqual(0, totals.Count);
        }

        // ---- reading the drudge's real DamageHistory -------------------------------------------------------------------------

        [TestMethod]
        public void ReadTotals_RealDamageHistory_CreditsPetsToTheirOwners_AndStrangersAreDropped()
        {
            var owner = BarePlayer("Owner");
            var direct = BarePlayer("Direct");
            var stranger = BarePlayer("Stranger");
            var drudge = Drudge();

            Hit(drudge, owner, 100);
            Hit(drudge, Pet(owner), 60);
            Hit(drudge, direct, 120);
            Hit(drudge, stranger, 500);
            Hit(drudge, Pet(stranger), 500);

            var totals = PowerChallenge.Aggregate(PowerChallenge.ReadTotals(drudge), new HashSet<uint> { owner.Guid.Full, direct.Guid.Full });

            Assert.AreEqual(2, totals.Count);
            Assert.AreEqual(160.0, totals[owner.Guid.Full], "100 direct + 60 by the pet");
            Assert.AreEqual(120.0, totals[direct.Guid.Full]);
        }

        [TestMethod]
        public void ReadTotals_PetWhoseOwnerIsGone_CreditsNobody()
        {
            var owner = BarePlayer("Owner");
            var pet = Pet(owner);
            var drudge = Drudge();

            Hit(drudge, pet, 80);
            drudge.DamageHistory.TotalDamage.Values.Single().PetOwner.SetTarget(null);

            var totals = PowerChallenge.Aggregate(PowerChallenge.ReadTotals(drudge), new HashSet<uint> { owner.Guid.Full });

            Assert.AreEqual(0, totals.Count);
        }

        [TestMethod]
        public void ReadTotals_NullCreature_IsEmpty()
        {
            Assert.AreEqual(0, PowerChallenge.ReadTotals(null).Count);
        }

        // ---- the board: ReachedAt and ties ------------------------------------------------------------------------------------

        [TestMethod]
        public void ReachedAt_UpdatesOnlyOnChange()
        {
            var board = new PowerChallenge.PowerBoard();
            var totals = new Dictionary<uint, double> { [1] = 100 };

            board.Update(totals, 10, _ => true);
            board.Update(totals, 20, _ => true);   // the same total: the time stays
            Assert.AreEqual(10.0, board.Scores(_ => true, _ => 0).Single().ReachedAt, "an unchanged total keeps its time");

            board.Update(new Dictionary<uint, double> { [1] = 130 }, 30, _ => true);
            var score = board.Scores(_ => true, _ => 0).Single();

            Assert.AreEqual(130.0, score.Total);
            Assert.AreEqual(30.0, score.ReachedAt, "a changed total takes the new time");
        }

        [TestMethod]
        public void Board_IneligibleGuid_IsNeverRecorded()
        {
            var board = new PowerChallenge.PowerBoard();

            board.Update(new Dictionary<uint, double> { [1] = 100, [2] = 100 }, 5, g => g == 1);

            Assert.AreEqual(1u, board.Scores(_ => true, _ => 0).Single().Guid);
        }

        [TestMethod]
        public void Tie_EarlierReach_Wins()
        {
            var rig = new Rig(3);
            var a = rig.Players[0];
            var b = rig.Players[1];

            rig.Start();

            // B reaches 100 first; A gets to 100 a few seconds later; both then sit on the same total.
            Hit(rig.Drudge, b, 100);
            rig.Tick();
            rig.Tick();
            Hit(rig.Drudge, a, 100);
            rig.Tick();
            rig.Tick();

            var places = rig.Rank();

            Assert.AreEqual(2, places.Count);
            Assert.AreEqual(new TymPlace(b.Guid.Full, 1), places[0], "same total, B got there first");
            Assert.AreEqual(new TymPlace(a.Guid.Full, 2), places[1]);
        }

        [TestMethod]
        public void Tie_ReachedTogether_FallsToArrivalOrder()
        {
            var rig = new Rig(3);
            var first = rig.Players[0];
            var second = rig.Players[1];

            rig.Start();

            Hit(rig.Drudge, second, 100);
            Hit(rig.Drudge, first, 100);
            rig.Tick();

            var places = rig.Rank();

            Assert.AreEqual(first.Guid.Full, places[0].Guid, "read in one snapshot: the earlier admitted wins");
        }

        // ---- contestants only ------------------------------------------------------------------------------------------------

        [TestMethod]
        public void NonContestantDamage_IsIgnored_EvenWhenItIsTheMost()
        {
            var rig = new Rig(2);
            var stranger = BarePlayer("Stranger");

            rig.Start();

            Hit(rig.Drudge, stranger, 9000);
            Hit(rig.Drudge, Pet(stranger), 9000);
            Hit(rig.Drudge, rig.Players[0], 10);
            rig.Tick();

            var places = rig.Rank();

            Assert.AreEqual(1, places.Count);
            Assert.AreEqual(new TymPlace(rig.Players[0].Guid.Full, 1), places[0]);
        }

        [TestMethod]
        public void PetDamage_CountsForItsOwner_InTheRanking()
        {
            var rig = new Rig(3);
            var owner = rig.Players[0];
            var plain = rig.Players[1];

            rig.Start();

            Hit(rig.Drudge, owner, 50);
            Hit(rig.Drudge, Pet(owner), 60);     // the owner's 110 beats...
            Hit(rig.Drudge, plain, 100);         // ...a plain 100
            rig.Tick();

            var places = rig.Rank();

            Assert.AreEqual(owner.Guid.Full, places[0].Guid);
            Assert.AreEqual(plain.Guid.Full, places[1].Guid);
        }

        [TestMethod]
        public void LeftOrEliminatedContestant_NeverScores()
        {
            var rig = new Rig(3);
            var leaver = rig.Players[0];
            var out_ = rig.Players[1];
            var stays = rig.Players[2];

            rig.Start();

            Hit(rig.Drudge, leaver, 900);
            Hit(rig.Drudge, out_, 800);
            Hit(rig.Drudge, stays, 10);
            rig.Ctx.MarkLeft(leaver.Guid.Full);
            rig.Ctx.Eliminate(out_.Guid.Full);
            rig.Tick();

            var places = rig.Rank();

            Assert.AreEqual(1, places.Count);
            Assert.AreEqual(stays.Guid.Full, places[0].Guid);
        }

        [TestMethod]
        public void ContestantWhoLeavesAfterScoring_IsDroppedFromTheRanking()
        {
            var rig = new Rig(3);
            var leaver = rig.Players[0];
            var stays = rig.Players[1];

            rig.Start();

            Hit(rig.Drudge, leaver, 900);
            Hit(rig.Drudge, stays, 10);
            rig.Tick();
            Assert.AreEqual(leaver.Guid.Full, rig.Rank()[0].Guid, "control: ahead before leaving");

            rig.Ctx.MarkLeft(leaver.Guid.Full);

            Assert.AreEqual(stays.Guid.Full, rig.Rank()[0].Guid);
        }

        [TestMethod]
        public void OfflineWinner_PassesThePlaceDown()
        {
            var rig = new Rig(3);

            rig.Start();

            Hit(rig.Drudge, rig.Players[0], 300);
            Hit(rig.Drudge, rig.Players[1], 200);
            Hit(rig.Drudge, rig.Players[2], 100);
            rig.Tick();

            var places = rig.Rank(g => g != rig.Players[0].Guid.Full);

            Assert.AreEqual(rig.Players[1].Guid.Full, places[0].Guid);
            Assert.AreEqual(rig.Players[2].Guid.Full, places[1].Guid);
        }

        [TestMethod]
        public void NobodyHit_NobodyPlaces()
        {
            var rig = new Rig(2);

            rig.Start();
            rig.RunToFinish();

            Assert.AreEqual(0, rig.Rank().Count);
        }

        // ---- when the drudge exists ------------------------------------------------------------------------------------------

        [TestMethod]
        public void BeforeStart_NothingIsSpawnedOrRead_SoNoDamageExists()
        {
            var rig = new Rig(2, (_, _, _) => null);

            // The planning pass and the countdown: TryPlan runs, the run never calls Start, ticks may arrive.
            Assert.IsTrue(rig.Challenge.TryPlan(rig.World, rig.Ctx, out _));
            rig.Tick(5);
            rig.Tick(5);

            Assert.AreEqual(0, rig.World.Spawns.Count, "no drudge before Start");
            Assert.AreEqual(0, rig.World.QueueOffers, "nothing to read before Start");
            Assert.AreEqual(0, rig.Rank().Count);
        }

        [TestMethod]
        public void TryPlan_SpawnsNothing_AndProbesTheTunedWcidAtTheAnchor()
        {
            uint probedWcid = 0;
            Position probedAt = null;
            var rig = new Rig(2, (_, wcid, at) => { probedWcid = wcid; probedAt = at; return null; });
            rig.Tuning.Power.Wcid = 4242;

            Assert.IsTrue(rig.Challenge.TryPlan(rig.World, rig.Ctx, out var failure));
            Assert.IsNull(failure);
            Assert.AreEqual(4242u, probedWcid);
            Assert.IsTrue(LiveTymWorld.OnAnchorBlock(rig.Ctx.Anchor, probedAt), "probed at the anchor");
            Assert.AreEqual(0, rig.World.Spawns.Count, "TryPlan enters nothing");
            Assert.AreEqual(0, rig.World.QueueOffers);
        }

        [TestMethod]
        public void TryPlan_ProbeCreateHook_BuildsTheTunedScaleBody()
        {
            float? probedScale = null;
            float? unscaled = null;
            var rig = new Rig(2, (create, wcid, _) =>
            {
                var wo = create(wcid);
                probedScale = wo.ObjScale;
                return null;
            });
            rig.Tuning.Power.Scale = 3.0;

            Assert.IsTrue(rig.Challenge.TryPlan(rig.World, rig.Ctx, out _));
            unscaled = Drudge().ObjScale;

            Assert.AreEqual(3.0f, probedScale, "the probe checks the body that will spawn");
            Assert.IsNull(unscaled, "control: the fixture drudge has no scale of its own, so 3 came from the multiplier");
        }

        [TestMethod]
        public void TryPlan_ProbeRefuses_FailsWithTheReason()
        {
            var rig = new Rig(2, (_, _, _) => "no landcell");

            Assert.IsFalse(rig.Challenge.TryPlan(rig.World, rig.Ctx, out var failure));
            StringAssert.Contains(failure, "no landcell");
            Assert.AreEqual(0, rig.World.Spawns.Count);
        }

        [TestMethod]
        public void Start_SpawnsOneDrudge_ScaledBeforeItEnters_FromTuning()
        {
            var rig = new Rig(2);
            rig.Tuning.Power.Wcid = 4242;
            rig.Tuning.Power.Scale = 2.5;

            rig.Start();

            Assert.AreEqual(1, rig.World.Spawns.Count);
            Assert.AreEqual(4242u, rig.World.Spawns[0].Wcid);
            Assert.IsTrue(LiveTymWorld.OnAnchorBlock(rig.Ctx.Anchor, rig.World.Spawns[0].At));
            CollectionAssert.AreEqual(new[] { "before-enter scale=2.5", "enter" }, rig.World.Events, "scaled by the tuned factor before it entered");
        }

        [TestMethod]
        public void Start_UsesTheShippedDefaults_WhenTuningIsUntouched()
        {
            var rig = new Rig(2);

            rig.Start();

            Assert.AreEqual(1008950u, rig.World.Spawns.Single().Wcid);
            Assert.AreEqual("before-enter scale=4", rig.World.Events[0]);
        }

        [TestMethod]
        public void Start_AnnouncesTheTunedDuration_ThroughTheWorld()
        {
            var rig = new Rig(2);
            rig.Tuning.Power.DurationSeconds = 45;

            rig.Start();

            Assert.AreEqual(1, rig.World.Inner.Locals.Count);
            StringAssert.Contains(rig.World.Inner.Locals[0], "45 seconds");
            Assert.IsTrue(rig.World.Inner.Locals[0].All(c => c < 128), "ASCII only");
            Assert.IsTrue(rig.Challenge.RuleLine.All(c => c < 128), "ASCII only");
        }

        // ---- the clock -------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Tick_ReadsTheDrudgeOnTheAnchorQueue_EveryTick()
        {
            var rig = new Rig(2);

            rig.Start();
            rig.Tick();
            rig.Tick();
            rig.Tick();

            Assert.AreEqual(3, rig.World.QueueOffers);
            Assert.AreEqual(3, rig.World.QueueRuns);
        }

        [TestMethod]
        public void Finishes_AfterTheTunedDuration_OnceARead_AtOrAfterTheEnd_HasLanded()
        {
            var rig = new Rig(2);
            rig.Tuning.Power.DurationSeconds = 10;

            rig.Start();
            Hit(rig.Drudge, rig.Players[0], 100);

            for (var i = 1; i <= 9; i++)
                Assert.AreEqual(TymTickResult.Continue, rig.Tick(), $"tick {i}: inside the window");

            // Lands after the last in-window read and before the final one, so only the final read can see it.
            Hit(rig.Drudge, rig.Players[1], 500);

            // The tick at the end offers one more read; the read it lands is the one that lets the next tick finish.
            Assert.AreEqual(TymTickResult.Continue, rig.Tick(), "tick 10 asks for the final read");
            Assert.AreEqual(TymTickResult.Finished, rig.Tick(1));

            Assert.AreEqual(rig.Players[1].Guid.Full, rig.Rank()[0].Guid);
        }

        [TestMethod]
        public void Finishes_AfterTheGrace_EvenIfTheFinalReadNeverLands()
        {
            var rig = new Rig(2);
            rig.Tuning.Power.DurationSeconds = 10;

            rig.Start();
            rig.World.QueueAccepts = false;   // the queue drops every read

            for (var i = 1; i <= 10; i++)
                Assert.AreEqual(TymTickResult.Continue, rig.Tick());

            for (var i = 1; i < (int)rig.Tuning.Power.FinalReadGraceSeconds; i++)
                Assert.AreEqual(TymTickResult.Continue, rig.Tick(), $"inside the grace, second {i}");

            Assert.AreEqual(TymTickResult.Finished, rig.Tick());
        }

        [TestMethod]
        public void TheGrace_IsReadFromTuning()
        {
            var rig = new Rig(2);
            rig.Tuning.Power.DurationSeconds = 10;
            rig.Tuning.Power.FinalReadGraceSeconds = 2;

            rig.Start();
            rig.World.QueueAccepts = false;

            for (var i = 1; i <= 11; i++)
                Assert.AreEqual(TymTickResult.Continue, rig.Tick(), $"tick {i}");

            Assert.AreEqual(TymTickResult.Finished, rig.Tick(), "end + 2 s, not end + 5 s");
        }

        [TestMethod]
        public void FinalRead_MakesTheDrudgeUnattackable_AndEarlierReadsDoNot()
        {
            var rig = new Rig(2);
            rig.Tuning.Power.DurationSeconds = 10;

            rig.Start();
            Assert.IsTrue(rig.Drudge.Attackable, "control: attackable at the start");

            for (var i = 1; i <= 9; i++)
                rig.Tick();

            Assert.IsTrue(rig.Drudge.Attackable, "still attackable on the last in-window read");

            rig.Tick();   // the tick at the end: its read is the final one

            Assert.IsFalse(rig.Drudge.Attackable, "no hit can land after the final read");
            Assert.AreEqual(TymTickResult.Finished, rig.Tick());
        }

        [TestMethod]
        public void ReadDelayedPastTheEnd_IsStillTheFinalRead()
        {
            var rig = new Rig(2);
            rig.Tuning.Power.DurationSeconds = 10;

            rig.Start();

            for (var i = 1; i <= 9; i++)
                rig.Tick();

            // The tick that asks is still inside the window (9.5 s of 10), but the landblock thread is behind and runs the read after the end.
            rig.World.HoldQueue = true;
            rig.World.Inner.Clock += 0.5;
            Assert.AreEqual(TymTickResult.Continue, rig.Challenge.Tick(rig.World, rig.Ctx, rig.World.Inner.Clock));
            Assert.IsTrue(rig.Drudge.Attackable, "control: nothing has run yet");

            rig.World.Inner.Clock += 1;
            rig.World.RunHeld();

            Assert.IsFalse(rig.Drudge.Attackable, "a read that runs after the end is the final read, whoever asked for it");
            Assert.AreEqual(TymTickResult.Finished, rig.Tick());
        }

        [TestMethod]
        public void RefusedSpawn_CallsTheContestOff_AtOnce_WithNoStartLine_AndNoWinner()
        {
            var rig = new Rig(2);
            rig.Tuning.Power.DurationSeconds = 10;
            rig.World.SpawnAccepted = false;

            rig.Start();

            Assert.AreEqual(1, rig.World.Inner.Locals.Count);
            StringAssert.Contains(rig.World.Inner.Locals[0], "called off");
            Assert.IsFalse(rig.World.Inner.Locals.Any(l => l.Contains("stands before you")), "nobody is told to strike a drudge that is not there");

            Assert.AreEqual(TymTickResult.Finished, rig.Tick(), "finished at the very next tick, not after the window");
            Assert.AreEqual(0, rig.Rank().Count);
            Assert.AreEqual(0, rig.World.QueueOffers, "nothing to read");
        }

        [TestMethod]
        public void DrudgeThatNeverEnters_IsCalledOff_AfterEntrySeconds_NotAfterTheWindow()
        {
            var rig = new Rig(2);
            rig.Tuning.Power.DurationSeconds = 60;
            rig.Tuning.Power.EntrySeconds = 5;
            rig.World.AutoEnter = false;

            rig.Start();

            Assert.AreEqual(0, rig.World.Inner.Locals.Count, "nothing is said while the drudge is still on its way");

            for (var i = 1; i < 5; i++)
                Assert.AreEqual(TymTickResult.Continue, rig.Tick(), $"tick {i}");

            Assert.AreEqual(TymTickResult.Finished, rig.Tick(), "entrySeconds after Start, long before the 60 s window");
            Assert.AreEqual(1, rig.World.Inner.Locals.Count);
            StringAssert.Contains(rig.World.Inner.Locals[0], "called off");
            Assert.AreEqual(0, rig.Rank().Count);
            Assert.AreEqual(0, rig.World.QueueOffers, "nothing to read");
        }

        [TestMethod]
        public void EntrySeconds_IsReadFromTuning()
        {
            var rig = new Rig(2);
            rig.Tuning.Power.EntrySeconds = 2;
            rig.World.AutoEnter = false;

            rig.Start();

            Assert.AreEqual(TymTickResult.Continue, rig.Tick());
            Assert.AreEqual(TymTickResult.Finished, rig.Tick(), "2 s, not the default 10 s");
        }

        [TestMethod]
        public void StartLine_IsSaidWhenTheDrudgeEnters_Once_AndCarriesTheKindName()
        {
            var rig = new Rig(2);
            rig.Tuning.Power.DurationSeconds = 45;
            rig.World.AutoEnter = false;

            rig.Start();
            rig.Tick(2);
            Assert.AreEqual(0, rig.World.Inner.Locals.Count, "not before the drudge is in the world");

            rig.World.EnterNow();
            rig.Tick(1);

            Assert.AreEqual(1, rig.World.Inner.Locals.Count);
            Assert.IsTrue(rig.World.Inner.Locals[0].StartsWith("Power: "), rig.World.Inner.Locals[0]);
            StringAssert.Contains(rig.World.Inner.Locals[0], "45 seconds");

            rig.Tick(1);
            rig.Tick(1);
            Assert.AreEqual(1, rig.World.Inner.Locals.Count, "said once");
        }

        [TestMethod]
        public void Announcements_UseTheZoneRadius()
        {
            var rig = new Rig(2);
            rig.Tuning.ZoneExtraRadius = 17;
            rig.World.SpawnAccepted = false;

            rig.Start();
            Assert.AreEqual(1, rig.World.Inner.LocalRadii.Count);
            Assert.AreEqual(TymRun.ZoneRadius(TymChallengeKind.Power, rig.Ctx.Radius, rig.Tuning), rig.World.Inner.LocalRadii[0], "the called-off line");
            Assert.AreEqual(25f + 17f, rig.World.Inner.LocalRadii[0]);

            var entered = new Rig(2);
            entered.Tuning.ZoneExtraRadius = 17;
            entered.Start();
            Assert.AreEqual(25f + 17f, entered.World.Inner.LocalRadii.Single(), "the start line");
        }

        // ---- where the drudge stands (F3) --------------------------------------------------------------------------------------

        [TestMethod]
        public void TryPlan_CentresTheDrudgeOffTheAnchor_OnTheAnchorBlock_AndStartSpawnsThere()
        {
            var rig = new Rig(2, (_, _, _) => null);

            Assert.IsTrue(rig.Challenge.TryPlan(rig.World, rig.Ctx, out var failure), failure);
            rig.Start();

            var centre = rig.Challenge.Centre;
            Assert.AreEqual(12.0, rig.Ctx.Anchor.Distance2D(centre), 0.05, "centreOffset metres from the anchor");
            Assert.IsTrue(LiveTymWorld.OnAnchorBlock(rig.Ctx.Anchor, centre));
            Assert.AreEqual(rig.Ctx.Anchor.PositionX + 12f, centre.PositionX, 0.01f, "the first compass direction, east, when it is clear");
            Assert.AreEqual(rig.Ctx.Anchor.PositionY, centre.PositionY, 0.01f);
            Assert.AreEqual(42f, centre.PositionZ, "settled to the ground");

            var spawned = rig.World.Spawns.Single().At;
            Assert.AreEqual(centre.PositionX, spawned.PositionX, 0.001f, "the drudge is spawned at the planned centre, not the anchor");
            Assert.AreEqual(centre.PositionY, spawned.PositionY, 0.001f);
        }

        [TestMethod]
        public void TryPlan_TriesTheCompassPointsInOrder_AndTheProbeDecidesWhichWins()
        {
            var probed = new List<Position>();
            var rig = new Rig(2, (_, _, at) =>
            {
                probed.Add(at);

                // East and north-east are blocked; north is the first clear one.
                var dx = at.PositionX - 96f;
                var dy = at.PositionY - 96f;
                return dx > 1f ? "blocked" : null;
            });
            rig.Tuning.CentreOffset = 10;

            Assert.IsTrue(rig.Challenge.TryPlan(rig.World, rig.Ctx, out _));

            var c = rig.Challenge.Centre;
            Assert.AreEqual(96f, c.PositionX, 0.01f, "north: x unchanged");
            Assert.AreEqual(106f, c.PositionY, 0.01f, "north: 10 m up");
            Assert.AreEqual(3, probed.Count, "east, north-east, north, then stop");
        }

        [TestMethod]
        public void TryPlan_NoOffsetPointFits_FallsBackToTheAnchor()
        {
            var rig = new Rig(2, (_, _, at) => Math.Abs(at.PositionX - 96f) < 0.01f && Math.Abs(at.PositionY - 96f) < 0.01f ? null : "blocked");

            Assert.IsTrue(rig.Challenge.TryPlan(rig.World, rig.Ctx, out var failure), failure);

            Assert.AreEqual(96f, rig.Challenge.Centre.PositionX, 0.001f);
            Assert.AreEqual(96f, rig.Challenge.Centre.PositionY, 0.001f);

            rig.Start();
            Assert.AreEqual(96f, rig.World.Spawns.Single().At.PositionX, 0.001f, "spawned on the anchor");
        }

        [TestMethod]
        public void TryPlan_AnOffsetPointOnASlopePastTheZoneBandLessABodyMargin_IsSkipped_TheNextCompassPointIsTaken()
        {
            // The east point's ground is 12 m above the anchor: a drudge fought there is outside the +/- 10 m protected band.
            var probed = new List<Position>();
            var rig = new Rig(2, (_, _, at) => { probed.Add(at); return null; });
            rig.Challenge.GroundFor = _ => (x, y) => Math.Abs(x - 108f) < 0.5f && Math.Abs(y - 96f) < 0.5f ? 42f + 12f : 42f;

            Assert.IsTrue(rig.Challenge.TryPlan(rig.World, rig.Ctx, out var failure), failure);

            Assert.AreEqual(104.5f, rig.Challenge.Centre.PositionX, 0.05f, "north-east, the next compass point");
            Assert.AreEqual(1, probed.Count, "the slope was refused before the body was ever probed there");

            var edge = new Rig(2, (_, _, at) => null);
            edge.Challenge.GroundFor = _ => (x, y) => Math.Abs(x - 108f) < 0.5f && Math.Abs(y - 96f) < 0.5f ? 42f + 7f : 42f;
            Assert.IsTrue(edge.Challenge.TryPlan(edge.World, edge.Ctx, out _));
            Assert.AreEqual(108f, edge.Challenge.Centre.PositionX, 0.05f, "control: 7 m is inside the limit (the band less two metres), so east is kept");
        }

        [TestMethod]
        public void TryPlan_NoGroundAtAnyOffsetPoint_FallsBackToTheAnchor()
        {
            var probes = 0;
            var rig = new Rig(2, (_, _, _) => { probes++; return null; });
            rig.Challenge.GroundFor = _ => (x, y) => null;

            Assert.IsTrue(rig.Challenge.TryPlan(rig.World, rig.Ctx, out _));

            Assert.AreEqual(96f, rig.Challenge.Centre.PositionX, 0.001f);
            Assert.AreEqual(1, probes, "no offset point had ground to probe; only the anchor was probed");
        }

        [TestMethod]
        public void TryPlan_NothingFitsAnywhere_IsRefused()
        {
            var rig = new Rig(2, (_, _, _) => "blocked");

            Assert.IsFalse(rig.Challenge.TryPlan(rig.World, rig.Ctx, out var failure));
            StringAssert.Contains(failure, "blocked");
        }

        [TestMethod]
        public void TryPlan_AnchorAtTheLandblockEdge_NeverProbesOffTheBlock()
        {
            var probed = new List<Position>();
            var rig = new Rig(2, (_, _, at) => { probed.Add(at); return null; });
            var edge = new Position(FakeTymWorld.Cell, 190f, 96f, 42f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);
            var ctx = new TymContext(1, TymChallengeKind.Power, edge, 25f, rig.Tuning);

            Assert.IsTrue(rig.Challenge.TryPlan(rig.World, ctx, out _));

            Assert.IsTrue(probed.All(p => p.PositionX >= 0.5f && p.PositionX <= 191.5f), "east (202) and north-east (198) are off the block and never probed");
            Assert.AreEqual(190f, rig.Challenge.Centre.PositionX, 0.01f, "north: the first direction that stays on the block");
            Assert.AreEqual(108f, rig.Challenge.Centre.PositionY, 0.01f);
        }

        [TestMethod]
        public void TimerRunsFromTheDrudgeEntering_NotFromTheStartCall()
        {
            var rig = new Rig(2);
            rig.Tuning.Power.DurationSeconds = 10;
            rig.World.AutoEnter = false;

            rig.Start();
            rig.Tick(4);                  // the spawn is queued behind other work
            rig.World.EnterNow();         // entered at t = 4

            // 10 s from the entry (start + 4) ends at start + 14: still running at +12 and +13, asking for the final read at +14.
            rig.Tick(8);
            Assert.AreEqual(TymTickResult.Continue, rig.Tick(1), "start + 13");
            Assert.AreEqual(TymTickResult.Continue, rig.Tick(1), "start + 14: asks for the final read");
            Assert.AreEqual(TymTickResult.Finished, rig.Tick(1));
        }

        // ---- cleanup and discovery -------------------------------------------------------------------------------------------

        [TestMethod]
        public void Cleanup_DestroysOnlyThroughDestroyAll_AndIsIdempotent()
        {
            var rig = new Rig(2);

            rig.Start();
            rig.Challenge.Cleanup(rig.World, rig.Ctx);
            rig.Challenge.Cleanup(rig.World, rig.Ctx);

            CollectionAssert.AreEqual(new uint[] { 1, 1 }, rig.World.Destroyed, "DestroyAll for this contest, each time, with no other path");

            // A read after the cleanup finds no drudge and publishes nothing.
            var before = rig.World.QueueRuns;
            rig.Tick();
            Assert.AreEqual(before + 1, rig.World.QueueRuns);
            Assert.AreEqual(0, rig.Rank().Count);
        }

        [TestMethod]
        public void Cleanup_WithoutStart_IsHarmless()
        {
            var rig = new Rig(2);

            rig.Challenge.Cleanup(rig.World, rig.Ctx);

            CollectionAssert.AreEqual(new uint[] { 1 }, rig.World.Destroyed);
        }

        [TestMethod]
        public void TheRegistryFindsIt_ForPower()
        {
            Assert.IsInstanceOfType(TymChallenges.Create(TymChallengeKind.Power), typeof(PowerChallenge));
            Assert.AreEqual(TymChallengeKind.Power, new PowerChallenge().Kind);
        }
    }
}
