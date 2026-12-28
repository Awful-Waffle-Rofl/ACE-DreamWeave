using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.ThreadDungeons;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.ThreadDungeons.Defs;
using ACE.Server.WorldEvents;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.WorldEvents
{
    /// <summary>
    /// What the shelter says to players (WorldEventShelter.Messages): the exact lines, who hears them (only a player with a sheltered live Thread
    /// run or Pinnacle fight), and the login variants. Delivery goes through the seams (run source, recipient source, send), so no session is needed.
    ///
    /// <para/>
    /// PropertyManager keys read: the three shelter keys (seeded and restored here). The send seam is replaced, so the announce chat type is never read.
    /// </summary>
    [TestClass]
    public class WorldEventShelterNoticeTests
    {
        private const uint OwnerA = 0x50000010u;
        private const uint OwnerB = 0x50000020u;
        private const uint OwnerC = 0x50000030u;
        private const uint PinA = 0x50000110u;
        private const uint PinB = 0x50000120u;

        private static readonly DateTime T = new DateTime(2026, 12, 9, 18, 0, 0, DateTimeKind.Utc);

        private DateTime clock;
        private readonly List<(uint To, string Text)> sent = new List<(uint, string)>();
        private IWorldEventStateListener[] savedListeners;
        private Func<uint, uint> savedMonarchOf;
        private Func<uint, IEnumerable<uint>> savedMembers;
        private Func<IEnumerable<ThreadDungeonRun>> savedRuns;
        private Func<IEnumerable<uint>> savedOwners;
        private Func<IEnumerable<uint>> savedSpared;
        private Func<ThreadDungeonRun, IReadOnlyList<uint>> savedRecipients;
        private Action<uint, string> savedSend;

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        [TestInitialize]
        public void Setup()
        {
            SeedDefaults();
            WorldEventShelter.ResetForTests();
            clock = T;
            WorldEventShelter.UtcNow = () => clock;

            savedListeners = WorldEventHooks.ClearStateListenersForTests();
            savedMonarchOf = WorldEventHooks.CharacterMonarchSource;
            savedMembers = WorldEventHooks.AllegianceMemberSource;
            savedRuns = WorldEventShelter.ThreadRunSource;
            savedOwners = WorldEventShelter.PinnacleOwnerSource;
            savedSpared = WorldEventShelter.PinnacleSparedSource;
            WorldEventShelter.PinnacleSparedSource = () => Array.Empty<uint>();
            savedRecipients = WorldEventShelter.ThreadRecipientSource;
            savedSend = WorldEventShelter.Send;

            WorldEventShelter.Send = (to, text) => sent.Add((to, text));
            WorldEventShelter.ThreadRecipientSource = run => new[] { run.OwnerGuid };
        }

        [TestCleanup]
        public void Cleanup()
        {
            WorldEventHooks.RestoreStateListenersForTests(savedListeners);
            WorldEventHooks.CharacterMonarchSource = savedMonarchOf;
            WorldEventHooks.AllegianceMemberSource = savedMembers;
            WorldEventShelter.ThreadRunSource = savedRuns;
            WorldEventShelter.PinnacleOwnerSource = savedOwners;
            WorldEventShelter.PinnacleSparedSource = savedSpared;
            WorldEventShelter.ThreadRecipientSource = savedRecipients;
            WorldEventShelter.Send = savedSend;
            WorldEventShelter.UtcNow = () => DateTime.UtcNow;
            WorldEventShelter.ResetForTests();
            SeedDefaults();
        }

        private static void SeedDefaults()
        {
            PropertyManager.ModifyBool("world_events_shelter_enabled", DefaultPropertyManager.DefaultBooleanProperties["world_events_shelter_enabled"].Item);
            PropertyManager.ModifyLong("world_events_shelter_return_minutes", DefaultPropertyManager.DefaultLongProperties["world_events_shelter_return_minutes"].Item);
            PropertyManager.ModifyLong("world_events_shelter_max_minutes", DefaultPropertyManager.DefaultLongProperties["world_events_shelter_max_minutes"].Item);
        }

        private static ThreadDungeonRun SoloRun(uint owner, uint runId = 0x80001234u)
        {
            var spec = new DungeonGemSpec("filos_doom", 100, 6, "any", 1, new (string, double)[0], 0, 0);
            var dungeon = new DungeonEntryDef { Id = "filos_doom", Name = "Filos's Doom", Landblock = 0x0150, ExitPortalWcid = 1003601 };
            return new ThreadDungeonRun(runId, owner, "Tester", 7, 0x80000099u, spec, dungeon, T.AddMinutes(-20), TimeSpan.FromMinutes(180));
        }

        private static WorldEvent Event(uint runId, uint? avatarId = null, uint? monarch = null, bool serverWide = true)
        {
            var request = new WorldEventRequest
            {
                SourceId = "ambush",
                FamilyId = "emberwrought",
                GoalId = "kill_count",
                AnnounceLeadSeconds = 30,
                Invoker = "test",
                AvatarId = avatarId,
                AvatarMonarchGuid = monarch,
                AnnounceServerWide = serverWide,
            };

            return new WorldEvent(runId, WorldEventCombatCreditTests.BuildComposition(), request, new WorldEventCombatCreditTests.OpenObjective(),
                () => new ACE.Server.WorldEvents.AudienceEstimate(3, 100, 150), () => 1_700_000_000d);
        }

        private static TimeSpan M(double minutes) => TimeSpan.FromMinutes(minutes);

        // ================= the exact lines =================

        [TestMethod]
        public void TheLines_AreExactlyTheApprovedText()
        {
            Assert.AreEqual("[World Event] ", WorldEventAnnouncer.AnnouncePrefix, "fixture: the prefix the lines use");

            Assert.AreEqual("[World Event] A World Event is starting at the Foundry. Your Thread is safe: go and join in. It will not expire while the event runs, and you will have 15 minutes after it ends to return.",
                WorldEventShelter.OpenThreadLine("the Foundry", M(15)));

            Assert.AreEqual("[World Event] A World Event is starting at the Foundry. Your Pinnacle trial is held until the event ends, and returning to it will not cost a Knot entry.",
                WorldEventShelter.OpenPinnacleLine("the Foundry"));

            Assert.AreEqual("[World Event] The World Event is over. Your Thread is held for 15 more minutes: return before then to keep your progress.",
                WorldEventShelter.OverThreadLine(M(15)));

            Assert.AreEqual("[World Event] The World Event is over. Your Pinnacle trial is held for 15 more minutes: return before then to keep your progress.",
                WorldEventShelter.OverPinnacleLine(M(15)));

            Assert.AreEqual("Your Thread is being held during the World Event. Return within 15 minutes of the event ending.",
                WorldEventShelter.LoginThreadLine(M(15)));

            Assert.AreEqual("Your Pinnacle trial is being held during the World Event. Return within 15 minutes of the event ending.",
                WorldEventShelter.LoginPinnacleLine(M(15)));
        }

        [TestMethod]
        public void TheHeldOnlyPinnacleLine_IsExactlyTheApprovedText_AndPromisesNoFreeReturn()
        {
            Assert.AreEqual("[World Event] A World Event is starting at the Foundry. Your Pinnacle trial is held until the event ends.",
                WorldEventShelter.OpenPinnacleHeldLine("the Foundry"));
            Assert.AreEqual("[World Event] A World Event is starting. Your Pinnacle trial is held until the event ends.", WorldEventShelter.OpenPinnacleHeldLine(null));
            Assert.AreEqual(WorldEventShelter.OpenPinnacleHeldLine(null), WorldEventShelter.OpenPinnacleHeldLine(" "));
            Assert.IsFalse(WorldEventShelter.OpenPinnacleHeldLine("x").Contains("Knot"));
        }

        [TestMethod]
        public void WithoutAnAnchor_TheOpeningLinesDropTheAtClause()
        {
            Assert.AreEqual("[World Event] A World Event is starting. Your Thread is safe: go and join in. It will not expire while the event runs, and you will have 15 minutes after it ends to return.",
                WorldEventShelter.OpenThreadLine(null, M(15)));
            Assert.AreEqual("[World Event] A World Event is starting. Your Pinnacle trial is held until the event ends, and returning to it will not cost a Knot entry.",
                WorldEventShelter.OpenPinnacleLine(""));
            Assert.AreEqual(WorldEventShelter.OpenPinnacleLine(null), WorldEventShelter.OpenPinnacleLine("  "));
        }

        [TestMethod]
        public void TheMinutes_FollowTheSetting()
        {
            PropertyManager.ModifyLong("world_events_shelter_return_minutes", 30);

            WorldEventShelter.ThreadRunSource = () => new[] { SoloRun(OwnerA) };
            WorldEventShelter.PinnacleOwnerSource = () => new[] { PinA };

            var evt = Event(1);
            WorldEventShelter.HandleStateChange(evt, WorldEventState.Announced);
            StringAssert.Contains(sent.Single(m => m.To == OwnerA).Text, "you will have 30 minutes after it ends to return.");

            sent.Clear();
            clock = T.AddMinutes(20);
            WorldEventShelter.HandleStateChange(evt, WorldEventState.Done);
            StringAssert.Contains(sent.Single(m => m.To == OwnerA).Text, "held for 30 more minutes");
            StringAssert.Contains(sent.Single(m => m.To == PinA).Text, "held for 30 more minutes");
        }

        // ================= a shelter that already closed at the cap =================

        [TestMethod]
        public void AnEventThatOutlastsTheCap_SendsNoReturnWindowLine_AtDone()
        {
            PropertyManager.ModifyLong("world_events_shelter_max_minutes", 30);

            WorldEventShelter.ThreadRunSource = () => new[] { SoloRun(OwnerA) };
            WorldEventShelter.PinnacleOwnerSource = () => new[] { PinA };

            var evt = Event(9);
            WorldEventShelter.HandleStateChange(evt, WorldEventState.Announced);
            Assert.AreEqual(2, sent.Count, "fixture: the open notices went out");
            sent.Clear();

            var before = WorldEventShelter.Current;
            clock = T.AddMinutes(31);                     // the 30 minute cap passed while the event was still Active
            Assert.IsFalse(WorldEventShelter.MarkOver(clock, 9, out _), "an already closed shelter has nothing to close");

            WorldEventShelter.HandleStateChange(evt, WorldEventState.Done);

            Assert.AreEqual(0, sent.Count, "no 'held for 15 more minutes': the shelter is gone and the line would be false");
            Assert.AreSame(before, WorldEventShelter.Current, "and the published window is unchanged");
            Assert.IsFalse(WorldEventShelter.Current.IsOpenAt(clock));
        }

        [TestMethod]
        public void AnEventThatEndsInsideTheCap_StillSendsTheReturnWindowLine()
        {
            WorldEventShelter.ThreadRunSource = () => new[] { SoloRun(OwnerA) };
            WorldEventShelter.PinnacleOwnerSource = () => Array.Empty<uint>();

            var evt = Event(10);
            WorldEventShelter.HandleStateChange(evt, WorldEventState.Announced);
            sent.Clear();

            clock = T.AddMinutes(60);
            WorldEventShelter.HandleStateChange(evt, WorldEventState.Done);

            Assert.AreEqual(1, sent.Count, "positive control for the cap test above");
        }

        [TestMethod]
        public void ThePinnacleNotices_GoOnlyToHeldOrWonAwaitingFights()
        {
            var src = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/PinnacleFightManager.cs");
            var body = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.MethodBody(src, "internal static System.Collections.Generic.List<uint> LiveFightOwners()");

            StringAssert.Contains(body, "var held = lf.Fight.State == PinnacleFightState.Held;");
            StringAssert.Contains(body, "var wonAwaiting = lf.Fight.State == PinnacleFightState.Won && lf.Fight.AwaitingDelivery;");
            StringAssert.Contains(body, "if (!held && !wonAwaiting)");
            Assert.IsFalse(body.Contains("PinnacleFightState.Running"), "a Running owner is inside the copy: the event does not touch their fight, so they get nothing");
        }

        // ================= who hears them =================

        [TestMethod]
        public void OpeningAPublicShelter_TellsEveryLiveRunsPlayersAndEveryPinnacleOwner()
        {
            WorldEventShelter.ThreadRunSource = () => new[] { SoloRun(OwnerA, 1), SoloRun(OwnerB, 2) };
            WorldEventShelter.PinnacleOwnerSource = () => new[] { PinA, PinB };
            WorldEventShelter.PinnacleSparedSource = () => new[] { PinA };      // PinA left the trial; PinB's hold is not eligible for the free return

            WorldEventShelter.HandleStateChange(Event(2), WorldEventState.Announced);

            var anchor = Event(2).AnchorName;
            CollectionAssert.AreEquivalent(new[] { OwnerA, OwnerB, PinA, PinB }, sent.Select(s => s.To).ToArray());
            Assert.AreEqual(WorldEventShelter.OpenThreadLine(anchor, M(15)), sent.Single(s => s.To == OwnerA).Text);
            Assert.AreEqual(WorldEventShelter.OpenPinnacleLine(anchor), sent.Single(s => s.To == PinA).Text, "an eligible hold hears the cost clause");
            Assert.AreEqual(WorldEventShelter.OpenPinnacleHeldLine(anchor), sent.Single(s => s.To == PinB).Text, "any other hold hears nothing about Knot entries");
            StringAssert.Contains(sent[0].Text, "at the test anchor", "the anchor name the start line uses");
        }

        [TestMethod]
        public void OnlyPlayersWithASheltered_LiveRun_AreTold()
        {
            var ended = SoloRun(OwnerC, 3);
            ended.MarkEnded("test");

            WorldEventShelter.ThreadRunSource = () => new[] { SoloRun(OwnerA, 1), ended };
            WorldEventShelter.PinnacleOwnerSource = () => Array.Empty<uint>();

            WorldEventShelter.HandleStateChange(Event(3), WorldEventState.Announced);

            CollectionAssert.AreEqual(new[] { OwnerA }, sent.Select(s => s.To).ToArray(), "an ended run's owner hears nothing, and with no Pinnacle fight there is no Pinnacle line");
        }

        private void ArrangePublicThenPrivateOverlap(out WorldEvent privateRun)
        {
            WorldEventHooks.CharacterMonarchSource = g => g == OwnerA || g == PinA ? OwnerA : g;
            WorldEventHooks.AllegianceMemberSource = m => new[] { PinA };

            WorldEventShelter.ThreadRunSource = () => new[] { SoloRun(OwnerA, 1), SoloRun(OwnerB, 2) };
            WorldEventShelter.PinnacleOwnerSource = () => new[] { PinA, PinB };

            WorldEventShelter.HandleStateChange(Event(1), WorldEventState.Announced);   // public run 1
            sent.Clear();

            clock = T.AddMinutes(5);
            privateRun = Event(2, avatarId: 77, monarch: OwnerA, serverWide: false);
        }

        [TestMethod]
        public void AQuietPrivateRun_OverAStillOpenPublicShelter_NotifiesOnlyItsOwnAudience_ButTheMergedShelterStillCoversEveryone()
        {
            ArrangePublicThenPrivateOverlap(out var run2);

            WorldEventShelter.HandleStateChange(run2, WorldEventState.Announced);

            CollectionAssert.AreEquivalent(new[] { OwnerA, PinA }, sent.Select(s => s.To).ToArray(), "outsiders OwnerB / PinB must not be told about the private event");
            Assert.IsTrue(WorldEventShelter.IsCharacterSheltered(OwnerB, clock), "coverage is the merged audience: unchanged");
            Assert.IsTrue(WorldEventShelter.IsCharacterSheltered(PinB, clock));
        }

        [TestMethod]
        public void TheOverLine_OfThatPrivateRun_AlsoGoesOnlyToItsOwnAudience()
        {
            ArrangePublicThenPrivateOverlap(out var run2);
            WorldEventShelter.HandleStateChange(run2, WorldEventState.Announced);
            sent.Clear();

            clock = T.AddMinutes(20);
            WorldEventShelter.HandleStateChange(run2, WorldEventState.Done);

            CollectionAssert.AreEquivalent(new[] { OwnerA, PinA }, sent.Select(s => s.To).ToArray());
            Assert.IsTrue(sent.All(s => s.Text.Contains("The World Event is over")));
        }

        [TestMethod]
        public void AnOutsiderSharingAGroupThreadRun_WithAnAudienceMember_IsNotToldAboutThePrivateEvent()
        {
            WorldEventHooks.CharacterMonarchSource = g => g == OwnerA || g == PinA ? OwnerA : g;
            WorldEventHooks.AllegianceMemberSource = m => new[] { PinA };
            WorldEventShelter.ThreadRunSource = () => new[] { SoloRun(OwnerA, 1) };
            WorldEventShelter.ThreadRecipientSource = run => new[] { OwnerA, OwnerB };   // a group run: both hear its lines
            WorldEventShelter.PinnacleOwnerSource = () => Array.Empty<uint>();

            WorldEventShelter.HandleStateChange(Event(1), WorldEventState.Announced);
            sent.Clear();

            clock = T.AddMinutes(5);
            var run2 = Event(2, avatarId: 77, monarch: OwnerA, serverWide: false);
            WorldEventShelter.HandleStateChange(run2, WorldEventState.Announced);
            CollectionAssert.AreEqual(new[] { OwnerA }, sent.Select(s => s.To).ToArray(), "open: OwnerB is outside the allegiance");

            sent.Clear();
            clock = T.AddMinutes(20);
            WorldEventShelter.HandleStateChange(run2, WorldEventState.Done);
            CollectionAssert.AreEqual(new[] { OwnerA }, sent.Select(s => s.To).ToArray(), "over: same");
        }

        [TestMethod]
        public void TheSparedPinnacleLine_GoesOnlyToTheAudienceMember_WhoGetsTheSparedText()
        {
            ArrangePublicThenPrivateOverlap(out var run2);
            WorldEventShelter.PinnacleSparedSource = () => new[] { PinA, PinB };

            WorldEventShelter.HandleStateChange(run2, WorldEventState.Announced);

            var pins = sent.Where(s => s.To == PinA || s.To == PinB).ToList();
            Assert.AreEqual(1, pins.Count);
            Assert.AreEqual(PinA, pins[0].To);
            Assert.AreEqual(WorldEventShelter.OpenPinnacleLine(run2.AnchorName), pins[0].Text);
        }

        [TestMethod]
        public void EndingRun1_AfterRun2HasCarriedTheShelter_SendsNothing()
        {
            ArrangePublicThenPrivateOverlap(out var run2);
            WorldEventShelter.HandleStateChange(run2, WorldEventState.Announced);
            sent.Clear();

            clock = T.AddMinutes(10);
            WorldEventShelter.HandleStateChange(Event(1), WorldEventState.Done);

            Assert.AreEqual(0, sent.Count);
            Assert.IsFalse(WorldEventShelter.Current.IsOver, "the shelter now belongs to run 2");
        }

        [TestMethod]
        public void APublicRun_OverAStillOpenPrivateShelter_NotifiesEveryoneCovered()
        {
            WorldEventHooks.CharacterMonarchSource = g => g == OwnerA || g == PinA ? OwnerA : g;
            WorldEventHooks.AllegianceMemberSource = m => new[] { PinA };

            WorldEventShelter.ThreadRunSource = () => new[] { SoloRun(OwnerA, 1), SoloRun(OwnerB, 2) };
            WorldEventShelter.PinnacleOwnerSource = () => new[] { PinA, PinB };

            WorldEventShelter.HandleStateChange(Event(1, avatarId: 77, monarch: OwnerA, serverWide: false), WorldEventState.Announced);
            sent.Clear();

            clock = T.AddMinutes(5);
            var publicRun = Event(2);
            WorldEventShelter.HandleStateChange(publicRun, WorldEventState.Announced);

            CollectionAssert.AreEquivalent(new[] { OwnerA, OwnerB, PinA, PinB }, sent.Select(s => s.To).ToArray());

            sent.Clear();
            clock = T.AddMinutes(20);
            WorldEventShelter.HandleStateChange(publicRun, WorldEventState.Done);
            CollectionAssert.AreEquivalent(new[] { OwnerA, OwnerB, PinA, PinB }, sent.Select(s => s.To).ToArray());
        }

        [TestMethod]
        public void APrivateShelter_TellsOnlyThePlayersItCovers()
        {
            WorldEventHooks.CharacterMonarchSource = g => g == OwnerA || g == PinA ? OwnerA : g;
            WorldEventHooks.AllegianceMemberSource = m => new[] { PinA };

            WorldEventShelter.ThreadRunSource = () => new[] { SoloRun(OwnerA, 1), SoloRun(OwnerB, 2) };
            WorldEventShelter.PinnacleOwnerSource = () => new[] { PinA, PinB };

            WorldEventShelter.HandleStateChange(Event(4, avatarId: 77, monarch: OwnerA, serverWide: false), WorldEventState.Announced);

            CollectionAssert.AreEquivalent(new[] { OwnerA, PinA }, sent.Select(s => s.To).ToArray(), "OwnerB and PinB are outside the allegiance");
        }

        [TestMethod]
        public void TheOverLine_GoesOnlyToRunsStillLive()
        {
            var a = SoloRun(OwnerA, 1);
            var b = SoloRun(OwnerB, 2);

            WorldEventShelter.ThreadRunSource = () => new[] { a, b };
            WorldEventShelter.PinnacleOwnerSource = () => new[] { PinA };

            var evt = Event(5);
            WorldEventShelter.HandleStateChange(evt, WorldEventState.Announced);
            sent.Clear();

            b.MarkEnded("expired while the event ran");
            clock = T.AddMinutes(25);
            WorldEventShelter.HandleStateChange(evt, WorldEventState.Done);

            CollectionAssert.AreEquivalent(new[] { OwnerA, PinA }, sent.Select(s => s.To).ToArray());
            Assert.AreEqual(WorldEventShelter.OverThreadLine(M(15)), sent.Single(s => s.To == OwnerA).Text);
            Assert.AreEqual(WorldEventShelter.OverPinnacleLine(M(15)), sent.Single(s => s.To == PinA).Text);
        }

        [TestMethod]
        public void ADisabledShelter_SaysNothing()
        {
            PropertyManager.ModifyBool("world_events_shelter_enabled", false);

            WorldEventShelter.ThreadRunSource = () => new[] { SoloRun(OwnerA) };
            WorldEventShelter.PinnacleOwnerSource = () => new[] { PinA };

            var evt = Event(6);
            WorldEventShelter.HandleStateChange(evt, WorldEventState.Announced);
            WorldEventShelter.HandleStateChange(evt, WorldEventState.Done);

            Assert.AreEqual(0, sent.Count);
        }

        [TestMethod]
        public void AFailureToTellOneRun_DoesNotStopTheRest()
        {
            WorldEventShelter.ThreadRunSource = () => new[] { SoloRun(OwnerA, 1), SoloRun(OwnerB, 2) };
            WorldEventShelter.PinnacleOwnerSource = () => new[] { PinA };
            WorldEventShelter.Send = (to, text) =>
            {
                if (to == OwnerA)
                    throw new InvalidOperationException("send");

                sent.Add((to, text));
            };

            WorldEventShelter.HandleStateChange(Event(7), WorldEventState.Announced);

            CollectionAssert.AreEquivalent(new[] { OwnerB, PinA }, sent.Select(s => s.To).ToArray());
        }

        [TestMethod]
        public void AShelterEventsStateChange_NeverThrowsFromTheListener()
        {
            WorldEventShelter.ThreadRunSource = () => throw new InvalidOperationException("registry");
            WorldEventShelter.PinnacleOwnerSource = () => throw new InvalidOperationException("registry");

            WorldEventShelter.HandleStateChange(Event(8), WorldEventState.Announced);

            Assert.IsTrue(WorldEventShelter.IsActive(T), "the shelter still opened");
        }

        // ================= recipients =================

        private static Player BarePlayer(uint guid)
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(player, new ObjectGuid(guid));
            return player;
        }

        [TestMethod]
        public void TheSoloOwner_IsHeardOnce_InsideOrOut()
        {
            var run = SoloRun(OwnerA);

            // outside the copy: reachable, and the inside list is empty because nobody online is inside
            CollectionAssert.AreEqual(new[] { OwnerA }, WorldEventShelter.ThreadRecipientGuids(run, _ => null, g => g == OwnerA).ToArray());

            // a solo owner is MessageRecipients' recipient with no inside test, and the outside list names them too: still once
            CollectionAssert.AreEqual(new[] { OwnerA }, WorldEventShelter.ThreadRecipientGuids(run, g => g == OwnerA ? BarePlayer(OwnerA) : null, g => g == OwnerA).ToArray());

            // offline: nobody
            Assert.AreEqual(0, WorldEventShelter.ThreadRecipientGuids(run, _ => null, _ => false).Count);
        }

        // ================= the login lines =================

        [TestMethod]
        public void TheLoginLines_AppearWhileTheShelterIsOpenOrReturning_ForACoveredPlayer()
        {
            var run = SoloRun(OwnerA);

            Assert.IsNull(WorldEventShelter.ThreadLoginLine(run, T), "no shelter yet");
            Assert.IsNull(WorldEventShelter.PinnacleLoginLine(PinA, T));

            var evt = Event(9);
            WorldEventShelter.ThreadRunSource = () => Array.Empty<ThreadDungeonRun>();
            WorldEventShelter.PinnacleOwnerSource = () => Array.Empty<uint>();
            WorldEventShelter.HandleStateChange(evt, WorldEventState.Announced);

            Assert.AreEqual("Your Thread is being held during the World Event. Return within 15 minutes of the event ending.", WorldEventShelter.ThreadLoginLine(run, T.AddMinutes(5)));
            Assert.AreEqual("Your Pinnacle trial is being held during the World Event. Return within 15 minutes of the event ending.", WorldEventShelter.PinnacleLoginLine(PinA, T.AddMinutes(5)));

            clock = T.AddMinutes(30);
            WorldEventShelter.HandleStateChange(evt, WorldEventState.Done);
            Assert.IsNotNull(WorldEventShelter.ThreadLoginLine(run, T.AddMinutes(44)), "still returning");
            Assert.IsNull(WorldEventShelter.ThreadLoginLine(run, T.AddMinutes(45)), "closed: the ordinary still-open line applies again");
            Assert.IsNull(WorldEventShelter.PinnacleLoginLine(PinA, T.AddMinutes(45)));
        }

        [TestMethod]
        public void TheLoginLines_AreNotShownToAPlayerTheShelterDoesNotCover()
        {
            WorldEventHooks.CharacterMonarchSource = g => g;
            WorldEventHooks.AllegianceMemberSource = m => Array.Empty<uint>();
            WorldEventShelter.ThreadRunSource = () => Array.Empty<ThreadDungeonRun>();
            WorldEventShelter.PinnacleOwnerSource = () => Array.Empty<uint>();

            WorldEventShelter.HandleStateChange(Event(10, avatarId: 77, monarch: OwnerA, serverWide: false), WorldEventState.Announced);

            Assert.IsNotNull(WorldEventShelter.ThreadLoginLine(SoloRun(OwnerA), T.AddMinutes(1)));
            Assert.IsNull(WorldEventShelter.ThreadLoginLine(SoloRun(OwnerB), T.AddMinutes(1)));
            Assert.IsNull(WorldEventShelter.PinnacleLoginLine(PinB, T.AddMinutes(1)));
        }

        [TestMethod]
        public void TheStillOpenLoginPaths_ConsultTheShelter()
        {
            var threads = PooledLootSourceText.Read("Source/ACE.Server/ThreadDungeons/ThreadDungeonManager.cs");
            StringAssert.Contains(threads, "WorldEventShelter.ThreadLoginLine(run, DateTime.UtcNow)");

            var pinnacles = PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/PinnacleFightManager.cs");
            StringAssert.Contains(pinnacles, "WorldEventShelter.PinnacleLoginLine(player.Guid.Full, DateTime.UtcNow)");
        }
    }
}
