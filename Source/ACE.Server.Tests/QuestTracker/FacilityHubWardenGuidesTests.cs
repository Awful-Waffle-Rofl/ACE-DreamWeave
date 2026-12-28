using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The 22 Facility Hub Warden guides (Content/quest-guides/FacilityHub&lt;Dungeon&gt;.json), read as shipped. Each is the same four steps:
    /// talk to the Warden (the Warden stamps fachub&lt;x&gt;portal_flag at level), take the hub portal (enter the landing landblock), find
    /// the item, show it to the Warden (the Warden's Refuse emote stamps fachub&lt;x&gt;, which is also the guide's complete). The golden
    /// table below is taken from ace_world (Warden emotes, hub portal weenies and their landblock_instance rows), not from the guide files.
    /// </summary>
    [TestClass]
    public class FacilityHubWardenGuidesTests
    {
        private const ushort HubLb = 0x8A02;

        /// <summary>id, Warden wcid, stamp suffix, talk stamp, accepted item wcids, landing landblock, level min (the Warden's level, or the dungeon guide's when higher: Bellig 50, Dryreach 50, Haunted Mansion 40), hub portal cell, hub portal x, y, z.</summary>
        private static readonly (string Id, int Warden, string X, string Flag, int[] Items, ushort Landing, int Min, ushort Cell, double Px, double Py, double Pz)[] Table =
        {
            ("FacilityHubGlendenWood", 42132, "glendenwood", "fachubglendenwoodportal_flag", new[] { 42121 }, 0xA0A4, 10, 0x01EA, 90, -70, 0.25273),
            ("FacilityHubMosswartCamp", 42137, "mosswartcamp", "fachubmosswartcampportal_flag", new[] { 1435 }, 0xD75D, 10, 0x01CE, 70, -70, 0.25273),
            ("FacilityHubFolthidEstate", 42130, "folthid", "fachubfolthidportal_flag", new[] { 5016, 5017 }, 0xC274, 10, 0x01E3, 80, -80, 0.25273),
            ("FacilityHubColier", 42125, "colier", "fachubcolierportal_flag", new[] { 7886 }, 0xAEC6, 15, 0x01D1, 79.9896, -39.9916, 0.25273),
            ("FacilityHubGreenMireGrave", 42133, "greenmiregrave", "fachubgreenmiregraveportal_flag", new[] { 38044, 38048 }, 0xD85C, 15, 0x01CA, 69.9684, -50.0737, 0.25273),
            ("FacilityHubHallsOfHelm", 42143, "hallsofhelm", "fachubhallsofhelmportal_flag", new[] { 1517, 1518 }, 0x8196, 15, 0x01E6, 90, -50, 0.25273),
            ("FacilityHubHuntersLeap", 42139, "huntersleap", "fachubhuntersleapportal_flag", new[] { 38050 }, 0xA9AC, 20, 0x01F1, 100, -70, 0.25273),
            ("FacilityHubDangerousCave", 42144, "dangerouscatacombs", "fachubdangerouscatacombsportal_flag", new[] { 3645 }, 0xB59D, 20, 0x020B, 120, -69.9866, 0.25273),
            ("FacilityHubTrothyrsRest", 42145, "trothyrsrest", "fachubtrothyrsrestportal_flag", new[] { 2018, 2019 }, 0xBE90, 20, 0x0205, 110, -80, 0.25273),
            ("FacilityHubFledgemastersCamp", 42129, "fledgemasterscamp", "fachubfledgemasterscampportal_flag", new[] { 29050 }, 0x34E0, 25, 0x01ED, 100.002, -49.9867, 0.25273),
            ("FacilityHubEastham", 42140, "eastham", "fachubeasthamportals_flag", new[] { 8363 }, 0xCE94, 25, 0x01F4, 109.997, -37.5519, -0.063),
            ("FacilityHubCatacombsOfTheForgotten", 42141, "catacombs", "fachubcatacombsportal_flag", new[] { 7770 }, 0xA895, 25, 0x0208, 119.998, -49.9599, 0.25273),
            ("FacilityHubMiteMaze", 42127, "mitemaze", "fachubmitemazeportal_flag", new[] { 2031, 24033, 2032 }, 0xC6B2, 30, 0x01B6, 40, -80, 0.25273),
            ("FacilityHubHauntedMansion", 42136, "hauntedmansion", "fachubhauntedmansionportal_flag", new[] { 42207, 42208, 42209 }, 0xB686, 40, 0x01A1, 29.9902, -69.9909, 0.25273),
            ("FacilityHubMountainSewer", 42142, "mountainsewer", "fachubmountainsewerportal_flag", new[] { 42210 }, 0xE533, 30, 0x01BD, 50, -70, 0.25273),
            ("FacilityHubSuntik", 42123, "suntik", "fachubsuntikportal_flag", new[] { 1439 }, 0x8494, 35, 0x019D, 30, -50, 0.25273),
            ("FacilityHubBanderlingCamp", 42124, "banderlingcamp", "fachubbanderlingcampportal_flag", new[] { 1481 }, 0x9EB6, 35, 0x01A4, 39.9348, -40.0149, 0.25273),
            ("FacilityHubSkeletonFort", 42138, "skeletonfort", "fachubskeletonfortportal_flag", new[] { 31363 }, 0xD2A7, 35, 0x01B9, 50, -50, 0.25273),
            ("FacilityHubCastleOfBaronNuvillus", 42110, "castle", "fachubcastleportal_flag", new[] { 26004 }, 0xDF60, 40, 0x0193, 10.2261, -80.0236, 0.25273),
            ("FacilityHubDryreach", 42128, "dryreach", "fachubdryreachportal_flag", new[] { 7300 }, 0xDB74, 50, 0x0184, 0, -70, 0.25273),
            ("FacilityHubBelligTowerBase", 42135, "bellig", "fachubbelligportal_flag", new[] { 1436 }, 0x9395, 50, 0x019A, 20.0014, -70.0133, 0.25273),
            ("FacilityHubBlackmireTemple", 42126, "blackmire", "fachubblackmireportal_flag",
                new[] { 27106, 27107, 27108, 27109, 27110, 27111, 27113, 27114, 27115, 27116 }, 0xBB64, 45, 0x0196, 19.9827, -50.1056, 0.25273),
        };

        /// <summary>The Wardens whose DB name is not plain "Warden" (weenie_properties_string type 1 in ace_world).</summary>
        private static readonly Dictionary<int, string> WardenNames = new() { [42136] = "Aun Warden", [42144] = "Mosswart Warden" };

        /// <summary>
        /// The units whose Warden item is a hand-in reward from an NPC, not a drop. Their wrapper item step carries that NPC and a relative
        /// pin on it; every other unit's item step carries no npc. Taken from the Warden emotes (category 13) and the recon table.
        /// </summary>
        private static readonly Dictionary<string, int> RewardNpcs = new()
        {
            ["FacilityHubHuntersLeap"] = 22818,       // Eldrista the Adventurer
            ["FacilityHubFledgemastersCamp"] = 29051, // Seneschal Dalmour
            ["FacilityHubEastham"] = 8362,            // Olivier Rognath
            ["FacilityHubGreenMireGrave"] = 38045,    // Hiro Ishigame
            ["FacilityHubHauntedMansion"] = 22088,    // Frest Greelving
            ["FacilityHubSkeletonFort"] = 31364,      // Jacob Durstan
            ["FacilityHubDryreach"] = 6848,           // Dansha-Ki
            ["FacilityHubBlackmireTemple"] = 27117,   // Translator Aun Laokhe
        };

        // The landblock each reward NPC stands in (ace_world landblock_instance, checked 2026-12-10).
        private static readonly Dictionary<string, ushort> RewardNpcLandblocks = new()
        {
            ["FacilityHubHuntersLeap"] = 0xA9AC,
            ["FacilityHubFledgemastersCamp"] = 0x33D8,
            ["FacilityHubEastham"] = 0xCE95,
            ["FacilityHubGreenMireGrave"] = 0xDA55,
            ["FacilityHubHauntedMansion"] = 0xB686,
            ["FacilityHubSkeletonFort"] = 0xC6A9,
            ["FacilityHubDryreach"] = 0xDB74,
            ["FacilityHubBlackmireTemple"] = 0xC6A9,
        };

        private static QuestGuideCatalog shipped;

        private static QuestGuideCatalog Shipped()
        {
            if (shipped != null)
                return shipped;

            var dir = new DirectoryInfo(ShippedGuides.RepoRoot());

            Assert.IsNotNull(dir, "Content/quest-guides not found walking up from the test directory");
            var c = QuestGuideCatalog.Load(Path.Combine(dir.FullName, "Content", QuestGuideCatalog.FolderName));

            foreach (var row in Table)
                Assert.IsNotNull(c.Get(row.Id), row.Id + " did not load: " + string.Join("\n", c.Diagnostics));

            return shipped = c;
        }

        private static string Current(QuestGuide g, FakeTrackerFacts f)
        {
            var ev = QuestTrackerEvaluator.Evaluate(g, f);
            return ev.CurrentIndex < 0 ? "none" : g.Steps[ev.CurrentIndex].Id;
        }

        private static int IndexOf(QuestGuide g, string stepId) => g.Steps.ToList().FindIndex(s => s.Id == stepId);

        // ------------------------------------------------------------------ shape invariants over all 22

        [TestMethod]
        public void TheShippedFacilityHubWardenGuides_AreExactlyThese22()
        {
            var dir = new DirectoryInfo(ShippedGuides.RepoRoot());

            var files = Directory.GetFiles(Path.Combine(dir.FullName, "Content", QuestGuideCatalog.FolderName), "FacilityHub*.json")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(n => n != "FacilityHub") // the intro guide is not a Warden guide
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();

            CollectionAssert.AreEqual(Table.Select(t => t.Id).OrderBy(n => n, StringComparer.Ordinal).ToArray(), files);
            Assert.AreEqual(22, Table.Length);
            Assert.AreEqual(22, Table.Select(t => t.Warden).Distinct().Count());
            Assert.AreEqual(22, Table.Select(t => t.X).Distinct().Count());
        }

        [TestMethod]
        public void EveryWardenGuide_HasTheSameRootShape()
        {
            foreach (var t in Table)
            {
                var g = Shipped().Get(t.Id);

                Assert.AreEqual(1, g.Version, t.Id);
                Assert.AreEqual(QuestGuideTier.A, g.Tier, t.Id);
                Assert.IsFalse(g.Exclusive, t.Id);
                Assert.AreEqual(QuestGuideSpoilers.All, g.Spoilers, t.Id);
                Assert.AreEqual("curated", g.Source.Kind, t.Id);
                Assert.AreEqual(0, g.Requires.Count, t.Id);
                Assert.AreEqual(0, g.Realm, t.Id + ": no realm key");
                Assert.IsNull(g.Next, t.Id + ": no chain out");
                Assert.IsNull(g.UntrackOnLeave, t.Id);
                Assert.IsNull(g.Repeat.ResetOn, t.Id);
                Assert.IsNull(g.Repeat.CooldownStamp, t.Id + ": the trophy-style 20h stamp is not a cooldown");
                Assert.IsNull(g.WikiUrl, t.Id);
                Assert.IsTrue(g.Title.StartsWith("Facility Hub: ", StringComparison.Ordinal), t.Id);
                Assert.IsTrue(g.Title.All(c => c >= 0x20 && c <= 0x7E) && g.Title.Length <= 64, t.Id);

                Assert.AreEqual(t.Min, g.Level.Min, t.Id);
                Assert.IsTrue(g.Level.Recommended >= t.Min, t.Id + ": Random needs a recommended level, at or above the gate");
                Assert.IsNull(g.Level.Max, t.Id);

                Assert.AreEqual(t.Warden, g.Giver.Wcid, t.Id);
            }
        }

        [TestMethod]
        public void EveryWardenGuide_HasHubAndArea_AndAtMostOneDungeonSet_AndRewardOnlyOnRewardUnits()
        {
            foreach (var t in Table)
            {
                var g = Shipped().Get(t.Id);

                // keys are hub, area, dungeon, plus reward only on a reward unit whose NPC is in neither area nor dungeon
                var keys = g.LandblockSets.Keys.Where(k => k != "dungeon" && k != "reward").ToArray();
                CollectionAssert.AreEquivalent(new[] { "area", "hub" }, keys, t.Id);
                Assert.IsTrue(!g.LandblockSets.ContainsKey("reward") || RewardNpcs.ContainsKey(t.Id), t.Id + ": a reward set only on a reward unit");

                if (g.LandblockSets.TryGetValue("reward", out var rewardSet))
                {
                    Assert.AreEqual(1, rewardSet.Count, t.Id + ": a relative pin needs one landblock per set");
                    Assert.IsFalse(g.LandblockSets["area"].Contains(rewardSet[0]) || (g.LandblockSets.TryGetValue("dungeon", out var d) && d.Contains(rewardSet[0])), t.Id + ": reward only when the NPC is in neither area nor dungeon");
                }
                CollectionAssert.AreEqual(new[] { HubLb }, g.LandblockSets["hub"].ToArray(), t.Id);
                CollectionAssert.AreEqual(new[] { t.Landing }, g.LandblockSets["area"].ToArray(), t.Id);
            }
        }

        [TestMethod]
        public void EveryWardenGuide_HasTheFourStepsAndNoOptionalOrBypassableStep()
        {
            foreach (var t in Table)
            {
                var g = Shipped().Get(t.Id);

                CollectionAssert.AreEqual(new[] { "talk", "travel", "item", "return" }, g.Steps.Select(s => s.Id).ToArray(), t.Id);
                Assert.IsFalse(g.Steps.Any(s => s.Optional), t.Id);
                Assert.IsFalse(g.Steps.Any(s => s.Bypassable), t.Id);
                Assert.IsFalse(g.Steps.Any(s => s.Guided == true), t.Id);
                Assert.IsTrue(g.Steps.All(s => s.Via.Count == 0), t.Id);

                foreach (var s in g.Steps)
                {
                    Assert.IsTrue(s.Text.Length <= QuestGuideCatalog.MaxStepTextBytes, t.Id + "/" + s.Id + ": " + s.Text);
                    Assert.IsTrue(s.Text.All(c => c >= 0x20 && c <= 0x7E), t.Id + "/" + s.Id + ": ASCII only, hyphens only");
                }
            }
        }

        [TestMethod]
        public void EveryWardenGuide_PinsOnlyRelativeToTheHub_NeverByWcid()
        {
            foreach (var t in Table)
            {
                var g = Shipped().Get(t.Id);

                Assert.IsFalse(g.Steps.Any(s => s.Pin is ByWcidLocation), t.Id + ": Brighteyes-style double placements make a wcid pin ambiguous");
                Assert.IsFalse(g.Steps.Any(s => s.Pin is AbsoluteLocation), t.Id);

                var pins = g.Steps.Where(s => s.Pin != null && s.Id == "travel").ToArray();
                Assert.AreEqual(1, pins.Length, t.Id);

                // the only other pin allowed is the wrapped item step's fallback: the dungeon, the reward NPC's landblock, or the area
                foreach (var other in g.Steps.Where(s => s.Pin != null && s.Id != "travel"))
                {
                    Assert.AreEqual("item", other.Id, t.Id);
                    Assert.IsNotNull(other.Guide, t.Id + ": only a wrapped item step may carry a pin");
                    var itemSet = ((RelativeLocation)other.Pin).Set;
                    CollectionAssert.Contains(new[] { "dungeon", "reward", "area" }, itemSet, t.Id);
                    Assert.AreEqual(1, g.LandblockSets[itemSet].Count, t.Id + ": a relative pin resolves to the landblock nearest the player, so its set holds one landblock");
                }

                var pin = (RelativeLocation)pins[0].Pin;
                Assert.AreEqual("hub", pin.Set, t.Id);
                Assert.AreEqual(t.Cell, pin.Cell, t.Id);
                Assert.AreEqual(t.Px, pin.X, 1e-3, t.Id);
                Assert.AreEqual(t.Py, pin.Y, 1e-3, t.Id);
                Assert.AreEqual(t.Pz, pin.Z, 1e-3, t.Id);
            }
        }

        [TestMethod]
        public void EveryWardenGuide_ReadsTheWardensOwnStamps_AndCompleteIsTheReturnStamp()
        {
            foreach (var t in Table)
            {
                var g = Shipped().Get(t.Id);

                var talk = (StampCondition)g.Steps[0].Done;
                var ret = (StampCondition)g.Steps[3].Done;
                var complete = (StampCondition)g.Complete;

                Assert.AreEqual(t.Flag, talk.Stamp, t.Id);
                Assert.AreEqual("fachub" + t.X, ret.Stamp, t.Id);
                Assert.AreEqual(ret.Stamp, complete.Stamp, t.Id + ": complete == the return stamp");
                Assert.IsNull(talk.Min, t.Id);
                Assert.IsNull(ret.Min, t.Id);
                Assert.IsNull(complete.Min, t.Id);

                Assert.AreEqual(t.Warden, g.Steps[0].Npc, t.Id);
                Assert.AreEqual(t.Warden, g.Steps[3].Npc, t.Id);
                Assert.IsNull(g.Steps[1].Npc, t.Id);

                // only a hand-in reward unit names the NPC on its item step; a drop or floor item has none
                if (RewardNpcs.TryGetValue(t.Id, out var rewardNpc))
                    Assert.AreEqual(rewardNpc, g.Steps[2].Npc, t.Id + ": the reward NPC");
                else
                    Assert.IsNull(g.Steps[2].Npc, t.Id);

                Assert.AreEqual("area", ((EnterCondition)g.Steps[1].Done).Set, t.Id);

                var wants = g.Steps[2].Done is HasItemCondition one
                    ? new[] { one.Wcid }
                    : ((AnyOfCondition)g.Steps[2].Done).Children.Cast<HasItemCondition>().Select(c => c.Wcid).ToArray();

                CollectionAssert.AreEquivalent(t.Items, wants, t.Id);
                Assert.AreEqual(t.Items.Length == 1, g.Steps[2].Done is HasItemCondition, t.Id + ": one item is a plain hasItem, several an anyOf");
                Assert.IsTrue(new[] { g.Steps[2].Done }.Concat((g.Steps[2].Done as AnyOfCondition)?.Children ?? new List<QuestCondition>())
                    .OfType<HasItemCondition>().All(h => h.Count == 1), t.Id);
            }
        }

        [TestMethod]
        public void TheWardenStampsAreAllDistinct_AndEveryStepNamesItsDungeon()
        {
            Assert.AreEqual(22, Table.Select(t => t.Flag).Distinct().Count());

            foreach (var t in Table)
            {
                var g = Shipped().Get(t.Id);
                var dungeon = g.Title.Substring("Facility Hub: ".Length);

                // the NPC names are the weenie names in ace_world (strings type 1); the step text calls each one "<dungeon> Warden"
                Assert.AreEqual(WardenNames.TryGetValue(t.Warden, out var dbName) ? dbName : "Warden", g.Giver.Name, t.Id + ": the giver is named as in the DB");
                Assert.IsTrue(g.Giver.Name.EndsWith("Warden", StringComparison.Ordinal), t.Id);
                Assert.IsTrue(g.Steps[0].Text.Contains(dungeon + " Warden"), t.Id + ": " + g.Steps[0].Text);
                Assert.IsTrue(g.Steps[3].Text.Contains(dungeon + " Warden"), t.Id + ": " + g.Steps[3].Text);
                Assert.IsFalse(g.Steps.Any(x => x.Text.Contains("Steward")), t.Id);
                Assert.IsTrue(g.Steps[1].Text.Contains(dungeon), t.Id + ": " + g.Steps[1].Text);
            }
        }

        [TestMethod]
        public void EveryWrappedWardenGuide_BindsItsInnerGuide_AndReturnNamesTheGem()
        {
            foreach (var t in Table)
            {
                var g = Shipped().Get(t.Id);
                var item = g.Steps.Single(s => s.Id == "item");

                if (item.Guide == null)
                    continue;

                Assert.IsNotNull(Shipped().Get(item.Guide.Id), t.Id + ": inner guide loads");
                Assert.IsNotNull(Shipped().WrapAt(g, IndexOf(g, "item")), t.Id + ": the bound guide exists");
                Assert.IsTrue(g.Steps.Single(s => s.Id == "return").Text.Contains("Facility Hub gem"), t.Id);
            }
        }

        [TestMethod]
        public void AllTwentyTwoWardenGuides_AreWrapped()
        {
            foreach (var t in Table)
            {
                var g = Shipped().Get(t.Id);
                var item = g.Steps.Single(s => s.Id == "item");

                Assert.IsNotNull(item.Guide, t.Id + ": the item step names an inner guide");
                Assert.IsNotNull(Shipped().WrapAt(g, IndexOf(g, "item")), t.Id + ": WrapAt resolves the bound guide");
            }
        }

        [TestMethod]
        public void RewardUnits_AreExactlyTheEight_AndTheirNpcPinLandsInTheNpcLandblockSet()
        {
            Assert.AreEqual(8, RewardNpcs.Count);

            foreach (var kv in RewardNpcs)
            {
                var g = Shipped().Get(kv.Key);
                var item = g.Steps.Single(s => s.Id == "item");
                var pin = (RelativeLocation)item.Pin;

                Assert.AreEqual(kv.Value, item.Npc, kv.Key);
                Assert.IsTrue(item.Text.StartsWith("Earn ", StringComparison.Ordinal), kv.Key + ": " + item.Text);
                Assert.IsTrue(g.LandblockSets.ContainsKey(pin.Set), kv.Key);
                CollectionAssert.AreEqual(new[] { RewardNpcLandblocks[kv.Key] }, g.LandblockSets[pin.Set].ToArray(), kv.Key + ": the reward pin set must hold only the NPC's landblock");
            }
        }

        [TestMethod]
        public void NoWrappedStep_HandsInAWardenItem()
        {
            foreach (var t in Table)
            {
                var g = Shipped().Get(t.Id);
                var item = g.Steps.Single(s => s.Id == "item");

                if (item.Guide == null)
                    continue;

                var inner = Shipped().Get(item.Guide.Id);
                var cut = inner.Steps.ToList().FindIndex(s => s.Id == item.Guide.Through);

                foreach (var s in inner.Steps.Take(cut + 1))
                    Assert.IsFalse(HandsIn(s.Done, t.Items), t.Id + "/" + s.Id + ": a wrapped step must never hand in the Warden item");
            }
        }

        private static bool HandsIn(QuestCondition c, int[] items)
        {
            switch (c)
            {
                case HandInCondition h: return h.Wcids.Any(w => items.Contains(w));
                case AnyOfCondition a: return a.Children.Any(x => HandsIn(x, items));
                case AllOfCondition a: return a.Children.Any(x => HandsIn(x, items));
                default: return false;
            }
        }

        [TestMethod]
        public void GlendenWood_IsWrapped()
        {
            var g = Shipped().Get("FacilityHubGlendenWood");
            var item = g.Steps.Single(s => s.Id == "item");

            Assert.AreEqual("GlendenWoodOgreHauberk", item.Guide.Id);
            Assert.AreEqual("loot", item.Guide.Through);
            Assert.IsInstanceOfType(item.Done, typeof(HasItemCondition));
            Assert.AreEqual(42121, ((HasItemCondition)item.Done).Wcid);
            Assert.AreEqual("dungeon", ((RelativeLocation)item.Pin).Set);
            CollectionAssert.AreEqual(new ushort[] { 0x01E3 }, g.LandblockSets["dungeon"].ToArray());
        }

        // ------------------------------------------------------------------ the walks

        private static void Walk(string id, uint firstItem)
        {
            var t = Table.Single(r => r.Id == id);
            var g = Shipped().Get(id);
            var f = new FakeTrackerFacts { Level = t.Min };

            Assert.AreEqual("talk", Current(g, f), id);
            Assert.IsFalse(QuestTrackerEvaluator.Evaluate(g, f).Complete, id);

            f.Stamp(t.Flag);
            Assert.AreEqual("travel", Current(g, f), id + ": the Warden's talk stamp passes step 1");

            // the hub is not the landing; the wrong realm is not the guide's realm; only the landing in realm 0 writes the row
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.Enter(HubLb, 0)).Count, id + ": standing in the hub is not taking the portal");
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.Enter(t.Landing, 1)).Count, id);
            var writes = QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.Enter(t.Landing, 0));
            Assert.AreEqual(g.DetectorStamp(IndexOf(g, "travel")), writes.Single().Stamp, id);
            f.Stamp(writes.Single().Stamp);
            Assert.AreEqual("item", Current(g, f), id);

            f.Items(firstItem, 1);
            Assert.AreEqual("return", Current(g, f), id);
            Assert.IsFalse(QuestTrackerEvaluator.Evaluate(g, f).Complete, id + ": holding the item is not the reward");

            f.Stamp("fachub" + t.X);
            Assert.AreEqual("none", Current(g, f), id);
            Assert.IsTrue(QuestTrackerEvaluator.Evaluate(g, f).Complete, id);
        }

        [TestMethod]
        public void GlendenWood_Walks_TalkPortalItemReturn()
            => Walk("FacilityHubGlendenWood", 42121);

        [TestMethod]
        public void GlendenWood_Wrapped_ShowsSubStepsAndPinsTheOgre()
        {
            DefaultPropertyManager.LoadDefaultProperties();

            var cat = Shipped();
            var g = cat.Get("FacilityHubGlendenWood");
            var bound = cat.WrapAt(g, IndexOf(g, "item")).Bound;
            var rig = new FeedRig { Catalog = cat, Primary = "v1|FacilityHubGlendenWood" };

            rig.Facts.Stamp("fachubglendenwoodportal_flag").Stamp(g.DetectorStamp(IndexOf(g, "travel")));

            // The enter step and the three key steps are held through their bound rows; the ogre kill is then the current sub-step.
            foreach (var id in new[] { "enter", "doorkey", "prisonkey", "prisonkey2" })
                rig.Facts.Stamp(bound.DetectorStamp(bound.Steps.ToList().FindIndex(s => s.Id == id)));

            rig.Feed.SetClientVersion(6);
            rig.Tick();

            var b = rig.Sent.Last(m => m[4] == (byte)QuestTrackerKind.Tracker);
            var d = Decoded.Parse(b);
            var sub = QuestTrackerWireV6Tests.ReadSubBlock(b);

            Assert.AreEqual(IndexOf(g, "item"), d.Current, "the wrapper's current step is the wrapped item step");
            Assert.IsNotNull(sub, "a sub-steps block is sent");
            Assert.AreEqual("GlendenWoodOgreHauberk", sub.InnerId);
            Assert.AreEqual(6, sub.Steps.Count, "enter, three keys, kill, loot");
            Assert.AreEqual(4, sub.CurrentSub, "the kill step is the current sub-step");
            Assert.AreEqual("Kill the Oversized Banderling Ogre.", sub.Steps[sub.CurrentSub].Text);
            Assert.IsTrue(d.HasPin);
            Assert.AreEqual(0x01E30349u, d.PinCell, "the pin follows the sub-step to the ogre");
        }

        [TestMethod]
        public void BlackmireTemple_AnyOfTheTenElysaItems_PassesTheItemStep()
        {
            var t = Table.Single(r => r.Id == "FacilityHubBlackmireTemple");

            foreach (var item in t.Items)
                Walk("FacilityHubBlackmireTemple", (uint)item);

            var g = Shipped().Get(t.Id);
            var f = new FakeTrackerFacts().Stamp(t.Flag).Stamp(g.DetectorStamp(IndexOf(g, "travel")));
            Assert.AreEqual("item", Current(g, f));
            f.Items(42121, 1);
            Assert.AreEqual("item", Current(g, f), "an item from another Warden does not count");
        }
    }
}
