using System;
using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.TestYourMight;

namespace ACE.Server.Tests.TestYourMight
{
    [TestClass]
    public class TymTuningTests
    {
        [TestMethod]
        public void EmptyObject_IsDefaults()
        {
            var t = TymTuning.Parse("{}", out var errors);

            Assert.IsNotNull(t);
            Assert.AreEqual(0, errors.Count);
            Assert.AreEqual(30.0, t.CountdownSeconds);
            CollectionAssert.AreEqual(new[] { 30, 10, 5 }, t.CountdownMarks);
            Assert.AreEqual(2, t.MinContestants);
            Assert.AreEqual(2.0, t.Reward.FirstMultiplier);
            Assert.AreEqual(1.0, t.Reward.SecondMultiplier);
            Assert.AreEqual("standard", t.Reward.Profile);
            Assert.AreEqual(1008950u, t.Power.Wcid);
            Assert.AreEqual(4.0, t.Power.Scale);
            Assert.AreEqual(60.0, t.Power.DurationSeconds);
            Assert.AreEqual(5.0, t.Power.FinalReadGraceSeconds);
            Assert.AreEqual(6, t.Jump.MaxRounds);
            Assert.AreEqual(60.0, t.Jump.RoundSeconds);
            Assert.AreEqual(1007961u, t.Jump.PadWcid);
            Assert.AreEqual(180.0, t.Speed.CapSeconds);
            Assert.AreEqual(8, t.Speed.Circles);
            Assert.AreEqual(300.0, t.Defense.CapSeconds);
            CollectionAssert.AreEqual(new uint[] { 1000307, 1000308 }, t.Defense.EnemyWcids);
            Assert.AreEqual(1.4, t.Defense.RampRate);
            Assert.AreEqual(10.0, t.Defense.EnterSeconds);
            Assert.AreEqual(12.0, t.CentreOffset);
            Assert.AreEqual(10.0, t.Power.EntrySeconds);
            Assert.AreEqual(10.0, t.Defense.FormSeconds);
            Assert.AreEqual(8.0, t.Defense.RespawnRingOffset);
            Assert.AreEqual(224u, t.Defense.RespawnProbeWcid);
            Assert.AreEqual(8.0, t.Defense.Radius);
            Assert.AreEqual(1.0, t.Defense.RadiusPerContestant);
            Assert.AreEqual(14.0, t.Defense.MaxRadius);
        }

        [TestMethod]
        public void AbsurdGrowthValues_AreRejectedAtParse_AndTheCeilingItselfIsAllowed()
        {
            foreach (var (key, ceiling, fallback) in new[] { ("maxRadius", 40.0, 14.0), ("radiusPerContestant", 10.0, 1.0) })
            {
                var t = TymTuning.Parse("{ \"defense\": { \"" + key + "\": " + (ceiling + 1) + " } }", out var errors);
                Assert.AreEqual(1, errors.Count, key);
                StringAssert.Contains(errors[0], "defense." + key);
                StringAssert.Contains(errors[0], "<= " + ceiling);
                Assert.AreEqual(fallback, key == "maxRadius" ? t.Defense.MaxRadius : t.Defense.RadiusPerContestant, key + " keeps the default");

                TymTuning.Parse("{ \"defense\": { \"" + key + "\": " + ceiling + " } }", out errors);
                Assert.AreEqual(0, errors.Count, key + " at the ceiling");

                TymTuning.Parse("{ \"defense\": { \"" + key + "\": 1e18 } }", out errors);
                Assert.AreEqual(1, errors.Count, key + " 1e18");
            }
        }

