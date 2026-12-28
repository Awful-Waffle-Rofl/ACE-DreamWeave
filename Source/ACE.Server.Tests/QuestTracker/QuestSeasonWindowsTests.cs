using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Step 3 of the seasonal gate: window resolution from the stopgap generator's PropertyInts (over real Weenie objects), the label and phase, and the golden
    /// phrase strings that Docs/WebClient/quest-tracker-v5.md and the dw-web tests share.
    /// </summary>
    [TestClass]
    public class QuestSeasonWindowsTests
    {
        // The real prod values of generator 80018 (holiday), 80069 (fall), 87093 (spring) and 80222 (new year), read from ace_world_prod on 2026-12-09
        // (weenie_properties_int types 143 and 144; type 142 is 1 on all four).
        internal const int HolidayStart = 1796360460, HolidayEnd = 1798865940;   // 2026-12-04T05:01Z .. 2027-01-02T04:59Z
        internal const int FallStart = 1790830860, FallEnd = 1793595540;         // 2026-10-01T05:01Z .. 2026-11-02T04:59Z
        internal const int SpringStart = 1775019660, SpringEnd = 1777697940;     // 2026-04-01T05:01Z .. 2026-05-02T04:59Z
        internal const int NewYearStart = 1798761600, NewYearEnd = 1801562340;   // 2027-01-01T00:00Z .. 2027-02-02T09:59Z

        private static Weenie Generator(int type, int start, int end)
            => new Weenie
            {
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.GeneratorTimeType] = type,
                    [PropertyInt.GeneratorStartTime] = start,
                    [PropertyInt.GeneratorEndTime] = end,
                },
            };

        private static QuestGuide Seasonal(string id, int? generator)
            => Guide(id, new[] { Step("a", Stamp(id + "A")) }, season: new QuestGuideSeason(id + "Event", generator));

        private static (QuestSeasonWindows Windows, List<string> Warnings) Resolve(Dictionary<uint, Weenie> weenies, params QuestGuide[] guides)
        {
            var warnings = new List<string>();
            var w = QuestSeasonWindows.Resolve(guides, wcid => weenies.TryGetValue(wcid, out var x) ? x : null, warnings.Add);
            return (w, warnings);
        }

        // ---- Resolve over real Weenie objects ----------------------------------------------------------------------------

        [TestMethod]
        public void ARealTimeGenerator_WithAnOrderedWindow_IsAccepted_WithExactlyItsUnixValues()
        {
            var (w, warnings) = Resolve(new() { [80018] = Generator(1, HolidayStart, HolidayEnd) }, Seasonal("Holly", 80018));

            Assert.AreEqual(new SeasonWindow((uint)HolidayStart, (uint)HolidayEnd), w.Get("Holly"));
            Assert.AreEqual(0, warnings.Count);
        }

        [TestMethod]
        public void AnyOtherGeneratorTimeType_IsRefused_WithOneWarning_AndNoWindow()
        {
            foreach (var type in new[] { 0, 2, 3, 4, 5 })
            {
                var (w, warnings) = Resolve(new() { [80018] = Generator(type, HolidayStart, HolidayEnd) }, Seasonal("Holly", 80018));

                Assert.IsNull(w.Get("Holly"), $"type {type}");
                Assert.AreEqual(1, warnings.Count);
                StringAssert.Contains(warnings[0], $"GeneratorTimeType {type}");
            }
        }

        [TestMethod]
        public void AWindowThatIsNotStartBeforeEnd_OrNotPositive_IsRefused()
        {
            foreach (var (start, end) in new[] { (HolidayEnd, HolidayStart), (HolidayStart, HolidayStart), (0, HolidayEnd), (-5, HolidayEnd), (0, 0) })
            {
                var (w, warnings) = Resolve(new() { [80018] = Generator(1, start, end) }, Seasonal("Holly", 80018));

                Assert.IsNull(w.Get("Holly"), $"{start}..{end}");
                Assert.AreEqual(1, warnings.Count);
                StringAssert.Contains(warnings[0], "0 < start < end");
            }
        }

        [TestMethod]
        public void AMissingWeenie_AThrowingLookup_AndAMissingProperty_EachWarnOnce()
        {
            var (missing, w1) = Resolve(new(), Seasonal("Holly", 80018));
            Assert.IsNull(missing.Get("Holly"));
            StringAssert.Contains(w1.Single(), "is not a weenie");

            var warnings = new List<string>();
            var thrown = QuestSeasonWindows.Resolve(new[] { Seasonal("Holly", 80018) }, _ => throw new InvalidOperationException("db down"), warnings.Add);
            Assert.IsNull(thrown.Get("Holly"));
            StringAssert.Contains(warnings.Single(), "could not be read");

            var (bare, w3) = Resolve(new() { [80018] = new Weenie() }, Seasonal("Holly", 80018));
            Assert.IsNull(bare.Get("Holly"), "a weenie with no properties at all");
            Assert.AreEqual(1, w3.Count);
        }

        [TestMethod]
        public void AGuideWithNoWindowGenerator_IsSkippedSilently_AndAnAllYearGuideToo()
        {
            var (w, warnings) = Resolve(new(), Seasonal("NoDates", null), Guide("Plain", new[] { Step("a", Stamp("PlainA")) }));

            Assert.AreEqual(0, w.Count);
            Assert.IsNull(w.Get("NoDates"));
            Assert.AreEqual(0, warnings.Count);
        }

        [TestMethod]
        public void SeveralGuides_EachGetTheirOwnGeneratorsWindow()
        {
            var weenies = new Dictionary<uint, Weenie>
            {
                [80018] = Generator(1, HolidayStart, HolidayEnd),
                [80069] = Generator(1, FallStart, FallEnd),
                [87093] = Generator(3, SpringStart, SpringEnd),
            };

            var (w, warnings) = Resolve(weenies, Seasonal("Holly", 80018), Seasonal("Fall", 80069), Seasonal("Spring", 87093));

            Assert.AreEqual(new SeasonWindow((uint)HolidayStart, (uint)HolidayEnd), w.Get("Holly"));
            Assert.AreEqual(new SeasonWindow((uint)FallStart, (uint)FallEnd), w.Get("Fall"));
            Assert.IsNull(w.Get("Spring"), "its generator is not RealTime");
            Assert.AreEqual(1, warnings.Count);
        }

        [TestMethod]
        public void For_ResolvesOncePerCatalogInstance_AndTheSnapshotCarriesTheSameWindows()
        {
            var calls = 0;
            var catalog = Catalog(Seasonal("Holly", 80018));

            Weenie Lookup(uint wcid)
            {
                calls++;
                return Generator(1, HolidayStart, HolidayEnd);
            }

            var first = QuestSeasonWindows.For(catalog, Lookup);
            var again = QuestSeasonWindows.For(catalog, _ => throw new InvalidOperationException("a second resolution"));

            Assert.AreSame(first, again);
            Assert.AreEqual(1, calls);
            Assert.AreEqual(new SeasonWindow((uint)HolidayStart, (uint)HolidayEnd), QuestSeason.WindowOf(catalog, catalog.Get("Holly"), HolidayStart), "what the chat lines read");

            var snap = QuestTrackerCatalog.Build(catalog, UnknownQuestRewardSource.Instance, _ => throw new InvalidOperationException("the snapshot reuses the catalog's windows"), HolidayStart);
            Assert.AreSame(first, snap.Windows);

            // A reload swaps the catalog instance, so the next ask reads the (re-stamped) generator again.
            var reloaded = Catalog(Seasonal("Holly", 80018));
            var restamped = QuestSeasonWindows.For(reloaded, _ => Generator(1, FallStart, FallEnd));
            Assert.AreEqual(new SeasonWindow((uint)FallStart, (uint)FallEnd), restamped.Get("Holly"));
        }

        [TestMethod]
        public void ValidUntil_IsTheEarliestEndStillToCome_AndPassesOverAnEndedWindow()
        {
            // Two yearly windows ending at different times, and one of over a year that ended long ago and never comes back.
            var longStart = (int)new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            var longEnd = (int)new DateTimeOffset(2021, 6, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            var (w, warnings) = Resolve(
                new() { [87093] = Generator(1, SpringStart, SpringEnd), [80069] = Generator(1, FallStart, FallEnd), [1] = Generator(1, longStart, longEnd) },
                Seasonal("Spring", 87093), Seasonal("Fall", 80069), Seasonal("Long", 1));

            Assert.AreEqual(0, warnings.Count);
            Assert.AreEqual((long)SpringEnd, w.ValidUntil(SpringStart), "the earliest end to come, not the latest and not the one long past");
            Assert.AreEqual((long)SpringEnd, w.ValidUntil(SpringEnd), "a window still holds at its own end");
            Assert.AreEqual((long)FallEnd, w.ValidUntil(SpringEnd + 1), "spring has moved to next year, so fall ends next");
        }

        // ---- the label ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Label_GoldenStrings_FromTheRealGeneratorValues()
        {
            Assert.AreEqual("Dec 4 - Jan 1", QuestSeason.Label(new SeasonWindow((uint)HolidayStart, (uint)HolidayEnd)));
            Assert.AreEqual("Oct 1 - Nov 1", QuestSeason.Label(new SeasonWindow((uint)FallStart, (uint)FallEnd)));
            Assert.AreEqual("Apr 1 - May 1", QuestSeason.Label(new SeasonWindow((uint)SpringStart, (uint)SpringEnd)));
            Assert.AreEqual("Dec 31 - Feb 2", QuestSeason.Label(new SeasonWindow((uint)NewYearStart, (uint)NewYearEnd)), "00:00Z is the evening before, at UTC-5");
        }

        [TestMethod]
        public void DateLabel_IsFixedUtcMinus5_AndInvariantCulture_WhateverTheHostCulture()
        {
            var saved = CultureInfo.CurrentCulture;

            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
                Assert.AreEqual("Dec 4", QuestSeason.DateLabel(HolidayStart), "invariant month name, not the host's");

                // The day boundary: 04:59:59Z is still the previous Eastern day, 05:00:00Z is the next.
                var boundary = new DateTimeOffset(2026, 12, 4, 5, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
                Assert.AreEqual("Dec 3", QuestSeason.DateLabel(boundary - 1));
                Assert.AreEqual("Dec 4", QuestSeason.DateLabel(boundary));
            }
            finally
            {
                CultureInfo.CurrentCulture = saved;
            }
        }

        // ---- the phase ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Phase_BeforeInsideAfter_AndTheInclusiveEnds_AndNoWindow()
        {
            SeasonWindow? w = new SeasonWindow((uint)HolidayStart, (uint)HolidayEnd);

            Assert.AreEqual(SeasonPhase.Upcoming, QuestSeason.Phase(HolidayStart - 1, w));
            Assert.AreEqual(SeasonPhase.Open, QuestSeason.Phase(HolidayStart, w));
            Assert.AreEqual(SeasonPhase.Open, QuestSeason.Phase(1_797_000_000, w));
            Assert.AreEqual(SeasonPhase.Open, QuestSeason.Phase(HolidayEnd, w), "the generator's own check ends the window after 144, not at it");
            Assert.AreEqual(SeasonPhase.Ended, QuestSeason.Phase(HolidayEnd + 1, w));
            Assert.AreEqual(SeasonPhase.None, QuestSeason.Phase(HolidayStart, null));
        }

        // ---- the phrase table: the golden strings the v5 doc and dw-web pin -------------------------------------------------

        private static readonly SeasonWindow Holiday = new((uint)HolidayStart, (uint)HolidayEnd);
        private static readonly SeasonWindow Fall = new((uint)FallStart, (uint)FallEnd);

        [TestMethod]
        public void RowText_Goldens()
        {
            // Out of season (event Off): the phase picks the phrase.
            Assert.AreEqual("Out of season - returns Dec 4", QuestSeason.RowText(false, SeasonPhase.Upcoming, Holiday));
            Assert.AreEqual("Out of season - event not running", QuestSeason.RowText(false, SeasonPhase.Open, Holiday));
            Assert.AreEqual("Out of season - not scheduled", QuestSeason.RowText(false, SeasonPhase.Ended, Fall));
            Assert.AreEqual("Out of season - not scheduled", QuestSeason.RowText(false, SeasonPhase.None, null));

            // In season (event On).
            Assert.AreEqual("Seasonal until Jan 1", QuestSeason.RowText(true, SeasonPhase.Open, Holiday));
            Assert.AreEqual("Seasonal", QuestSeason.RowText(true, SeasonPhase.None, null), "no window");
            Assert.AreEqual("Seasonal", QuestSeason.RowText(true, SeasonPhase.Ended, Fall), "an admin started it past its window: no end date to quote");
            Assert.AreEqual("Seasonal", QuestSeason.RowText(true, SeasonPhase.Upcoming, Holiday), "an admin started it before its window");
        }

        [TestMethod]
        public void TrackRefusal_And_LogState_Goldens()
        {
            Assert.AreEqual("Holly Jolly Helper is a seasonal quest and is out of season (Dec 4 - Jan 1).", QuestSeason.TrackRefusalText("Holly Jolly Helper", SeasonPhase.Upcoming, Holiday));
            Assert.AreEqual("Holly Jolly Helper is a seasonal quest and is out of season (event not running).", QuestSeason.TrackRefusalText("Holly Jolly Helper", SeasonPhase.Open, Holiday));
            Assert.AreEqual("Harvest Reaper is a seasonal quest and is out of season (not scheduled this year).", QuestSeason.TrackRefusalText("Harvest Reaper", SeasonPhase.Ended, Fall));
            Assert.AreEqual("Harvest Reaper is a seasonal quest and is out of season (not scheduled this year).", QuestSeason.TrackRefusalText("Harvest Reaper", SeasonPhase.None, null));

            Assert.AreEqual("out of season (Dec 4 - Jan 1)", QuestSeason.LogStateText(SeasonPhase.Upcoming, Holiday));
            Assert.AreEqual("out of season (event not running)", QuestSeason.LogStateText(SeasonPhase.Open, Holiday));
            Assert.AreEqual("out of season (not scheduled)", QuestSeason.LogStateText(SeasonPhase.Ended, Fall));
            Assert.AreEqual("out of season (not scheduled)", QuestSeason.LogStateText(SeasonPhase.None, null));
            Assert.AreEqual("Not open yet: out of season (Dec 4 - Jan 1).", QuestSeason.NotOpenNoteText(SeasonPhase.Upcoming, Holiday));
        }

        // ---- the chat lines read the resolved window (the production path: window from the catalog, now from the facts) ----

        [TestMethod]
        public void TheTrackRefusalAndLogLine_NameTheResolvedWindow_ByThePhaseAtTheCharactersNow()
        {
            var guide = Guide("Holly", new[] { Step("a", Stamp("HollyA")) }, title: "Holly Jolly Helper", levelMin: 1, season: new QuestGuideSeason("HollyEvent", 80018));
            var catalog = Catalog(guide);
            QuestSeasonWindows.For(catalog, _ => Generator(1, HolidayStart, HolidayEnd));

            string Track(long now, bool on)
            {
                var f = new FakeTrackerFacts { Level = 10, NowUnix = now };

                if (on)
                    f.EventOn("HollyEvent");

                return QuestSeason.TrackRefusal(guide, catalog, f);
            }

            Assert.AreEqual("Holly Jolly Helper is a seasonal quest and is out of season (Dec 4 - Jan 1).", Track(HolidayStart - 86400, false), "Upcoming");
            Assert.AreEqual("Holly Jolly Helper is a seasonal quest and is out of season (event not running).", Track(HolidayStart + 86400, false), "Open but the event is Off");
            Assert.AreEqual("Holly Jolly Helper is a seasonal quest and is out of season (Dec 4 - Jan 1).", Track(HolidayEnd + 86400, false), "over: next year's window is Upcoming");
            Assert.IsNull(Track(HolidayStart + 86400, true), "the event is On: open");

            var nothing = new FakeTrackerFacts { Level = 10, NowUnix = HolidayStart + 86400 };
            Assert.AreEqual("out of season (event not running)", QuestSeason.LogState(guide, catalog, nothing, started: false, complete: false));
            Assert.IsNull(QuestSeason.LogState(guide, catalog, nothing, started: true, complete: false), "in progress");
        }

        [TestMethod]
        public void AfterAWindowEnds_TheSameCatalogQuotesNextYearsDates_WithNoReload()
        {
            var guide = Guide("Spring", new[] { Step("a", Stamp("SpringA")) }, title: "Spring Fling", levelMin: 1, season: new QuestGuideSeason("SpringEvent", 87093));
            var catalog = Catalog(guide);
            QuestSeasonWindows.For(catalog, _ => Generator(1, SpringStart, SpringEnd));

            var before = QuestSeason.WindowOf(catalog, guide, SpringEnd);
            var after = QuestSeason.WindowOf(catalog, guide, SpringEnd + 1);
            var nextStart = new DateTimeOffset(2027, 4, 1, 5, 1, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            var nextEnd = new DateTimeOffset(2027, 5, 2, 4, 59, 0, TimeSpan.Zero).ToUnixTimeSeconds();

            Assert.AreEqual(new SeasonWindow((uint)SpringStart, (uint)SpringEnd), before);
            Assert.AreEqual(new SeasonWindow((uint)nextStart, (uint)nextEnd), after);
            Assert.AreEqual("Out of season - returns Apr 1", QuestSeason.RowText(false, QuestSeason.Phase(SpringEnd + 1, after), after));

            var f = new FakeTrackerFacts { Level = 10, NowUnix = SpringEnd + 1 };
            Assert.AreEqual("Spring Fling is a seasonal quest and is out of season (Apr 1 - May 1).", QuestSeason.TrackRefusal(guide, catalog, f));
            Assert.AreEqual("out of season (Apr 1 - May 1)", QuestSeason.LogState(guide, catalog, f, started: false, complete: false));
            Assert.AreEqual("Not open yet: out of season (Apr 1 - May 1).", QuestSeason.NextNote(guide, catalog, f, started: false, complete: false));
        }

        [TestMethod]
        public void AWindowOfAYearOrLonger_StillReadsEnded()
        {
            var guide = Guide("Long", new[] { Step("a", Stamp("LongA")) }, title: "Long Haul", levelMin: 1, season: new QuestGuideSeason("LongEvent", 1));
            var catalog = Catalog(guide);
            var end = SpringStart + 400 * 86400;
            QuestSeasonWindows.For(catalog, _ => Generator(1, SpringStart, end));

            var f = new FakeTrackerFacts { Level = 10, NowUnix = end + 1 };
            Assert.AreEqual("Long Haul is a seasonal quest and is out of season (not scheduled this year).", QuestSeason.TrackRefusal(guide, catalog, f));
        }
    }
}
