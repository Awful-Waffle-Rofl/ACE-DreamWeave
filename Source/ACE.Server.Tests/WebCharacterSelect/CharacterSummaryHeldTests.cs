using System.Linq;
using System.Text.Json;

using ACE.Server.WebCharacterSelect;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.WebCharacterSelect
{
    [TestClass]
    public class CharacterSummaryHeldTests
    {
        private static string BuildFirst(string held, string look = WebLookSnapshotTests.GoldenSnapshot)
        {
            var facts = CharacterSummaryBuilderTests.GoldenFacts().Take(1).Select(f => new CharacterSummaryFacts
            {
                Guid = f.Guid, Name = f.Name, Level = f.Level, Heritage = f.Heritage, Gender = f.Gender, Template = f.Template,
                Location = f.Location, LogoffTimestamp = f.LogoffTimestamp, OfflineBonusRemaining = f.OfflineBonusRemaining,
                LookSnapshot = look, HeldSnapshot = held,
            }).ToList();

            return CharacterSummaryBuilder.Build(facts, CharacterSummaryBuilderTests.Now, CharacterSummaryBuilderTests.BonusOn, CharacterSummaryBuilderTests.Towns());
        }

        /// <summary>Expected strings are the origin/master golden (GoldenJson), whose first character is the same fixture.</summary>
        private static string MasterFirstCharacterOnly()
        {
            var json = CharacterSummaryBuilderTests.GoldenJson;
            var end = json.IndexOf(",{\"guid\":1342177282", System.StringComparison.Ordinal);
            return json.Substring(0, end) + "]}";
        }

        [TestMethod]
        public void NoHeldSnapshot_IsByteIdenticalToTheMasterOutput()
        {
            Assert.AreEqual(MasterFirstCharacterOnly(), BuildFirst(null));
            Assert.AreEqual(MasterFirstCharacterOnly(), BuildFirst(""));
        }

        [TestMethod]
        public void MalformedHeldSnapshot_IsOmitted_AndNeverVoidsTheLook()
        {
            Assert.AreEqual(MasterFirstCharacterOnly(), BuildFirst("h1|garbage"));
            Assert.AreEqual(MasterFirstCharacterOnly(), BuildFirst("h2|1/2/3/3F800000/0///"));
        }

        [TestMethod]
        public void HeldWithNullLook_IsOmitted_LookStaysNull()
        {
            var json = BuildFirst(WebHeldSnapshotTests.GoldenHeld, look: null);

            StringAssert.Contains(json, "\"look\":null");
            Assert.IsFalse(json.Contains("held"));
        }

        [TestMethod]
        public void Held_IsEmittedLastInsideLook_WithTheContractFieldOrder()
        {
            var json = BuildFirst(WebHeldSnapshotTests.GoldenHeld);

            var expectedTail =
                "\"anim_parts\":[{\"part\":16,\"model\":16779964}]," +
                "\"held\":[" +
                "{\"loc\":1,\"placement\":2,\"setup\":33554448,\"scale\":1,\"palette\":0,\"sub_palettes\":[],\"texture_changes\":[{\"part\":0,\"old\":83886371,\"new\":83887190}],\"anim_parts\":[]}," +
                "{\"loc\":3,\"placement\":9,\"setup\":33554464,\"scale\":1.2,\"palette\":67108990,\"sub_palettes\":[{\"id\":67113524,\"offset\":0,\"length\":24},{\"id\":67131000,\"offset\":24,\"length\":8}],\"texture_changes\":[{\"part\":0,\"old\":83886371,\"new\":83887190}],\"anim_parts\":[{\"part\":16,\"model\":16779964}]}" +
                "]}}]}";

            Assert.IsTrue(json.EndsWith(expectedTail), json);
            // Everything before "held" is exactly the master output.
            Assert.IsTrue(MasterFirstCharacterOnly().StartsWith(json.Substring(0, json.IndexOf(",\"held\":", System.StringComparison.Ordinal))));

            using var doc = JsonDocument.Parse(json);
            var held = doc.RootElement.GetProperty("characters")[0].GetProperty("look").GetProperty("held");
            Assert.AreEqual(2, held.GetArrayLength());
            CollectionAssert.AreEqual(
                new[] { "loc", "placement", "setup", "scale", "palette", "sub_palettes", "texture_changes", "anim_parts" },
                held[0].EnumerateObject().Select(p => p.Name).ToArray());
        }
    }
}