        [TestMethod]
        public void MaxRadiusBelowRadius_IsATuningError_AndKeepsPreviousOrDefault()
        {
            // No previous: reported, and the field takes the default (14), not the bad value.
            var t = TymTuning.Parse("{ \"defense\": { \"radius\": 8, \"maxRadius\": 5 } }", out var errors);
            Assert.AreEqual(1, errors.Count);
            StringAssert.Contains(errors[0], "defense.maxRadius");
            Assert.AreEqual(14.0, t.Defense.MaxRadius);

            // With a previous tuning: the previous value is kept, the same as for any other bad field.
            var previous = TymTuning.Parse("{ \"defense\": { \"maxRadius\": 12 } }", out _);
            var kept = TymTuning.Parse("{ \"defense\": { \"maxRadius\": 5 } }", previous, out errors);
            Assert.AreEqual(1, errors.Count);
            StringAssert.Contains(errors[0], "defense.maxRadius");
            Assert.AreEqual(12.0, kept.Defense.MaxRadius);

            // Raising the radius past the default maxRadius without raising maxRadius is the same mistake.
            TymTuning.Parse("{ \"defense\": { \"radius\": 20 } }", out errors);
            Assert.AreEqual(1, errors.Count);

            // Equal is fine (no growth), and so is above.
            TymTuning.Parse("{ \"defense\": { \"radius\": 8, \"maxRadius\": 8 } }", out errors);
            Assert.AreEqual(0, errors.Count);
            TymTuning.Parse("{ \"defense\": { \"radius\": 20, \"maxRadius\": 30 } }", out errors);
            Assert.AreEqual(0, errors.Count);
        }

        [TestMethod]
        public void DefenseCircleGrowth_ParsesBothKeys_AndRejectsBadValues_KeepingPrevious()
        {
            var parsed = TymTuning.Parse(AllNonDefaultJson, out var errors);
            Assert.AreEqual(0, errors.Count);
            Assert.AreEqual(0.75, parsed.Defense.RadiusPerContestant, "the parsed key reaches the field");
            Assert.AreEqual(12.5, parsed.Defense.MaxRadius);

            // maxRadius must be > 0; radiusPerContestant may be 0 (no growth) but not negative.
            foreach (var bad in new[] { "0", "-3", "\"x\"" })
            {
                var r = TymTuning.Parse("{ \"defense\": { \"maxRadius\": " + bad + " } }", parsed, out var e);
                Assert.AreEqual(1, e.Count, "maxRadius = " + bad);
                StringAssert.Contains(e[0], "defense.maxRadius");
                Assert.AreEqual(12.5, r.Defense.MaxRadius, "maxRadius = " + bad + " keeps the previous value");
            }

            foreach (var bad in new[] { "-0.5", "\"x\"" })
            {
                var r = TymTuning.Parse("{ \"defense\": { \"radiusPerContestant\": " + bad + " } }", parsed, out var e);
                Assert.AreEqual(1, e.Count, "radiusPerContestant = " + bad);
                StringAssert.Contains(e[0], "defense.radiusPerContestant");
                Assert.AreEqual(0.75, r.Defense.RadiusPerContestant, "radiusPerContestant = " + bad + " keeps the previous value");
            }

            var zero = TymTuning.Parse("{ \"defense\": { \"radiusPerContestant\": 0 } }", out var zeroErrors);
            Assert.AreEqual(0, zeroErrors.Count, "0 turns growth off");
            Assert.AreEqual(0.0, zero.Defense.RadiusPerContestant);
        }

        [TestMethod]
        public void FixWaveKeys_ParseAndRejectNonPositive_KeepingPrevious()
        {
            var parsed = TymTuning.Parse(AllNonDefaultJson, out var errors);
            Assert.AreEqual(0, errors.Count);
            Assert.AreEqual(14.0, parsed.CentreOffset, "the parsed key reaches the field");
            Assert.AreEqual(8.0, parsed.Power.EntrySeconds);
            Assert.AreEqual(9.0, parsed.Defense.FormSeconds);
            Assert.AreEqual(9.5, parsed.Defense.RespawnRingOffset);
            Assert.AreEqual(2000008u, parsed.Defense.RespawnProbeWcid);

            foreach (var (json, path, read, previous) in new (string, string, Func<TymTuning, double>, double)[]
            {
                ("{ \"centreOffset\": {0} }", "centreOffset", t => t.CentreOffset, 14.0),
                ("{ \"power\": { \"entrySeconds\": {0} } }", "power.entrySeconds", t => t.Power.EntrySeconds, 8.0),
                ("{ \"defense\": { \"formSeconds\": {0} } }", "defense.formSeconds", t => t.Defense.FormSeconds, 9.0),
                ("{ \"defense\": { \"respawnRingOffset\": {0} } }", "defense.respawnRingOffset", t => t.Defense.RespawnRingOffset, 9.5),
                ("{ \"defense\": { \"respawnProbeWcid\": {0} } }", "defense.respawnProbeWcid", t => t.Defense.RespawnProbeWcid, 2000008.0),
            })
                foreach (var bad in new[] { "0", "-3", "\"x\"" })
                {
                    var r = TymTuning.Parse(json.Replace("{0}", bad), parsed, out var e);
                    Assert.AreEqual(1, e.Count, path + " = " + bad);
                    StringAssert.Contains(e[0], path);
                    Assert.AreEqual(previous, read(r), path + " = " + bad + " keeps the previous value");
                }
        }

