using System.Linq;
using System.Reflection;

using ACE.Entity.Enum.Properties;
using ACE.Server.QuestStatus;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    [TestClass]
    public class QuestIndicatorSpecTests
    {
        [TestMethod]
        public void QuestIndicator_Is9036_AndCarriesNeitherClientAttribute()
        {
            var member = typeof(PropertyString).GetField(nameof(PropertyString.QuestIndicator));

            Assert.AreEqual((ushort)9036, member.GetRawConstantValue());
            var names = member.GetCustomAttributes().Select(a => a.GetType().Name).ToList();

            Assert.IsFalse(names.Any(n => n.Contains("SendOnLogin")), string.Join(",", names));
            Assert.IsFalse(names.Any(n => n.Contains("Assessment")), string.Join(",", names));

            // The two sets the network layer filters on (AppraiseInfo.BuildProperties, PlayerDescription).
            Assert.IsFalse(AssessmentProperties.PropertiesString.Contains((ushort)PropertyString.QuestIndicator), "appraisal must never serialize 9036");
            Assert.IsFalse(SendOnLoginProperties.PropertiesString.Contains((ushort)PropertyString.QuestIndicator), "login must never serialize 9036");
        }

        [TestMethod]
        public void AbsentOrUnversioned_IsAutoWithNoText()
        {
            foreach (var raw in new[] { null, "", "mode=off", "v2|mode=off|title=x", "V1|mode=off", " v1|mode=off", "garbage" })
            {
                var spec = QuestIndicatorSpec.Parse(raw);

                Assert.AreEqual(QuestIndicatorMode.Auto, spec.Mode, raw ?? "null");
                Assert.IsNull(spec.Title, raw ?? "null");
                Assert.IsNull(spec.Hint, raw ?? "null");
            }
        }

        [TestMethod]
        public void FullForm_Parses()
        {
            var spec = QuestIndicatorSpec.Parse("v1|mode=auto|title=The Ruschk Totem|hint=Kill 30 Ruschk, then bring a totem");

            Assert.AreEqual(QuestIndicatorMode.Auto, spec.Mode);
            Assert.AreEqual("The Ruschk Totem", spec.Title);
            Assert.AreEqual("Kill 30 Ruschk, then bring a totem", spec.Hint);
        }

        [TestMethod]
        public void ModeOff_Parses_AndAnUnknownModeStaysAuto()
        {
            Assert.AreEqual(QuestIndicatorMode.Off, QuestIndicatorSpec.Parse("v1|mode=off").Mode);
            Assert.AreEqual(QuestIndicatorMode.Off, QuestIndicatorSpec.Parse("v1|mode=OFF").Mode);
            Assert.AreEqual(QuestIndicatorMode.Auto, QuestIndicatorSpec.Parse("v1|mode=sometimes").Mode);
            Assert.AreEqual(QuestIndicatorMode.Auto, QuestIndicatorSpec.Parse("v1").Mode);
        }

        [TestMethod]
        public void UnknownKeysAndMalformedFields_AreIgnored_WithoutLosingTheRest()
        {
            var spec = QuestIndicatorSpec.Parse("v1|colour=red|=nokey|novalue|mode=off|title=Kept|x=y=z");

            Assert.AreEqual(QuestIndicatorMode.Off, spec.Mode);
            Assert.AreEqual("Kept", spec.Title);
            Assert.IsNull(spec.Hint);
        }

        [TestMethod]
        public void ValueMayContainEquals_AndTheLastRepeatWins()
        {
            var spec = QuestIndicatorSpec.Parse("v1|title=first|title=a=b");

            Assert.AreEqual("a=b", spec.Title);
        }

        [TestMethod]
        public void TextCaps_AreUtf8Bytes_AndOverCapTextIsDropped()
        {
            var title64 = new string('t', QuestIndicatorSpec.MaxTitleBytes);
            var hint160 = new string('h', QuestIndicatorSpec.MaxHintBytes);

            var atCap = QuestIndicatorSpec.Parse($"v1|title={title64}|hint={hint160}");
            Assert.AreEqual(title64, atCap.Title);
            Assert.AreEqual(hint160, atCap.Hint);

            var over = QuestIndicatorSpec.Parse($"v1|mode=off|title={title64}t|hint={hint160}h");
            Assert.IsNull(over.Title);
            Assert.IsNull(over.Hint);
            Assert.AreEqual(QuestIndicatorMode.Off, over.Mode, "an over-cap field does not discard the others");

            // 32 two-byte characters are 64 bytes; 33 are 66 and over the cap, though only 33 chars long.
            var twoByte = new string((char)0x00E9, 32);
            Assert.AreEqual(twoByte, QuestIndicatorSpec.Parse("v1|title=" + twoByte).Title);
            Assert.IsNull(QuestIndicatorSpec.Parse("v1|title=" + twoByte + (char)0x00E9).Title);
        }

        [TestMethod]
        public void EmptyText_IsNull()
        {
            var spec = QuestIndicatorSpec.Parse("v1|title=|hint=");

            Assert.IsNull(spec.Title);
            Assert.IsNull(spec.Hint);
        }
    }
}
