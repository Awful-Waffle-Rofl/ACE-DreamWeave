using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Models;
using ACE.Server.WebCharacterSelect;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.WebCharacterSelect
{
    [TestClass]
    public class WebHeldSnapshotTests
    {
        internal const string GoldenHeld = "h1|1/2/2000010/3F800000/0//0:5000123:5000456/|3/9/2000020/3F99999A/400007E/4001234:0:18,4005678:18:8/0:5000123:5000456/10:1000ABC";

        internal static WebHeldSource Sword() => new WebHeldSource
        {
            Loc = 1, Placement = 2, SetupId = 0x02000010, Scale = null,
            ObjDesc = new ObjDesc { PaletteID = 0 },
        };

        internal static WebHeldSource Shield() => new WebHeldSource
        {
            Loc = 3, Placement = 9, SetupId = 0x02000020, Scale = 1.2f, ObjDesc = WebLookSnapshotTests.GoldenObjDesc(),
        };

        private static WebHeldSource WithLists(int subPalettes, int textures, int parts, uint setup = 0x02000030)
        {
            var od = new ObjDesc();
            for (var i = 0; i < subPalettes; i++) od.SubPalettes.Add(new PropertiesPalette { SubPaletteId = 0x04001234, Offset = 1, Length = 2 });
            for (var i = 0; i < textures; i++) od.TextureChanges.Add(new PropertiesTextureMap { PartIndex = 1, OldTexture = 0x05000001, NewTexture = 0x05000002 });
            for (var i = 0; i < parts; i++) od.AnimPartChanges.Add(new PropertiesAnimPart { Index = 1, AnimationId = 0x01000001 });
            return new WebHeldSource { Loc = 1, Placement = 2, SetupId = setup, ObjDesc = od };
        }

        [TestMethod]
        public void Encode_ProducesTheDocumentedCompactForm()
        {
            var sword = Sword();
            sword.ObjDesc.TextureChanges.Add(new PropertiesTextureMap { PartIndex = 0, OldTexture = 0x05000123, NewTexture = 0x05000456 });

            Assert.AreEqual(GoldenHeld, WebHeldSnapshot.Encode(new[] { sword, Shield() }));
        }

        [TestMethod]
        public void RoundTrip_PreservesEveryFieldAndTheScaleExactly()
        {
            var text = WebHeldSnapshot.Encode(new[] { Sword(), Shield() });

            Assert.IsTrue(WebHeldSnapshot.TryDecode(text, out var items));
            Assert.AreEqual(2, items.Count);

            Assert.AreEqual(1u, items[0].Loc);
            Assert.AreEqual(2u, items[0].Placement);
            Assert.AreEqual(0x02000010u, items[0].SetupId);
            Assert.AreEqual(1f, items[0].Scale);

            var s = items[1];
            Assert.AreEqual(3u, s.Loc);
            Assert.AreEqual(9u, s.Placement);
            Assert.AreEqual(1.2f, s.Scale);
            Assert.AreEqual(0x0400007Eu, s.PaletteId);
            CollectionAssert.AreEqual(new[] { (0x04001234u, (byte)0, (byte)0x18), (0x04005678u, (byte)0x18, (byte)8) }, s.SubPalettes.ToArray());
            CollectionAssert.AreEqual(new[] { ((byte)0, 0x05000123u, 0x05000456u) }, s.TextureChanges.ToArray());
            CollectionAssert.AreEqual(new[] { ((byte)0x10, 0x01000ABCu) }, s.AnimParts.ToArray());
        }

        [TestMethod]
        public void Encode_NothingEncodable_IsEmptyString_AndNullInputIsNull()
        {
            Assert.AreEqual("", WebHeldSnapshot.Encode(new List<WebHeldSource>()));
            Assert.AreEqual("", WebHeldSnapshot.Encode(new WebHeldSource[] { null, new WebHeldSource() }));
            Assert.IsNull(WebHeldSnapshot.Encode(null));
        }

        [TestMethod]
        public void Encode_BadScale_IsStoredAsOne()
        {
            foreach (var bad in new float?[] { 0f, -2f, float.NaN, float.PositiveInfinity, null })
            {
                var item = Sword();
                var withScale = new WebHeldSource { Loc = item.Loc, Placement = item.Placement, SetupId = item.SetupId, Scale = bad, ObjDesc = item.ObjDesc };
                Assert.IsTrue(WebHeldSnapshot.TryDecode(WebHeldSnapshot.Encode(new[] { withScale }), out var items));
                Assert.AreEqual(1f, items[0].Scale);
            }
        }

        [TestMethod]
        public void Encode_MoreThanFourItems_DropsTheTrailingOnes()
        {
            var many = Enumerable.Range(0, 7).Select(i => WithLists(0, 0, 0, 0x02000100u + (uint)i)).ToList();

            Assert.IsTrue(WebHeldSnapshot.TryDecode(WebHeldSnapshot.Encode(many), out var items));
            CollectionAssert.AreEqual(new[] { 0x02000100u, 0x02000101u, 0x02000102u, 0x02000103u }, items.Select(i => i.SetupId).ToArray());
        }

        [TestMethod]
        public void Encode_AnItemWithAnOverCapList_IsSkipped_NotTheWholeSet()
        {
            var text = WebHeldSnapshot.Encode(new[] { WithLists(0, 0, 0, 0x02000001), WithLists(65, 0, 0, 0x02000002), WithLists(0, 65, 0, 0x02000003), WithLists(0, 0, 65, 0x02000004), WithLists(64, 64, 64, 0x02000005) });

            Assert.IsTrue(WebHeldSnapshot.TryDecode(text, out var items));
            CollectionAssert.AreEqual(new[] { 0x02000001u, 0x02000005u }, items.Select(i => i.SetupId).ToArray());
        }

        [TestMethod]
        public void Encode_WorstCaseFourFullItems_FitsTheLengthCap()
        {
            var full = Enumerable.Range(0, 4).Select(i => WithLists(64, 64, 64, 0x0200FFFFu - (uint)i)).ToList();
            foreach (var f in full)
            {
                foreach (var p in f.ObjDesc.SubPalettes) { p.SubPaletteId = 0xFFFFFFFF; p.Offset = 0xFF; p.Length = 0xFF; }
                foreach (var t in f.ObjDesc.TextureChanges) { t.PartIndex = 0xFF; t.OldTexture = 0xFFFFFFFF; t.NewTexture = 0xFFFFFFFF; }
                foreach (var a in f.ObjDesc.AnimPartChanges) { a.Index = 0xFF; a.AnimationId = 0xFFFFFFFF; }
            }

            var text = WebHeldSnapshot.Encode(full);

            Assert.IsTrue(text.Length <= WebHeldSnapshot.MaxLength, text.Length.ToString());
            Assert.IsTrue(WebHeldSnapshot.TryDecode(text, out var items));
            Assert.AreEqual(4, items.Count);
        }

        [TestMethod]
        public void TryDecode_RejectsMalformedInput_WithoutThrowing()
        {
            var good = WebHeldSnapshot.Encode(new[] { Shield() });
            var entry = good.Substring(3);

            var bad = new List<string>
            {
                null, "", "h1", "h1|", "h2|" + entry, "v1|" + entry, "H1|" + entry,
                "h1|" + string.Join("|", Enumerable.Repeat(entry, 5)),
                "h1|" + entry + "|",
                "h1|1/2/3/3F800000/0//",             // too few fields
                "h1|1/2/3/3F800000/0/////",          // too many fields
                "h1|1/2/3/0/0///",                   // scale 0
                "h1|1/2/3/80000000/0///",            // scale -0
                "h1|1/2/3/BF800000/0///",            // scale -1
                "h1|1/2/3/7FC00000/0///",            // scale NaN
                "h1|1/2/3/7F800000/0///",            // scale +inf
                "h1|1/2/3/3F800000/0/1:2/ / ",       // short sub-palette tuple
                "h1|G/2/3/3F800000/0///",            // not hex
                "h1|100000000/2/3/3F800000/0///",    // 9 digits
                "h1|1/2/3/3F800000/0/1:100:2//",     // byte overflow
                "h1|1/2/3/3F800000/0/ 1:2:3//",      // whitespace
                "h1|1/2/3/3F800000/0///1:2:3",       // anim part with 3 tokens
                "h1|1/2/3/3F800000/0/" + string.Join(",", Enumerable.Repeat("1:2:3", 65)) + "//",
                "h1|1/2/3/3F800000/0//" + string.Join(",", Enumerable.Repeat("1:2:3", 65)) + "/",
                "h1|1/2/3/3F800000/0///" + string.Join(",", Enumerable.Repeat("1:2", 65)),
                new string('x', WebHeldSnapshot.MaxLength + 1),
            };

            foreach (var text in bad)
            {
                Assert.IsFalse(WebHeldSnapshot.TryDecode(text, out var items), text);
                Assert.IsNull(items);
            }
        }

        [TestMethod]
        public void TryDecode_AcceptsTheCapsExactly()
        {
            var text = WebHeldSnapshot.Encode(new[] { WithLists(64, 64, 64) });
            Assert.IsTrue(WebHeldSnapshot.TryDecode(text, out var items));
            Assert.AreEqual(64, items[0].SubPalettes.Count);
            Assert.AreEqual(64, items[0].TextureChanges.Count);
            Assert.AreEqual(64, items[0].AnimParts.Count);
        }
    }
}