        [TestMethod]
        public void RespawnRingOffset_MustClearTheEnemyTether_AndZoneExtraRadius_MustCoverTheGroundProbeHeight()
        {
            var previous = TymTuning.Parse("{ \"defense\": { \"respawnRingOffset\": 9 }, \"zoneExtraRadius\": 15 }", out var none);
            Assert.AreEqual(0, none.Count);

            // The tether reaches radius + 2, so an offset of 2 or less puts a respawn among the enemies.
            foreach (var bad in new[] { "2", "1.5", "0.1" })
            {
                var t = TymTuning.Parse("{ \"defense\": { \"respawnRingOffset\": " + bad + " } }", previous, out var errors);
                Assert.AreEqual(1, errors.Count, "respawnRingOffset " + bad);
                StringAssert.Contains(errors[0], "defense.respawnRingOffset");
                Assert.AreEqual(9.0, t.Defense.RespawnRingOffset, "respawnRingOffset " + bad + " keeps the previous value");
            }

            Assert.AreEqual(2.5, TymTuning.Parse("{ \"defense\": { \"respawnRingOffset\": 2.5 } }", out var ok1).Defense.RespawnRingOffset);
            Assert.AreEqual(0, ok1.Count);

            // The zone is a band of zoneExtraRadius around the anchor; the ground probes accept ground up to ScatterMaxDropZ away in height.
            foreach (var bad in new[] { "9.9", "5", "0" })
            {
                var t = TymTuning.Parse("{ \"zoneExtraRadius\": " + bad + " }", previous, out var errors);
                Assert.AreEqual(1, errors.Count, "zoneExtraRadius " + bad);
                StringAssert.Contains(errors[0], "zoneExtraRadius");
                Assert.AreEqual(15.0, t.ZoneExtraRadius, "zoneExtraRadius " + bad + " keeps the previous value");
            }

            Assert.AreEqual(ACE.Server.ThreadDungeons.ThreadDungeonSpawner.ScatterMaxDropZ, (float)TymTuning.Parse("{ \"zoneExtraRadius\": 10 }", out var ok2).ZoneExtraRadius, "the limit itself is allowed");
            Assert.AreEqual(0, ok2.Count);
        }

        [TestMethod]
        public void DefenseEnterSeconds_ZeroOrNegative_IsRejected_AndKeepsPrevious()
        {
            var previous = TymTuning.Parse("{ \"defense\": { \"enterSeconds\": 6 } }", out _);

            foreach (var bad in new[] { "0", "-3" })
            {
                var t = TymTuning.Parse("{ \"defense\": { \"enterSeconds\": " + bad + " } }", previous, out var errors);

                Assert.IsNotNull(t);
                Assert.AreEqual(1, errors.Count, bad);
                Assert.AreEqual(6.0, t.Defense.EnterSeconds, bad);
            }
        }

        [TestMethod]
        public void PartialOverride_KeepsOtherDefaults()
        {
            var t = TymTuning.Parse("{ \"countdownSeconds\": 12, \"jump\": { \"maxRounds\": 3 }, \"reward\": { \"firstMultiplier\": 1.5 } }", out var errors);

            Assert.IsNotNull(t);
            Assert.AreEqual(0, errors.Count);
            Assert.AreEqual(12.0, t.CountdownSeconds);
            Assert.AreEqual(3, t.Jump.MaxRounds);
            Assert.AreEqual(60.0, t.Jump.RoundSeconds);
            Assert.AreEqual(1.5, t.Reward.FirstMultiplier);
            Assert.AreEqual(1.0, t.Reward.SecondMultiplier);
            Assert.AreEqual(300.0, t.Defense.CapSeconds);
        }

        [TestMethod]
        public void MaxRoundsSeven_IsErrorAndKeepsPrevious()
        {
            var previous = TymTuning.Parse("{ \"jump\": { \"maxRounds\": 3 } }", out _);
            var t = TymTuning.Parse("{ \"jump\": { \"maxRounds\": 7, \"roundSeconds\": 45 } }", previous, out var errors);

            Assert.IsNotNull(t);
            Assert.AreEqual(1, errors.Count);
            StringAssert.Contains(errors[0], "maxRounds");
            Assert.AreEqual(3, t.Jump.MaxRounds);
            Assert.AreEqual(45.0, t.Jump.RoundSeconds);
        }

