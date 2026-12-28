using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    [TestClass]
    public class DriftTierStoreTests
    {
        private static DriftTierDef Parse(JsonObject o, out string diagnostic, string fileName = "testtier.json")
            => DriftTierStore.ParseFile(fileName, o.ToJsonString(), out diagnostic);

        private static void AssertDropped(JsonObject o, string expectedTag, string expectedField = null)
        {
            var tier = Parse(o, out var d);

            Assert.IsNull(tier, "the file should have been dropped");
            Assert.IsNotNull(d);
            StringAssert.Contains(d, expectedTag);

            if (expectedField != null)
                StringAssert.Contains(d, expectedField);
        }

        [TestMethod]
        public void GoodFile_Loads_WithEveryField()
        {
            var tier = Parse(DriftTierTestData.Good(), out var d);

            Assert.IsNotNull(tier, d);
            Assert.IsNull(d);
            Assert.AreEqual("testtier", tier.Id);
            Assert.IsTrue(tier.Enabled);
            Assert.AreEqual(250, tier.MinPlayerTargetLevel);
            Assert.AreEqual(39387u, tier.TurnIn.NpcWcid);
            CollectionAssert.AreEqual(new uint[] { 1008755, 1008756, 1008757 }, tier.TurnIn.TomeWcids);
            Assert.AreEqual("Not now.", tier.TurnIn.Texts.Busy);
            Assert.AreEqual("SummoningTthuunReady", tier.RetailLock.EventName);
            Assert.AreEqual(1, tier.SummonerSites.Count);
            Assert.AreEqual(13305008u, tier.SummonerSites[0].Position.Cell);
            Assert.AreEqual(2, tier.SummonerSites[0].AddCount);
            Assert.AreEqual(JsonValueKind.Object, tier.Defense.ValueKind, "the raw defense block is kept");
            Assert.IsNotNull(tier.DefenseDef, "the lint parses the defense block");
            Assert.AreEqual(1008758u, tier.DefenseDef.KnightWcid);
            Assert.AreEqual(2, tier.DefenseDef.Portals.Count);
            Assert.AreEqual(1, tier.DefenseDef.Waves.Count);
            Assert.AreEqual("DriftTier_testtier_Pending", tier.Stamps.Pending);
        }

        [TestMethod]
        public void CommentsAndTrailingCommas_AreAccepted()
        {
            var json = "// header comment\n" + DriftTierTestData.GoodJson.Replace("\"version\": 1,", "\"version\": 1, /* inline */");
            Assert.IsNotNull(DriftTierStore.ParseFile("testtier.json", json, out var d), d);
        }

        [TestMethod]
        public void EmptyOrUnparseable_IsBadFile()
        {
            Assert.IsNull(DriftTierStore.ParseFile("testtier.json", "", out var d1));
            StringAssert.Contains(d1, DriftTierStore.BadFile);

            Assert.IsNull(DriftTierStore.ParseFile("testtier.json", "{ not json", out var d2));
            StringAssert.Contains(d2, DriftTierStore.BadFile);
        }

        [TestMethod]
        public void WrongVersion_IsBadFile()
        {
            var o = DriftTierTestData.Good();
            o["version"] = 2;
            AssertDropped(o, DriftTierStore.BadFile, "version 2");
        }

        [TestMethod]
        public void Id_MustMatchPattern_AndFileName()
        {
            var o = DriftTierTestData.Good();
            o["id"] = "Bad Id";
            AssertDropped(o, DriftTierStore.BadId);

            o = DriftTierTestData.Good();
            o.Remove("id");
            AssertDropped(o, DriftTierStore.BadId);

            Assert.IsNull(Parse(DriftTierTestData.Good(), out var d, "other.json"));
            StringAssert.Contains(d, "does not match its file name 'other'");
        }

        [TestMethod]
        public void DisplayName_Required()
        {
            var o = DriftTierTestData.Good();
            o["displayName"] = " ";
            AssertDropped(o, DriftTierStore.BadField, "displayName");
        }

        [TestMethod]
        public void MinPlayerTargetLevel_Range()
        {
            foreach (var bad in new[] { 0, -5, 1001 })
            {
                var o = DriftTierTestData.Good();
                o["minPlayerTargetLevel"] = bad;
                AssertDropped(o, DriftTierStore.BadField, "minPlayerTargetLevel");
            }

            var ok = DriftTierTestData.Good();
            ok["minPlayerTargetLevel"] = 1000;
            Assert.IsNotNull(Parse(ok, out var d), d);
        }

        [TestMethod]
        public void TurnIn_Required()
        {
            var o = DriftTierTestData.Good();
            o.Remove("turnIn");
            AssertDropped(o, DriftTierStore.BadField, "turnIn");
        }

        [TestMethod]
        public void TomeWcids_CountAndDuplicates()
        {
            var o = DriftTierTestData.Good();
            o["turnIn"]["tomeWcids"] = new JsonArray();
            AssertDropped(o, DriftTierStore.BadField, "turnIn.tomeWcids");

            o = DriftTierTestData.Good();
            o["turnIn"]["tomeWcids"] = new JsonArray(1, 2, 3, 4, 5, 6, 7, 8, 9);
            AssertDropped(o, DriftTierStore.BadField, "turnIn.tomeWcids");

            o = DriftTierTestData.Good();
            o["turnIn"]["tomeWcids"] = new JsonArray(1008755, 1008755, 1008757);
            AssertDropped(o, DriftTierStore.BadField, "listed twice");
        }

        [TestMethod]
        public void Texts_EachRequired_AndAtMost255()
        {
            foreach (var key in new[] { "accepted", "missingTomes", "busy" })
            {
                var o = DriftTierTestData.Good();
                o["turnIn"]["texts"].AsObject().Remove(key);
                AssertDropped(o, DriftTierStore.BadField, "turnIn.texts." + key);

                o = DriftTierTestData.Good();
                o["turnIn"]["texts"][key] = new string('x', 256);
                AssertDropped(o, DriftTierStore.BadField, "turnIn.texts." + key);
            }

            var none = DriftTierTestData.Good();
            none["turnIn"].AsObject().Remove("texts");
            AssertDropped(none, DriftTierStore.BadField, "turnIn.texts");
        }

        [TestMethod]
        public void MaxArmedSeconds_DefaultsTo600_AndIsRanged()
        {
            var o = DriftTierTestData.Good();
            o["turnIn"].AsObject().Remove("maxArmedSeconds");
            Assert.AreEqual(600, Parse(o, out var d).TurnIn.MaxArmedSeconds, d);

            foreach (var bad in new[] { 29, 3601 })
            {
                o = DriftTierTestData.Good();
                o["turnIn"]["maxArmedSeconds"] = bad;
                AssertDropped(o, DriftTierStore.BadField, "turnIn.maxArmedSeconds");
            }
        }

        [TestMethod]
        public void RetailLock_Optional_ButNeedsAName()
        {
            var o = DriftTierTestData.Good();
            o.Remove("retailLock");
            Assert.IsNull(Parse(o, out var d).RetailLock, d);

            o = DriftTierTestData.Good();
            o["retailLock"] = new JsonObject();
            AssertDropped(o, DriftTierStore.BadField, "retailLock.eventName");
        }

        [TestMethod]
        public void RetailLock_RejectsAt_InEitherName()
        {
            var o = DriftTierTestData.Good();
            o["retailLock"]["eventName"] = "SummoningTthuunReady@comment";
            AssertDropped(o, DriftTierStore.BadField, "retailLock.eventName");

            o = DriftTierTestData.Good();
            o["retailLock"]["restartUnlessEvent"] = "X@y";
            AssertDropped(o, DriftTierStore.BadField, "retailLock.restartUnlessEvent");

            o = DriftTierTestData.Good();
            o["retailLock"]["restartUnlessEvent"] = " ";
            AssertDropped(o, DriftTierStore.BadField, "retailLock.restartUnlessEvent");

            o = DriftTierTestData.Good();
            o["retailLock"]["restartUnlessEvent"] = "SummoningTthuunStarted";
            Assert.AreEqual("SummoningTthuunStarted", Parse(o, out var d).RetailLock.RestartUnlessEvent, d);
        }

        [TestMethod]
        public void EnabledTier_RefusesAnEventNotInTheTable_DraftOnlyLoads()
        {
            System.Func<string, bool> table = n => n == "SummoningTthuunReady" || n == "SummoningTthuunStarted";

            var o = DriftTierTestData.Good();
            o["retailLock"]["eventName"] = "NoSuchEvent";
            Assert.IsNull(DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out var d, table));
            StringAssert.Contains(d, DriftTierStore.UnknownEvent);

            o = DriftTierTestData.Good();
            o["retailLock"]["restartUnlessEvent"] = "NoSuchEvent";
            Assert.IsNull(DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out d, table));
            StringAssert.Contains(d, "restartUnlessEvent");

            Assert.IsNotNull(DriftTierStore.ParseFile("testtier.json", DriftTierTestData.GoodJson, out d, table), d);

            o = DriftTierTestData.Good();
            o["enabled"] = false;
            o["retailLock"]["eventName"] = "NoSuchEvent";
            Assert.IsNotNull(DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out d, table), "a draft is not checked against the table");
        }

        [TestMethod]
        public void SummonerSite_EachField()
        {
            void Breaks(string field, JsonNode value, string expect)
            {
                var o = DriftTierTestData.Good();
                var site = o["summonerSites"][0].AsObject();

                if (value == null)
                    site.Remove(field);
                else
                    site[field] = value;

                AssertDropped(o, DriftTierStore.BadField, expect);
            }

            Breaks("siteId", null, "summonerSites[0].siteId");
            Breaks("siteId", "Has Space", "summonerSites[0].siteId");
            Breaks("position", null, "summonerSites[0].position");
            Breaks("position", JsonNode.Parse("{\"cell\":0,\"x\":1,\"y\":1,\"z\":1}"), "summonerSites[0].position");
            Breaks("bossLevel", 0, "summonerSites[0].bossLevel");
            Breaks("bossLevel", 1001, "summonerSites[0].bossLevel");
            Breaks("addCount", -1, "summonerSites[0].addCount");
            Breaks("addCount", 9, "summonerSites[0].addCount");
            Breaks("addLevel", 0, "summonerSites[0].addLevel");
            Breaks("tetherRadius", 0, "summonerSites[0].tetherRadius");
            Breaks("tetherRadius", 501, "summonerSites[0].tetherRadius");
            Breaks("ttlSeconds", 0, "summonerSites[0].ttlSeconds");
            Breaks("rearmSeconds", -1, "summonerSites[0].rearmSeconds");

            var dup = DriftTierTestData.Good();
            dup["summonerSites"].AsArray().Add(dup["summonerSites"][0].DeepClone());
            AssertDropped(dup, DriftTierStore.BadField, "listed twice");
        }

        [TestMethod]
        public void AddLevel_NotRequired_WhenNoAdds()
        {
            var o = DriftTierTestData.Good();
            o["summonerSites"][0]["addCount"] = 0;
            o["summonerSites"][0]["addLevel"] = 0;
            o["summonerSites"][0]["addWcid"] = 0;
            Assert.IsNotNull(Parse(o, out var d), d);
        }

        [TestMethod]
        public void Defense_MustBeAnObject()
        {
            var o = DriftTierTestData.Good();
            o.Remove("defense");
            AssertDropped(o, DriftTierStore.BadField, "defense");

            o = DriftTierTestData.Good();
            o["defense"] = new JsonArray();
            AssertDropped(o, DriftTierStore.BadField, "defense");

            // an empty block is a draft's (it loads, with every default) but never an enabled tier's: nothing could run
            o = DriftTierTestData.Good();
            o["defense"] = new JsonObject();
            AssertDropped(o, DriftTierStore.BadField, "knightWcid");

            o = DriftTierTestData.Good();
            o["enabled"] = false;
            o["defense"] = new JsonObject();
            var draft = Parse(o, out var d);
            Assert.IsNotNull(draft, d);
            Assert.AreEqual(3, draft.DefenseDef.Portals.Count, "the default portals");
        }

        [TestMethod]
        public void Announcements_EachRequired()
        {
            foreach (var key in new[] { "start", "endSuccess", "endFail" })
            {
                var o = DriftTierTestData.Good();
                o["announcements"].AsObject().Remove(key);
                AssertDropped(o, DriftTierStore.BadField, "announcements." + key);
            }

            var none = DriftTierTestData.Good();
            none.Remove("announcements");
            AssertDropped(none, DriftTierStore.BadField, "announcements");
        }

        [TestMethod]
        public void Stamps_Rules()
        {
            var o = DriftTierTestData.Good();
            o.Remove("stamps");
            AssertDropped(o, DriftTierStore.BadField, "stamps");

            o = DriftTierTestData.Good();
            o["stamps"]["rewardOwed"] = "has space";
            AssertDropped(o, DriftTierStore.BadField, "stamps.rewardOwed");

            o = DriftTierTestData.Good();
            o["stamps"]["pending"] = "";
            AssertDropped(o, DriftTierStore.BadField, "stamps.pending");

            o = DriftTierTestData.Good();
            o["stamps"]["pending"] = "DriftTier_testtier_RewardOwed";
            AssertDropped(o, DriftTierStore.BadField, "must differ");

            o = DriftTierTestData.Good();
            o["stamps"]["pending"] = "QuestStampX";
            AssertDropped(o, DriftTierStore.BadField, "QuestStamp");
        }

        [TestMethod]
        public void EnabledTier_RefusesPlaceholderWcids_AndNeedsASite()
        {
            var o = DriftTierTestData.Good();
            o["turnIn"]["npcWcid"] = 0;
            AssertDropped(o, DriftTierStore.PlaceholderWcid, "npcWcid");

            o = DriftTierTestData.Good();
            o["turnIn"]["tomeWcids"] = new JsonArray(0, 0, 0);
            AssertDropped(o, DriftTierStore.PlaceholderWcid, "tomeWcids");

            o = DriftTierTestData.Good();
            o["summonerSites"][0]["bossWcid"] = 0;
            AssertDropped(o, DriftTierStore.PlaceholderWcid, "bossWcid");

            o = DriftTierTestData.Good();
            o["summonerSites"][0]["addWcid"] = 0;
            AssertDropped(o, DriftTierStore.PlaceholderWcid, "addWcid");

            o = DriftTierTestData.Good();
            o["summonerSites"] = new JsonArray();
            AssertDropped(o, DriftTierStore.BadField, "at least one site");
        }

        [TestMethod]
        public void DraftTier_AllowsPlaceholders_AndNoSites()
        {
            var o = DriftTierTestData.Good();
            o["enabled"] = false;
            o["turnIn"]["npcWcid"] = 0;
            o["turnIn"]["tomeWcids"] = new JsonArray(0, 0, 0);
            o["summonerSites"] = new JsonArray();

            var tier = Parse(o, out var d);
            Assert.IsNotNull(tier, d);
            Assert.IsFalse(tier.Enabled);

            var missing = DriftTierTestData.Good();
            missing.Remove("enabled");
            Assert.IsFalse(Parse(missing, out d).Enabled, "a tier is a draft unless its file says enabled");
        }

        [TestMethod]
        public void Parse_DropsOnlyTheBadFile_AndOrdersById()
        {
            var good2 = DriftTierTestData.Good();
            good2["id"] = "alpha";

            var bad = DriftTierTestData.Good();
            bad["id"] = "broken";
            bad["minPlayerTargetLevel"] = 0;

            var store = DriftTierStore.Parse(new List<(string, string)>
            {
                ("testtier.json", DriftTierTestData.GoodJson),
                ("broken.json", bad.ToJsonString()),
                ("alpha.json", good2.ToJsonString()),
            });

            CollectionAssert.AreEqual(new[] { "alpha", "testtier" }, store.Tiers.Select(t => t.Id).ToArray());
            Assert.AreEqual(1, store.Diagnostics.Count);
            StringAssert.Contains(store.Diagnostics[0], "broken.json");
            Assert.IsNotNull(store.Get("TESTTIER"), "lookup ignores case");
            Assert.IsNull(store.Get("broken"));
        }

        [TestMethod]
        public void Load_ReadsAFolder()
        {
            var dir = Path.Combine(Path.GetTempPath(), "drifttier-store-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);

            try
            {
                File.WriteAllText(Path.Combine(dir, "testtier.json"), DriftTierTestData.GoodJson);
                File.WriteAllText(Path.Combine(dir, "notes.txt"), "ignored");

                var store = DriftTierStore.Load(dir);

                Assert.AreEqual(1, store.Tiers.Count, string.Join("; ", store.Diagnostics));
                Assert.AreEqual(dir, store.Folder);
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [TestMethod]
        public void Load_MissingFolder_IsADiagnostic_NotAThrow()
        {
            var store = DriftTierStore.Load(Path.Combine(Path.GetTempPath(), "drifttier-missing-" + Guid.NewGuid().ToString("N")));

            Assert.AreEqual(0, store.Tiers.Count);
            Assert.AreEqual(1, store.Diagnostics.Count);
        }

        [TestMethod]
        public void ShippedSummoningFile_LoadsEnabled()
        {
            var json = PooledLootSourceText.ReadRaw("Content/drift-tiers/summoning.json");
            var tier = DriftTierStore.ParseFile("summoning.json", json, out var d);

            Assert.IsNotNull(tier, d);
            Assert.IsTrue(tier.Enabled, "WP7 assigned every wcid and enabled summoning");
            Assert.AreEqual(39387u, tier.TurnIn.NpcWcid, "the retail reward Captain Tulmada");
            CollectionAssert.AreEqual(new uint[] { 1008755, 1008756, 1008757 }, tier.TurnIn.TomeWcids.ToArray(), "the three Drifted Summoning Rituals");
            Assert.AreEqual("SummoningTthuunReady", tier.RetailLock.EventName);
            Assert.AreEqual("SummoningTthuunStarted", tier.RetailLock.RestartUnlessEvent, "a retail run in progress keeps Ready off at End");
            Assert.AreEqual(250, tier.MinPlayerTargetLevel);
            Assert.AreEqual(3, tier.SummonerSites.Count);
            Assert.IsTrue(tier.SummonerSites.All(s => s.TtlSeconds == 900 && s.RearmSeconds == 300), "Q8: 15 min boss despawn, 5 min re-arm");
            Assert.AreEqual("DriftTier_summoning_RewardOwed", tier.Stamps.RewardOwed);
            Assert.AreEqual("DriftTier_summoning_Pending", tier.Stamps.Pending);
        }
    }
}
