using System.Text.Json.Nodes;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>A known-good enabled tier file, as a mutable JSON tree, so each store test breaks exactly one field.</summary>
    internal static class DriftTierTestData
    {
        public const string GoodJson = @"{
  ""version"": 1,
  ""id"": ""testtier"",
  ""displayName"": ""Test Tier"",
  ""enabled"": true,
  ""minPlayerTargetLevel"": 250,
  ""turnIn"": {
    ""npcWcid"": 39387,
    ""tomeWcids"": [ 1008755, 1008756, 1008757 ],
    ""texts"": { ""accepted"": ""Accepted."", ""missingTomes"": ""Bring all three."", ""busy"": ""Not now."" },
    ""maxArmedSeconds"": 600
  },
  ""retailLock"": { ""eventName"": ""SummoningTthuunReady"" },
  ""summonerSites"": [
    { ""siteId"": ""a"", ""position"": { ""cell"": 13305008, ""x"": 1, ""y"": 2, ""z"": 3 },
      ""bossWcid"": 1008759, ""bossLevel"": 400, ""addWcid"": 1008762, ""addCount"": 2, ""addLevel"": 400,
      ""tetherRadius"": 30, ""ttlSeconds"": 900, ""rearmSeconds"": 300 }
  ],
  ""defense"": {
    ""knightWcid"": 1008758,
    ""portals"": [ { ""wcid"": 1008765, ""bearingDegrees"": 60, ""distance"": 50 }, { ""wcid"": 1008766, ""bearingDegrees"": 180, ""distance"": 50 } ],
    ""waves"": [ { ""perPortal"": 4, ""levelMin"": 350, ""levelMax"": 380, ""wcidPool"": [ 38412, 40472 ], ""seekerShare"": 0.34 } ],
    ""finale"": { ""bossWcids"": [ 39348 ], ""escortWcidPool"": [ 38412 ] }
  },
  ""announcements"": { ""start"": ""{player} started {tier}."", ""endSuccess"": ""Won."", ""endFail"": ""Lost."" },
  ""stamps"": { ""rewardOwed"": ""DriftTier_testtier_RewardOwed"", ""pending"": ""DriftTier_testtier_Pending"" }
}";

        public static JsonObject Good() => JsonNode.Parse(GoodJson).AsObject();
    }
}