        [TestMethod]
        public void Parse_LeavesDefaultsUnchanged()
        {
            TymTuning.Parse("{ \"countdownSeconds\": 12, \"jump\": { \"maxRounds\": 3 }, \"countdownMarks\": [1] }", out _);

            Assert.AreEqual(30.0, TymTuning.Defaults.CountdownSeconds);
            Assert.AreEqual(6, TymTuning.Defaults.Jump.MaxRounds);
            CollectionAssert.AreEqual(new[] { 30, 10, 5 }, TymTuning.Defaults.CountdownMarks);
        }

        [TestMethod]
        public void Current_IsNeverTheSharedDefaultsInstance()
        {
            var saved = TymTuning.Current;

            try
            {
                TymTuning.SetCurrentForTest(null);
                Assert.AreNotSame(TymTuning.Defaults, TymTuning.Current);
                Assert.AreEqual(30.0, TymTuning.Current.CountdownSeconds);
            }
            finally
            {
                TymTuning.SetCurrentForTest(saved);
            }
        }

        [TestMethod]
        public void Multiplier2Point5_IsError()
        {
            var t = TymTuning.Parse("{ \"reward\": { \"firstMultiplier\": 2.5 } }", out var errors);

            Assert.IsNotNull(t);
            Assert.AreEqual(1, errors.Count);
            Assert.AreEqual(2.0, t.Reward.FirstMultiplier);
        }

        [TestMethod]
        public void NonPositiveSeconds_IsError()
        {
            var t = TymTuning.Parse("{ \"countdownSeconds\": 0, \"speed\": { \"capSeconds\": -5 } }", out var errors);

            Assert.AreEqual(2, errors.Count);
            Assert.AreEqual(30.0, t.CountdownSeconds);
            Assert.AreEqual(180.0, t.Speed.CapSeconds);
        }

        [TestMethod]
        public void PowerFinalReadGrace_MustBePositive()
        {
            var t = TymTuning.Parse("{ \"power\": { \"finalReadGraceSeconds\": 0 } }", out var errors);

            Assert.AreEqual(1, errors.Count);
            StringAssert.Contains(errors[0], "power.finalReadGraceSeconds");
            Assert.AreEqual(5.0, t.Power.FinalReadGraceSeconds);
        }

        [TestMethod]
        public void SpeedKeys_ParseDefaultsAndRejectBadValues()
        {
            var d = TymTuning.Parse("{}", out var none);
            Assert.AreEqual(0, none.Count);
            Assert.AreEqual(10.0, d.Speed.TeleportResetMetres);
            Assert.AreEqual(10.0, d.Speed.MarkerEntrySeconds);

            var t = TymTuning.Parse(AllNonDefaultJson, out var errors);
            Assert.AreEqual(0, errors.Count);
            Assert.AreEqual(12.0, t.Speed.TeleportResetMetres, "the parsed key reaches the field");
            Assert.AreEqual(7.0, t.Speed.MarkerEntrySeconds);

            foreach (var key in new[] { "teleportResetMetres", "markerEntrySeconds" })
                foreach (var bad in new[] { "0", "-3", "\"x\"" })
                {
                    var r = TymTuning.Parse("{ \"speed\": { \"" + key + "\": " + bad + " } }", out var e);
                    Assert.AreEqual(1, e.Count, key + " = " + bad);
                    Assert.AreEqual(10.0, r.Speed.TeleportResetMetres, key + " = " + bad + " keeps the default");
                    Assert.AreEqual(10.0, r.Speed.MarkerEntrySeconds, key + " = " + bad + " keeps the default");
                }
        }

