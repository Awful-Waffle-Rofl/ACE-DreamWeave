using System.Collections.Generic;

using ACE.Database.Models.Auth;
using ACE.Entity;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.WebCharacterSelect
{
    /// <summary>An in-memory IPlayer for the web summary tests: properties in plain dictionaries, an optional account.</summary>
    internal sealed class WebSummaryFakePlayer : IPlayer
    {
        public WebSummaryFakePlayer(uint guid, string name, uint? accountId)
        {
            Guid = new ObjectGuid(guid);
            Strings[PropertyString.Name] = name;
            Account = accountId.HasValue ? new Account { AccountId = accountId.Value } : null;
        }

        public Dictionary<PropertyInt, int> Ints { get; } = new Dictionary<PropertyInt, int>();
        public Dictionary<PropertyFloat, double> Floats { get; } = new Dictionary<PropertyFloat, double>();
        public Dictionary<PropertyString, string> Strings { get; } = new Dictionary<PropertyString, string>();

        public ObjectGuid Guid { get; }
        public Account Account { get; }
        public string Name => GetProperty(PropertyString.Name);
        public int? Level => GetProperty(PropertyInt.Level);
        public int? Heritage => GetProperty(PropertyInt.HeritageGroup);
        public int? Gender => GetProperty(PropertyInt.Gender);
        public bool IsDeleted => false;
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
        public double? GetProperty(PropertyFloat property) => Floats.TryGetValue(property, out var v) ? v : null;
        public uint? GetProperty(PropertyInstanceId property) => null;
        public int? GetProperty(PropertyInt property) => Ints.TryGetValue(property, out var v) ? v : null;
        public long? GetProperty(PropertyInt64 property) => null;
        public string GetProperty(PropertyString property) => Strings.TryGetValue(property, out var v) ? v : null;

        public void SetProperty(PropertyBool property, bool value) { }
        public void SetProperty(PropertyDataId property, uint value) { }
        public void SetProperty(PropertyFloat property, double value) => Floats[property] = value;
        public void SetProperty(PropertyInstanceId property, uint value) { }
        public void SetProperty(PropertyInt property, int value) => Ints[property] = value;
        public void SetProperty(PropertyInt64 property, long value) { }
        public void SetProperty(PropertyString property, string value) => Strings[property] = value;

        public void RemoveProperty(PropertyBool property) { }
        public void RemoveProperty(PropertyDataId property) { }
        public void RemoveProperty(PropertyFloat property) => Floats.Remove(property);
        public void RemoveProperty(PropertyInstanceId property) { }
        public void RemoveProperty(PropertyInt property) => Ints.Remove(property);
        public void RemoveProperty(PropertyInt64 property) { }
        public void RemoveProperty(PropertyString property) => Strings.Remove(property);

        public uint GetCurrentLoyalty() => 0;
        public uint GetCurrentLeadership() => 0;
        public void SaveBiotaToDatabase(bool enqueueSave = true) { }
        public void UpdateProperty(PropertyInstanceId prop, uint? value, bool broadcast = false) { }
    }
}
