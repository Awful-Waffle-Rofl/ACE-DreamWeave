using System.Text.RegularExpressions;

using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// Source pins on the defense runtime's live wiring, which this harness cannot run (landblock queues, EnterWorld, the
    /// announcer, the landblock hold, LandblockManager). Each reads comment-stripped code and checks one call or one ordering,
    /// so removing or reordering that call fails exactly that test.
    /// </summary>
    [TestClass]
    public class DriftDefenseWiringPinTests
    {
        private const string Runner = "Source/ACE.Server/DriftTiers/DriftDefenseRunner.cs";
        private const string Manager = "Source/ACE.Server/DriftTiers/DriftTierManager.cs";
        private const string Generators = "Source/ACE.Server/WorldObjects/WorldObject_Generators.cs";
        private const string Admin = "Source/ACE.Server/Command/Handlers/DriftTierAdminCommands.cs";

        private static string Body(string path, string signature)
            => PooledLootSourceText.MethodBody(PooledLootSourceText.Read(path), signature);

        private static void Has(string body, string pattern, string what)
            => Assert.IsTrue(Regex.IsMatch(body, pattern, RegexOptions.Singleline), what);

        /// <summary>Asserts <paramref name="first"/> matches before <paramref name="second"/> in <paramref name="body"/>.</summary>
        private static void Before(string body, string first, string second, string what)
        {
            var a = Regex.Match(body, first, RegexOptions.Singleline);
            var b = Regex.Match(body, second, RegexOptions.Singleline);

            Assert.IsTrue(a.Success, $"{what}: '{first}' not found");
            Assert.IsTrue(b.Success, $"{what}: '{second}' not found");
            Assert.IsTrue(a.Index < b.Index, what);
        }

        private const string StartSig = "public void Start(DriftTierDef tier, Position position, DriftTierStarter starter)";
        private const string FinishSig = "private void Finish(DriftDefenseSession s, DriftDefenseStep step)";
        private const string TeardownSig = "private void Teardown(DriftDefenseSession s, DriftTierEndReason reason)";
        private const string SpawnOneSig = "private void SpawnOne(DriftDefenseSession s, DriftDefensePortal portal, DriftPlannedSpawn spawn)";

        // ---- registration -------------------------------------------------------------------------------------------

        [TestMethod]
        public void LiveEnvironment_RegistersTheRunner()
            => Has(PooledLootSourceText.ExpressionBody(PooledLootSourceText.Read(Manager), "public static DriftTierEnvironment LiveEnvironment()"),
                @"Defense\s*=\s*DriftDefenseRunner\.CreateLive\(\)", "the live environment runs the real defense, not the logging stub");

        [TestMethod]
        public void ManagerTick_TicksTheRunner()
            => Has(Body(Manager, "public void TickAt(DateTime now)"), @"env\.Defense\.Tick\(now\)", "the manager's world tick drives the defense");

        [TestMethod]
        public void ManagerEnd_AnAbortAfterAWinIsASuccess()
        {
            var body = Body(Manager, "public bool End(string tierId, DriftTierEndReason reason, string why = null, long? runId = null)");
            Has(body, @"if\s*\(reason\s*==\s*DriftTierEndReason\.Abort\s*&&\s*Probe\(\(\)\s*=>\s*env\.Defense\.HasWon\(tierId\)", "a won run is checked on Abort");
            Before(body, @"env\.Defense\.HasWon\(tierId\)", @"reason\s*=\s*DriftTierEndReason\.Success;", "and its reason becomes Success");
            Before(body, @"reason\s*=\s*DriftTierEndReason\.Success;", @"slot\.TryEnd\(", "before the run is ended (so Stop and the refund see the new reason)");
        }

        // ---- spawn: everything stamped before EnterWorld ----------------------------------------------------------

        [TestMethod]
        public void SpawnOne_PreparesBeforeEnterWorld()
            => Before(Body(Runner, SpawnOneSig), @"PrepareCreature\(c,\s*s\.Tier\.MinPlayerTargetLevel,\s*spawn,\s*s\.Tier\.ScalingOptions,\s*s\.DialKeys,", @"c\.EnterWorld\(\)", "the level gate (and transient, rot, activation, level) before EnterWorld");

        [TestMethod]
        public void SpawnOne_TagsSeekersBeforeEnterWorld()
            => Before(Body(Runner, SpawnOneSig), @"if\s*\(spawn\.Seeker\)\s*ThreadDefenseHold\.TagAsSeeker\(c,\s*s\.View\)", @"c\.EnterWorld\(\)", "the seeker tag before the physics layer caches it");

        [TestMethod]
        public void PlaceKnight_PreparesThePillarBeforeEnterWorld()
            => Before(Body(Runner, "private void PlaceKnight(DriftDefenseSession s)"), @"ThreadDefenseHold\.PreparePillar\(c,\s*s\.View,", @"c\.EnterWorld\(\)", "the knight tag before EnterWorld");

        // ---- start: announcer, landblock hold, arena -------------------------------------------------------------

        [TestMethod]
        public void Start_AnnouncesGloballyWithTheDiscordRelay()
            => Has(Body(Runner, StartSig), @"WorldEventAnnouncer\.Broadcast\(WorldEventAnnouncer\.Global\(DriftDefenseRules\.Fill\(tier\.Announcements\?\.Start,[^;]*relayToDiscord:\s*true\)", "the start broadcast");

        [TestMethod]
        public void Start_HoldsTheLandblocks_WithThePermaloadSnapshot()
        {
            var body = Body(Runner, StartSig);
            Before(body, @"var\s+prior\s*=\s*bridge\.SnapshotPermaload\(\)", @"bridge\.Hold\(position,\s*true\)", "the snapshot is taken BEFORE the hold");
            Has(body, @"WorldEventLandblockHold\.ComputeRelease\(prior,\s*keys\)", "only blocks this run made permanent are released");
        }

        [TestMethod]
        public void Start_SuppressesTheArena_AndSweeps()
        {
            var body = Body(Runner, StartSig);
            Has(body, @"DriftTierArena\.Suppress\(anchorLandblock\.Id\.Landblock,\s*anchorLandblock\.Instance,\s*encounterWcids\)", "ambient encounters suppressed");
            Has(body, @"Enqueue\(block,\s*\(\)\s*=>\s*Sweep\(session,\s*block\)\)", "sweepWcids swept on each held block's own queue");
        }

        [TestMethod]
        public void Generators_SkipASuppressedEncounterPass()
            => Before(Body(Generators, "public void Generator_Generate()"), @"if\s*\(ACE\.Server\.DriftTiers\.DriftTierArena\.SuppressesEncounterSpawn\(this\)\)\s*return;", @"if\s*\(!GeneratorDisabled\)", "the arena check runs first");

        // ---- outcomes: field cleared before End; the win holds End for the claim window ---------------------------

        [TestMethod]
        public void Finish_Win_AnnouncesStampsClears_ButDoesNotEnd()
        {
            var body = Body(Runner, FinishSig);
            var win = Regex.Match(body, @"if\s*\(step\.Kind\s*==\s*DriftDefenseStepKind\.Win\)\s*\{(?<b>.*?)\breturn;\s*\}", RegexOptions.Singleline);

            Assert.IsTrue(win.Success, "the Win branch");

            var b = win.Groups["b"].Value;
            Has(b, @"tier\.Announcements\?\.EndSuccess", "the success broadcast");
            Has(b, @"StampEligible\(s\)", "the rewardOwed stamps");
            Has(b, @"ClearField\(s,\s*includeKnight:\s*false\)", "the field is cleared, the knight stays");
            Assert.IsFalse(Regex.IsMatch(b, @"\bend\("), "B2: no End at the win: the retail lock is held until the knight goes");
        }

        [TestMethod]
        public void Finish_ClearsEverythingBeforeEnd()
            => Before(Body(Runner, FinishSig), @"ClearField\(s,\s*includeKnight:\s*true\)", @"\bend\(tier\.Id,\s*reason,", "every non-win end destroys creatures, portals and the knight BEFORE End");

        [TestMethod]
        public void Finish_LoseAnnouncesFailure()
            => Has(Body(Runner, FinishSig), @"if\s*\(reason\s*==\s*DriftTierEndReason\.Fail\)\s*WorldEventAnnouncer\.Broadcast\(WorldEventAnnouncer\.Global\(DriftDefenseRules\.Fill\(tier\.Announcements\?\.EndFail,[^;]*relayToDiscord:\s*true\)", "the failure broadcast");

        [TestMethod]
        public void Stop_TearsDown()
            => Has(Body(Runner, "public void Stop(DriftTierDef tier, DriftTierEndReason reason)"), @"Teardown\(session,\s*reason\)", "a manager Stop tears the session down");

        [TestMethod]
        public void Teardown_DestroysReleasesArenaAndPermaload()
        {
            var body = Body(Runner, TeardownSig);
            Has(body, @"ClearField\(s,\s*includeKnight:\s*true\)", "everything destroyed, knight included");
            Has(body, @"DriftTierArena\.Release\(s\.AnchorLandblock\.Id\.Landblock,\s*s\.AnchorLandblock\.Instance\)", "the arena suppression lifted");
            Has(body, @"ReleasePermaload\(s\.ReleaseKeys\)", "the hold released");
        }

        /// <summary>Owner ruling 2026-12-01: no presence is sampled during the run; eligibility is decided once, at the win.</summary>
        [TestMethod]
        public void Tick_SamplesNoPresence()
            => Assert.IsFalse(Regex.IsMatch(Body(Runner, "private void TickSession(DriftDefenseSession s, DateTime now)"), @"Presence|Sample"), "no per-wave sampling");

        [TestMethod]
        public void Start_UsesTheHealCappedStaticTuning_ScaledByTheKnightDial()
        {
            var start = Body(Runner, StartSig);

            Has(start, @"var knightHealthMult = DriftTierTunables\.KnightHealthMult\(DriftTierTunables\.KeysFor\(tier\.Id\)\);", "the knight health dial, read once at Start");
            Has(start, @"var knight = DriftDefenseRules\.KnightTuning\(def,\s*knightHealthMult\);", "B3 numbers through KnightTuning with the dial");
            Has(start, @"new ThreadDefenseHoldView\(ThreadDefenseHoldView\.BuildTuning\(knight\.UndefendedSeconds,\s*knight\.MinDeathSeconds,\s*knight\.PlayerHealCap\)\)", "the heal-capped three-argument tuning");
        }

        [TestMethod]
        public void Admin_DefenseVerb_AllowsDrafts()
            => Has(Body(Admin, "public static void HandleDriftTier(Session session, params string[] parameters)"),
                @"manager\.Arm\(tierId,\s*request,\s*out\s+var\s+run,\s*ignoreMasterSwitch:\s*true,\s*allowDraft:\s*verb\s*==\s*DriftTierAdminVerb\.Defense\)", "/drifttier defense starts a draft tier");
    
        // ---- review round 1 (#2446) ------------------------------------------------------------------------------

        /// <summary>Item 1: an AiImmobile (or missing) creature wcid refuses the run before anything is held.</summary>
        [TestMethod]
        public void Start_RefusesImmobileCreatures_BeforeTheHold()
            => Before(Body(Runner, StartSig), @"DriftDefenseRules\.ImmobileRefusal\(def,\s*isImmobile\)", @"bridge\.Hold\(", "the immobile check runs before the landblock hold");

        /// <summary>Item 2: the arena is taken under the session gate and only while not stopped.</summary>
        [TestMethod]
        public void Start_TakesTheArenaUnderTheGate_OnlyWhenNotStopped()
            => Has(Body(Runner, StartSig),
                @"lock\s*\(session\.Gate\)\s*\{\s*if\s*\(!session\.Stopped\)\s*\{\s*DriftTierArena\.Suppress\([^;]*;\s*session\.ArenaHeld\s*=\s*true;",
                "a Stop that already tore the session down never leaves a suppression behind");

        /// <summary>Item 3: what can throw without a hold runs before it; from the hold to registration, a throw releases it.</summary>
        [TestMethod]
        public void Start_ResolvesBeforeTheHold_AndReleasesTheHoldOnAThrow()
        {
            var body = Body(Runner, StartSig);
            Before(body, @"new\s+ThreadDefenseHoldView\(", @"bridge\.Hold\(", "the view before the hold");
            Before(body, @"ResolvePortals\(tier,\s*def,\s*position\)", @"bridge\.Hold\(", "the portal spots before the hold");
            Before(body, @"bridge\.Hold\(", @"DriftDefenseRules\.ReleasingOnThrow\(", "the guard covers what follows the hold");
            Has(body, @"DriftDefenseRules\.ReleasingOnThrow\(\(\)\s*=>\s*\{.*?sessions\[tier\.Id\]\s*=\s*created;.*?\},\s*\(\)\s*=>\s*bridge\.ReleasePermaload\(release\)", "registration is inside the guard, whose release is the permaload release");
        }

        [TestMethod]
        public void Start_TheDirectorKnowsThePlannedFinaleBosses()
            => Has(Body(Runner, StartSig), @"DriftDefenseDirector\.For\(def,\s*plan\.Finale\.Count\(x\s*=>\s*x\.Kind\s*==\s*DriftSpawnKind\.Boss\)\)", "item 6: placed < planned aborts");

        /// <summary>Item 5a: the view is active before the knight is published, inside the gate.</summary>
        [TestMethod]
        public void PlaceKnight_ActivatesTheViewBeforePublishingTheKnight()
            => Has(Body(Runner, "private void PlaceKnight(DriftDefenseSession s)"),
                @"lock\s*\(s\.Gate\)\s*\{\s*s\.KnightResolved\s*=\s*true;\s*if\s*\(knight\s*!=\s*null\s*&&\s*!s\.Stopped\)\s*\{\s*s\.View\.Activate\(\);\s*s\.Knight\s*=\s*knight;",
                "Activate, then Knight, under the gate");

        /// <summary>Item 5b: idle seekers are woken too, through the engine's own TryHoldWake on their own queue.</summary>
        [TestMethod]
        public void Tick_IdleIncludesSeekers()
        {
            var body = Body(Runner, "private void TickSession(DriftDefenseSession s, DateTime now)");
            Has(body, @"idle\s*=\s*standing\.Where\(c\s*=>\s*c\.Creature\.MonsterState\s*==\s*Creature\.State\.Idle\)", "every idle creature");
            Assert.IsFalse(Regex.IsMatch(body, @"!c\.Seeker"), "seekers are not filtered out");
        }

        [TestMethod]
        public void WakeIdle_RetriesTheHoldWakeForSeekers()
            => Has(Body(Runner, "private static void WakeIdle(DriftDefenseSession s, List<DriftSpawnedCreature> idle)"),
                @"if\s*\(entry\.Seeker\)\s*\{\s*new\s+ActionChain\(creature,.*?creature\.TryHoldWake\(\);.*?\.EnqueueChain\(\);\s*continue;",
                "a seeker retries the engine wake on its own queue");

        /// <summary>Owner ruling 2026-12-01: the win stamps exactly the online players SelectEligible finds around the knight now.</summary>
        [TestMethod]
        public void StampEligible_SelectsPresentAtTheWin_AroundTheKnight()
        {
            var body = Body(Runner, "private static int StampEligible(DriftDefenseSession s)");
            Has(body, @"var\s+at\s*=\s*s\.Knight\?\.Location\s*\?\?\s*s\.Anchor;", "measured from the knight where he stands");
            Has(body, @"DriftDefenseRules\.SelectEligible\(Candidates\(online\),\s*at\.Instance,\s*kx,\s*ky,\s*at\.PositionZ,\s*s\.Def\.PresenceRadius\)", "one at-win selection");
            Before(body, @"DriftDefenseRules\.SelectEligible\(", @"target\.QuestManager\.Stamp\(stamp\)", "stamps follow the selection");
            Has(body, @"var\s+present\s*=\s*DriftDefenseRules\.SelectEligible\(.*?foreach\s*\(var\s+guid\s+in\s+present\)", "only the selected players are stamped");
        }

        /// <summary>Item 4: the manager stops the defense before it releases the retail lock.</summary>
        [TestMethod]
        public void ManagerEnd_StopsTheDefenseBeforeTheUnlock()
            => Before(Body(Manager, "public bool End(string tierId, DriftTierEndReason reason, string why = null, long? runId = null)"),
                @"env\.Defense\.Stop\(ended\.Tier,\s*reason\)", @"env\.EventLock\.Unlock\(", "teardown first");
}
}