        [TestMethod]
        public void SpeedHighlight_DefaultsParseAndRejectBadValues()
        {
            var d = TymTuning.Parse("{}", out _);
            Assert.AreEqual(14.0, d.Speed.MinSpacing, "circles are 14 m apart by default");
            Assert.AreEqual(3.0, d.Speed.HighlightSeconds);
            Assert.AreEqual("SkillUpGreen", d.Speed.HighlightEffect);

            var t = TymTuning.Parse(AllNonDefaultJson, out var errors);
            Assert.AreEqual(0, errors.Count);
            Assert.AreEqual(4.5, t.Speed.HighlightSeconds);
            Assert.AreEqual("ShieldUpBlue", t.Speed.HighlightEffect);

            var off = TymTuning.Parse("{ \"speed\": { \"highlightSeconds\": 0 } }", out var offErrors);
            Assert.AreEqual(0, offErrors.Count, "0 is allowed: it turns the highlight off");
            Assert.AreEqual(0.0, off.Speed.HighlightSeconds);

            foreach (var bad in new[] { "-1", "\"x\"" })
            {
                var r = TymTuning.Parse("{ \"speed\": { \"highlightSeconds\": " + bad + " } }", out var e);
                Assert.AreEqual(1, e.Count, bad);
                Assert.AreEqual(3.0, r.Speed.HighlightSeconds, bad + " keeps the default");
            }

            foreach (var bad in new[] { "\"NotAScript\"", "\"\"", "12", "\"99999\"" })
            {
                var r = TymTuning.Parse("{ \"speed\": { \"highlightEffect\": " + bad + " } }", out var e);
                Assert.AreEqual(1, e.Count, bad);
                Assert.AreEqual("SkillUpGreen", r.Speed.HighlightEffect, bad + " keeps the default");
            }

            var none = TymTuning.Parse("{ \"speed\": { \"highlightEffect\": \"none\" } }", out var noneErrors);
            Assert.AreEqual(0, noneErrors.Count, "none is accepted");
            Assert.AreEqual("none", none.Speed.HighlightEffect);
        }

        [TestMethod]
        public void WispsPerCircle_MoreThanTheRingSamples_IsRejected()
        {
            var ok = TymTuning.Parse("{ \"speed\": { \"wispsPerCircle\": 8 } }", out var okErrors);
            Assert.AreEqual(0, okErrors.Count);
            Assert.AreEqual(8, ok.Speed.WispsPerCircle);

            var t = TymTuning.Parse("{ \"speed\": { \"wispsPerCircle\": 9 } }", out var errors);
            Assert.AreEqual(1, errors.Count);
            Assert.AreEqual(6, t.Speed.WispsPerCircle, "keeps the default");
        }

        [TestMethod]
        public void MalformedJson_ReturnsNullWithError()
        {
            var t = TymTuning.Parse("{ not json", out var errors);

            Assert.IsNull(t);
            Assert.AreEqual(1, errors.Count);
        }

        [TestMethod]
        public void JumpPlatformHalf_WithNoRoomForTheNextCourse_IsAnErrorAndKeepsTheDefault()
        {
            // The pre-change shipped file said 3.0: valid on its own, but a 6 m summit leaves a 1.5 m box for round 2's course.
            var t = TymTuning.Parse("{ \"jump\": { \"platformHalf\": 3.0 } }", out var errors);

            Assert.AreEqual(1, errors.Count, string.Join("; ", errors));
            StringAssert.StartsWith(errors[0], "jump.platformHalf");
            Assert.AreEqual(8.0, t.Jump.PlatformHalf, "the refused value keeps the default");

            // The margin is part of it: 8 less 4 leaves 4 m, under the 5 m the planning needs.
            t = TymTuning.Parse("{ \"jump\": { \"summitMargin\": 4 } }", out errors);
            Assert.AreEqual(1, errors.Count, string.Join("; ", errors));
            Assert.AreEqual(8.0, t.Jump.PlatformHalf);
            Assert.AreEqual(1.5, t.Jump.SummitMargin, "still short with the default half side, so the margin falls back too");

            // Both given: a larger half side makes a larger margin fine.
            TymTuning.Parse("{ \"jump\": { \"platformHalf\": 12, \"summitMargin\": 4 } }", out errors);
            Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
        }

        [TestMethod]
        public void JumpPlatformHalf_AtExactlyTheMinimumRoom_IsAccepted_JustUnderIsNot()
        {
            Assert.AreEqual(5.0, TymTuning.JumpTuning.MinCourseRoom);
            var t = TymTuning.Parse("{ \"jump\": { \"platformHalf\": 6.5 } }", out var errors);
            Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
            Assert.AreEqual(6.5, t.Jump.PlatformHalf);

            TymTuning.Parse("{ \"jump\": { \"platformHalf\": 6.49 } }", out errors);
            Assert.AreEqual(1, errors.Count);
        }

