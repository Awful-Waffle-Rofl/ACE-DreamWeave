using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Server.Entity;

namespace ACE.Server.Tests
{
    /// <summary>
    /// SalvageMaterialNames parses player-typed material names and owns the MaterialType => bag wcid table.
    /// Nothing here touches Player, so no world database is needed.
    /// </summary>
    [TestClass]
    public class SalvageMaterialNamesTests
    {
        [TestMethod]
        [DataRow("tiger eye", MaterialType.TigerEye)]
        [DataRow("TigerEye", MaterialType.TigerEye)]
        [DataRow("tiger_eye", MaterialType.TigerEye)]
        [DataRow("Green Jade", MaterialType.GreenJade)]
        [DataRow("  amethyst ", MaterialType.Amethyst)]
        public void TryParse_AcceptsSpellingVariants(string text, MaterialType expected)
        {
            Assert.IsTrue(SalvageMaterialNames.TryParse(text, out var material));
            Assert.AreEqual(expected, material);
        }

        [TestMethod]
        [DataRow("foo")]
        [DataRow("")]
        [DataRow(null)]
        [DataRow("Cloth")]
        [DataRow("   ")]
        public void TryParse_RefusesUnknownEmptyAndCategoryHeaders(string text)
        {
            Assert.IsFalse(SalvageMaterialNames.TryParse(text, out _));
        }

        [TestMethod]
        public void DisplayName_ForgeMaterials_UseTheForgeName()
        {
            Assert.AreEqual("Tiger Eye", SalvageMaterialNames.DisplayName(MaterialType.TigerEye));
            Assert.AreEqual("Obsidian", SalvageMaterialNames.DisplayName(MaterialType.Obsidian));
            Assert.AreEqual("Tourmaline", SalvageMaterialNames.DisplayName(MaterialType.Tourmaline));
            Assert.AreEqual("Amethyst", SalvageMaterialNames.DisplayName(MaterialType.Amethyst));
            Assert.AreEqual("Serpentine", SalvageMaterialNames.DisplayName(MaterialType.Serpentine));
            Assert.AreEqual("Green Jade", SalvageMaterialNames.DisplayName(MaterialType.GreenJade));
        }

        [TestMethod]
        public void DisplayName_OtherMaterials_SplitBeforeCapitals()
        {
            Assert.AreEqual("White Sapphire", SalvageMaterialNames.DisplayName(MaterialType.WhiteSapphire));
            Assert.AreEqual("Iron", SalvageMaterialNames.DisplayName(MaterialType.Iron));
        }

        [TestMethod]
        public void IsForgeable_IsTrueForExactlyTheThirteenForgeMaterials()
        {
            var expected = new[]
            {
                MaterialType.TigerEye, MaterialType.Obsidian, MaterialType.Tourmaline,
                MaterialType.Amethyst, MaterialType.Serpentine, MaterialType.GreenJade,
                MaterialType.Steel, MaterialType.Iron, MaterialType.Granite, MaterialType.Brass,
                MaterialType.Mahogany, MaterialType.GreenGarnet, MaterialType.Velvet,
            };

            var forgeable = System.Enum.GetValues(typeof(MaterialType)).Cast<MaterialType>()
                .Where(SalvageMaterialNames.IsForgeable)
                .OrderBy(m => (int)m)
                .ToList();

            CollectionAssert.AreEqual(expected.OrderBy(m => (int)m).ToList(), forgeable);
        }

        [TestMethod]
        public void TryGetBagWcid_ReturnsTheBagForAMaterial_AndFailsForACategoryHeader()
        {
            Assert.IsTrue(SalvageMaterialNames.TryGetBagWcid(MaterialType.Amethyst, out var wcid));
            Assert.AreEqual(21036u, wcid);

            Assert.IsFalse(SalvageMaterialNames.TryGetBagWcid(MaterialType.Cloth, out wcid));
            Assert.AreEqual(0u, wcid);
        }
    }
}
