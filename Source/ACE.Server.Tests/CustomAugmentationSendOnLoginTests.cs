using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Auth;
using ACE.Entity;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The custom augmentation counts (PropertyInt 9062-9064) are in the login PlayerDescription so the web
    /// client's Character Information panel can show them without waiting for a gem use. GameEventPlayerDescription
    /// filters the player's ints through SendOnLoginProperties.PropertiesInt, which is built from the [SendOnLogin]
    /// attribute, so membership in that set is the login contract. They are player-only: not an
    /// AssessmentProperty, so they are not put in any other object's appraisal either.
    ///
    /// This class reads no PropertyManager key, so there is nothing to seed or restore.
    /// </summary>
    [TestClass]
    public class CustomAugmentationSendOnLoginTests
    {
        [TestMethod]
        public void CustomAugCounts_AreSentOnLogin_AndAreNotAssessmentProperties()
        {
            Assert.AreEqual(9062, (int)PropertyInt.AugmentationMuleSpace);
            Assert.AreEqual(9063, (int)PropertyInt.AugmentationPickupSpeed);
            Assert.AreEqual(9064, (int)PropertyInt.AugmentationSpellDurationCustom);

            foreach (var p in new[] { PropertyInt.AugmentationMuleSpace, PropertyInt.AugmentationPickupSpeed, PropertyInt.AugmentationSpellDurationCustom })
            {
                Assert.IsTrue(SendOnLoginProperties.PropertiesInt.Contains((ushort)p), p + " must be in the login PlayerDescription");
                Assert.IsFalse(AssessmentProperties.PropertiesInt.Contains((ushort)p), p + " is player-only, never an AssessmentProperty");
            }
        }

        [TestMethod]
        public void SendOnLoginFilter_ControlsDiscriminate()
        {
            // Positive control: a retail login int. Negative control: a custom int that stays out.
            Assert.IsTrue(SendOnLoginProperties.PropertiesInt.Contains((ushort)PropertyInt.Level));
            Assert.IsFalse(SendOnLoginProperties.PropertiesInt.Contains((ushort)PropertyInt.ActiveFacetSlot), "neighbouring custom id 9061 stays out of the login send");
        }

        [TestMethod]
        public void MuleSpace_ClientValueIsTheAccountSum_AtLogin()
        {
            var chars = new List<IPlayer> { new FakeChar(2), new FakeChar(1), new FakeChar(5, deleted: true) };
            var sum = CustomAugBroker.SumAugCount(chars, PropertyInt.AugmentationMuleSpace);
            Assert.AreEqual(3, sum, "2 + 1, the deleted character is skipped");

            // The login table starts with this character's own stored value (2); the client must get 3.
            var ints = new Dictionary<PropertyInt, int> { { PropertyInt.AugmentationMuleSpace, 2 }, { PropertyInt.Level, 10 } };
            CustomAugBroker.ApplyMuleSpaceToLoginInts(ints, sum);
            Assert.AreEqual(3, ints[PropertyInt.AugmentationMuleSpace]);
            Assert.AreEqual(10, ints[PropertyInt.Level], "other ints are untouched");
        }

        [TestMethod]
        public void MuleSpace_ZeroAccountSum_IsOmittedAtLogin()
        {
            var ints = new Dictionary<PropertyInt, int> { { PropertyInt.AugmentationMuleSpace, 0 } };
            CustomAugBroker.ApplyMuleSpaceToLoginInts(ints, 0);
            Assert.IsFalse(ints.ContainsKey(PropertyInt.AugmentationMuleSpace));
        }

        [TestMethod]
        public void MuleSpace_GemUseClientValue_IsZeroWithoutAnAccount_AndPerCharacterValuesStillSum()
        {
            // Not covered here: DoAugmentation's enqueue needs a live Player (its constructor reads the
            // auth database). It calls the same MuleSpaceClientValue that reads the same in-memory index
            // AccountAugCount sums; the sum itself is pinned above.
            Assert.AreEqual(0, CustomAugBroker.MuleSpaceClientValue(0));
        }

        private sealed class FakeChar : IPlayer
        {
            private readonly int mule;

            public FakeChar(int mule, bool deleted = false)
            {
                this.mule = mule;
                IsDeleted = deleted;
            }

            public ObjectGuid Guid => new ObjectGuid(1);
            public Account Account => null;
            public string Name => "fake";
            public int? Level => 1;
            public int? Heritage => null;
            public int? Gender => null;
            public bool IsDeleted { get; }
            public bool IsPendingDeletion => false;
            public uint? MonarchId { get; set; }
            public uint? PatronId { get; set; }
            public ulong AllegianceXPCached { get; set; }
            public ulong AllegianceXPGenerated { get; set; }
            public int? AllegianceRank { get; set; }
            public int? AllegianceOfficerRank { get; set; }
            public bool ExistedBeforeAllegianceXpChanges { get; set; }
            public uint? HouseId { get; set; }
            public uint? HouseInstance { get; set; }
            public int? HousePurchaseTimestamp { get; set; }
            public int? HouseRentTimestamp { get; set; }
            public Allegiance Allegiance { get; set; }
            public AllegianceNode AllegianceNode { get; set; }

            public bool? GetProperty(PropertyBool property) => null;
            public uint? GetProperty(PropertyDataId property) => null;
            public double? GetProperty(PropertyFloat property) => null;
            public uint? GetProperty(PropertyInstanceId property) => null;
            public int? GetProperty(PropertyInt property) => property == PropertyInt.AugmentationMuleSpace ? mule : (int?)null;
            public long? GetProperty(PropertyInt64 property) => null;
            public string GetProperty(PropertyString property) => null;

            public void SetProperty(PropertyBool property, bool value) { }
            public void SetProperty(PropertyDataId property, uint value) { }
            public void SetProperty(PropertyFloat property, double value) { }
            public void SetProperty(PropertyInstanceId property, uint value) { }
            public void SetProperty(PropertyInt property, int value) { }
            public void SetProperty(PropertyInt64 property, long value) { }
            public void SetProperty(PropertyString property, string value) { }

            public void RemoveProperty(PropertyBool property) { }
            public void RemoveProperty(PropertyDataId property) { }
            public void RemoveProperty(PropertyFloat property) { }
            public void RemoveProperty(PropertyInstanceId property) { }
            public void RemoveProperty(PropertyInt property) { }
            public void RemoveProperty(PropertyInt64 property) { }
            public void RemoveProperty(PropertyString property) { }

            public uint GetCurrentLoyalty() => 0;
            public uint GetCurrentLeadership() => 0;

            public void SaveBiotaToDatabase(bool enqueueSave = true) { }
            public void UpdateProperty(PropertyInstanceId prop, uint? value, bool broadcast = false) { }
        }
    }
}