        private const string AllNonDefaultJson = @"{
  ""countdownSeconds"": 11, ""countdownMarks"": [7, 3], ""minContestants"": 3, ""zoneExtraRadius"": 12, ""adminRadius"": 40,
  ""zoneExpirySeconds"": 800, ""leaveGraceSeconds"": 9, ""tickSeconds"": 0.25, ""centreOffset"": 14,
  ""reward"": { ""profile"": ""alt"", ""firstMultiplier"": 1.5, ""secondMultiplier"": 0.5 },
  ""power"": { ""wcid"": 2000001, ""scale"": 3.5, ""durationSeconds"": 55, ""finalReadGraceSeconds"": 7, ""entrySeconds"": 8 },
  ""jump"": { ""summitPanelWcid"": 2000002, ""padWcid"": 2000003, ""roundSeconds"": 80, ""maxRounds"": 4, ""platformHalf"": 9.5,
              ""platformGap"": 0.9, ""roundFormSeconds"": 7, ""layoutAttempts"": 12, ""gapStepPerRound"": 0.4, ""riseStepPerRound"": 0.2,
              ""padScaleStepPerRound"": 0.05, ""padScaleMin"": 0.5, ""summitMargin"": 2.5, ""groundFallBelow"": 3.5 },
  ""speed"": { ""markerWcid"": 2000004, ""wispWcid"": 2000005, ""circles"": 7, ""passRadius"": 2.4, ""wispsPerCircle"": 5,
               ""circleRadius"": 1.9, ""minSpacing"": 5.5, ""maxSlopeDeltaZ"": 0.5, ""capSeconds"": 170,
               ""teleportResetMetres"": 12, ""markerEntrySeconds"": 7, ""highlightSeconds"": 4.5, ""highlightEffect"": ""ShieldUpBlue"" },
  ""defense"": { ""radius"": 7.5, ""radiusPerContestant"": 0.75, ""maxRadius"": 12.5, ""outsideGraceSeconds"": 1.5, ""enterSeconds"": 6, ""formSeconds"": 9, ""respawnRingOffset"": 9.5, ""respawnProbeWcid"": 2000008, ""capSeconds"": 290, ""wispWcid"": 2000006, ""enemyWcids"": [2000007],
                 ""baseEnemies"": 3, ""enemiesPerContestant"": 2, ""maxEnemies"": 11, ""intervalSeconds"": 9, ""rampRate"": 1.3,
                 ""ratingPerTier"": 7 }
}";

        private static void Flatten(object o, string prefix, Dictionary<string, string> into)
        {
            foreach (var f in o.GetType().GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                var v = f.GetValue(o);
                var path = prefix + f.Name;

                if (v is System.Array arr)
                    into[path] = string.Join(",", System.Linq.Enumerable.Cast<object>(arr));
                else if (v != null && v.GetType().Namespace == typeof(TymTuning).Namespace && !v.GetType().IsPrimitive && !(v is string))
                    Flatten(v, path + ".", into);
                else
                    into[path] = System.Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        private static string BreakEveryLeaf(string json)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(json).AsObject();

            foreach (var kv in new List<KeyValuePair<string, System.Text.Json.Nodes.JsonNode>>(node))
            {
                if (kv.Value is System.Text.Json.Nodes.JsonObject section)
                    foreach (var inner in new List<string>(System.Linq.Enumerable.Select(section, p => p.Key)))
                        section[inner] = section[inner] is System.Text.Json.Nodes.JsonValue jv && jv.TryGetValue<string>(out _) ? (System.Text.Json.Nodes.JsonNode)5 : "bad";
                else
                    node[kv.Key] = "bad";
            }

            return node.ToJsonString();
        }

        [TestMethod]
        public void EveryKeyInvalid_EveryFieldKeepsPreviousValue_NotDefault()
        {
            var previous = TymTuning.Parse(AllNonDefaultJson, out var prevErrors);
            Assert.AreEqual(0, prevErrors.Count);

            var prevMap = new Dictionary<string, string>();
            var defMap = new Dictionary<string, string>();
            Flatten(previous, "", prevMap);
            Flatten(TymTuning.Defaults, "", defMap);

            foreach (var kv in prevMap)
                Assert.AreNotEqual(defMap[kv.Key], kv.Value, "previous value must differ from the default for " + kv.Key);

            var t = TymTuning.Parse(BreakEveryLeaf(AllNonDefaultJson), previous, out var errors);
            Assert.IsNotNull(t);

            var map = new Dictionary<string, string>();
            Flatten(t, "", map);

            foreach (var kv in prevMap)
                Assert.AreEqual(kv.Value, map[kv.Key], "field " + kv.Key + " did not keep its previous value");

            Assert.AreEqual(prevMap.Count, errors.Count, "every field should have produced exactly one error");
        }

        private static void WithFolder(System.Action<string> body)
        {
            var saved = TymTuning.Current;
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tym-tuning-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);

            try
            {
                TymTuning.SetCurrentForTest(null);
                body(dir);
            }
            finally
            {
                TymTuning.SetCurrentForTest(saved);
                System.IO.Directory.Delete(dir, true);
            }
        }

