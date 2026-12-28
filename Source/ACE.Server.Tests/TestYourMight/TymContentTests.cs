using System;
using System.IO;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.TestYourMight;

namespace ACE.Server.Tests.TestYourMight
{
    [TestClass]
    public class TymContentTests
    {
        private const string TuningRelativePath = "Content/events/test-your-might/tuning.json";

        private static string FindInRepo(string relativePath)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }
            return null;
        }

        [TestMethod]
        public void ShippedTuning_ParsesAndMatchesDefaults()
        {
            var path = FindInRepo(TuningRelativePath);
            Assert.IsNotNull(path, $"Could not find {TuningRelativePath} by walking up from {AppContext.BaseDirectory}.");

            var t = TymTuning.Parse(File.ReadAllText(path), out var errors);

            Assert.IsNotNull(t);
            Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
            Assert.AreEqual(2.0, t.Reward.FirstMultiplier);
            Assert.AreEqual(1.0, t.Reward.SecondMultiplier);
            Assert.AreEqual(6, t.Jump.MaxRounds);
            Assert.AreEqual(60.0, t.Jump.RoundSeconds);
            Assert.AreEqual(180.0, t.Speed.CapSeconds);
            Assert.AreEqual(300.0, t.Defense.CapSeconds);
            Assert.AreEqual(60.0, t.Power.DurationSeconds);
            Assert.AreEqual(5.0, t.Power.FinalReadGraceSeconds);
            Assert.AreEqual(1008950u, t.Power.Wcid);

            // The file claims every value equals the C# default: pin that for the fields the brief lists beyond the spot checks.
            var d = TymTuning.Defaults;
            Assert.AreEqual(d.CentreOffset, t.CentreOffset);
            Assert.AreEqual(d.Power.EntrySeconds, t.Power.EntrySeconds);
            Assert.AreEqual(d.Defense.FormSeconds, t.Defense.FormSeconds);
            Assert.AreEqual(d.Defense.RespawnRingOffset, t.Defense.RespawnRingOffset);
            Assert.AreEqual(d.Defense.RespawnProbeWcid, t.Defense.RespawnProbeWcid);
            Assert.AreEqual(d.Defense.Radius, t.Defense.Radius);
            Assert.AreEqual(d.Defense.RadiusPerContestant, t.Defense.RadiusPerContestant);
            Assert.AreEqual(d.Defense.MaxRadius, t.Defense.MaxRadius);
            Assert.AreEqual(d.Power.Scale, t.Power.Scale);
            Assert.AreEqual(d.Jump.SummitPanelWcid, t.Jump.SummitPanelWcid);
            Assert.AreEqual(d.Jump.PadWcid, t.Jump.PadWcid);
            Assert.AreEqual(d.Jump.PlatformHalf, t.Jump.PlatformHalf);
            Assert.AreEqual(d.Jump.GapStepPerRound, t.Jump.GapStepPerRound);
            Assert.AreEqual(d.Jump.RiseStepPerRound, t.Jump.RiseStepPerRound);
            Assert.AreEqual(d.Jump.PadScaleStepPerRound, t.Jump.PadScaleStepPerRound);
            Assert.AreEqual(d.Jump.PadScaleMin, t.Jump.PadScaleMin);
            Assert.AreEqual(d.Jump.SummitMargin, t.Jump.SummitMargin);
            Assert.AreEqual(d.Jump.GroundFallBelow, t.Jump.GroundFallBelow);
            Assert.AreEqual(d.Speed.MarkerWcid, t.Speed.MarkerWcid);
            Assert.AreEqual(d.Speed.WispWcid, t.Speed.WispWcid);
            Assert.AreEqual(d.Speed.MinSpacing, t.Speed.MinSpacing);
            Assert.AreEqual(14.0, t.Speed.MinSpacing, "the shipped file asks for 14 m between circles");
            Assert.AreEqual(d.Speed.HighlightSeconds, t.Speed.HighlightSeconds);
            Assert.AreEqual(d.Speed.HighlightEffect, t.Speed.HighlightEffect);
            Assert.AreEqual(d.Defense.RampRate, t.Defense.RampRate);
            Assert.AreEqual(d.Defense.RatingPerTier, t.Defense.RatingPerTier);
            CollectionAssert.AreEqual(d.Defense.EnemyWcids, t.Defense.EnemyWcids);
            CollectionAssert.AreEqual(d.CountdownMarks, t.CountdownMarks);
        }
    }
}
