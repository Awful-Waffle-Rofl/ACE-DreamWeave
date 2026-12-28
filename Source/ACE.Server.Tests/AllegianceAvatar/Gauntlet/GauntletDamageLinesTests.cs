using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using ACE.Server.Avatars.Gauntlet;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Avatars.Gauntlet
{
    /// <summary>The pure half of the Gauntlet's end-of-run damage lines (GauntletDamageLines): ranking and line text.</summary>
    [TestClass]
    public class GauntletDamageLinesTests
    {
        private static IReadOnlyList<GauntletDamageStanding> Rank(params (uint Guid, string Name, long Damage)[] rows)
        {
            var names = rows.ToDictionary(r => r.Guid, r => r.Name);
            return GauntletDamageLines.Rank(rows.ToDictionary(r => r.Guid, r => r.Damage), g => names[g]);
        }

        [TestMethod]
        public void TopLine_NamesThreeHighestFirst_AndRanksEveryDealer()
        {
            var ranked = Rank((1, "Cara", 12_345), (2, "Alice", 1_234_567), (3, "Dan", 10), (4, "Bob", 900_000));

            Assert.AreEqual("Top damage: Alice 1,234,567, Bob 900,000, Cara 12,345.", GauntletDamageLines.TopLine(ranked));
            Assert.AreEqual("You dealt 10 damage this run, rank 4 of 4.", GauntletDamageLines.OwnLine(ranked, 3), "fourth is ranked though not named");
            Assert.AreEqual("You dealt 900,000 damage this run, rank 2 of 4.", GauntletDamageLines.OwnLine(ranked, 4));
        }

        [TestMethod]
        public void EqualTotals_AreOrderedByName()
        {
            var ranked = Rank((1, "zed", 50), (2, "Ann", 50), (3, "mona", 50));

            Assert.AreEqual("Top damage: Ann 50, mona 50, zed 50.", GauntletDamageLines.TopLine(ranked));
            Assert.AreEqual("You dealt 50 damage this run, rank 3 of 3.", GauntletDamageLines.OwnLine(ranked, 1));
        }

        [TestMethod]
        public void FewerThanThree_NamesThoseThereAre()
        {
            Assert.AreEqual("Top damage: Solo 7.", GauntletDamageLines.TopLine(Rank((1, "Solo", 7))));
            Assert.AreEqual("Top damage: A 9, B 8.", GauntletDamageLines.TopLine(Rank((1, "B", 8), (2, "A", 9))));
        }

        [TestMethod]
        public void NobodyDealtDamage_NoTopLine_AndNotRanked()
        {
            var ranked = Rank((1, "Idle", 0));

            Assert.AreEqual(0, ranked.Count);
            Assert.IsNull(GauntletDamageLines.TopLine(ranked));
            Assert.AreEqual("You dealt no damage this run.", GauntletDamageLines.OwnLine(ranked, 1));
        }

        [TestMethod]
        public void ACharacterWithNoName_KeepsTheirPlace()
        {
            var ranked = GauntletDamageLines.Rank(new Dictionary<uint, long> { [1] = 100, [2] = 5 }, g => g == 2 ? "Named" : null);

            Assert.AreEqual("Top damage: Unknown 100, Named 5.", GauntletDamageLines.TopLine(ranked));
            Assert.AreEqual("You dealt 5 damage this run, rank 2 of 2.", GauntletDamageLines.OwnLine(ranked, 2));
        }

        [TestMethod]
        public void Separators_DoNotFollowTheHostCulture()
        {
            var before = CultureInfo.CurrentCulture;

            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("en-US") { NumberFormat = { NumberGroupSeparator = "." } };
                Assert.AreEqual("1.000", 1000.ToString("N0"), "control: the host culture would print a dot");
                Assert.AreEqual("Top damage: A 1,234,567.", GauntletDamageLines.TopLine(Rank((1, "A", 1_234_567))));
                Assert.AreEqual("You dealt 1,234,567 damage this run, rank 1 of 1.", GauntletDamageLines.OwnLine(Rank((1, "A", 1_234_567)), 1));
            }
            finally
            {
                CultureInfo.CurrentCulture = before;
            }
        }

        [TestMethod]
        public void Lines_StayUnderTheChatLimit()
        {
            var longName = new string('W', 200);
            var ranked = Rank((1, longName, long.MaxValue), (2, longName, long.MaxValue), (3, longName, long.MaxValue));

            Assert.IsTrue(GauntletDamageLines.TopLine(ranked).Length < 255, GauntletDamageLines.TopLine(ranked).Length.ToString());
            Assert.IsTrue(GauntletDamageLines.OwnLine(ranked, 3).Length < 255);

            var full = new string('W', 32);
            StringAssert.Contains(GauntletDamageLines.TopLine(Rank((1, full, 1))), full, "a full-length character name is printed whole");
        }
    }
}