        private static void Write(string dir, string text) => System.IO.File.WriteAllText(System.IO.Path.Combine(dir, TymTuning.FileName), text);

        [TestMethod]
        public void ReloadFrom_NullFolder_KeepsPrevious()
        {
            WithFolder(dir =>
            {
                Write(dir, "{ \"countdownSeconds\": 12 }");
                TymTuning.ReloadFrom(dir, out _);
                var errs = TymTuning.ReloadFrom(null, out var errors);

                Assert.AreEqual(1, errs);
                Assert.AreEqual(1, errors.Count);
                Assert.AreEqual(12.0, TymTuning.Current.CountdownSeconds);
            });
        }

        [TestMethod]
        public void ReloadFrom_MissingFile_KeepsPrevious()
        {
            WithFolder(dir =>
            {
                Write(dir, "{ \"countdownSeconds\": 12 }");
                TymTuning.ReloadFrom(dir, out _);
                System.IO.File.Delete(System.IO.Path.Combine(dir, TymTuning.FileName));
                var errs = TymTuning.ReloadFrom(dir, out _);

                Assert.AreEqual(1, errs);
                Assert.AreEqual(12.0, TymTuning.Current.CountdownSeconds);
            });
        }

        [TestMethod]
        public void ReloadFrom_InvalidJson_KeepsPrevious()
        {
            WithFolder(dir =>
            {
                Write(dir, "{ \"countdownSeconds\": 12 }");
                TymTuning.ReloadFrom(dir, out _);
                Write(dir, "{ not json");
                var errs = TymTuning.ReloadFrom(dir, out _);

                Assert.AreEqual(1, errs);
                Assert.AreEqual(12.0, TymTuning.Current.CountdownSeconds);
            });
        }

        [TestMethod]
        public void ReloadFrom_ValidPartial_Swaps()
        {
            WithFolder(dir =>
            {
                var before = TymTuning.Current;
                Write(dir, "{ \"countdownSeconds\": 12 }");
                var errs = TymTuning.ReloadFrom(dir, out _);

                Assert.AreEqual(0, errs);
                Assert.AreNotSame(before, TymTuning.Current);
                Assert.AreEqual(12.0, TymTuning.Current.CountdownSeconds);
                Assert.AreEqual(60.0, TymTuning.Current.Jump.RoundSeconds);
            });
        }

        [TestMethod]
        public void ReloadFrom_DeletedKey_ReturnsToDefault()
        {
            WithFolder(dir =>
            {
                Write(dir, "{ \"countdownSeconds\": 12 }");
                TymTuning.ReloadFrom(dir, out _);
                Write(dir, "{}");
                TymTuning.ReloadFrom(dir, out _);

                Assert.AreEqual(30.0, TymTuning.Current.CountdownSeconds);
            });
        }

        [TestMethod]
        public void ReloadFrom_BadValue_KeepsPreviousNotDefault()
        {
            WithFolder(dir =>
            {
                Write(dir, "{ \"countdownSeconds\": 12, \"jump\": { \"maxRounds\": 3 } }");
                TymTuning.ReloadFrom(dir, out _);
                Write(dir, "{ \"countdownSeconds\": 0, \"jump\": { \"maxRounds\": 7 }, \"speed\": { \"capSeconds\": 99 } }");
                var errs = TymTuning.ReloadFrom(dir, out _);

                Assert.AreEqual(2, errs);
                Assert.AreEqual(12.0, TymTuning.Current.CountdownSeconds);
                Assert.AreEqual(3, TymTuning.Current.Jump.MaxRounds);
                Assert.AreEqual(99.0, TymTuning.Current.Speed.CapSeconds);
            });
        }
    }
}
