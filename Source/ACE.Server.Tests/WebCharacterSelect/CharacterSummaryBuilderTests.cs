using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;

using ACE.Entity;
using ACE.Server.Entity;
using ACE.Server.WebCharacterSelect;
using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.WebCharacterSelect
{
    [TestClass]
    public class CharacterSummaryBuilderTests
    {
        internal const double Now = 1795000000;

        internal static readonly OfflineBonusSettings BonusOn = new OfflineBonusSettings(true, 1.0, 86400);

        /// <summary>
        /// The golden sample, byte for byte. Docs/WebClient/character-summaries-v1.md carries the same text (pinned by
        /// <see cref="Doc_CarriesTheGoldenSampleVerbatim"/>), and the web client copies it as its parser fixture.
        /// </summary>
        internal const string GoldenJson =
            "{\"v\":1,\"enabled\":true,\"characters\":[" +
            "{\"guid\":1342177281,\"name\":\"Aerin Vale\",\"level\":126,\"heritage\":1,\"gender\":1,\"template\":\"Swordsman\",\"town\":\"Holtburg\",\"indoors\":false,\"last_played_unix\":1794996400," +
            "\"offline_bonus\":{\"enabled\":true,\"multiplier\":1,\"seconds\":4600,\"disabled\":false}," +
            "\"look\":{\"setup\":33554433,\"motion\":150994945,\"palette\":67108990," +
            "\"sub_palettes\":[{\"id\":67113524,\"offset\":0,\"length\":24},{\"id\":67131000,\"offset\":24,\"length\":8}]," +
            "\"texture_changes\":[{\"part\":0,\"old\":83886371,\"new\":83887190}]," +
            "\"anim_parts\":[{\"part\":16,\"model\":16779964}]}}," +
            "{\"guid\":1342177282,\"name\":\"Tal'mor\",\"level\":12,\"heritage\":2,\"gender\":2,\"template\":null,\"town\":null,\"indoors\":true,\"last_played_unix\":null," +
            "\"offline_bonus\":{\"enabled\":true,\"multiplier\":1,\"seconds\":0,\"disabled\":false},\"look\":null}" +
            "]}";

        internal static Position Outdoor() => new Position(0xA9B40001, new Vector3(10, 10, 0), Quaternion.Identity);

        internal static Position Indoor() => new Position(0x01D90108, new Vector3(10, 10, 0), Quaternion.Identity);

        internal static IReadOnlyList<WorldEventTown> Towns()
        {
            var here = Outdoor().ToGlobal();
            return new[]
            {
                new WorldEventTown("Holtburg", here.X + 5, here.Y + 5),
                new WorldEventTown("Far Town", here.X + 5000, here.Y + 5000),
            };
        }

        internal static List<CharacterSummaryFacts> GoldenFacts() => new List<CharacterSummaryFacts>
        {
            new CharacterSummaryFacts
            {
                Guid = 0x50000001, Name = "Aerin Vale", Level = 126, Heritage = 1, Gender = 1, Template = "Swordsman",
                Location = Outdoor(), LogoffTimestamp = Now - 3600, OfflineBonusRemaining = 1000,
                LookSnapshot = WebLookSnapshotTests.GoldenSnapshot,
            },
            new CharacterSummaryFacts
            {
                Guid = 0x50000002, Name = "Tal'mor", Level = 12, Heritage = 2, Gender = 2, Template = "",
                Location = Indoor(), LogoffTimestamp = null, OfflineBonusRemaining = 0, LookSnapshot = null,
            },
        };

        [TestMethod]
        public void Build_MatchesTheGoldenSample()
        {
            Assert.AreEqual(GoldenJson, CharacterSummaryBuilder.Build(GoldenFacts(), Now, BonusOn, Towns()));
        }

        [TestMethod]
        public void GoldenSample_IsValidJson_WithTheContractShape()
        {
            using var doc = JsonDocument.Parse(GoldenJson);
            var root = doc.RootElement;

            Assert.AreEqual(1, root.GetProperty("v").GetInt32());
            Assert.IsTrue(root.GetProperty("enabled").GetBoolean());

            var first = root.GetProperty("characters")[0];
            foreach (var key in new[] { "guid", "name", "level", "heritage", "gender", "template", "town", "indoors", "last_played_unix", "offline_bonus", "look" })
                Assert.IsTrue(first.TryGetProperty(key, out _), $"character key {key}");

            var look = first.GetProperty("look");
            foreach (var key in new[] { "setup", "motion", "palette", "sub_palettes", "texture_changes", "anim_parts" })
                Assert.IsTrue(look.TryGetProperty(key, out _), $"look key {key}");
        }

        [TestMethod]
        public void Doc_CarriesTheGoldenSampleVerbatim()
        {
            var doc = ThreadDungeons.PooledLootSourceText.ReadRaw("Docs/WebClient/character-summaries-v1.md");
            StringAssert.Contains(doc, GoldenJson);
            StringAssert.Contains(doc, CharacterSummaryBuilder.DisabledJson);
        }

        [TestMethod]
        public void DisabledJson_IsTheContractLiteral()
        {
            Assert.AreEqual("{\"v\":1,\"enabled\":false,\"characters\":[]}", CharacterSummaryBuilder.DisabledJson);
        }

        [TestMethod]
        public void Build_EmptyAndNullCharacterLists()
        {
            Assert.AreEqual("{\"v\":1,\"enabled\":true,\"characters\":[]}", CharacterSummaryBuilder.Build(new List<CharacterSummaryFacts>(), Now, BonusOn, Towns()));
            Assert.AreEqual("{\"v\":1,\"enabled\":true,\"characters\":[]}", CharacterSummaryBuilder.Build(null, Now, BonusOn, null));
        }

        [TestMethod]
        public void Town_IsNullOutdoorsWhenNoTownsAreLoaded_AndIndoorsIsFalse()
        {
            var json = CharacterSummaryBuilder.Build(new[] { GoldenFacts()[0] }, Now, BonusOn, new WorldEventTown[0]);
            StringAssert.Contains(json, "\"town\":null,\"indoors\":false");
        }

        [TestMethod]
        public void Town_PicksTheNearest()
        {
            var here = Outdoor().ToGlobal();
            var towns = new[] { new WorldEventTown("Far Town", here.X + 5000, here.Y), new WorldEventTown("Yaraq", here.X - 30, here.Y) };
            StringAssert.Contains(CharacterSummaryBuilder.Build(new[] { GoldenFacts()[0] }, Now, BonusOn, towns), "\"town\":\"Yaraq\"");
        }

        [TestMethod]
        public void UnparseableSnapshot_SendsLookNull()
        {
            var facts = GoldenFacts()[0];
            var broken = new CharacterSummaryFacts { Guid = facts.Guid, Name = facts.Name, LookSnapshot = "v1|garbage" };
            StringAssert.Contains(CharacterSummaryBuilder.Build(new[] { broken }, Now, BonusOn, Towns()), "\"look\":null");
        }

        [TestMethod]
        public void OfflineBonusDisabled_IsEmittedInsideTheOfflineBonusObject_WithANotDisabledControl()
        {
            var g = GoldenFacts()[0];
            CharacterSummaryFacts With(bool disabled) => new CharacterSummaryFacts
            {
                Guid = g.Guid, Name = g.Name, Location = g.Location, LogoffTimestamp = g.LogoffTimestamp,
                OfflineBonusRemaining = g.OfflineBonusRemaining, OfflineBonusDisabled = disabled,
            };

            StringAssert.Contains(CharacterSummaryBuilder.Build(new[] { With(true) }, Now, BonusOn, Towns()), "\"offline_bonus\":{\"enabled\":true,\"multiplier\":1,\"seconds\":4600,\"disabled\":true}");
            StringAssert.Contains(CharacterSummaryBuilder.Build(new[] { With(false) }, Now, BonusOn, Towns()), "\"offline_bonus\":{\"enabled\":true,\"multiplier\":1,\"seconds\":4600,\"disabled\":false}");
        }

        [TestMethod]
        public void NonFiniteMultiplier_IsSentAsZeroRatherThanThrowing()
        {
            var json = CharacterSummaryBuilder.Build(GoldenFacts(), Now, new OfflineBonusSettings(true, double.NaN, 86400), Towns());
            StringAssert.Contains(json, "\"multiplier\":0,");
        }

        // ---- offline bonus projection ---------------------------------------------------------------

        private static CharacterSummaryFacts Bank(double stored, double? logoff, bool online = false) =>
            new CharacterSummaryFacts { Guid = 1, Name = "x", OfflineBonusRemaining = stored, LogoffTimestamp = logoff, IsOnline = online };

        [TestMethod]
        public void Bonus_OfflineGapAccruesOneForOne()
        {
            Assert.AreEqual(4600, CharacterSummaryBuilder.ProjectOfflineBonusSeconds(Bank(1000, Now - 3600), Now, BonusOn));
        }

        [TestMethod]
        public void Bonus_AccrualStopsAtTheCap()
        {
            Assert.AreEqual(86400, CharacterSummaryBuilder.ProjectOfflineBonusSeconds(Bank(86000, Now - 3600), Now, BonusOn));
        }

        [TestMethod]
        public void Bonus_OverCapBankFromTheAvatarBlessingIsKept_NotClampedDown()
        {
            // OfflineBonus.Accrue returns an at-or-over-cap bank unchanged; a Math.Min(bank + gap, cap) re-implementation gives 86400.
            Assert.AreEqual(90000, CharacterSummaryBuilder.ProjectOfflineBonusSeconds(Bank(90000, Now - 3600), Now, BonusOn));
        }

        [TestMethod]
        public void Bonus_FuturePkLogoffAccruesNothing_AndLastPlayedIsClampedToNow()
        {
            var pk = Bank(1000, Now + 20);
            Assert.AreEqual(1000, CharacterSummaryBuilder.ProjectOfflineBonusSeconds(pk, Now, BonusOn));
            Assert.AreEqual((long)Now, CharacterSummaryBuilder.LastPlayedUnix(pk, Now));
        }

        [TestMethod]
        public void Bonus_NoLogoffEverRecordedAccruesNothing()
        {
            Assert.AreEqual(0, CharacterSummaryBuilder.ProjectOfflineBonusSeconds(Bank(0, null), Now, BonusOn));
            Assert.AreEqual(0, CharacterSummaryBuilder.ProjectOfflineBonusSeconds(Bank(0, 0), Now, BonusOn));
            Assert.IsNull(CharacterSummaryBuilder.LastPlayedUnix(Bank(0, null), Now));
        }

        [TestMethod]
        public void Bonus_DisabledReportsTheStoredBankUnprojected()
        {
            var off = new OfflineBonusSettings(false, 1.0, 86400);
            Assert.AreEqual(1000, CharacterSummaryBuilder.ProjectOfflineBonusSeconds(Bank(1000, Now - 3600), Now, off));
            StringAssert.Contains(CharacterSummaryBuilder.Build(new[] { Bank(1000, Now - 3600) }, Now, off, null), "\"offline_bonus\":{\"enabled\":false,\"multiplier\":1,\"seconds\":1000,\"disabled\":false}");
        }

        [TestMethod]
        public void Bonus_OnlineCharacterReportsTheLiveBank_AndLastPlayedNow()
        {
            var live = Bank(500, Now - 100000, online: true);
            Assert.AreEqual(500, CharacterSummaryBuilder.ProjectOfflineBonusSeconds(live, Now, BonusOn));
            Assert.AreEqual((long)Now, CharacterSummaryBuilder.LastPlayedUnix(live, Now));
        }

        [TestMethod]
        public void Bonus_FractionalSecondsFloor()
        {
            Assert.AreEqual(1001, CharacterSummaryBuilder.ProjectOfflineBonusSeconds(Bank(1000.9, Now - 0.5), Now, BonusOn));
        }
    }
}
