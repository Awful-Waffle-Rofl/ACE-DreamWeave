using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.Tests.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>A step with no authored pin and no npc is pinned at the first map coordinate pair in its text.</summary>
    [TestClass]
    public class QuestMapCoordinateTests
    {
        private static readonly string Degree = ((char)0xB0).ToString();

        private static QuestGuideStep TextStep(string text, int? npc = null, QuestLocation pin = null)
            => new("s", text, new ManualCondition(), npc, pin, Array.Empty<QuestLocation>(), false);

        private static QuestPinPlanner Planner(Func<double, double, float?> z = null)
            => new(new QuestPinResolver(() => Fx.Graph(), new RouteCache(), () => false), Fx.IsDungeon, null, z ?? ((x, y) => 7f));

        private static QuestPinPlan Plan(QuestGuideStep step, QuestPinPlanner planner = null)
        {
            var g = Gd.Guide("G", new[] { step }, giver: new QuestGuideGiver(30991, "Some Giver"));
            return (planner ?? Planner()).Plan(g, g.Steps[0], Fx.Pos(Fx.OutCell(Fx.Holtburg)), null);
        }

        // ------------------------------------------------------------------ parser

        [TestMethod]
        [DataRow("Go north, then east, to Hagra's Holdfast (48.2N, 88.5W).", 48.2, -88.5)]
        [DataRow("Go to 48.2N 88.5W now", 48.2, -88.5)]
        [DataRow("Head to the camp (12.3S, 45.6E)", -12.3, 45.6)]
        [DataRow("Make for the Gear Knight dig site at 36.0S, 7.2E.", -36.0, 7.2)]
        [DataRow("Head for the Tusker Armory (0.0N, 89.4E); wait inside.", 0.0, 89.4)]
        [DataRow("Go to 5.9N, 69.0W and kill a man", 5.9, -69.0)]
        [DataRow("Go to 12.3S 45.6W", -12.3, -45.6)]
        [DataRow("Go to 7N, 9E", 7.0, 9.0)]
        [DataRow("Go to 12.3 S, 45.6 E", -12.3, 45.6)]
        public void Parse_AcceptsTheShippedForms(string text, double ns, double ew, bool ok = true)
        {
            Assert.AreEqual(ok, QuestMapCoordinates.TryParse(text, out var loc), text);

            if (!ok)
                return;

            Assert.AreEqual(ns, loc.NorthSouth, 1e-9, text);
            Assert.AreEqual(ew, loc.EastWest, 1e-9, text);
        }

        [TestMethod]
        public void Parse_AcceptsDegreeSigns()
        {
            Assert.IsTrue(QuestMapCoordinates.TryParse($"Go to (48.2{Degree}N, 88.5{Degree}W)", out var a));
            Assert.AreEqual(48.2, a.NorthSouth, 1e-9);
            Assert.AreEqual(-88.5, a.EastWest, 1e-9);

            Assert.IsTrue(QuestMapCoordinates.TryParse($"Go to 12.3 {Degree} S 45.6 {Degree} E", out var b));
            Assert.AreEqual(-12.3, b.NorthSouth, 1e-9);
            Assert.AreEqual(45.6, b.EastWest, 1e-9);
        }

        [TestMethod]
        public void Parse_TwoOrMorePairs_IsNoPin()
        {
            Assert.IsFalse(QuestMapCoordinates.TryParse("Mid: Mistress Halmera's Dig (8.6N, 58.6W). High: Mistress Gabille's Dig (8.5N, 88.9W).", out var loc));
            Assert.IsNull(loc);
            Assert.IsFalse(QuestMapCoordinates.TryParse("Go to 8.6N 58.6W, then 8.5N 88.9W, then 1.0S 2.0E", out _));
            Assert.IsNull(TextStep("Take the key (90.7N, 56.4W), then open the chest (96.3N, 60.0W).").EffectivePin);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("Speak with Hea Kassoka.")]
        [DataRow("Go north, then east.")]
        [DataRow("Head to 48.2N only")]
        [DataRow("Head to 88.5W, 48.2N")]
        [DataRow("Use markers 21 to 25 in the four wings.")]
        [DataRow("Kill 5 Ns and 3 Es")]
        [DataRow("Take 5 s east, then 4 w north")]
        [DataRow("version 1.2.3N, 4.5E")]
        [DataRow("48.2n, 88.5w")]
        public void Parse_RefusesTextWithoutAPair(string text)
        {
            Assert.IsFalse(QuestMapCoordinates.TryParse(text, out var loc), text);
            Assert.IsNull(loc);
            Assert.IsNull(QuestMapCoordinates.FromText(text));
        }

        [TestMethod]
        public void Display_IsTheMapForm()
        {
            Assert.AreEqual("48.2N, 88.5W", new MapLocation(48.2, -88.5, "").Display);
            Assert.AreEqual("12.3S, 45.6E", new MapLocation(-12.3, 45.6, "").Display);
        }

        // ------------------------------------------------------------------ conversion

        [TestMethod]
        public void Conversion_IsTheExistingMapPositionConversion()
        {
            foreach (var (ns, ew) in new[] { (48.2f, -88.5f), (-36.0f, 7.2f), (0.0f, 89.4f), (42.1f, 33.6f), (-101.0f, -101.0f), (101.0f, 101.0f) })
            {
                var expected = new Position(new Vector2(ew, ns));

                Assert.IsTrue(QuestMapCoordinates.TryPosition(new MapLocation(ns, ew, ""), 0x12345u, (x, y) => 3f, out var at), $"{ns},{ew}");
                Assert.AreEqual(expected.Cell, at.Cell, $"{ns},{ew}");
                Assert.AreEqual(expected.PositionX, at.PositionX, $"{ns},{ew}");
                Assert.AreEqual(expected.PositionY, at.PositionY, $"{ns},{ew}");
                Assert.AreEqual(3f, at.PositionZ, "Z comes from the terrain reader");
                Assert.AreEqual(0x12345u, at.Instance, "the position takes the instance it was asked for");
                Assert.IsTrue((at.Cell & 0xFFFF) < 0x100, "an outdoor cell");
            }
        }

        [TestMethod]
        public void Conversion_PutsHoltburgInHoltburgsLandblock()
        {
            // 42.1N, 33.6E is Holtburg on the map; the fixture (and the game) know its landblock as 0xA9B4.
            Assert.IsTrue(QuestMapCoordinates.TryPosition(new MapLocation(42.1, 33.6, ""), 0, null, out var at));
            Assert.AreEqual((ushort)0xA9B4, (ushort)(at.Cell >> 16));
            Assert.AreEqual(0f, at.PositionZ, "no terrain reader means Z 0");
        }

        [TestMethod]
        [DataRow(102.0, 5.0)]
        [DataRow(5.0, -102.0)]
        [DataRow(150.0, 5.0)]
        [DataRow(double.NaN, 5.0)]
        public void Conversion_RefusesAPairOffTheMap(double ns, double ew)
        {
            Assert.IsFalse(QuestMapCoordinates.TryPosition(new MapLocation(ns, ew, ""), 0, (x, y) => 1f, out var at));
            Assert.IsNull(at);
            Assert.IsFalse(QuestMapCoordinates.TryPosition(null, 0, null, out _));
        }

        // ------------------------------------------------------------------ precedence

        [TestMethod]
        public void EffectivePin_Precedence_AuthoredPin_ThenNpc_ThenTextCoordinates()
        {
            const string text = "Go to the vault (48.2N, 88.5W).";
            var authored = new AbsoluteLocation(Fx.InCell(Fx.A), 1, 2, 3, null);

            Assert.AreSame(authored, TextStep(text, npc: 5, pin: authored).EffectivePin, "an authored pin beats both");
            Assert.AreSame(authored, TextStep(text, pin: authored).EffectivePin);
            Assert.AreEqual(new ByWcidLocation(5), TextStep(text, npc: 5).EffectivePin, "an npc beats the text");

            var fromText = TextStep(text).EffectivePin;

            Assert.IsInstanceOfType(fromText, typeof(MapLocation));
            Assert.AreEqual(48.2, ((MapLocation)fromText).NorthSouth, 1e-9);
            Assert.IsNull(TextStep("Speak with someone.").EffectivePin, "no pin, no npc, no coordinates");
        }

        [TestMethod]
        public void DependsOnPlayerLandblock_IsFalseForACoordinatePin()
        {
            Assert.IsFalse(QuestPinPlanner.DependsOnPlayerLandblock(TextStep("Go to the vault (48.2N, 88.5W).")));
        }

        // ------------------------------------------------------------------ planner

        [TestMethod]
        public void Plan_AStepNamingCoordinates_PinsThereWithTheStepTextAsLabel()
        {
            var seen = new List<(double, double)>();
            var plan = Plan(TextStep("Go north, then east, to Hagra's Holdfast (48.2N, 88.5W)."), Planner((x, y) => { seen.Add((x, y)); return 7f; }));

            Assert.IsNotNull(plan.View, "a pin block is sent");
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Beam, plan.View.Mode);
            Assert.AreEqual(0x10BBu, plan.View.CellId >> 16, "48.2N, 88.5W is landblock 0x10BB");
            Assert.AreEqual(7f, plan.View.Z, "Z is the terrain reader's");
            Assert.AreEqual("Go north, then east, to Hagra's Holdfast (48.2N, 88.5W).", plan.View.Label);
            Assert.AreEqual(1, seen.Count, "the terrain is read once for the pin");
        }

        [TestMethod]
        public void Plan_ALabelThatLosesTheCoordinatesInTheCut_NamesThePin()
        {
            var plan = Plan(TextStep("Fight through the long and winding Viamontian Fortress tunnels to Camp Entemarre and skip the side rooms (62.7S, 82.5W)."));

            Assert.IsNotNull(plan.View);
            Assert.AreEqual("Pin: 62.7S, 82.5W", plan.View.Label);
        }

        [TestMethod]
        public void Plan_AnNpcStepKeepsItsNpcPin_NotTheCoordinates()
        {
            var placements = new FakePlacements();
            placements.Map[555] = new List<WcidPlacement> { new(Fx.OutCell(Fx.Holtburg), 3, 3, 3) };
            var planner = new QuestPinPlanner(new QuestPinResolver(() => Fx.Graph(), new RouteCache(), () => false), Fx.IsDungeon, placements, (x, y) => 7f);
            var plan = Plan(TextStep("Hand it to Tharin (74.0S, 92.3E).", npc: 555), planner);

            Assert.AreEqual((ushort)0xA9B4, (ushort)(plan.View.CellId >> 16), "the npc's placement, not the text's landblock");
            Assert.AreEqual(3f, plan.View.X);
        }

        private static QuestPinPlan PlanFor(QuestGuideStep step, Position player)
        {
            var g = Gd.Guide("G", new[] { step }, giver: new QuestGuideGiver(30991, "Some Giver"));
            return Planner().Plan(g, g.Steps[0], player, null);
        }

        [TestMethod]
        public void Plan_APlayerInRealm1_GetsThePinInRealm1_LikeAnAuthoredPinWithNoRealm()
        {
            var player = Fx.Pos(Fx.OutCell(Fx.Holtburg), realm: 1);
            var fromText = PlanFor(TextStep("Go to the vault (48.2N, 88.5W)."), player);

            Assert.IsTrue(QuestMapCoordinates.TryPosition(new MapLocation(48.2, -88.5, ""), player.Instance, (x, y) => 7f, out var at));

            var authored = PlanFor(TextStep("Go to the vault.", pin: new AbsoluteLocation(at.Cell, at.PositionX, at.PositionY, 7, null)), player);

            Assert.IsNotNull(fromText.View);
            Assert.AreEqual((ushort)1, fromText.View.RealmId, "the pin is in the player's own realm");
            Assert.AreEqual(authored.View.RealmId, fromText.View.RealmId);
            Assert.AreEqual(authored.View.Mode, fromText.View.Mode);
            Assert.AreEqual(authored.View.CellId, fromText.View.CellId);
        }

        [TestMethod]
        public void Plan_APlayerInAnEphemeralInstance_GetsTheSameAnswerAsAnAuthoredPinWithNoRealm()
        {
            // Inside a dungeon instance the target is not in the player's space, which is the path that handles an ephemeral instance.
            var player = Fx.Pos(Fx.InCell(Fx.A), instanceOverride: Position.InstanceIDFromVars(0, 5, true));
            var fromText = PlanFor(TextStep("Go to the vault (48.2N, 88.5W)."), player);

            Assert.IsTrue(QuestMapCoordinates.TryPosition(new MapLocation(48.2, -88.5, ""), player.Instance, (x, y) => 7f, out var at));

            var authored = PlanFor(TextStep("Go to the vault.", pin: new AbsoluteLocation(at.Cell, at.PositionX, at.PositionY, 7, null)), player);

            Assert.IsNotNull(fromText.View);
            Assert.AreEqual(authored.View.Mode, fromText.View.Mode);
            Assert.AreEqual(authored.View.Flags, fromText.View.Flags);
            Assert.AreEqual(authored.View.RealmId, fromText.View.RealmId);
            Assert.AreEqual(authored.Result.Reason, fromText.Result.Reason);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Unreachable, fromText.View.Mode, "a target outside the ephemeral instance is the X (design 4.4)");
        }

        [TestMethod]
        public void Plan_AnAuthoredPinWinsOverTheText()
        {
            var plan = Plan(TextStep("Go to (48.2N, 88.5W).", pin: new AbsoluteLocation(Fx.OutCell(Fx.Holtburg), 4, 5, 6, null)));

            Assert.AreEqual((ushort)0xA9B4, (ushort)(plan.View.CellId >> 16));
            Assert.AreEqual(4f, plan.View.X);
        }

        [TestMethod]
        public void Plan_APairOffTheMap_IsNoPin()
        {
            var plan = Plan(TextStep("Go to (150.0N, 88.5W)."));

            Assert.IsNull(plan.View);
            Assert.IsFalse(plan.Pending);
        }

        [TestMethod]
        public void Plan_TextWithoutCoordinates_IsStillNoPin()
        {
            Assert.IsNull(Plan(TextStep("Go north, then east.")).View);
        }

        // ------------------------------------------------------------------ timeout and keeping

        // Nested repetition on a run of a's followed by a non-match backtracks far past its timeout.
        private static readonly Regex TimesOut = new Regex(@"(a+)+$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(20));

        private static readonly string SlowText = "Go to (48.2N, 88.5W). " + new string('a', 64) + "!";

        [TestMethod]
        public void Parse_ATimeoutWhileEvaluating_IsReportedNotThrown()
        {
            Assert.IsFalse(QuestMapCoordinates.TryParse(SlowText, TimesOut, out var loc, out var timedOut));
            Assert.IsNull(loc);
            Assert.IsTrue(timedOut);
        }

        [TestMethod]
        public void EffectivePin_FromText_IsWorkedOutOnceAndKept()
        {
            var step = TextStep("Go to the vault (48.2N, 88.5W).");
            var first = step.EffectivePin;

            Assert.IsNotNull(first);
            Assert.AreSame(first, step.EffectivePin);
            Assert.AreSame(first, QuestMapCoordinates.ForStep(step, TimesOut), "a kept pin is not evaluated again");
        }

        [TestMethod]
        public void EffectivePin_ATextWithoutAPair_IsKeptToo()
        {
            var step = TextStep("version 1.2.3N 4E");
            var wouldMatch = new Regex(@"(\d)(N) (\d)(E)");

            Assert.IsNull(step.EffectivePin);
            Assert.IsNull(QuestMapCoordinates.ForStep(step, wouldMatch), "the first answer is kept");
        }

        [TestMethod]
        public void EffectivePin_AValueLostToATimeout_IsNotKept()
        {
            var step = TextStep(SlowText);

            Assert.IsNull(QuestMapCoordinates.ForStep(step, TimesOut));
            Assert.IsInstanceOfType(step.EffectivePin, typeof(MapLocation));
        }

        // ------------------------------------------------------------------ shipped guides

        private static string GuidesFolder()
        {
            return ShippedGuides.Folder();
        }

        // A deliberately loose detector, independent of the parser: any "number N|S" followed by "number E|W".
        private static readonly Regex Loose = new Regex(@"\d+(\.\d+)?\s*\S{0,2}\s*[NS]\b[^0-9]{0,4}\d+(\.\d+)?\s*\S{0,2}\s*[EW]\b", RegexOptions.CultureInvariant);

        [TestMethod]
        public void ShippedGuides_EveryStepNamingOnePairWithoutAPinOrNpc_GetsAPinThatConverts()
        {
            var c = QuestGuideCatalog.Load(GuidesFolder());
            var gained = 0;
            var ambiguous = 0;

            foreach (var g in c.Guides)
                foreach (var s in g.Steps.Where(s => s.Pin == null && s.Npc == null && Loose.IsMatch(s.Text)))
                {
                    if (Loose.Matches(s.Text).Count > 1)
                    {
                        Assert.IsNull(s.EffectivePin, $"{g.Id}/{s.Id}: names two or more places, so it gets no text pin: {s.Text}");
                        ambiguous++;
                        continue;
                    }

                    var pin = s.EffectivePin as MapLocation;

                    Assert.IsNotNull(pin, $"{g.Id}/{s.Id}: no coordinate pin from: {s.Text}");
                    Assert.IsTrue(QuestMapCoordinates.TryPosition(pin, 0, null, out _), $"{g.Id}/{s.Id}: {pin.Display} does not convert");
                    gained++;
                }

            Assert.AreEqual(317, gained, "shipped steps that gain a coordinate pin (+1 EasthamSewer sword, +1 EleonorasHeart heart, whose texts now say where to go; was 42 before the three Tusker/Eviscerator travel steps moved to relative hub pins, 39 after, then +25 from the batch 01 retail guides, then +42 from batch 02, then +30 from batch 03, then +65 from batch 04, then +44 from batch 05, then +25 from batch 06a and 06b, then +14 from batch 06c, then +32 from batch 07a and 07b, then +21 from batch 07c, then +1 from the seasonal batch, then -13 when the Facility Hub wrapped-guide batches pinned steps that already named a coordinate, then +1 when the Defeating the Curator of Torment guide pointed at the always-open Catacombs portal, then -1 when a chest step that already named a coordinate got a wcid pin, #2790, then -10 when ten steps got parts, which name the places instead)");
            Assert.AreEqual(3, ambiguous, "shipped steps that name two or more pairs (FacesOfTheMukkirMidHigh dig, FiunHealingMachine hook and orb)");
        }

        [TestMethod]
        public void ShippedGuides_EveryPartOfAStep_HasAPlace_AndATextPlaceConverts()
        {
            var c = QuestGuideCatalog.Load(GuidesFolder());
            var parts = 0;
            var fromText = 0;
            var without = new List<string>();

            foreach (var g in c.Guides)
                for (var i = 0; i < g.Steps.Count; i++)
                {
                    if (g.Steps[i].Parts == null)
                        continue;

                    foreach (var part in g.PartsGuide(i).Steps)
                    {
                        parts++;

                        if (part.EffectivePin == null)
                        {
                            without.Add($"{g.Id}/{g.Steps[i].Id}:{part.Id}");
                            continue;
                        }

                        if (part.Pin != null || part.Npc != null)
                            continue;

                        var pin = (MapLocation)part.EffectivePin;

                        Assert.IsTrue(QuestMapCoordinates.TryPosition(pin, 0, null, out _), $"{g.Id}/{g.Steps[i].Id}:{part.Id}: {pin.Display} does not convert");
                        fromText++;
                    }
                }

            Assert.IsTrue(parts > 0, "no shipped step has parts, so this test checks nothing");
            Assert.IsTrue(fromText > 0, "no shipped part gets its place from its text");
            // The Northern raiders roam the mountains north of Arwic, and the wiki names no coordinate.
            CollectionAssert.AreEqual(new[] { "QuiddityOrb/fragments:north" }, without, "a part without a place has no Directions button: give it a pin, an npc or one coordinate pair in its text");
        }

        [TestMethod]
        public void HeaBoneAndHideShirt_TheHoldfastStep_GetsAPinAtItsLandblock()
        {
            var c = QuestGuideCatalog.Load(GuidesFolder());
            var g = c.Get("HeaBoneAndHideShirt");

            Assert.IsNotNull(g, string.Join("\n", c.Diagnostics));

            var step = g.Steps.Single(s => s.Id == "travel");

            Assert.IsNull(step.Pin);
            Assert.IsNull(step.Npc);

            var plan = Planner().Plan(g, step, Fx.Pos(Fx.OutCell(Fx.Holtburg)), null);

            Assert.IsNotNull(plan.View, "the step now has a marker");
            Assert.AreEqual(0x10BBu, plan.View.CellId >> 16);
        }
    }
}
