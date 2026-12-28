using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Models;
using ACE.Server.WebCharacterSelect;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.WebCharacterSelect
{
    [TestClass]
    public class WebLookSnapshotTests
    {
        internal const string GoldenSnapshot = "v1|2000001|9000001|400007E|4001234:0:18,4005678:18:8|0:5000123:5000456|10:1000ABC";

        internal static ObjDesc GoldenObjDesc()
        {
            var od = new ObjDesc { PaletteID = 0x0400007E };
            od.SubPalettes.Add(new PropertiesPalette { SubPaletteId = 0x04001234, Offset = 0, Length = 0x18 });
            od.SubPalettes.Add(new PropertiesPalette { SubPaletteId = 0x04005678, Offset = 0x18, Length = 0x08 });
            od.TextureChanges.Add(new PropertiesTextureMap { PartIndex = 0, OldTexture = 0x05000123, NewTexture = 0x05000456 });
            od.AnimPartChanges.Add(new PropertiesAnimPart { Index = 0x10, AnimationId = 0x01000ABC });
            return od;
        }

        [TestMethod]
        public void Encode_ProducesTheDocumentedCompactForm()
        {
            Assert.AreEqual(GoldenSnapshot, WebLookSnapshot.Encode(0x02000001, 0x09000001, GoldenObjDesc()));
        }

        [TestMethod]
        public void RoundTrip_PreservesEveryFieldInOrder()
        {
            var encoded = WebLookSnapshot.Encode(0x02000001, 0x09000001, GoldenObjDesc());

            Assert.IsTrue(WebLookSnapshot.TryDecode(encoded, out var look));
            Assert.AreEqual(0x02000001u, look.SetupId);
            Assert.AreEqual(0x09000001u, look.MotionTableId);
            Assert.AreEqual(0x0400007Eu, look.PaletteId);
            CollectionAssert.AreEqual(new[] { (0x04001234u, (byte)0, (byte)0x18), (0x04005678u, (byte)0x18, (byte)0x08) }, look.SubPalettes.ToArray());
            CollectionAssert.AreEqual(new[] { ((byte)0, 0x05000123u, 0x05000456u) }, look.TextureChanges.ToArray());
            CollectionAssert.AreEqual(new[] { ((byte)0x10, 0x01000ABCu) }, look.AnimParts.ToArray());
        }

        [TestMethod]
        public void RoundTrip_EmptyListsAndMaxValues()
        {
            var od = new ObjDesc { PaletteID = uint.MaxValue };
            od.SubPalettes.Add(new PropertiesPalette { SubPaletteId = uint.MaxValue, Offset = ushort.MaxValue, Length = ushort.MaxValue });
            od.AnimPartChanges.Add(new PropertiesAnimPart { Index = byte.MaxValue, AnimationId = uint.MaxValue });

            var encoded = WebLookSnapshot.Encode(0, uint.MaxValue, od);

            Assert.AreEqual("v1|0|FFFFFFFF|FFFFFFFF|FFFFFFFF:FF:FF||FF:FFFFFFFF", encoded);
            Assert.IsTrue(WebLookSnapshot.TryDecode(encoded, out var look));
            Assert.AreEqual(0, look.TextureChanges.Count);
            Assert.AreEqual((byte.MaxValue, uint.MaxValue), look.AnimParts[0]);

            Assert.IsTrue(WebLookSnapshot.TryDecode("v1|1|2|3|||", out var bare));
            Assert.AreEqual(0, bare.SubPalettes.Count + bare.TextureChanges.Count + bare.AnimParts.Count);
        }

        [DataTestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("v2|2000001|9000001|400007E|||")]           // unknown version
        [DataRow("V1|2000001|9000001|400007E|||")]           // version tag is case-sensitive
        [DataRow("v1|2000001|9000001|400007E||")]            // 6 fields
        [DataRow("v1|2000001|9000001|400007E||||")]          // 8 fields
        [DataRow("v1||9000001|400007E|||")]                  // empty id
        [DataRow("v1|0x2000001|9000001|400007E|||")]         // 0x prefix
        [DataRow("v1| 2000001|9000001|400007E|||")]          // whitespace
        [DataRow("v1|-1|9000001|400007E|||")]                // sign
        [DataRow("v1|G000001|9000001|400007E|||")]           // non-hex digit
        [DataRow("v1|100000000|9000001|400007E|||")]         // 9 digits, over u32
        [DataRow("v1|1|2|3|4001234:0|0:1:2|1:2")]            // sub-palette missing length
        [DataRow("v1|1|2|3|4001234:0:18:1||")]               // sub-palette extra token
        [DataRow("v1|1|2|3|4001234:10000:18||")]             // offset over u16
        [DataRow("v1|1|2|3|4001234:100:18||")]               // offset over u8 (the wire carries one byte)
        [DataRow("v1|1|2|3|4001234:0:100||")]                // length over u8
        [DataRow("v1|1|2|3|4001234:0:18,||")]                // trailing comma
        [DataRow("v1|1|2|3||100:1:2|")]                      // texture part over u8
        [DataRow("v1|1|2|3|||1")]                            // anim part missing model
        [DataRow("v1|1|2|3|||1:2:3")]                        // anim part extra token
        public void TryDecode_RejectsMalformedInput(string text)
        {
            Assert.IsFalse(WebLookSnapshot.TryDecode(text, out var look));
            Assert.IsNull(look);
        }

        [TestMethod]
        public void SubPaletteOffsetAndLength_AreTruncatedToTheWireByte()
        {
            // SerializeModelData writes (byte)palette.Offset and (byte)palette.Length, so a stored 256 reaches the
            // retail client as 0, and the snapshot must carry what the client was actually sent.
            var od = new ObjDesc { PaletteID = 0x0400007E };
            od.SubPalettes.Add(new PropertiesPalette { SubPaletteId = 0x04001234, Offset = 0x0118, Length = 256 });

            var encoded = WebLookSnapshot.Encode(1, 2, od);

            Assert.AreEqual("v1|1|2|400007E|4001234:18:0||", encoded);
            Assert.IsTrue(WebLookSnapshot.TryDecode(encoded, out var look));
            Assert.AreEqual((byte)0x18, look.SubPalettes[0].Offset);
            Assert.AreEqual((byte)0, look.SubPalettes[0].Length);
        }

        [TestMethod]
        public void Encode_RefusesMoreEntriesThanTheWireCanCarry_AndTheWorstCaseFitsTheBound()
        {
            var full = new ObjDesc { PaletteID = uint.MaxValue };

            for (var i = 0; i < WebLookSnapshot.MaxEntriesPerList; i++)
            {
                full.SubPalettes.Add(new PropertiesPalette { SubPaletteId = uint.MaxValue, Offset = ushort.MaxValue, Length = ushort.MaxValue });
                full.TextureChanges.Add(new PropertiesTextureMap { PartIndex = byte.MaxValue, OldTexture = uint.MaxValue, NewTexture = uint.MaxValue });
                full.AnimPartChanges.Add(new PropertiesAnimPart { Index = byte.MaxValue, AnimationId = uint.MaxValue });
            }

            var worst = WebLookSnapshot.Encode(uint.MaxValue, uint.MaxValue, full);

            Assert.IsNotNull(worst, "255 maximal entries in every list must still encode");
            Assert.IsTrue(worst.Length <= WebLookSnapshot.MaxLength, $"worst case {worst.Length} must fit {WebLookSnapshot.MaxLength}");
            Assert.IsTrue(WebLookSnapshot.TryDecode(worst, out var decoded));
            Assert.AreEqual(255, decoded.TextureChanges.Count);

            full.TextureChanges.Add(new PropertiesTextureMap { PartIndex = 1, OldTexture = 1, NewTexture = 2 });
            Assert.IsNull(WebLookSnapshot.Encode(1, 1, full), "a 256th entry cannot be represented on the wire");

            Assert.IsNull(WebLookSnapshot.Encode(1, 1, null));
        }

        [TestMethod]
        public void TryDecode_RejectsOversizedAndOverCountInput()
        {
            var tooLong = "v1|1|2|3|||" + new string('0', WebLookSnapshot.MaxLength);
            Assert.IsFalse(WebLookSnapshot.TryDecode(tooLong, out _));

            var entries = string.Join(",", Enumerable.Repeat("1:2", WebLookSnapshot.MaxEntriesPerList + 1));
            Assert.IsFalse(WebLookSnapshot.TryDecode("v1|1|2|3|||" + entries, out _), "256 anim parts exceed the per-list cap");

            var atCap = string.Join(",", Enumerable.Repeat("1:2", WebLookSnapshot.MaxEntriesPerList));
            Assert.IsTrue(WebLookSnapshot.TryDecode("v1|1|2|3|||" + atCap, out _));
        }

        [TestMethod]
        public void Encode_NullEntryIsRefusedRatherThanThrowing()
        {
            var od = new ObjDesc();
            od.TextureChanges = new List<PropertiesTextureMap> { null };
            Assert.IsNull(WebLookSnapshot.Encode(1, 2, od));
        }
    }
}
