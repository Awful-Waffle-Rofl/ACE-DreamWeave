using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.AutoTest;
using ACE.Server.Command;
using ACE.Server.Command.Handlers;
using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.Tests.QuestTracker;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoTest
{
    /// <summary>
    /// /test navto (the same destination as goto, as a Nav route) and the item verbs (locate, goto, navto and regen item), driven on a bare Player
    /// through <see cref="AutoTestSeams"/>. What the world database, the loaded landblocks, the generators and the Nav session do is what the seams stand in for.
    /// </summary>
    [TestClass]
    public class AutoTestNavtoItemTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _)
        {
            DefaultPropertyManager.LoadDefaultProperties();
            TestGameTables.EnsureInitialized();
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<PositionType, Position> EphemeralPositions(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<PositionType, Position> PositionCache(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "actionQueue")]
        private static extern ref ActionQueue QueueOf(Player player);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Dispatch")]
        private static extern void Dispatch(Player player, AutoTestCommand cmd);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "NavLookupTarget")]
        private static extern NavTargetLookup NavLookup(Player player, int indicator);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "AutoTestOnLogOut")]
        private static extern void LogOut(Player player);

        private static Player Bare(List<string> replies, AutoTestSeams seams)
        {
            var p = QuestStatusPlayerKit.BarePlayer();
            EphemeralPositions(p) = new Dictionary<PositionType, Position>();
            PositionCache(p) = new Dictionary<PositionType, Position>();
            QueueOf(p) = new ActionQueue();
            p.AutoTestReplyHook = replies.Add;
            p.AutoTestHooks = seams;
            p.Location = At(0x7202_0021);
            return p;
        }

        private static void Run(Player p, string line)
        {
            var parsed = AutoTestArgs.Parse(line.Split(' '));
            Assert.IsTrue(parsed.Ok, line + " : " + parsed.Error);
            Dispatch(p, parsed.Command);
        }

        private static Position At(uint cell, ushort realm = 0) => new Position(cell, 5, 5, 0, 0, 0, 0, 1, Position.InstanceIDFromVars(realm, 0, false));

        private static Weenie W(uint wcid, WeenieType type, string name) => new Weenie
        {
            WeenieClassId = wcid,
            WeenieType = type,
            PropertiesString = name == null ? new Dictionary<PropertyString, string>() : new Dictionary<PropertyString, string> { [PropertyString.Name] = name },
        };

        private static Func<uint, Weenie> Weenies(params Weenie[] all) => wcid => all.FirstOrDefault(w => w.WeenieClassId == wcid);

        private static readonly Weenie Greeter = W(30991, WeenieType.Creature, "Academy Greeter");
        private static readonly Weenie Cap = W(13239, WeenieType.Clothing, "Leather Cap");

        private static bool SamePlace(Position a, Position b) => a.Cell == b.Cell && a.PositionX == b.PositionX && a.PositionY == b.PositionY && a.PositionZ == b.PositionZ && a.Instance == b.Instance;

        private const uint CellA = 0x01AD0001;
        private const uint CellB = 0x01AE0001;
        private const uint CellFar = 0x7F7F0001;

        // ------------------------------------------------------------------ the grammar: navto IS goto's, token for token

        [DataTestMethod]
        [DataRow("npc 100")]
        [DataRow("npc 100 2")]
        [DataRow("step G s")]
        [DataRow("step G 3")]
        [DataRow("loc 7F7F0001 1 2 3")]
        [DataRow("loc 0x7F7F0001 1 2 3 9")]
        [DataRow("set G zone")]
        [DataRow("set G zone i=2")]
        [DataRow("set G zone 3")]
        [DataRow("item 13239")]
        [DataRow("item 13239 4")]
        public void Navto_ParsesEveryGotoForm_IntoTheSameCommand_FlaggedAsNavto(string rest)
        {
            var go = AutoTestArgs.Parse(("#7 goto " + rest).Split(' ')).Command;
            var nav = AutoTestArgs.Parse(("#7 navto " + rest).Split(' '));

            Assert.IsTrue(nav.Ok, nav.Error);

            var c = nav.Command;

            Assert.IsTrue(c.Navto);
            Assert.IsFalse(go.Navto);
            Assert.AreEqual("navto", c.Verb, "every navto reply carries the verb navto");
            Assert.AreEqual(go.Op, c.Op, "the goto op, so the destination is resolved by goto's own code");
            Assert.AreEqual(go.Wcid, c.Wcid);
            Assert.AreEqual(go.GuideId, c.GuideId);
            Assert.AreEqual(go.StepRef, c.StepRef);
            Assert.AreEqual(go.SetKey, c.SetKey);
            Assert.AreEqual(go.PlacementIndex, c.PlacementIndex);
            Assert.AreEqual(go.PlacementIndexGiven, c.PlacementIndexGiven);
            Assert.AreEqual(go.Cell, c.Cell);
            Assert.AreEqual(go.X, c.X);
            Assert.AreEqual(go.Realm, c.Realm);
            Assert.AreEqual("7", c.Seq);
        }

        [DataTestMethod]
        [DataRow("navto")]
        [DataRow("navto nonsense")]
        [DataRow("navto npc")]
        [DataRow("navto npc x")]
        [DataRow("navto npc 1 -1")]
        [DataRow("navto step G")]
        [DataRow("navto loc 7F7F0001 1 2")]
        [DataRow("navto set G")]
        [DataRow("navto item")]
        [DataRow("navto item 1 2 3")]
        public void Navto_RejectsExactlyWhatGotoRejects_UnderItsOwnVerb(string line)
        {
            var r = AutoTestArgs.Parse(("#3 " + line).Split(' '));

            Assert.IsFalse(r.Ok);
            Assert.AreEqual("navto", r.Verb);
            Assert.IsFalse(r.Error.Contains("goto"), "the usage names navto: " + r.Error);
            Assert.IsFalse(AutoTestArgs.Parse(("#3 " + line.Replace("navto", "goto")).Split(' ')).Ok, "goto rejects the same line");
        }

        [TestMethod]
        public void LocateAndRegen_ParseTheItemForm_AndRefuseAnyOtherNoun()
        {
            var locate = AutoTestArgs.Parse("#1 locate item 13239".Split(' ')).Command;
            Assert.AreEqual(AutoTestOp.LocateItem, locate.Op);
            Assert.AreEqual("locate-item", locate.Verb);
            Assert.AreEqual(13239u, locate.Wcid);
            Assert.IsFalse(locate.PlacementIndexGiven);

            var regen = AutoTestArgs.Parse("#2 regen item 13239 2".Split(' ')).Command;
            Assert.AreEqual(AutoTestOp.RegenItem, regen.Op);
            Assert.AreEqual("regen-item", regen.Verb);
            Assert.AreEqual(2, regen.PlacementIndex);
            Assert.IsTrue(regen.PlacementIndexGiven);

            var go = AutoTestArgs.Parse("#3 goto item 13239".Split(' ')).Command;
            Assert.AreEqual(AutoTestOp.GotoItem, go.Op);
            Assert.AreEqual("goto-item", go.Verb);

            foreach (var bad in new[] { "locate", "locate npc 5", "locate item", "locate item x", "locate item 5 -1", "regen", "regen npc 5", "regen item 5 1 2" })
            {
                var r = AutoTestArgs.Parse(("#4 " + bad).Split(' '));
                Assert.IsFalse(r.Ok, bad);
                Assert.IsTrue(r.Verb.StartsWith("locate") || r.Verb.StartsWith("regen"), bad + " -> " + r.Verb);
            }
        }

        [DataTestMethod]
        [DataRow("navto npc 5")]
        [DataRow("goto item 5")]
        [DataRow("locate item 5")]
        [DataRow("regen item 5")]
        public void ClosedGate_RepliesDisabled_ForTheNewForms_WithoutParsingOrEnqueueing(string line)
        {
            var replies = new List<string>();
            var enqueued = new List<AutoTestCommand>();

            AutoTestRouter.Route(("#8 " + line).Split(' '), () => false, replies.Add, enqueued.Add);

            Assert.AreEqual("@@T1 8 gate ERR disabled", replies.Single());
            Assert.AreEqual(0, enqueued.Count);
        }

        [TestMethod]
        public void UsageString_NamesTheNewForms()
        {
            var attr = typeof(AutoTestCommands).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .SelectMany(m => m.GetCustomAttributes<CommandHandlerAttribute>()).Single();

            foreach (var form in new[] { "goto item <wcid> [i]", "navto npc|step|set|loc|item", "locate item <wcid> [i]", "regen item <wcid> [i]" })
                StringAssert.Contains(attr.Usage, form);
        }

        // ------------------------------------------------------------------ navto: the target is goto's destination

        private sealed class NavRig
        {
            public readonly List<string> Replies = new();
            public readonly List<Position> Teleports = new();
            public readonly List<Action<NavSettled>> Starts = new();
            public bool GateOpen = true;
            public Player Player;
            public FakePlacements Placements = new();

            /// <summary>The route cost of a candidate target, or null for no route: what the fake Nav planner answers. Default: its grid distance from the player (so a test that does not care gets the grid-nearest copy).</summary>
            public Func<NavTarget, double?> Cost;

            /// <summary>Every list of candidates the pick was asked about, in the order it got them.</summary>
            public readonly List<IReadOnlyList<NavTarget>> Asked = new();

            /// <summary>When set, the pick's answer is held here instead of being given at once (the real one comes back from a background job).</summary>
            public List<Action> Held;

            /// <summary>The targets the fake planner was asked to price, in order.</summary>
            public readonly List<NavTarget> Planned = new();

            /// <summary>The stale check of each pick, as the production code handed it over.</summary>
            public readonly List<Func<bool>> Stale = new();

            public NavRig(Action<AutoTestSeams> configure = null)
            {
                Placements.Map[30991] = new List<WcidPlacement> { new WcidPlacement(CellA, 12.5f, 20f, 0.5f) };

                var seams = new AutoTestSeams
                {
                    Weenie = Weenies(Greeter, Cap),
                    Placements = Placements,
                    NavStart = Starts.Add,
                    GateOpen = () => GateOpen,
                    NavPickCheapest = (targets, done, stale) =>
                    {
                        Asked.Add(targets);
                        Stale.Add(stale);

                        var answer = NavCheapestPick.Choose(targets, t =>
                        {
                            Planned.Add(t);
                            var cost = Cost != null ? Cost(t) : Player.Location.DistanceTo(t.Position);
                            return cost == null
                                ? new NavPlan(NavClearReason.NoRoute, Array.Empty<NavStep>(), 0)
                                : new NavPlan(NavClearReason.None, new NavStep[1], cost.Value);
                        }, stale);

                        if (Held != null)
                            Held.Add(() => done(answer));
                        else
                            done(answer);
                    },
                };

                configure?.Invoke(seams);
                Player = Bare(Replies, seams);
                Player.AutoTestTeleportHook = Teleports.Add;
            }

            public Position Target => Player.AutoTestNavTarget.Target?.Position;
        }

        [TestMethod]
        public void Navto_Npc_TargetsExactlyWhereGotoNpcTeleports()
        {
            var rig = new NavRig();

            Run(rig.Player, "#1 goto npc 30991");
            Run(rig.Player, "#2 navto npc 30991");

            Assert.AreEqual(1, rig.Teleports.Count, "navto teleports nowhere");
            Assert.IsNotNull(rig.Target);
            Assert.IsTrue(SamePlace(rig.Teleports[0], rig.Target), $"goto {rig.Teleports[0]} vs navto {rig.Target}");
            Assert.AreEqual(rig.Teleports[0].RealmID, rig.Player.AutoTestNavTarget.Target.Realm);
            Assert.AreEqual(1, rig.Starts.Count, "one ordinary route start");
        }

        // The Training Academy has twenty copies of the Greeter in separate dungeon landblocks, and the Nav planner has no route between them. Live run
        // 2026-12-13: a player standing in the 0x7F03 copy was sent to copy 0 (0x7202) and got ERR noroute.
        private const uint AcademyA = 0x720201AD;
        private const uint AcademyB = 0x7F0301AD;
        private const uint AcademyC = 0x860201AD;

        private static NavRig AcademyRig(uint playerCell, ushort playerRealm = 0)
        {
            var rig = new NavRig();
            rig.Placements.Map[30991] = new List<WcidPlacement> { new WcidPlacement(AcademyC, 9f, -31f, 0f), new WcidPlacement(AcademyB, 9f, -31f, 0f), new WcidPlacement(AcademyA, 9f, -31f, 0f) };
            rig.Player.Location = At(playerCell, playerRealm);
            return rig;
        }

        [TestMethod]
        public void Navto_Npc_NoIndex_RoutesToTheCopyThePlayerStandsIn_NotEntryZero()
        {
            var rig = AcademyRig(0x7F030021);

            Run(rig.Player, "#1 navto npc 30991");

            Assert.AreEqual(AcademyB, rig.Target.Cell, "the 0x7F03 copy, not the first of the stable order (0x7202)");
            Assert.IsTrue(rig.Replies.Count == 0 || !rig.Replies.Any(r => r.Contains("ERR")), string.Join("|", rig.Replies));
        }

        [TestMethod]
        public void Navto_Npc_NoIndex_FollowsThePlayerToAnotherCopy()
        {
            var rig = AcademyRig(0x860201F0);

            Run(rig.Player, "#1 navto npc 30991");

            Assert.AreEqual(AcademyC, rig.Target.Cell);
        }

        [TestMethod]
        public void Navto_Npc_AnIndexGiven_IsTheStableOrdersEntry_WhereverThePlayerStands()
        {
            var rig = AcademyRig(0x7F030021);

            Run(rig.Player, "#1 navto npc 30991 0");

            Assert.AreEqual(AcademyA, rig.Target.Cell, "entry 0 of the stable order (cell ascending)");
        }

        // Generator-spawned copies (GeneratorPlacementExpansion): the Mosswart Muckers of the camp exist only through generator 1471, while the wcid's one
        // placed row is in a landblock far away. Live run 2026-12-21: navto npc 1461 from the camp's portal drop priced only that far row (608 m past three
        // portals) and swapped the route's target away from the camp the player stood in.
        private const uint CampDrop = 0xD75D0029;
        private const uint CampSpawn = 0xD85D0009;
        private const uint FarStatic = 0xBB6C0001;
        private const uint CampGenerator = 1471;
        private const uint HoldingGenerator = 87734;

        [TestMethod]
        public void Navto_Npc_NoIndex_AGeneratorCopyNearThePlayer_BeatsAFarPlacedRow()
        {
            var rig = new NavRig();
            rig.Placements.Map[30991] = new List<WcidPlacement>
            {
                new WcidPlacement(FarStatic, 88.2f, 180.5f, 6f),
                new WcidPlacement(CampSpawn, 29.39f, 11.68f, 8f, null, CampGenerator),
            };
            rig.Player.Location = At(CampDrop, 0);

            Run(rig.Player, "#1 navto npc 30991");

            Assert.AreEqual(CampSpawn, rig.Target.Cell, "the camp spawn the generator creates, not the far placed row");
            Assert.AreEqual(2, rig.Planned.Count, "both sources were priced");
        }

        [TestMethod]
        public void Navto_Npc_NoIndex_ASingleNearGeneratorIsInTheFirstBatch_AgainstAFortyCopyGenerator()
        {
            // Forty copies of one generator, all CLOSER by grid distance than the single copy of another (and all routable), would fill the first batch of
            // eight if the sources were ranked as one list. Ranked per source, the single copy is in it, and its cheap route wins.
            const uint SingleCell = 0x30300001;
            var rig = new NavRig { Cost = t => t.Position.Cell == SingleCell ? 10.0 : 1000.0 + FromDrop(t) };
            var list = new List<WcidPlacement> { new WcidPlacement(FarStatic, 88.2f, 180.5f, 6f) };

            for (var i = 0; i < 40; i++)
                list.Add(new WcidPlacement(0xD65D0001u + (uint)i, 10f + i, 20f, 6f, null, HoldingGenerator));

            list.Add(new WcidPlacement(SingleCell, 5f, 5f, 6f, null, CampGenerator));
            rig.Placements.Map[30991] = list;
            rig.Player.Location = At(CampDrop, 0);

            Run(rig.Player, "#1 navto npc 30991");

            Assert.AreEqual(SingleCell, rig.Target.Cell, "the single generator copy was priced in the first batch and its route is the cheapest");
            Assert.IsTrue(rig.Asked.First().Any(t => t.Position.Cell == SingleCell), "first batch holds every source's nearest copy");
        }

        private static double FromDrop(NavTarget t) => At(CampDrop, 0).DistanceTo(t.Position);

        [TestMethod]
        public void Goto_Npc_NoIndex_StaysTheWcidsOwnRow_WhenGeneratorCopiesExist()
        {
            // The indices of a wcid's own rows do not move when generator copies join the list: the generator copies sort after them.
            var rig = new NavRig();
            rig.Placements.Map[30991] = new List<WcidPlacement>
            {
                new WcidPlacement(CampSpawn, 29.39f, 11.68f, 8f, null, CampGenerator),
                new WcidPlacement(0xEB1D0001, 88.2f, 180.5f, 6f),
            };

            Run(rig.Player, "#1 goto npc 30991");
            Run(rig.Player, "#2 goto npc 30991 1");

            Assert.AreEqual(0xEB1D0001u >> 16, rig.Teleports[0].Cell >> 16, "entry 0 is the wcid's own placed row even though the generator copy has the smaller cell");
            Assert.AreEqual(CampSpawn >> 16, rig.Teleports[1].Cell >> 16, "entry 1 is the generator's");
        }

        [TestMethod]
        public void Goto_Npc_NoIndex_StaysEntryZero_SoOnlyNavtoMoved()
        {
            var rig = AcademyRig(0x7F030021);

            Run(rig.Player, "#1 goto npc 30991");

            Assert.AreEqual(AcademyA, rig.Teleports.Single().Cell);
        }

        [TestMethod]
        public void Navto_Npc_NoIndex_ReplyNamesTheEntryItPicked()
        {
            var rig = AcademyRig(0x7F030021);
            rig.Starts.Clear();

            Run(rig.Player, "#1 navto npc 30991");
            rig.Starts.Single()(new NavSettled(NavClearReason.None, 3));

            var reply = rig.Replies.Last();
            Assert.IsTrue(reply.Contains("n=3") && reply.Contains("i=1"), reply);
        }

        [TestMethod]
        public void AutoTestNpcPick_Ranked_PrefersTheSameRealm_ThenTheShorterDistance_AndTiesKeepTheStableOrder_AndIsCapped()
        {
            var home = At(0x7F030021);
            var list = new List<WcidPlacement>
            {
                new WcidPlacement(0x7F030100, 5, 5, 0, 1),   // 0: same landblock, but realm 1
                new WcidPlacement(0x7F030200, 5, 5, 0),      // 1: realm 0, same landblock
                new WcidPlacement(0x7F030300, 5, 5, 0),      // 2: realm 0, same landblock, same distance in x/y as 1
            };

            CollectionAssert.AreEqual(new[] { 1, 2, 0 }, AutoTestNpcPick.Ranked(list, home, 8), "realm first (entry 0 is nearer by distance but is another realm), tie to the earlier entry");
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, AutoTestNpcPick.Ranked(list, At(0x7F030021, 1), 8), "a realm 1 player: the realm 1 placement first");
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, AutoTestNpcPick.Ranked(list, null, 8), "no position: the stable order");
            CollectionAssert.AreEqual(new[] { 1, 2 }, AutoTestNpcPick.Ranked(list, home, 2), "capped at the short list");
            Assert.AreEqual(0, AutoTestNpcPick.Ranked(new List<WcidPlacement>(), home, 8).Count);
        }

        // ------------------------------------------------------------------ navto npc, no index: the copy with the cheapest route

        // The live case (2026-12-13): the player in the Olthoi hive, Sentry 30990 in five copies; the grid-nearest copy was an 8-step route the client
        // got stuck on. The pick prices the routes, so a copy the grid ranks first but the planner cannot route to never wins.
        private const uint Sentry0 = 0x7F0302C2, Sentry1 = 0x800402C2, Sentry2 = 0x8A0102C2, Sentry3 = 0x8D0302C2, Sentry4 = 0x900102C2;

        private static NavRig SentryRig(NavRig rig = null)
        {
            rig ??= new NavRig();
            rig.Placements.Map[30990] = new List<WcidPlacement>
            {
                new WcidPlacement(Sentry0, 9f, -31f, 0f),   // stable 0: grid rank 5th
                new WcidPlacement(Sentry1, 9f, -31f, 0f),   // stable 1: grid rank 4th
                new WcidPlacement(Sentry2, 9f, -31f, 0f),   // stable 2: grid rank 2nd
                new WcidPlacement(Sentry3, 9f, -31f, 0f),   // stable 3: grid rank 1st (the next landblock over from the hive 0x8D04024C)
                new WcidPlacement(Sentry4, 9f, -31f, 0f),   // stable 4: grid rank 3rd (ties 2 on distance)
            };
            rig.Player.Location = At(0x8D04024C);
            return rig;
        }

        [TestMethod]
        public void NavtoNpc_NoIndex_TheGridNearestCopyIsNoRoute_TheCopyThatRoutesIsPickedAndNamedInTheReply()
        {
            var rig = SentryRig();
            rig.Cost = t => t.Position.Cell == Sentry0 ? 4000 : (double?)null;

            Run(rig.Player, "#1 navto npc 30990");

            CollectionAssert.AreEqual(new[] { Sentry3, Sentry2, Sentry4, Sentry1, Sentry0 }, rig.Asked.Single().Select(t => t.Position.Cell).ToList(), "fixture: the grid rank the pick is given");
            Assert.AreEqual(Sentry0, rig.Target.Cell, "the grid-nearest copy has no route; the copy the planner can route to");
            Assert.AreEqual(1, rig.Starts.Count, "the ordinary route start runs after the pick");

            rig.Starts[0](new NavSettled(NavClearReason.None, 4));
            Assert.IsTrue(rig.Replies.Last().Contains("n=5") && rig.Replies.Last().Contains("i=0"), rig.Replies.Last());
        }

        [TestMethod]
        public void NavtoNpc_NoIndex_TheCheapestRouteWins_EvenWhenAnotherCopyIsNearerOnTheGrid()
        {
            var rig = SentryRig();
            var cost = new Dictionary<uint, double> { [Sentry0] = 900, [Sentry1] = 700, [Sentry2] = 150, [Sentry3] = 600, [Sentry4] = 300 };
            rig.Cost = t => cost[t.Position.Cell];

            Run(rig.Player, "#1 navto npc 30990");
            rig.Starts.Single()(new NavSettled(NavClearReason.None, 2));

            Assert.AreEqual(Sentry2, rig.Target.Cell);
            Assert.IsTrue(rig.Replies.Last().Contains("i=2"), rig.Replies.Last());
        }

        [TestMethod]
        public void NavtoNpc_NoIndex_EqualCosts_GoToTheBetterGridRank()
        {
            var rig = SentryRig();
            rig.Cost = t => t.Position.Cell is Sentry2 or Sentry3 ? 500 : (double?)null;

            Run(rig.Player, "#1 navto npc 30990");

            Assert.AreEqual(Sentry3, rig.Target.Cell, "equal costs: the better grid rank (and not the earlier stable entry, Sentry2)");
        }

        private static NavRig TwelveCopiesRig()
        {
            var rig = new NavRig();
            rig.Placements.Map[30990] = Enumerable.Range(0, 12).Select(i => new WcidPlacement(CopyCell(i), 9f, -31f, 0f)).ToList();
            rig.Player.Location = At((0x7007u << 16) | 0x0021);
            return rig;
        }

        private static uint CopyCell(int i) => (0x7000u + (uint)i) << 16 | 0x03C2;

        [TestMethod]
        public void NavtoNpc_NoIndex_PricesTheCopiesInGridRankOrder_EightFirst_AndOnlyEightWhenOneRoutes()
        {
            var rig = TwelveCopiesRig();
            rig.Cost = t => 1000;

            Run(rig.Player, "#1 navto npc 30990");

            var asked = rig.Asked.Single();
            Assert.AreEqual(12, asked.Count, "the pick is told of every copy, best grid rank first");
            Assert.AreEqual(CopyCell(7), asked[0].Position.Cell, "best grid rank first: the copy the player stands in");
            Assert.AreEqual(8, rig.Planned.Count, "a route in the first batch of eight: the other four are never priced");
            CollectionAssert.AreEqual(asked.Take(8).ToList(), rig.Planned, "the eight best grid ranks, in rank order");

            var cells = rig.Planned.Select(t => t.Position.Cell).ToList();
            foreach (var near in Enumerable.Range(4, 7))
                CollectionAssert.Contains(cells, CopyCell(near), "the copies within three landblocks are all in the first batch");
            foreach (var far in Enumerable.Range(0, 3))
                CollectionAssert.DoesNotContain(cells, CopyCell(far), "the farthest copies are not");
        }

        [TestMethod]
        public void NavtoNpc_NoIndex_TheFirstEightHaveNoRoute_TheTenthDoes_TheTenthIsPicked()
        {
            var rig = TwelveCopiesRig();
            rig.Cost = t => t.Position.Cell == rig.Asked[0][9].Position.Cell ? 100 : (double?)null;

            Run(rig.Player, "#1 navto npc 30990");

            var tenth = rig.Asked.Single()[9].Position.Cell;
            Assert.AreEqual(tenth, rig.Target.Cell, "the tenth by grid rank");
            Assert.AreEqual(12, rig.Planned.Count, "the second batch of four was priced after the first eight failed");
            Assert.AreEqual(1, rig.Starts.Count);

            rig.Starts[0](new NavSettled(NavClearReason.None, 2));
            var stable = Enumerable.Range(0, 12).Select(CopyCell).ToList().IndexOf(tenth);
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(rig.Replies.Last(), $@"n=12 i={stable}( |$)"), rig.Replies.Last());
        }

        [TestMethod]
        public void NavtoNpc_NoIndex_NoCopyAmongTwelveHasARoute_EveryCopyIsPriced_ThenNoroute()
        {
            var rig = TwelveCopiesRig();
            rig.Cost = _ => null;

            Run(rig.Player, "#1 navto npc 30990");

            Assert.AreEqual(12, rig.Planned.Count);
            StringAssert.StartsWith(rig.Replies.Single(), "@@T1 1 navto ERR noroute ");
            Assert.AreEqual(0, rig.Starts.Count);
        }

        [TestMethod]
        public void NavtoNpc_NoIndex_AGotoAfterAPickInFlight_SupersedesIt_TheStaleCheckSaysSo_AndItAnswersStopped()
        {
            var rig = SentryRig();
            rig.Held = new List<Action>();

            Run(rig.Player, "#1 navto npc 30990");
            Assert.IsFalse(rig.Stale.Single()(), "not stale while it is the newest command");

            Run(rig.Player, "#2 goto npc 30990 2");

            Assert.IsTrue(rig.Stale.Single()(), "the goto superseded it: the background planning would stop at its next candidate");

            rig.Held.Single()();

            Assert.AreEqual(Sentry2, rig.Teleports.Single().Cell);
            StringAssert.StartsWith(rig.Replies.Last(), "@@T1 1 navto ERR stopped ");
            Assert.AreEqual(0, rig.Starts.Count, "the stale pick started no route");
            Assert.IsNull(rig.Target);
        }

        [TestMethod]
        public void NavtoNpc_NoIndex_ALateAnswerAfterLogout_WithNoSessionAndNoReplyHook_ThrowsNothingAndStartsNothing()
        {
            var rig = SentryRig();
            rig.Held = new List<Action>();

            Run(rig.Player, "#1 navto npc 30990");
            LogOut(rig.Player);
            rig.Player.AutoTestReplyHook = null;

            Assert.IsNull(rig.Player.Session, "fixture: a logged-out player has no session to send to");
            Assert.IsTrue(rig.Stale.Single()(), "logout supersedes the pick");

            rig.Held.Single()();

            Assert.AreEqual(0, rig.Starts.Count);
            Assert.IsNull(rig.Target);
            Assert.AreEqual(0, rig.Replies.Count);
        }

        [TestMethod]
        public void NavtoNpc_NoIndex_NoCopyHasARoute_IsErrNoroute_AndStartsNothing()
        {
            var rig = SentryRig();
            rig.Cost = _ => null;

            Run(rig.Player, "#1 navto npc 30990");

            Assert.AreEqual("@@T1 1 navto ERR noroute cell=8D0302C2 realm=0", rig.Replies.Single(), "the pairs of the best grid-ranked copy, as a navto to it would say");
            Assert.AreEqual(0, rig.Starts.Count);
            Assert.IsNull(rig.Target, "nothing left behind for a later /navto quest");
        }

        [TestMethod]
        public void NavtoNpc_NoIndex_TheAnswerIsAsync_NothingIsSaidOrStartedUntilItArrives()
        {
            var rig = SentryRig();
            rig.Held = new List<Action>();
            rig.Cost = t => t.Position.Cell == Sentry4 ? 100 : 5000;

            Run(rig.Player, "#1 navto npc 30990");

            Assert.AreEqual(0, rig.Replies.Count);
            Assert.AreEqual(0, rig.Starts.Count);
            Assert.IsNull(rig.Target);

            rig.Held.Single()();

            Assert.AreEqual(1, rig.Starts.Count);
            Assert.AreEqual(Sentry4, rig.Target.Cell);
        }

        [TestMethod]
        public void NavtoNpc_NoIndex_ANewerNavtoSupersedesAPickStillBeingPlanned()
        {
            var rig = SentryRig();
            rig.Held = new List<Action>();

            Run(rig.Player, "#1 navto npc 30990");
            Run(rig.Player, "#2 navto npc 30990 3");

            Assert.AreEqual(1, rig.Starts.Count, "the second navto (an index) started at once");
            Assert.AreEqual(Sentry3, rig.Target.Cell);

            rig.Held.Single()();

            StringAssert.StartsWith(rig.Replies.Single(), "@@T1 1 navto ERR stopped ");
            Assert.AreEqual(1, rig.Starts.Count, "the stale pick starts nothing");
            Assert.AreEqual(Sentry3, rig.Target.Cell, "and does not touch the newer target");
        }

        [TestMethod]
        public void NavtoNpc_AnIndexGiven_NeverAsksThePick_AndGotoNeverDoes()
        {
            var rig = SentryRig();

            Run(rig.Player, "#1 navto npc 30990 2");
            Run(rig.Player, "#2 goto npc 30990");

            Assert.AreEqual(0, rig.Asked.Count);
            Assert.AreEqual(Sentry2, rig.Target.Cell);
            Assert.AreEqual(Sentry0, rig.Teleports.Single().Cell, "goto keeps the stable order's entry 0");
        }

        [TestMethod]
        public void NavtoNpc_NoIndex_PendWhileTheGraphBuilds_IsPend_AndPlacementErrorsPassThrough()
        {
            var pending = SentryRig();
            pending.Player.AutoTestHooks.NavPickCheapest = (_, done, _) => done(NavPick.Of(NavPickKind.Pending, NavClearReason.None));

            Run(pending.Player, "#1 navto npc 30990");
            Run(pending.Player, "#2 navto npc 555");
            pending.Placements.Loading.Add(30990);
            Run(pending.Player, "#3 navto npc 30990");

            CollectionAssert.AreEqual(new[]
            {
                "@@T1 1 navto PEND",
                "@@T1 2 navto ERR noplacement wcid=555",
                "@@T1 3 navto PEND",
            }, pending.Replies);
            Assert.AreEqual(0, pending.Starts.Count);
            Assert.IsNull(pending.Target);
        }

        [DataTestMethod]
        [DataRow(NavPickKind.Disabled, NavClearReason.Disabled, "navdisabled")]
        [DataRow(NavPickKind.Failed, NavClearReason.GraphFailed, "graphfailed")]
        [DataRow(NavPickKind.NotHere, NavClearReason.NotHere, "nothere")]
        [DataRow(NavPickKind.NoRoute, NavClearReason.OtherRealm, "otherrealm")]
        public void NavtoNpc_NoIndex_APickThatCannotRun_RepliesTheSameCodesARouteWould(NavPickKind kind, NavClearReason reason, string code)
        {
            var rig = SentryRig();
            rig.Player.AutoTestHooks.NavPickCheapest = (_, done, _) => done(NavPick.Of(kind, reason));

            Run(rig.Player, "#1 navto npc 30990");

            StringAssert.StartsWith(rig.Replies.Single(), $"@@T1 1 navto ERR {code} ");
            Assert.AreEqual(0, rig.Starts.Count);
            Assert.IsNull(rig.Target);
        }

        [TestMethod]
        public void Navto_EveryForm_TargetsGotosDestination_ForTheSameArguments()
        {
            var guide = Gd.Guide("G1", new[] { Gd.Step("s", Gd.Manual(), npc: 30991) }, realm: 0);
            var spots = new Dictionary<ushort, IReadOnlyList<AutoTestSpot>> { [0x1234] = new[] { new AutoTestSpot(0x12340100, 1, 2, 3, 1) } };
            var guideWithSet = Gd.Guide("G2", new[] { Gd.Step("enter", Gd.EnterDet("zone")) }, complete: Gd.Stamp("Never"),
                sets: new Dictionary<string, IReadOnlyList<ushort>> { ["zone"] = new ushort[] { 0x1234 } });
            var planner = new QuestPinPlanner(new ACE.Server.QuestTracker.Portals.QuestPinResolver(() => ACE.Server.Tests.QuestTracker.Portals.Fx.Graph(), new ACE.Server.QuestTracker.Portals.RouteCache(), () => false),
                ACE.Server.Tests.QuestTracker.Portals.Fx.IsDungeon, new FakePlacements { Map = { [30991] = new List<WcidPlacement> { new WcidPlacement(CellA, 12.5f, 20f, 0.5f) } } });
            var candidate = new AutoTestItemCandidate(AutoTestItemKind.Generator, CellB, 3f, 4f, 5f, 0, 9000, 77);

            foreach (var rest in new[] { "npc 30991", "step G1 s", "loc 7F7F0001 1 2 3", "loc 7F7F0001 1 2 3 5", "set G2 zone", "item 13239" })
            {
                var rig = new NavRig(s =>
                {
                    s.Guide = id => id == "G1" ? guide : id == "G2" ? guideWithSet : null;
                    s.Planner = planner;
                    s.Spots = (ushort lb, int realm, out IReadOnlyList<AutoTestSpot> found) => { found = spots.TryGetValue(lb, out var l) ? l : null; return found != null; };
                    s.LiveItems = _ => Array.Empty<AutoTestItemCandidate>();
                    s.Items = (uint wcid, out IReadOnlyList<AutoTestItemCandidate> found) => { found = new[] { candidate }; return true; };
                });

                var prior = QuestGuideCatalog.Current;

                try
                {
                    QuestGuideCatalog.SetCurrent(Gd.Catalog(guideWithSet));
                    Run(rig.Player, "#1 goto " + rest);
                    Run(rig.Player, "#2 navto " + rest);
                }
                finally
                {
                    QuestGuideCatalog.SetCurrent(prior);
                }

                Assert.AreEqual(1, rig.Teleports.Count, rest + ": " + string.Join(" | ", rig.Replies));
                Assert.IsNotNull(rig.Target, rest + ": " + string.Join(" | ", rig.Replies));
                Assert.IsTrue(SamePlace(rig.Teleports[0], rig.Target), $"{rest}: goto {rig.Teleports[0]} vs navto {rig.Target}");
            }
        }

        [TestMethod]
        public void Navto_RepliesOnlyWhenThePlanIsIn_WithStepsAfterTheRealm_AndTheGotoPairsAfterThat()
        {
            var rig = new NavRig();

            Run(rig.Player, "#1 navto npc 30991");

            Assert.AreEqual(0, rig.Replies.Count, "no reply while the plan is being made");
            Assert.AreEqual(1, rig.Starts.Count);

            rig.Starts[0](new NavSettled(NavClearReason.None, 3));

            Assert.AreEqual("@@T1 1 navto OK cell=01AD0001 x=12.5 y=20 z=0.5 realm=0 steps=3 n=1 i=0 wcid=30991 name=Academy%20Greeter", rig.Replies.Single());
            Assert.IsNotNull(rig.Target, "the target stays set after the answer, so the agent's own route request finds it");
        }

        [DataTestMethod]
        [DataRow(NavClearReason.NoRoute, "noroute")]
        [DataRow(NavClearReason.OtherRealm, "otherrealm")]
        [DataRow(NavClearReason.GraphFailed, "graphfailed")]
        [DataRow(NavClearReason.TargetGone, "targetgone")]
        [DataRow(NavClearReason.NotHere, "nothere")]
        [DataRow(NavClearReason.Disabled, "navdisabled")]
        public void Navto_ARouteThatEndsBeforeItIsFollowed_IsAnErr_AndDropsItsTarget(NavClearReason reason, string code)
        {
            var rig = new NavRig();

            Run(rig.Player, "#1 navto npc 30991");
            Assert.IsNotNull(rig.Target);

            rig.Starts[0](new NavSettled(reason, 0));

            Assert.AreEqual($"@@T1 1 navto ERR {code} cell=01AD0001 realm=0", rig.Replies.Single());
            Assert.IsNull(rig.Target, "a refused navto leaves nothing behind for a later /navto quest");
        }

        [TestMethod]
        public void Navto_PlannerNotReady_IsPend_AndDropsItsTarget()
        {
            var rig = new NavRig();

            Run(rig.Player, "#1 navto npc 30991");
            Assert.IsNotNull(rig.Target, "positive control");

            rig.Starts[0](new NavSettled(NavClearReason.NotReady, 0));

            Assert.AreEqual("@@T1 1 navto PEND", rig.Replies.Single());
            Assert.IsNull(rig.Target, "the runner sends the navto again, which sets the target again");
        }

        [TestMethod]
        public void Navto_AnOlderNavtoThatFailsLater_DoesNotDropTheNewerTarget()
        {
            var rig = new NavRig();
            rig.Placements.Map[30991].Add(new WcidPlacement(CellB, 1f, 2f, 3f));

            Run(rig.Player, "#1 navto npc 30991 0");
            var first = rig.Target;

            Run(rig.Player, "#2 navto npc 30991 1");
            var second = rig.Target;

            Assert.IsFalse(SamePlace(first, second));

            // An older request that fails after a newer navto set its target must not take that target with it.
            rig.Starts[0](new NavSettled(NavClearReason.NoRoute, 0));

            StringAssert.StartsWith(rig.Replies.Single(), "@@T1 1 navto ERR noroute ");
            Assert.IsTrue(SamePlace(second, rig.Target), "the newer target survives");

            rig.Starts[1](new NavSettled(NavClearReason.None, 2));
            StringAssert.StartsWith(rig.Replies.Last(), "@@T1 2 navto OK ");
        }

        [TestMethod]
        public void Navto_AStartThatThrows_LeavesNoTargetBehind()
        {
            var rig = new NavRig(s => s.NavStart = _ => throw new InvalidOperationException("session broke"));

            Assert.ThrowsExactly<InvalidOperationException>(() => Run(rig.Player, "#1 navto npc 30991"));

            Assert.IsNull(rig.Target, "the override is cleared; RunAutoTest turns the exception into ERR exception");
        }

        [TestMethod]
        public void Navto_GotosOwnErrors_PassThrough_AndNothingIsStartedOrSet()
        {
            var rig = new NavRig();

            Run(rig.Player, "#1 navto npc 555");
            Run(rig.Player, "#2 navto npc 30991 5");
            Run(rig.Player, "#3 navto step Nope s");
            rig.Placements.Loading.Add(30991);
            Run(rig.Player, "#4 navto npc 30991");

            CollectionAssert.AreEqual(new[]
            {
                "@@T1 1 navto ERR noplacement wcid=555",
                "@@T1 2 navto ERR badindex n=1",
                "@@T1 3 navto ERR unknownguide id=Nope",
                "@@T1 4 navto PEND",
            }, rig.Replies);
            Assert.AreEqual(0, rig.Starts.Count);
            Assert.IsNull(rig.Target);
        }

        // ------------------------------------------------------------------ the override: first for indicator 0, gated, cleared

        [TestMethod]
        public void TheTarget_AnswersIndicatorZeroFirst_WhileTheGateIsOpen()
        {
            var rig = new NavRig();

            Run(rig.Player, "#1 navto npc 30991");

            var look = NavLookup(rig.Player, 0);

            Assert.AreEqual(NavLookupState.Found, look.State);
            Assert.AreEqual(rig.Target.Cell, look.Target.Position.Cell);
            Assert.AreEqual("Academy Greeter", look.Target.Label);
        }

        [TestMethod]
        public void TheTarget_IsNeverHonoured_WithTheGateClosed_AndIsDroppedForGood()
        {
            var rig = new NavRig();

            Run(rig.Player, "#1 navto npc 30991");
            Assert.IsNotNull(rig.Target, "positive control: the target is set");

            rig.GateOpen = false;
            var closed = NavLookup(rig.Player, 0);

            Assert.IsFalse(closed.State == NavLookupState.Found && closed.Target.Label == "Academy Greeter", "a player without the gate gets the plain quest behaviour");
            Assert.IsNull(rig.Target, "and the target is dropped");

            rig.GateOpen = true;
            var reopened = NavLookup(rig.Player, 0);

            Assert.IsFalse(reopened.State == NavLookupState.Found && reopened.Target.Label == "Academy Greeter", "a gate that closed is not re-trusted when it reopens");
        }

        [TestMethod]
        public void ThePinSlots_AreNeverTheTarget()
        {
            var rig = new NavRig();

            Run(rig.Player, "#1 navto npc 30991");

            for (var slot = 1; slot <= 5; slot++)
            {
                var look = NavLookup(rig.Player, slot);
                Assert.IsFalse(look.State == NavLookupState.Found && look.Target.Label == "Academy Greeter", "slot " + slot);
            }
        }

        [TestMethod]
        public void TheTarget_IsClearedByTrack_ResetQuests_AndLogout()
        {
            foreach (var clear in new Action<Player>[]
            {
                p => Run(p, "#9 track none"),
                p => Run(p, "#9 reset quests all"),
                p => LogOut(p),
            })
            {
                var rig = new NavRig();

                Run(rig.Player, "#1 navto npc 30991");
                Assert.IsNotNull(rig.Target, "positive control");

                clear(rig.Player);

                Assert.IsNull(rig.Target);
                var look = NavLookup(rig.Player, 0);
                Assert.IsFalse(look.State == NavLookupState.Found && look.Target.Label == "Academy Greeter");
            }
        }

        [TestMethod]
        public void TheTarget_IsClearedByAFailedTrack_Too()
        {
            var rig = new NavRig();

            Run(rig.Player, "#1 navto npc 30991");
            Run(rig.Player, "#2 track NoSuchGuide");

            Assert.AreEqual("@@T1 2 track ERR unknownguide id=NoSuchGuide", rig.Replies.Last());
            Assert.IsNull(rig.Target);
        }

        // ------------------------------------------------------------------ the item locator: every kind, the order, the pick

        private static AutoTestItemCandidate Live(uint cell, float x, uint gen = 0, ushort realm = 0)
            => new AutoTestItemCandidate(AutoTestItemKind.Live, cell, x, 0f, 0f, realm, gen == 0 ? 0u : 9000u, gen, 0, 0xABC00001);

        private static Player ItemPlayer(List<string> replies, IReadOnlyList<AutoTestItemCandidate> live, IReadOnlyList<AutoTestItemCandidate> statics, Func<bool> loaded = null,
            Action<AutoTestSeams> configure = null)
        {
            var seams = new AutoTestSeams
            {
                Weenie = Weenies(Cap),
                LiveItems = _ => live ?? Array.Empty<AutoTestItemCandidate>(),
                Items = (uint wcid, out IReadOnlyList<AutoTestItemCandidate> found) =>
                {
                    found = (loaded?.Invoke() ?? true) ? statics ?? Array.Empty<AutoTestItemCandidate>() : null;
                    return found != null;
                },
            };

            configure?.Invoke(seams);
            return Bare(replies, seams);
        }

        [TestMethod]
        public void Locate_ALiveObjectWithAGenerator_IsKindLive_Gen1_AndStamps()
        {
            var replies = new List<string>();
            var p = ItemPlayer(replies, new[] { Live(CellA, 12.5f, gen: 77) }, null);

            Run(p, "#1 locate item 13239");

            Assert.AreEqual("@@T1 1 locate-item OK cell=01AD0001 x=12.5 y=0 z=0 realm=0 kind=live n=1 i=0 gen=1 genwcid=9000 name=Leather%20Cap", replies.Single());
        }

        [TestMethod]
        public void Locate_ALiveObjectWithNoGenerator_IsKindLive_Gen0_NoStamp()
        {
            var replies = new List<string>();
            var p = ItemPlayer(replies, new[] { Live(CellA, 12.5f) }, null);

            Run(p, "#1 locate item 13239");

            Assert.AreEqual("@@T1 1 locate-item OK cell=01AD0001 x=12.5 y=0 z=0 realm=0 kind=live n=1 i=0 gen=0 nostamp=1 name=Leather%20Cap", replies.Single());
        }

        [TestMethod]
        public void Locate_StaticKinds_Generator_Linked_Plain()
        {
            var generator = new AutoTestItemCandidate(AutoTestItemKind.Generator, CellA, 1f, 2f, 3f, 0, 9000, 77);
            var linked = new AutoTestItemCandidate(AutoTestItemKind.Linked, CellB, 4f, 5f, 6f, 0, 15759, 88, 99);
            var plain = new AutoTestItemCandidate(AutoTestItemKind.Plain, CellFar, 7f, 8f, 9f, 0);

            var expected = new Dictionary<AutoTestItemKind, string>
            {
                [AutoTestItemKind.Generator] = "@@T1 1 locate-item OK cell=01AD0001 x=1 y=2 z=3 realm=0 kind=generator n=1 i=0 genwcid=9000 name=Leather%20Cap",
                [AutoTestItemKind.Linked] = "@@T1 1 locate-item OK cell=01AE0001 x=4 y=5 z=6 realm=0 kind=linked n=1 i=0 genwcid=15759 name=Leather%20Cap",
                [AutoTestItemKind.Plain] = "@@T1 1 locate-item OK cell=7F7F0001 x=7 y=8 z=9 realm=0 kind=plain n=1 i=0 nostamp=1 name=Leather%20Cap",
            };

            foreach (var (cand, kind) in new[] { (generator, AutoTestItemKind.Generator), (linked, AutoTestItemKind.Linked), (plain, AutoTestItemKind.Plain) })
            {
                var replies = new List<string>();
                var p = ItemPlayer(replies, null, new[] { cand });

                Run(p, "#1 locate item 13239");

                Assert.AreEqual(expected[kind], replies.Single(), kind.ToString());
            }
        }

        [TestMethod]
        public void Locate_ALiveObject_BeatsTheStaticAnswer_OnlyWhenOneExists()
        {
            var replies = new List<string>();
            var generator = new AutoTestItemCandidate(AutoTestItemKind.Generator, CellA, 1f, 2f, 3f, 0, 9000, 77);

            var p = ItemPlayer(replies, new[] { Live(CellB, 4f, gen: 77) }, new[] { generator });
            Run(p, "#1 locate item 13239");
            StringAssert.Contains(replies.Last(), "kind=live", "a live object is the first answer");

            p = ItemPlayer(replies, Array.Empty<AutoTestItemCandidate>(), new[] { generator });
            Run(p, "#2 locate item 13239");
            StringAssert.Contains(replies.Last(), "kind=generator", "none live: the static answer");
        }

        [TestMethod]
        public void Locate_ColdStaticAnswer_IsPend_ThenOkOnceLoaded_AndNeverBlocks()
        {
            var replies = new List<string>();
            var ready = false;
            var p = ItemPlayer(replies, null, new[] { new AutoTestItemCandidate(AutoTestItemKind.Plain, CellA, 1f, 2f, 3f, 0) }, () => ready);

            Run(p, "#1 locate item 13239");
            Assert.AreEqual("@@T1 1 locate-item PEND", replies.Last());

            ready = true;
            Run(p, "#2 locate item 13239");
            StringAssert.StartsWith(replies.Last(), "@@T1 2 locate-item OK ");
        }

        [TestMethod]
        public void Locate_NothingAnywhere_IsNoPlacement_AndABadIndexSaysHowMany()
        {
            var replies = new List<string>();
            var none = ItemPlayer(replies, null, null);

            Run(none, "#1 locate item 13239");
            Assert.AreEqual("@@T1 1 locate-item ERR noplacement wcid=13239", replies.Last());

            var two = ItemPlayer(replies, null, new[]
            {
                new AutoTestItemCandidate(AutoTestItemKind.Plain, CellA, 1f, 2f, 3f, 0),
                new AutoTestItemCandidate(AutoTestItemKind.Plain, CellB, 1f, 2f, 3f, 0),
            });

            Run(two, "#2 locate item 13239 2");
            Assert.AreEqual("@@T1 2 locate-item ERR badindex n=2", replies.Last());
        }

        [TestMethod]
        public void Locate_IndexIsInTheStableOrder_AndNoIndexIsTheNearestToThePlayer()
        {
            // Stable order (kind, realm, cell, x, y, z): generator 0x01AD..., generator 0x01AE..., linked far, plain.
            var near = new AutoTestItemCandidate(AutoTestItemKind.Plain, 0x7202_0001, 6f, 5f, 0f, 0);     // beside the player (7202/5,5,0)
            var gen = new AutoTestItemCandidate(AutoTestItemKind.Generator, CellA, 1f, 2f, 3f, 0, 9000, 77);
            var linked = new AutoTestItemCandidate(AutoTestItemKind.Linked, CellB, 4f, 5f, 6f, 0, 15759, 88, 99);
            var pool = new[] { near, linked, gen };

            var replies = new List<string>();
            var p = ItemPlayer(replies, null, pool);

            Run(p, "#1 locate item 13239");
            StringAssert.Contains(replies.Last(), "cell=72020001", "no index: the nearest");
            StringAssert.Contains(replies.Last(), " n=3 i=2 ", "its place in the stable order is reported, so a runner can ask for it again");

            Run(p, "#2 locate item 13239 0");
            StringAssert.Contains(replies.Last(), "kind=generator");
            Run(p, "#3 locate item 13239 1");
            StringAssert.Contains(replies.Last(), "kind=linked");
            Run(p, "#4 locate item 13239 2");
            StringAssert.Contains(replies.Last(), "kind=plain");

            // Moving the player changes the nearest, never the index order.
            p.Location = At(0x01AD0001);
            Run(p, "#5 locate item 13239");
            StringAssert.Contains(replies.Last(), "kind=generator");
            StringAssert.Contains(replies.Last(), " i=0 ");
            Run(p, "#6 locate item 13239 2");
            StringAssert.Contains(replies.Last(), "kind=plain");
        }

        [TestMethod]
        public void Locate_ThePlayersOwnRealmBeatsACloserOtherRealm()
        {
            var otherRealmClose = new AutoTestItemCandidate(AutoTestItemKind.Plain, 0x7202_0001, 5f, 5f, 0f, 3);
            var sameRealmFar = new AutoTestItemCandidate(AutoTestItemKind.Plain, CellFar, 5f, 5f, 0f, 0);

            var replies = new List<string>();
            var p = ItemPlayer(replies, null, new[] { otherRealmClose, sameRealmFar });

            Run(p, "#1 locate item 13239");

            StringAssert.Contains(replies.Last(), "cell=7F7F0001");
            StringAssert.Contains(replies.Last(), "realm=0");
        }

        [TestMethod]
        public void GotoItem_TeleportsToTheChosenCandidate_AndCarriesTheLocateFields()
        {
            var linked = new AutoTestItemCandidate(AutoTestItemKind.Linked, CellB, 4f, 5f, 6f, 5, 15759, 88, 99);
            var replies = new List<string>();
            var dests = new List<Position>();
            var p = ItemPlayer(replies, null, new[] { linked });
            p.AutoTestTeleportHook = dests.Add;

            Run(p, "#1 goto item 13239");

            Assert.AreEqual("@@T1 1 goto-item OK cell=01AE0001 x=4 y=5 z=6 realm=5 kind=linked n=1 i=0 genwcid=15759 name=Leather%20Cap", replies.Single());
            Assert.AreEqual(Position.InstanceIDFromVars(5, 0, false), dests.Single().Instance);
            Assert.AreEqual(CellB, dests.Single().Cell);
        }

        [TestMethod]
        public void NavtoItem_Reply_CarriesTheLocateFields_AfterSteps()
        {
            var gen = new AutoTestItemCandidate(AutoTestItemKind.Generator, CellA, 1f, 2f, 3f, 0, 9000, 77);
            var starts = new List<Action<NavSettled>>();
            var replies = new List<string>();
            var p = ItemPlayer(replies, null, new[] { gen }, null, s => s.NavStart = starts.Add);

            Run(p, "#1 navto item 13239");
            starts.Single()(new NavSettled(NavClearReason.None, 4));

            Assert.AreEqual("@@T1 1 navto OK cell=01AD0001 x=1 y=2 z=3 realm=0 steps=4 kind=generator n=1 i=0 genwcid=9000 name=Leather%20Cap", replies.Single());
        }

        // ------------------------------------------------------------------ regen item

        [TestMethod]
        public void Regen_HandsTheChosenCandidateToTheGenerator_AndReportsWhatItSpawned()
        {
            var gen = new AutoTestItemCandidate(AutoTestItemKind.Generator, CellA, 1f, 2f, 3f, 0, 9000, 77);
            var seen = new List<(AutoTestItemCandidate, uint)>();
            var replies = new List<string>();
            var p = ItemPlayer(replies, null, new[] { gen }, null, s => s.Regen = (cand, wcid, done) =>
            {
                seen.Add((cand, wcid));
                done(new AutoTestRegenOutcome(null, 1, 0, new Position(CellA, 1f, 2f, 3f, 0, 0, 0, 1, Position.InstanceIDFromVars(0, 0, false))));
            });

            Run(p, "#1 regen item 13239");

            Assert.AreEqual((gen, 13239u), seen.Single());
            Assert.AreEqual("@@T1 1 regen-item OK spawned=1 present=0 cell=01AD0001 x=1 y=2 z=3 realm=0 kind=generator n=1 i=0 genwcid=9000 name=Leather%20Cap", replies.Single());
        }

        [TestMethod]
        public void Regen_AnItemThatIsAlreadyThere_IsOkWithSpawned0()
        {
            var replies = new List<string>();
            var p = ItemPlayer(replies, new[] { Live(CellA, 1f, gen: 77) }, null, null,
                s => s.Regen = (cand, wcid, done) => done(new AutoTestRegenOutcome(null, 0, 1)));

            Run(p, "#1 regen item 13239");

            Assert.AreEqual("@@T1 1 regen-item OK spawned=0 present=1 kind=live n=1 i=0 gen=1 genwcid=9000 name=Leather%20Cap", replies.Single());
        }

        [TestMethod]
        public void Regen_Errors_CarryTheirCode_AndTheLandblockWhenItIsNotLoaded()
        {
            var gen = new AutoTestItemCandidate(AutoTestItemKind.Generator, CellFar, 1f, 2f, 3f, 0, 9000, 77);

            foreach (var code in new[] { "nogenerator", "notloaded", "noprofile", "spawnfailed" })
            {
                var replies = new List<string>();
                var p = ItemPlayer(replies, null, new[] { gen }, null, s => s.Regen = (cand, wcid, done) => done(AutoTestRegenOutcome.Fail(code)));

                Run(p, "#1 regen item 13239");

                Assert.AreEqual(code == "notloaded" ? "@@T1 1 regen-item ERR notloaded lb=7F7F kind=generator" : $"@@T1 1 regen-item ERR {code} kind=generator", replies.Single());
            }
        }

        [TestMethod]
        public void Regen_OnlyGeneratorOwnedCandidatesCount_APlainOrStrayLiveOneNeverHidesTheGenerator()
        {
            var plain = new AutoTestItemCandidate(AutoTestItemKind.Plain, CellFar, 1f, 2f, 3f, 0);
            var gen = new AutoTestItemCandidate(AutoTestItemKind.Generator, CellA, 1f, 2f, 3f, 0, 9000, 77);
            var seen = new List<AutoTestItemCandidate>();
            var replies = new List<string>();

            // Only a plain placement: there is no generator to ask.
            var p = ItemPlayer(replies, null, new[] { plain }, null, s => s.Regen = (c, w, d) => seen.Add(c));
            Run(p, "#1 regen item 13239");
            Assert.AreEqual("@@T1 1 regen-item ERR nogenerator wcid=13239", replies.Last());

            // A stray live copy (nobody's generator spawned it) beside a generator placement: regen goes to the generator.
            p = ItemPlayer(replies, new[] { Live(CellB, 4f) }, new[] { plain, gen }, null, s => s.Regen = (c, w, d) => seen.Add(c));
            Run(p, "#2 regen item 13239");
            Assert.AreEqual(gen, seen.Single());

            // locate, by contrast, still reports the live stray first.
            Run(p, "#3 locate item 13239");
            StringAssert.Contains(replies.Last(), "kind=live");
        }

        [TestMethod]
        public void Regen_PendAndNoPlacement_NeverReachTheGenerator()
        {
            var called = 0;
            var replies = new List<string>();
            var p = ItemPlayer(replies, null, null, () => false, s => s.Regen = (c, w, d) => called++);

            Run(p, "#1 regen item 13239");
            Assert.AreEqual("@@T1 1 regen-item PEND", replies.Single());

            p = ItemPlayer(replies, null, null, null, s => s.Regen = (c, w, d) => called++);
            Run(p, "#2 regen item 13239");
            Assert.AreEqual("@@T1 2 regen-item ERR noplacement wcid=13239", replies.Last());
            Assert.AreEqual(0, called);
        }

        // ------------------------------------------------------------------ navto npc W1,W2: the cheapest route over the copies of several wcids

        // The live case (2026-12-17, TrainingAcademy, item 12710 Bellows): dropper 12703 spawns only in landblocks 0x0363-0x0368, dropper 29333 in all
        // twenty academies, and the player stands in 0x8D04. The planner sent the character to 12703 (a 7-step route out of the academy).
        private const uint Mosswart = 12703, Thrungus = 29333;
        private const uint MosswartCell = 0x036302C2, ThrungusHere = 0x8D0402C2, ThrungusOther = 0x8A0102C2;

        private static NavRig DropperRig(double mosswartCost = 7000, double thrungusCost = 40)
        {
            var rig = new NavRig(s => s.Weenie = Weenies(Greeter, Cap, W(Mosswart, WeenieType.Creature, "Thieving Mosswart"), W(Thrungus, WeenieType.Creature, "Thieving Thrungus")));
            rig.Placements.Map[Mosswart] = new List<WcidPlacement> { new WcidPlacement(MosswartCell, 9f, -31f, 0f) };
            rig.Placements.Map[Thrungus] = new List<WcidPlacement> { new WcidPlacement(ThrungusOther, 9f, -31f, 0f), new WcidPlacement(ThrungusHere, 9f, -31f, 0f) };
            rig.Player.Location = At(0x8D040021);
            rig.Cost = t => t.Position.Cell switch { MosswartCell => mosswartCost, ThrungusHere => thrungusCost, _ => 9000 };
            return rig;
        }

        [TestMethod]
        public void NavtoNpcList_TheSecondWcidsCopyIsCheaper_ThatCopyWins_AndTheReplyNamesItsWcid()
        {
            var rig = DropperRig();

            Run(rig.Player, "#1 navto npc 12703,29333");

            Assert.AreEqual(1, rig.Asked.Count, "one pick over every copy of every wcid");
            CollectionAssert.AreEquivalent(new[] { MosswartCell, ThrungusHere, ThrungusOther }, rig.Asked.Single().Select(t => t.Position.Cell).ToList());
            Assert.AreEqual(ThrungusHere, rig.Target.Cell);
            Assert.AreEqual(1, rig.Starts.Count);

            rig.Starts[0](new NavSettled(NavClearReason.None, 3));
            var reply = rig.Replies.Last();
            StringAssert.StartsWith(reply, $"@@T1 1 navto OK cell={ThrungusHere:X8} ");
            StringAssert.Contains(reply, " steps=3 n=2 i=1 wcid=29333 name=Thieving%20Thrungus");
        }

        [TestMethod]
        public void NavtoNpcList_TheFirstWcidsCopyIsCheaper_ThatCopyWins_WhateverTheOrderListed()
        {
            var rig = DropperRig(mosswartCost: 10, thrungusCost: 400);
            Run(rig.Player, "#1 navto npc 12703,29333");
            Assert.AreEqual(MosswartCell, rig.Target.Cell);
            rig.Starts.Single()(new NavSettled(NavClearReason.None, 2));
            StringAssert.Contains(rig.Replies.Last(), " n=1 i=0 wcid=12703 name=Thieving%20Mosswart");

            var flipped = DropperRig(mosswartCost: 10, thrungusCost: 400);
            Run(flipped.Player, "#1 navto npc 29333,12703");
            Assert.AreEqual(MosswartCell, flipped.Target.Cell, "the list order does not decide the winner, the route cost does");
        }

        [TestMethod]
        public void NavtoNpcList_EqualCosts_GoToTheBetterGridRank()
        {
            var rig = DropperRig(mosswartCost: 100, thrungusCost: 100);

            Run(rig.Player, "#1 navto npc 12703,29333");

            Assert.AreEqual(ThrungusHere, rig.Target.Cell, "the player stands in 0x8D04: the 0x8D04 copy ranks first, though 12703 is listed first");
        }

        // ---- prefer live across the candidates: a wcid whose every place hangs under an event that is off (the event-only fallback) is not there now

        [TestMethod]
        public void NavtoNpcList_ALiveCandidateBeatsANearerCheaperFallbackOnlyOne()
        {
            // Mosswart stands in for the Dryreach Tumerok Guard: cheapest route by far, but its only place is the event-only fallback. Thrungus has a live place.
            var rig = DropperRig(mosswartCost: 10, thrungusCost: 400);
            rig.Placements.EventOnly.Add(Mosswart);

            Run(rig.Player, "#1 navto npc 12703,29333");

            CollectionAssert.AreEquivalent(new[] { ThrungusHere, ThrungusOther }, rig.Asked.Single().Select(t => t.Position.Cell).ToList(), "the fallback-only wcid's copy is not offered to the pick");
            Assert.AreEqual(ThrungusHere, rig.Target.Cell);
            rig.Starts.Single()(new NavSettled(NavClearReason.None, 3));
            StringAssert.Contains(rig.Replies.Last(), " wcid=29333 ");
        }

        [TestMethod]
        public void NavtoNpcList_TheListOrderDoesNotMatter_ForTheFallbackDrop()
        {
            var rig = DropperRig(mosswartCost: 10, thrungusCost: 400);
            rig.Placements.EventOnly.Add(Mosswart);

            Run(rig.Player, "#1 navto npc 29333,12703");

            Assert.AreEqual(ThrungusHere, rig.Target.Cell);
        }

        [TestMethod]
        public void NavtoNpcList_WhenEveryCandidateIsFallbackOnly_NoneIsDropped()
        {
            var rig = DropperRig(mosswartCost: 10, thrungusCost: 400);
            rig.Placements.EventOnly.Add(Mosswart);
            rig.Placements.EventOnly.Add(Thrungus);

            Run(rig.Player, "#1 navto npc 12703,29333");

            CollectionAssert.AreEquivalent(new[] { MosswartCell, ThrungusHere, ThrungusOther }, rig.Asked.Single().Select(t => t.Position.Cell).ToList(), "no live candidate: all are kept");
            Assert.AreEqual(MosswartCell, rig.Target.Cell, "and the cheapest route decides, as before");
        }

        [TestMethod]
        public void NavtoNpcList_ACandidateWithNoPlaceAtAllIsNotLive_SoItDoesNotDropTheFallbackOne()
        {
            var rig = DropperRig(mosswartCost: 10, thrungusCost: 400);
            rig.Placements.EventOnly.Add(Mosswart);
            rig.Placements.Map[Thrungus] = new List<WcidPlacement>();

            Run(rig.Player, "#1 navto npc 12703,29333");

            Assert.AreEqual(MosswartCell, rig.Target.Cell, "the other candidate has nothing to go to, so the fallback place stands");
        }

        [TestMethod]
        public void NavtoNpc_ASingleFallbackOnlyWcid_IsStillAnswered()
        {
            var rig = DropperRig(mosswartCost: 10, thrungusCost: 400);
            rig.Placements.EventOnly.Add(Mosswart);

            Run(rig.Player, "#1 navto npc 12703");

            Assert.AreEqual(MosswartCell, rig.Target.Cell, "the drop is across candidates; one wcid has none to be ranked against");
        }

        // A wcid with many near copies must not starve one with a single farther copy: ONE ranking over the pooled copies would fill the first batch of eight
        // (the pick only goes on when no copy of the batch has a route) with the crowd's copies. Each wcid is ranked on its own and the rankings interleave.
        private static uint CrowdCell(int i) => (0x7000u + (uint)i) << 16 | 0x03C2;

        private const uint LoneCell = 0xA00703C2;

        private static NavRig CrowdRig()
        {
            var rig = new NavRig(s => s.Weenie = Weenies(Greeter, Cap, W(Mosswart, WeenieType.Creature, "Thieving Mosswart"), W(Thrungus, WeenieType.Creature, "Thieving Thrungus")));
            rig.Placements.Map[Mosswart] = Enumerable.Range(0, 20).Select(i => new WcidPlacement(CrowdCell(i), 9f, -31f, 0f)).ToList();
            rig.Placements.Map[Thrungus] = new List<WcidPlacement> { new WcidPlacement(LoneCell, 9f, -31f, 0f) };
            rig.Player.Location = At((0x7007u << 16) | 0x0021);
            rig.Cost = t => t.Position.Cell == LoneCell ? 40 : 5000;
            return rig;
        }

        [TestMethod]
        public void NavtoNpcList_AWcidWithTwentyNearCopies_DoesNotStarveOneWithASingleFarCheapCopy()
        {
            var rig = CrowdRig();

            Run(rig.Player, "#1 navto npc 12703,29333");

            // Fixture: ranked over the pooled copies (the old way) the lone copy comes LAST, 21st of 21.
            var pooled = rig.Placements.Map[Mosswart].Concat(rig.Placements.Map[Thrungus]).ToList();
            Assert.AreEqual(20, AutoTestNpcPick.Ranked(pooled, rig.Player.Location, 21).Last(), "fixture: pooled grid rank puts the lone copy 21st");

            var asked = rig.Asked.Single();
            Assert.AreEqual(21, asked.Count, "every copy of both wcids is handed to the pick");
            Assert.IsTrue(asked.Take(8).Any(t => t.Position.Cell == LoneCell), "the lone copy is inside the first batch of eight the pick prices");
            Assert.IsTrue(rig.Planned.Take(8).Any(t => t.Position.Cell == LoneCell), "...and was priced there: " + string.Join(",", rig.Planned.Select(t => t.Position.Cell.ToString("X8"))));
            Assert.AreEqual(LoneCell, rig.Target.Cell, "the cheap copy of the second wcid wins over the crowd's 5000s");

            rig.Starts.Single()(new NavSettled(NavClearReason.None, 2));
            StringAssert.Contains(rig.Replies.Last(), " n=1 i=0 wcid=29333 ");
        }

        [TestMethod]
        public void AutoTestNpcPick_RankedRoundRobin_InterleavesEachGroupsOwnRanking_BestOfEachFirst_AndOneGroupIsRanked()
        {
            var home = At(0x7F030021);
            var a = new List<WcidPlacement> { new WcidPlacement(0x7F030300, 5, 5, 0), new WcidPlacement(0x7F030100, 5, 5, 0), new WcidPlacement(0x7F030200, 5, 5, 0) }; // indices 0..2
            var b = new List<WcidPlacement> { new WcidPlacement(0x7F030100, 5, 5, 0, 1), new WcidPlacement(0x7F030400, 5, 5, 0) };                                    // indices 3..4 (3 is realm 1)

            var rr = AutoTestNpcPick.RankedRoundRobin(new IReadOnlyList<WcidPlacement>[] { a, b }, home, 99);

            CollectionAssert.AreEquivalent(new[] { 0, 1, 2, 3, 4 }, rr, "every copy exactly once");
            var rankedA = AutoTestNpcPick.Ranked(a, home, 3);
            var rankedB = AutoTestNpcPick.Ranked(b, home, 2).Select(i => i + 3).ToList();
            CollectionAssert.AreEquivalent(new[] { rankedA[0], rankedB[0] }, rr.Take(2).ToArray(), "round 0 is each group's best");
            CollectionAssert.AreEquivalent(new[] { rankedA[1], rankedB[1] }, rr.Skip(2).Take(2).ToArray(), "round 1 is each group's second");
            Assert.AreEqual(rankedA[2], rr[4], "the group with more copies is left over at the end");
            CollectionAssert.AreEqual(rr.Take(3).ToArray(), AutoTestNpcPick.RankedRoundRobin(new IReadOnlyList<WcidPlacement>[] { a, b }, home, 3).ToArray(), "capped at max");
            CollectionAssert.AreEqual(AutoTestNpcPick.Ranked(a, home, 8), AutoTestNpcPick.RankedRoundRobin(new IReadOnlyList<WcidPlacement>[] { a }, home, 8), "one group is exactly Ranked");
        }

        [TestMethod]
        public void NavtoNpcList_AWcidWithNoCopy_IsDropped_AndAllWithNoneIsNoplacementNamingTheList()
        {
            var rig = DropperRig();
            rig.Placements.Map[Mosswart] = new List<WcidPlacement>();

            Run(rig.Player, "#1 navto npc 12703,29333");
            Assert.AreEqual(ThrungusHere, rig.Target.Cell);
            rig.Starts.Single()(new NavSettled(NavClearReason.None, 1));
            StringAssert.Contains(rig.Replies.Last(), " wcid=29333 ");

            var none = DropperRig();
            none.Placements.Map.Clear();
            Run(none.Player, "#2 navto npc 12703,29333");
            Assert.AreEqual("@@T1 2 navto ERR noplacement wcid=12703%2C29333", none.Replies.Single());
            Assert.AreEqual(0, none.Asked.Count);
            Assert.AreEqual(0, none.Starts.Count);
        }

        [TestMethod]
        public void NavtoNpcList_AnyWcidStillLoading_IsPend_AndEveryWcidIsAskedSoTheLoadsOverlap()
        {
            var asked = new List<uint>();
            var rig = DropperRig();
            rig.Player.AutoTestHooks.Placements = new RecordingPlacements(rig.Placements, asked);
            rig.Placements.Loading.Add(Mosswart);

            Run(rig.Player, "#1 navto npc 12703,29333");

            Assert.AreEqual("@@T1 1 navto PEND", rig.Replies.Single());
            CollectionAssert.AreEqual(new[] { Mosswart, Thrungus }, asked, "the second wcid is asked for even though the first is still loading");
            Assert.AreEqual(0, rig.Asked.Count);
            Assert.IsNull(rig.Target);
        }

        private sealed class RecordingPlacements : IWcidPlacements
        {
            private readonly IWcidPlacements inner;
            private readonly List<uint> asked;

            public RecordingPlacements(IWcidPlacements inner, List<uint> asked) { this.inner = inner; this.asked = asked; }

            public bool TryGet(uint wcid, out IReadOnlyList<WcidPlacement> placements)
            {
                asked.Add(wcid);
                return inner.TryGet(wcid, out placements);
            }
        }

        [TestMethod]
        public void NavtoNpcList_NoCopyHasARoute_IsNoroute_WithTheBestGridRankedCopysPairs()
        {
            var rig = DropperRig();
            rig.Cost = _ => null;

            Run(rig.Player, "#1 navto npc 12703,29333");

            Assert.AreEqual("@@T1 1 navto ERR noroute cell=8D0402C2 realm=0", rig.Replies.Single());
            Assert.IsNull(rig.Target);
        }

        [TestMethod]
        public void NavtoNpcList_DuplicatesCollapse_ToTheOrdinarySingleWcidForm()
        {
            var rig = DropperRig();
            var parsed = AutoTestArgs.Parse("#1 navto npc 29333,29333".Split(' '));

            Assert.IsTrue(parsed.Ok, parsed.Error);
            Assert.AreEqual(0, parsed.Command.Wcids.Count);
            Assert.AreEqual(Thrungus, parsed.Command.Wcid);

            Dispatch(rig.Player, parsed.Command);
            rig.Starts.Single()(new NavSettled(NavClearReason.None, 1));
            StringAssert.Contains(rig.Replies.Last(), " n=2 i=1 wcid=29333 ");
        }

        [TestMethod]
        public void NavtoNpc_ASingleWcid_BehavesAsBefore_AndItsReplyAlsoCarriesTheWcid()
        {
            var rig = SentryRig();
            var cost = new Dictionary<uint, double> { [Sentry0] = 900, [Sentry1] = 700, [Sentry2] = 150, [Sentry3] = 600, [Sentry4] = 300 };
            rig.Cost = t => cost[t.Position.Cell];

            Run(rig.Player, "#1 navto npc 30990");
            rig.Starts.Single()(new NavSettled(NavClearReason.None, 2));

            Assert.AreEqual(Sentry2, rig.Target.Cell);
            var reply = rig.Replies.Last();
            StringAssert.Contains(reply, " n=5 i=2 wcid=30990");
            Assert.IsTrue(reply.IndexOf("wcid=30990", StringComparison.Ordinal) > reply.IndexOf("i=2", StringComparison.Ordinal), "wcid= after n= and i=");
        }

        [TestMethod]
        public void NavtoNpc_AnExplicitIndex_AlsoNamesTheWcid_ButGotoNeverDoes()
        {
            var rig = AcademyRig(0x7F030021);

            Run(rig.Player, "#1 navto npc 30991 0");
            rig.Starts.Single()(new NavSettled(NavClearReason.None, 2));
            StringAssert.Contains(rig.Replies.Last(), " n=3 i=0 wcid=30991 ");

            Run(rig.Player, "#2 goto npc 30991 0");
            Assert.IsFalse(rig.Replies.Last().Contains("wcid="), rig.Replies.Last());
        }

        [TestMethod]
        public void NavtoNpcList_Parses_InListedOrder_WithNoIndex()
        {
            var r = AutoTestArgs.Parse("#4 navto npc 12703,29333,5".Split(' '));

            Assert.IsTrue(r.Ok, r.Error);
            Assert.IsTrue(r.Command.Navto);
            Assert.AreEqual(AutoTestOp.GotoNpc, r.Command.Op);
            Assert.IsFalse(r.Command.PlacementIndexGiven);
            Assert.AreEqual(12703u, r.Command.Wcid);
            CollectionAssert.AreEqual(new uint[] { 12703, 29333, 5 }, r.Command.Wcids.ToList());
        }

        [DataTestMethod]
        [DataRow("navto npc 12703,29333 1", "an index goes with ONE wcid")]
        [DataRow("navto npc 12703,", "usage")]
        [DataRow("navto npc ,12703", "usage")]
        [DataRow("navto npc 12703,,29333", "usage")]
        [DataRow("navto npc 12703,x", "usage")]
        [DataRow("navto npc 12703,0", "usage")]
        [DataRow("navto npc 12703,-1", "usage")]
        [DataRow("navto npc 1,2,3,4,5,6,7,8,9", "at most 8")]
        public void NavtoNpcList_RejectsAMalformedList_UnderTheVerbNavto(string line, string says)
        {
            var r = AutoTestArgs.Parse(("#3 " + line).Split(' '));

            Assert.IsFalse(r.Ok);
            Assert.AreEqual("navto", r.Verb, "reply verb");
            StringAssert.Contains(r.Error, says);
            Assert.IsFalse(r.Error.Contains("goto"), "the usage names navto: " + r.Error);
        }

        [TestMethod]
        public void GotoNpc_NeverTakesAList_OnlyNavtoDoes()
        {
            Assert.IsFalse(AutoTestArgs.Parse("#1 goto npc 12703,29333".Split(' ')).Ok);
            Assert.IsFalse(AutoTestArgs.Parse("#1 navto item 12703,29333".Split(' ')).Ok);
            Assert.IsFalse(AutoTestArgs.Parse("#1 navto step 1,2".Split(' ')).Ok);
        }

        [TestMethod]
        public void UsageString_NamesTheNavtoNpcList()
        {
            var attr = typeof(AutoTestCommands).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .SelectMany(m => m.GetCustomAttributes<CommandHandlerAttribute>()).Single();

            StringAssert.Contains(attr.Usage, "wcid,wcid,..");
            StringAssert.Contains(attr.Usage, "wcid=");
        }
    }
}
