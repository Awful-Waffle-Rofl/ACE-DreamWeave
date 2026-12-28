using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;

using ACE.Entity.Enum.Properties;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.Tests.QuestTracker.Portals;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The onboarding chain over the SHIPPED catalog: Training Academy -> Pathwarden (home town) -> the four Unbidden Door guides -> the Facility Hub intro. Every
    /// test reads Content/quest-guides as shipped, so a changed stamp, wcid or candidate order in a guide file fails here. The Player tests
    /// seed and restore every process-static they read (the catalog, the chain and tracker settings, the cached derived quest rows).
    /// </summary>
    [TestClass]
    public class OnboardingChainShippedFlowTests
    {
        private static readonly string[] Towns = { "Holtburg", "Shoushi", "Yaraq", "Sanamar" };
        private static readonly string[] Canonical = { "Holtburg", "Shoushi", "Sanamar", "Yaraq" };

        private static readonly Dictionary<string, ushort> TownLandblock = new()
        {
            ["Holtburg"] = 0xA9B4, ["Shoushi"] = 0xDA55, ["Yaraq"] = 0x7D64, ["Sanamar"] = 0x33D9,
        };

        private const ushort AcademyLb = 0x7202;
        private const ushort Elsewhere = 0x1234;

        private static QuestGuideCatalog shipped;

        private static QuestGuideCatalog Shipped()
        {
            if (shipped != null)
                return shipped;

            var dir = new DirectoryInfo(ShippedGuides.RepoRoot());

            Assert.IsNotNull(dir, "Content/quest-guides not found walking up from the test directory");
            var c = QuestGuideCatalog.Load(Path.Combine(dir.FullName, "Content", QuestGuideCatalog.FolderName));

            foreach (var id in AllIds())
                Assert.IsNotNull(c.Get(id), id + " did not load: " + string.Join("\n", c.Diagnostics));

            return shipped = c;
        }

        private static IEnumerable<string> AllIds()
            => new[] { "TrainingAcademy" }.Concat(Towns.Select(t => "Pathwarden" + t)).Concat(Towns.Select(t => "UnbiddenDoor" + t)).Concat(new[] { "FacilityHub" });

        private static string[] Next(QuestGuide g) => g.Next.Guides.Select(c => c.Id).ToArray();

        private static string Current(QuestGuide g, FakeTrackerFacts f)
        {
            var ev = QuestTrackerEvaluator.Evaluate(g, f);
            return ev.CurrentIndex < 0 ? "none" : g.Steps[ev.CurrentIndex].Id;
        }

        private static int IndexOf(QuestGuide g, string stepId) => g.Steps.ToList().FindIndex(s => s.Id == stepId);

        // ------------------------------------------------------------------ the data: chain wiring

        [TestMethod]
        public void Academy_NamesOnePathwardenPerTown_EachGatedOnItsTownLandblock_WithNoCatchAll()
        {
            var g = Shipped().Get("TrainingAcademy");

            Assert.AreEqual(QuestGuideNextOn.Leave, g.Next.On);
            CollectionAssert.AreEqual(new[] { "PathwardenHoltburg", "PathwardenShoushi", "PathwardenYaraq", "PathwardenSanamar" }, Next(g));
            Assert.IsTrue(g.Next.Guides.All(c => c.At != null), "no candidate may be a catch-all (an Academy leave anywhere else clears)");

            foreach (var t in Towns)
            {
                var cand = g.Next.Guides.Single(c => c.Id == "Pathwarden" + t);
                CollectionAssert.AreEqual(new[] { TownLandblock[t] }, g.LandblockSets[cand.At].ToArray(), t);
            }
        }

        [TestMethod]
        public void PathwardenGuides_ChainToTheHomeDoorFirst_ThenTheCanonicalOrder_NoDuplicates()
        {
            foreach (var t in Towns)
            {
                var g = Shipped().Get("Pathwarden" + t);
                var expected = new[] { "UnbiddenDoor" + t }.Concat(Canonical.Where(o => o != t).Select(o => "UnbiddenDoor" + o)).ToArray();

                Assert.AreEqual(QuestGuideNextOn.Complete, g.Next.On, t);
                CollectionAssert.AreEqual(expected, Next(g), t);
                Assert.AreEqual(4, Next(g).Distinct().Count(), t);
                Assert.IsNull(g.UntrackOnLeave, t);
                Assert.AreEqual(0, g.Realm, t);
            }
        }

        [TestMethod]
        public void UnbiddenDoorGuides_ChainToTheOtherThreeDoors_ThenTheFacilityHubIntro()
        {
            foreach (var t in Towns)
            {
                var g = Shipped().Get("UnbiddenDoor" + t);

                Assert.AreEqual(QuestGuideNextOn.Complete, g.Next.On, t);
                CollectionAssert.AreEqual(Canonical.Where(o => o != t).Select(o => "UnbiddenDoor" + o).Concat(new[] { "FacilityHub" }).ToArray(), Next(g), t);
                Assert.AreEqual("FacilityHub", g.Next.Guides.Last().Id, t + ": the intro is the LAST candidate, so every unfinished door comes first");
                Assert.IsTrue(g.Next.Guides.All(c => c.At == null), t);
                Assert.AreEqual(1, g.Realm, t);
                Assert.AreEqual(5, g.Level.Min, t + ": the doors' MinLevel");
                Assert.IsNull(g.UntrackOnLeave, "an area-bound guide would never be chosen from outside its area: " + t);
            }
        }

        [TestMethod]
        public void TheNewGuides_AreRequiredWalkThroughs_AndOnlyTheArmorStepIsBypassable()
        {
            foreach (var id in AllIds().Where(i => i != "TrainingAcademy"))
            {
                var g = Shipped().Get(id);

                Assert.IsFalse(g.Steps.Any(s => s.Optional), id);
                CollectionAssert.AreEqual(id.StartsWith("Pathwarden") ? new[] { "armor" } : Array.Empty<string>(),
                    g.Steps.Where(s => s.Bypassable).Select(s => s.Id).ToArray(), id);
                Assert.IsTrue(g.Steps.All(s => s.Text.Length <= 64 && s.Text.All(c => c >= 0x20 && c <= 0x7E)), id + ": step text is ASCII and fits a pin label");
            }
        }

        // ------------------------------------------------------------------ the guides walk their steps with the real stamps and wcids

        [TestMethod]
        public void EachPathwardenGuide_WalksCrierBarkeepTokenArmor_WithTheSharedStamps()
        {
            var npcs = new Dictionary<string, int[]>
            {
                ["Holtburg"] = new int[] { 44895, 44891, 33596 },
                ["Shoushi"] = new int[] { 44897, 44893, 33614 },
                ["Yaraq"] = new int[] { 44896, 44892, 33616 },
                ["Sanamar"] = new int[] { 44890, 44894, 33615 },
            };

            foreach (var t in Towns)
            {
                var g = Shipped().Get("Pathwarden" + t);
                var f = new FakeTrackerFacts();

                CollectionAssert.AreEqual(new[] { "crier", "barkeep", "token", "armor" }, g.Steps.Select(s => s.Id).ToArray(), t);
                CollectionAssert.AreEqual(new[] { npcs[t][0], npcs[t][1], npcs[t][2], npcs[t][2] }, g.Steps.Select(s => s.Npc ?? 0).ToArray(), t);
                Assert.AreEqual(npcs[t][0], g.Giver.Wcid, t);

                Assert.AreEqual("crier", Current(g, f), t);
                f.Stamp("LifestoneFound1111");
                Assert.AreEqual("barkeep", Current(g, f), t);
                f.Stamp("BartenderFound1111");
                Assert.AreEqual("token", Current(g, f), t);
                f.Stamp("PathwardenComplete");
                Assert.AreEqual("armor", Current(g, f), t + ": the chain waits for the armor");
                Assert.IsFalse(QuestTrackerEvaluator.Evaluate(g, f).Complete, t);

                f.Items(33606, 1);
                Assert.AreEqual("none", Current(g, f), t);
                Assert.IsTrue(QuestTrackerEvaluator.Evaluate(g, f).Complete, t);
            }
        }

        [TestMethod]
        public void PathwardenArmor_AnyOfTheThreePieces_OrABypass_Completes()
        {
            var g = Shipped().Get("PathwardenHoltburg");

            foreach (var wcid in new uint[] { 33605, 33606, 33607 })
            {
                var f = new FakeTrackerFacts().Stamp("LifestoneFound1111").Stamp("BartenderFound1111").Stamp("PathwardenComplete").Items(wcid, 1);
                Assert.IsTrue(QuestTrackerEvaluator.Evaluate(g, f).Complete, "piece " + wcid);
            }

            var bypass = new FakeTrackerFacts().Stamp("LifestoneFound1111").Stamp("BartenderFound1111").Stamp("PathwardenComplete");
            Assert.AreEqual("armor", Current(g, bypass));
            Assert.IsTrue(g.IsMarkable(IndexOf(g, "armor")));
            bypass.Stamp(g.MarkStamp(IndexOf(g, "armor")));
            Assert.IsTrue(QuestTrackerEvaluator.Evaluate(g, bypass).Complete, "dismissing the armor step lets the chain run");
        }

        [TestMethod]
        public void UnbiddenDoorHoltburgAndYaraq_Walk_TalkDoorBossReturn()
        {
            foreach (var (t, warden, door, offered, stamp, trophy) in new[]
            {
                ("Holtburg", 1000080, 1000086, "HoltburgUnbiddenDoorOffered", "HoltburgUnbiddenDoor", 1000084),
                ("Yaraq", 1000130, 1000131, "YaraqUnbiddenDoorOffered", "YaraqUnbiddenDoor", 1000137),
            })
            {
                var g = Shipped().Get("UnbiddenDoor" + t);
                var f = new FakeTrackerFacts();

                CollectionAssert.AreEqual(new[] { "talk", "door", "boss", "return" }, g.Steps.Select(s => s.Id).ToArray(), t);
                Assert.AreEqual(warden, g.Giver.Wcid, t);
                Assert.AreEqual(warden, g.Steps[0].Npc, t);
                Assert.AreEqual(warden, g.Steps[3].Npc, t);
                Assert.AreEqual(door, ((ByWcidLocation)g.Steps[1].Pin).Wcid, t + ": the door step pins the door");

                Assert.AreEqual("talk", Current(g, f), t);
                f.Stamp(offered);
                Assert.AreEqual("door", Current(g, f), t);
                f.Stamp(g.DetectorStamp(IndexOf(g, "door")));
                Assert.AreEqual("boss", Current(g, f), t);
                f.Stamp(stamp); // picking up the trophy stamps the town stamp (weenie property Quest)
                Assert.AreEqual("return", Current(g, f), t);
                f.Stamp(g.DetectorStamp(IndexOf(g, "return")));
                Assert.AreEqual("none", Current(g, f), t);
                Assert.IsTrue(QuestTrackerEvaluator.Evaluate(g, f).Complete, t);

                var handIn = (HandInCondition)((AnyOfCondition)g.Steps[3].Done).Children.Single(c => c is HandInCondition);
                Assert.AreEqual(trophy, handIn.Wcids.Single(), t);
                Assert.AreEqual(warden, handIn.Npcs.Single(), t);
            }
        }

        [TestMethod]
        public void UnbiddenDoorShoushiAndSanamar_Walk_TalkDoorThinBossReturn()
        {
            foreach (var (t, warden, accepted, kills, trophy) in new[]
            {
                ("Shoushi", 1000103, "ShoushiUnbiddenDoorAccepted", "ShoushiUnbiddenDoorKills", 1000107),
                ("Sanamar", 1000164, "SanamarUnbiddenDoorAccepted", "SanamarUnbiddenDoorKills", 1000168),
            })
            {
                var g = Shipped().Get("UnbiddenDoor" + t);
                var f = new FakeTrackerFacts();

                CollectionAssert.AreEqual(new[] { "talk", "door", "thin", "boss", "return" }, g.Steps.Select(s => s.Id).ToArray(), t);
                Assert.AreEqual(warden, g.Steps[0].Npc, t);
                Assert.AreEqual(warden, g.Steps[4].Npc, t);

                Assert.AreEqual("talk", Current(g, f), t);
                f.Stamp(accepted);
                Assert.AreEqual("door", Current(g, f), t);
                f.Stamp(g.DetectorStamp(IndexOf(g, "door")));
                Assert.AreEqual("thin", Current(g, f), t);
                f.Stamp(kills, solves: 14);
                Assert.AreEqual("thin", Current(g, f), t + ": 14 kills is not enough");
                f.Stamp(kills, solves: 15);
                Assert.AreEqual("boss", Current(g, f), t);
                f.Items((uint)trophy, 1);
                Assert.AreEqual("return", Current(g, f), t);
                f.Items((uint)trophy, 0).Stamp(g.DetectorStamp(IndexOf(g, "return")));
                Assert.AreEqual("none", Current(g, f), t);
                Assert.IsTrue(QuestTrackerEvaluator.Evaluate(g, f).Complete, t);
            }
        }

        private static readonly (string Town, ushort Dungeon, int Door, int Warden, int Trophy)[] Doors =
        {
            ("Holtburg", 0x01E0, 1000086, 1000080, 1000084),
            ("Shoushi", 0x5C47, 1000105, 1000103, 1000107),
            ("Yaraq", 0x015A, 1000131, 1000130, 1000137),
            ("Sanamar", 0x02C1, 1000166, 1000164, 1000168),
        };

        [TestMethod]
        public void EveryReturnStep_IsAHandInOrTheReturnedStamp_NeverTheKillReportStamp()
        {
            // Shoushi and Sanamar stamp <Town>UnbiddenDoor only when the player reports 15 kills; the trophy Give stamps nothing on its own.
            // So the step reads the hand-in OR <Town>UnbiddenDoorReturned (written by the Give emote), which also covers a door finished while
            // another guide was tracked (the hand-in row is only written for the primary guide).
            foreach (var (t, _, _, warden, trophy) in Doors)
            {
                var g = Shipped().Get("UnbiddenDoor" + t);
                var ret = g.Steps.Last();

                Assert.AreEqual("return", ret.Id, t);
                var any = (AnyOfCondition)ret.Done;
                var hand = (HandInCondition)any.Children.Single(c => c is HandInCondition);
                var stamp = (StampCondition)any.Children.Single(c => c is StampCondition);

                Assert.AreEqual(2, any.Children.Count, t);
                Assert.AreEqual(trophy, hand.Wcids.Single(), t);
                Assert.AreEqual(warden, hand.Npcs.Single(), t);
                Assert.AreEqual(t + "UnbiddenDoorReturned", stamp.Stamp, t);
            }
        }

        [TestMethod]
        public void TheReturnedStampAlone_CompletesEachDoor_WithNoHandInRow()
        {
            foreach (var (t, _, _, _, _) in Doors)
            {
                var g = Shipped().Get("UnbiddenDoor" + t);
                var f = new FakeTrackerFacts().Stamp(t + "UnbiddenDoorReturned");

                Assert.IsTrue(QuestTrackerEvaluator.Evaluate(g, f).Complete, t + ": finished while untracked, the Give emote's stamp is enough");
                Assert.IsFalse(QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts()).Complete, t);
            }
        }

        [TestMethod]
        public void EveryDoorGuide_PinsItsDoorDungeonRealmAndHandIn_ThroughThePlanner()
        {
            foreach (var (t, lb, door, warden, trophy) in Doors)
            {
                var g = Shipped().Get("UnbiddenDoor" + t);
                var talked = new FakeTrackerFacts().Stamp(g.Steps[0].Done is StampCondition sc ? sc.Stamp : throw new AssertFailedException("talk is a stamp"));
                var doorRow = g.DetectorStamp(IndexOf(g, "door"));
                var retRow = g.DetectorStamp(IndexOf(g, "return"));

                CollectionAssert.AreEqual(new[] { lb }, g.LandblockSets["dungeon"].ToArray(), t);
                Assert.AreEqual(door, ((ByWcidLocation)g.Steps[IndexOf(g, "door")].Pin).Wcid, t);
                Assert.AreEqual(1, g.Realm, t);

                // the realm-1 enter path writes the door row; realm 0 and a neighbouring landblock do not
                var enter = QuestTrackerDetectors.Plan(g, talked, false, new DetectorTrigger.Enter(lb, 1));
                Assert.AreEqual(doorRow, enter.Single().Stamp, t);
                Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, talked, false, new DetectorTrigger.Enter(lb, 0)).Count, t + ": realm 0 is not the door's dungeon");
                Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, talked, false, new DetectorTrigger.Enter((ushort)(lb + 1), 1)).Count, t);

                // the hand-in needs this item and this warden
                var ready = new FakeTrackerFacts().Stamp(doorRow);
                foreach (var s in g.Steps.Where(x => x.Id != "return" && x.Id != "door" && x.Id != "talk"))
                    ready.Stamp(g.DetectorStamp(IndexOf(g, s.Id)));
                ready.Stamp(g.Steps[0].Done is StampCondition tc ? tc.Stamp : "");

                Assert.AreEqual(retRow, QuestTrackerDetectors.Plan(g, ready, false, new DetectorTrigger.HandIn(trophy, warden)).Single().Stamp, t);
                Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, ready, false, new DetectorTrigger.HandIn(trophy, warden + 1)).Count, t + ": wrong npc");
                Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, ready, false, new DetectorTrigger.HandIn(trophy + 1, warden)).Count, t + ": wrong item");
            }
        }

        [TestMethod]
        public void TheKillCounterReaching15_WritesTheThinLatch_ThroughThePlanner_AndNotAt14()
        {
            foreach (var t in new[] { "Shoushi", "Sanamar" })
            {
                var g = Shipped().Get("UnbiddenDoor" + t);
                var thinRow = g.DetectorStamp(IndexOf(g, "thin"));
                var f = new FakeTrackerFacts().Stamp(t + "UnbiddenDoorAccepted").Stamp(g.DetectorStamp(IndexOf(g, "door")));

                f.Stamp(t + "UnbiddenDoorKills", solves: 14);
                Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.Observe()).Count, t + ": 14 kills writes no latch");

                f.Stamp(t + "UnbiddenDoorKills", solves: 15);
                var writes = QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.Observe());
                Assert.AreEqual(thinRow, writes.Single().Stamp, t);

                foreach (var w in writes)
                    f.Stamp(w.Stamp);

                f.Erase(t + "UnbiddenDoorKills"); // the kill report erases the counter
                Assert.AreEqual("boss", Current(g, f), t + ": the latch keeps thin done");
            }
        }

        // ------------------------------------------------------------------ chain on complete, over the shipped catalog

        private static FakeTrackerFacts Finished(params string[] guideIds)
        {
            var f = new FakeTrackerFacts();

            foreach (var id in guideIds)
                f.Stamp(Shipped().Get(id).CompletionStamp);

            return f;
        }

        [TestMethod]
        public void EachPathwardenComplete_StartsItsHomeDoor()
        {
            foreach (var t in Towns)
            {
                var from = Shipped().Get("Pathwarden" + t);
                var primary = QuestTrackerChain.NextPrimary(from, QuestGuideNextOn.Complete, TownLandblock[t], Shipped(), Finished("Pathwarden" + t));

                Assert.AreEqual("v1|UnbiddenDoor" + t, primary, t);
            }
        }

        [TestMethod]
        public void EachDoorComplete_StartsTheNextUnfinishedOne_InCanonicalOrder()
        {
            foreach (var t in Towns)
            {
                var from = Shipped().Get("UnbiddenDoor" + t);
                var done = new List<string> { "UnbiddenDoor" + t };
                var order = Canonical.Where(o => o != t).ToList();

                foreach (var next in order)
                {
                    var primary = QuestTrackerChain.NextPrimary(from, QuestGuideNextOn.Complete, 0xA9B4, Shipped(), Finished(done.ToArray()));
                    Assert.AreEqual("v1|UnbiddenDoor" + next, primary, t + " after " + string.Join(",", done));
                    done.Add("UnbiddenDoor" + next);
                }

                Assert.AreEqual("v1|FacilityHub", QuestTrackerChain.NextPrimary(from, QuestGuideNextOn.Complete, 0xA9B4, Shipped(), Finished(done.ToArray())),
                    t + ": all four finished, the Facility Hub intro is next");

                done.Add("FacilityHub");
                Assert.IsNull(QuestTrackerChain.NextPrimary(from, QuestGuideNextOn.Complete, 0xA9B4, Shipped(), Finished(done.ToArray())),
                    t + ": the intro already finished, the last door stays latched");
            }
        }

        [TestMethod]
        public void TheWholeRun_FromAHolderOfAnyTown_VisitsEveryDoorOnce()
        {
            foreach (var t in Towns)
            {
                var visited = new List<string>();
                var done = new List<string> { "Pathwarden" + t };
                var current = QuestTrackerChain.NextGuide(Shipped().Get("Pathwarden" + t), QuestGuideNextOn.Complete, TownLandblock[t], Shipped(), Finished(done.ToArray()));

                // stop at the intro: it chains on into the Warden guides, which this test is not about
                while (current != null && visited.Count < 8 && !visited.Contains("FacilityHub"))
                {
                    visited.Add(current.Id);
                    done.Add(current.Id);
                    current = QuestTrackerChain.NextGuide(current, QuestGuideNextOn.Complete, TownLandblock[t], Shipped(), Finished(done.ToArray()));
                }

                Assert.AreEqual(5, visited.Count, t);
                CollectionAssert.AreEquivalent(Towns.Select(x => "UnbiddenDoor" + x).ToArray(), visited.Take(4).ToArray(), t);
                Assert.AreEqual("UnbiddenDoor" + t, visited[0], t + ": home door first");
                Assert.AreEqual("FacilityHub", visited[4], t + ": the intro comes after the fourth door");
            }
        }

        [TestMethod]
        public void TheDoorChain_NeverBlocksOnLevel_AndTheUnderLevelLineIsPrinted()
        {
            var from = Shipped().Get("PathwardenHoltburg");
            var to = Shipped().Get("UnbiddenDoorHoltburg");
            var facts = new FakeTrackerFacts { Level = 3 }.Stamp(from.CompletionStamp);

            Assert.AreEqual("v1|UnbiddenDoorHoltburg", QuestTrackerChain.NextPrimary(from, QuestGuideNextOn.Complete, 0xA9B4, Shipped(), facts));

            var lines = QuestTrackerChain.Lines(from, to, 3, fromComplete: true);
            Assert.AreEqual(2, lines.Count);
            Assert.AreEqual("The Unbidden Door (Holtburg) is meant for level 5+. You can start it now, but it will be dangerous.", lines[1]);
        }

        // ------------------------------------------------------------------ chain on leave, through a real Player and the shipped catalog

        private static readonly string[] Derived =
            AllIds().Select(i => "QuestTracker:" + i).ToArray();

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> EphemeralPositions(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> PositionCache(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "WriteQuestTrackerPrimary")]
        private static extern void WritePrimary(Player player, string value);

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        [TestInitialize]
        public void SeedWorldQuests()
        {
            foreach (var name in Derived)
                ACE.Database.DatabaseManager.World.AddCachedQuest(new ACE.Database.Models.World.Quest { Name = name, MaxSolves = -1, MinDelta = 0 });
        }

        [TestCleanup]
        public void ClearWorldQuests()
        {
            foreach (var name in Derived)
                ACE.Database.DatabaseManager.World.ClearCachedQuest(name);
        }

        private static Player Bare()
        {
            var p = QuestStatusPlayerKit.BarePlayer();
            EphemeralPositions(p) = new Dictionary<PositionType, ACE.Entity.Position>();
            PositionCache(p) = new Dictionary<PositionType, ACE.Entity.Position>();
            return p;
        }

        private static ACE.Entity.Position At(ushort landblock) => Fx.Pos((uint)landblock << 16 | 0x0021);

        private static string Primary(Player p) => p.GetProperty(PropertyString.QuestTrackerPrimary);

        private static void With(bool chainEnabled, Action body)
        {
            var priorCatalog = QuestGuideCatalog.Current;
            var priorChain = PropertyManager.GetBool("quest_tracker_chain_enabled").Item;
            var priorEnabled = PropertyManager.GetBool("quest_tracker_enabled").Item;

            try
            {
                QuestGuideCatalog.SetCurrent(Shipped());
                PropertyManager.ModifyBool("quest_tracker_chain_enabled", chainEnabled);
                PropertyManager.ModifyBool("quest_tracker_enabled", true);
                body();
            }
            finally
            {
                QuestGuideCatalog.SetCurrent(priorCatalog);
                PropertyManager.ModifyBool("quest_tracker_chain_enabled", priorChain);
                PropertyManager.ModifyBool("quest_tracker_enabled", priorEnabled);
            }
        }

        [TestMethod]
        public void EachTown_LatchedAcademyLeave_StartsThatTownsPathwarden_AndKeepsTheAcademyComplete()
        {
            foreach (var t in Towns)
            {
                var p = Bare();

                With(true, () =>
                {
                    p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|TrainingAcademy|done");
                    p.Location = At(AcademyLb);
                    p.CheckQuestTrackerLeave();
                    Assert.AreEqual("v1|TrainingAcademy|done", Primary(p), t + ": inside the Academy nothing happens");

                    p.Location = At(TownLandblock[t]);
                    p.CheckQuestTrackerLeave();

                    Assert.AreEqual("v1|Pathwarden" + t, Primary(p), t);
                    Assert.IsNotNull(p.QuestManager.GetQuest("QuestTracker:TrainingAcademy"), t + ": the finished Academy keeps its completion row");
                });
            }
        }

        [TestMethod]
        public void JonathanRoute_UnlatchedAcademyLeaveAtHoltburg_StartsPathwarden_AndTheAcademyIsNotComplete()
        {
            var p = Bare();

            With(true, () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|TrainingAcademy");
                p.Location = At(AcademyLb);
                p.CheckQuestTrackerLeave();

                p.Location = At(0xA9B4);
                p.CheckQuestTrackerLeave();

                Assert.AreEqual("v1|PathwardenHoltburg", Primary(p));
                Assert.IsNull(p.QuestManager.GetQuest("QuestTracker:TrainingAcademy"), "an unfinished Academy gets no completion row");

                var facts = new ACE.Server.QuestStatus.PlayerQuestStatusFacts(p, ACE.Server.QuestStatus.WorldQuestStatusQuestCache.Instance);
                Assert.IsFalse(QuestTrackerEvaluator.Evaluate(Shipped().Get("TrainingAcademy"), facts, includeEarnsStamp: false).Complete, "the Quest Log still reads the Academy unfinished");
            });
        }

        [TestMethod]
        public void LeavingToANonTownLandblock_ClearsTheAcademy_WithNoChain()
        {
            var p = Bare();

            With(true, () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|TrainingAcademy|done");
                p.Location = At(AcademyLb);
                p.CheckQuestTrackerLeave();

                p.Location = At(Elsewhere);
                p.CheckQuestTrackerLeave();

                Assert.IsNull(Primary(p));
                Assert.IsNotNull(p.QuestManager.GetQuest("QuestTracker:TrainingAcademy"), "the finished Academy still reads Complete after the clear");
            });
        }

        [TestMethod]
        public void AnotherPrimaryWhenLeaving_IsLeftAlone()
        {
            var p = Bare();

            With(true, () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|UnbiddenDoorHoltburg");
                p.Location = At(AcademyLb);
                p.CheckQuestTrackerLeave();

                p.Location = At(0xA9B4);
                p.CheckQuestTrackerLeave();

                Assert.AreEqual("v1|UnbiddenDoorHoltburg", Primary(p));
            });
        }

        [TestMethod]
        public void TheChainSettingOff_AcademyLeaveClearsAsBefore()
        {
            var p = Bare();

            With(false, () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|TrainingAcademy|done");
                p.Location = At(AcademyLb);
                p.CheckQuestTrackerLeave();

                p.Location = At(0xA9B4);
                p.CheckQuestTrackerLeave();

                Assert.IsNull(Primary(p), "no Pathwarden is started with quest_tracker_chain_enabled off");
            });
        }

        [TestMethod]
        public void ThePathwardenComplete_OnTheTick_StartsTheHomeDoor_ThroughTheRealPlayer()
        {
            var p = Bare();

            With(true, () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|PathwardenYaraq");
                p.Location = At(TownLandblock["Yaraq"]);
                WritePrimary(p, "v1|PathwardenYaraq|done"); // the latch transition arms the chain

                p.CheckQuestTrackerLeave();

                Assert.AreEqual("v1|UnbiddenDoorYaraq", Primary(p));
                Assert.IsNotNull(p.QuestManager.GetQuest("QuestTracker:PathwardenYaraq"), "the finished Pathwarden keeps reading Complete");
            });
        }

        // ------------------------------------------------------------------ the Facility Hub intro (the tail of the chain)

        private static readonly string[] HubWardenFirstEight =
        {
            "FacilityHubGlendenWood", "FacilityHubMosswartCamp", "FacilityHubFolthidEstate", "FacilityHubColier",
            "FacilityHubGreenMireGrave", "FacilityHubHallsOfHelm", "FacilityHubHuntersLeap", "FacilityHubTrothyrsRest",
        };

        private const ushort HubLb = 0x8A02;
        private const int Steward = 42134;

        [TestMethod]
        public void TheFacilityHubIntro_IsLevel10_RealmZero_AndChainsToTheEightLowestWardenGuidesInOrder()
        {
            var g = Shipped().Get("FacilityHub");

            Assert.AreEqual("The Facility Hub", g.Title);
            Assert.AreEqual(10, g.Level.Min);
            Assert.AreEqual(10, g.Level.Recommended);
            Assert.AreEqual(Steward, g.Giver.Wcid);
            CollectionAssert.AreEqual(new[] { HubLb }, g.LandblockSets["hub"].ToArray());
            Assert.AreEqual(QuestGuideNextOn.Complete, g.Next.On);
            CollectionAssert.AreEqual(HubWardenFirstEight, Next(g));
            Assert.IsTrue(g.Next.Guides.All(c => c.At == null));
            Assert.IsNull(g.UntrackOnLeave);

            // the gem's spell (5175, PortalSending) sends to a position whose instance is 0, which Player.Teleport keeps as realm 0, whatever realm
            // the player used it from (WorldObject_Magic.HandleCastSpell_PortalSending); so the guide's default realm 0 is the one the hub step must count in
            Assert.AreEqual(0, g.Realm);

            foreach (var id in HubWardenFirstEight)
                Assert.IsNotNull(Shipped().Get(id), id + ": every intro candidate is a loaded guide");
        }

        [TestMethod]
        public void TheFacilityHubIntro_Walks_GemThenSteward()
        {
            var g = Shipped().Get("FacilityHub");
            var f = new FakeTrackerFacts();

            CollectionAssert.AreEqual(new[] { "gem", "steward" }, g.Steps.Select(s => s.Id).ToArray());
            Assert.AreEqual(Steward, g.Steps[1].Npc);
            Assert.AreEqual("gem", Current(g, f));

            // the gem lands the player in the hub in realm 0; the hub in realm 1 or another landblock does not count
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.Enter(HubLb, 1)).Count, "the hub's realm-1 copy is not where the gem sends");
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.Enter(Elsewhere, 0)).Count);
            var gemRow = QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.Enter(HubLb, 0)).Single().Stamp;
            Assert.AreEqual(g.DetectorStamp(IndexOf(g, "gem")), gemRow);
            f.Stamp(gemRow);
            Assert.AreEqual("steward", Current(g, f));

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.Talk(Steward + 1, 0)).Count, "another NPC is not the Steward");
            var talkRow = QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.Talk(Steward, 0)).Single().Stamp;
            Assert.AreEqual(g.DetectorStamp(IndexOf(g, "steward")), talkRow);
            f.Stamp(talkRow);
            Assert.AreEqual("none", Current(g, f));
            Assert.IsTrue(QuestTrackerEvaluator.Evaluate(g, f).Complete);
        }

        [TestMethod]
        public void TheFacilityHubIntro_ChainsOnIntoTheFirstUnfinishedWardenGuide_AndNeverBlocksOnLevel()
        {
            var g = Shipped().Get("FacilityHub");

            Assert.AreEqual("v1|FacilityHubGlendenWood", QuestTrackerChain.NextPrimary(g, QuestGuideNextOn.Complete, HubLb, Shipped(), Finished("FacilityHub")));
            Assert.AreEqual("v1|FacilityHubMosswartCamp", QuestTrackerChain.NextPrimary(g, QuestGuideNextOn.Complete, HubLb, Shipped(), Finished("FacilityHub", "FacilityHubGlendenWood")));

            var allEight = Finished(new[] { "FacilityHub" }.Concat(HubWardenFirstEight).ToArray());
            Assert.IsNull(QuestTrackerChain.NextPrimary(g, QuestGuideNextOn.Complete, HubLb, Shipped(), allEight), "all eight finished: the intro stays latched");

            var lines = QuestTrackerChain.Lines(g, Shipped().Get("FacilityHubGlendenWood"), 10, fromComplete: true);
            Assert.AreEqual("The Facility Hub complete. Now tracking: Facility Hub: Glenden Wood.", lines[0]);
        }

        [TestMethod]
        public void TheFourthDoorComplete_StartsTheFacilityHub_AndAFinishedHubLeavesTheChainLatched_ThroughTheRealPlayer()
        {
            var p = Bare();

            With(true, () =>
            {
                foreach (var t in new[] { "Holtburg", "Shoushi", "Yaraq" })
                    p.QuestManager.Stamp("QuestTracker:UnbiddenDoor" + t);

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|UnbiddenDoorSanamar");
                p.Location = At(TownLandblock["Sanamar"]);
                WritePrimary(p, "v1|UnbiddenDoorSanamar|done"); // the latch transition arms the chain

                p.CheckQuestTrackerLeave();

                Assert.AreEqual("v1|FacilityHub", Primary(p), "the fourth door finished: the chain starts the Facility Hub intro");
                Assert.IsNotNull(p.QuestManager.GetQuest("QuestTracker:UnbiddenDoorSanamar"), "the finished door keeps reading Complete");
            });

            var q = Bare();

            With(true, () =>
            {
                foreach (var t in Towns.Where(x => x != "Sanamar"))
                    q.QuestManager.Stamp("QuestTracker:UnbiddenDoor" + t);

                q.QuestManager.Stamp("QuestTracker:FacilityHub"); // the intro was already finished, for example by a character who found the gem early

                q.SetProperty(PropertyString.QuestTrackerPrimary, "v1|UnbiddenDoorSanamar");
                q.Location = At(TownLandblock["Sanamar"]);
                WritePrimary(q, "v1|UnbiddenDoorSanamar|done");

                q.CheckQuestTrackerLeave();

                Assert.AreEqual("v1|UnbiddenDoorSanamar|done", Primary(q), "the intro is complete: nothing to chain to, the last door stays latched");
            });
        }

        [TestMethod]
        public void AVeteranWhoAlreadyFoundTheHub_ChainedIn_HasTheGemStepDone_AndTheStewardCurrent()
        {
            var g = Shipped().Get("FacilityHub");
            var f = new FakeTrackerFacts().Stamp("FaciltyHubFound_1111"); // retail's spelling: the gem's first use stamps it

            Assert.AreEqual("steward", Current(g, f));
            Assert.AreEqual(QuestStepState.Done, QuestTrackerEvaluator.Evaluate(g, f).Steps[IndexOf(g, "gem")].State);
            Assert.AreEqual("gem", Current(g, new FakeTrackerFacts()), "a newcomer still starts at the gem");
        }
    }
}
