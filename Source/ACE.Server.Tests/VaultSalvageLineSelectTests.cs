using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

using AccountVaultStack = ACE.Database.Models.Shard.AccountVaultStack;
using ShardAccountVault = ACE.Database.Models.Shard.AccountVault;
using Weenie = ACE.Entity.Models.Weenie;

namespace ACE.Server.Tests
{
    /// <summary>
    /// /mule withdraw salvage, store side (Docs/MuleVendor/2026-11-28-bulk-salvage-withdraw.md step 5a):
    /// AccountVaultStore.TryGetFullSalvageLines picks the vault lines of FULL bags of one material, lowest
    /// workmanship first, and SalvageUnlistedAmount sizes each one to its unlisted part. Driven over the store fakes;
    /// the market hooks are small fakes that apply MarketManager's own rule (a ledger/class line survives a withdraw
    /// that leaves at least the listed count; any withdraw of a listed stored item or group closes it).
    /// </summary>
    [TestClass]
    public class VaultSalvageLineSelectTests
    {
        private const uint OwnerAccount = 6401;
        private const uint OwnerCharacter = 0x50000401;

        private const uint TigerEyeBag = 21081;
        private const uint IronBag = 20986;
        private const uint TigerEyeHammer = 1001918;

        /// <summary>A second full-bag weenie of Tiger Eye, standing in for the Hea and Marketplace bags.</summary>
        private const uint SecondTigerEyeBag = 1003299;

        /// <summary>A Tiger Eye weenie authored part full, for a ledger line that is not a full bag.</summary>
        private const uint PartialTigerEyeWeenie = 1003298;

        private const uint AquamarineBag = 29571;
        private const uint FoolproofAquamarine = 30094;

        /// <summary>The fork's Foolproof White Quartz, dressed here as an Aquamarine bag so only the Foolproof rule can refuse it.</summary>
        private const uint ForkFoolproof = 1002700;

        /// <summary>Per-wcid bag burden; a wcid with no entry keeps the fake's 100.</summary>
        private readonly Dictionary<uint, int> burdens = new Dictionary<uint, int>();

        private static readonly VaultActor Owner = new VaultActor(OwnerAccount, OwnerCharacter, "Selectowner");

        private FakeVaultBackend backend;
        private FakeVaultWorld world;
        private uint nextRowId = 1;

        private Func<uint, uint?, uint, int, string, int?> savedWouldDelistHook;
        private Action<uint, uint?, uint, int, string> savedPreWithdrawHook;

        /// <summary>Fake listings: class display id or stored guid to listed count.</summary>
        private readonly Dictionary<string, int> classListings = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<uint, int> storedListings = new Dictionary<uint, int>();
        private readonly List<(string Key, int Amount)> closed = new List<(string, int)>();

        [TestInitialize]
        public void Setup()
        {
            backend = new FakeVaultBackend();

            // Every probe and every withdrawn bag is a Tiger Eye bag in this world, unless a test says otherwise.
            world = new FakeVaultWorld
            {
                PristineResult = false,
                ClassifyResult = true,
                MaterializeTransform = bag => Dress(bag),
            };

            // A stack ledger line is judged (and withdrawn) from an object built off the weenie alone.
            world.CreateTransform = made => Dress(FakeVaultWorld.MakeSalvageBag(
                made.WeenieClassId, made.WeenieClassId == PartialTigerEyeWeenie ? 40 : 100, null, null, 0));

            Assert.IsTrue(PropertyManager.ModifyLong("account_vault_entry_cap", 100000));
            Assert.IsTrue(PropertyManager.ModifyLong("account_vault_landblock",
                DefaultPropertyManager.DefaultLongProperties["account_vault_landblock"].Item));

            VaultClassTestConfig.Seed();

            savedWouldDelistHook = AccountVaultStore.WithdrawWouldDelistHook;
            savedPreWithdrawHook = AccountVaultStore.PreWithdrawHook;

            AccountVaultStore.WithdrawWouldDelistHook = null;
            AccountVaultStore.PreWithdrawHook = null;
        }

        [TestCleanup]
        public void Cleanup()
        {
            AccountVaultStore.WithdrawWouldDelistHook = savedWouldDelistHook;
            AccountVaultStore.PreWithdrawHook = savedPreWithdrawHook;

            PropertyManager.ModifyLong("account_vault_entry_cap", DefaultPropertyManager.DefaultLongProperties["account_vault_entry_cap"].Item);
            PropertyManager.ModifyBool("account_vault_class_storage", DefaultPropertyManager.DefaultBooleanProperties["account_vault_class_storage"].Item);
            PropertyManager.ModifyBool("account_vault_salvage_combine", DefaultPropertyManager.DefaultBooleanProperties["account_vault_salvage_combine"].Item);
        }

        /// <summary>What a wcid's weenie says about a bag: its material, its burden, and a Hammer's tool charges.</summary>
        private WorldObject Dress(WorldObject bag)
        {
            bag.MaterialType = MaterialTypeFor(bag.WeenieClassId);

            if (bag.WeenieClassId == TigerEyeHammer)
                bag.SetProperty(PropertyInt.SalvageToolCharges, 10);

            if (burdens.TryGetValue(bag.WeenieClassId, out var burden))
            {
                bag.SetProperty(PropertyInt.EncumbranceVal, burden);
                bag.SetProperty(PropertyInt.StackUnitEncumbrance, burden);
            }

            return bag;
        }

        private static MaterialType MaterialTypeFor(uint wcid) =>
            wcid == AquamarineBag || wcid == FoolproofAquamarine || wcid == ForkFoolproof ? MaterialType.Aquamarine
            : wcid == TigerEyeBag || wcid == TigerEyeHammer || wcid == SecondTigerEyeBag || wcid == PartialTigerEyeWeenie ? MaterialType.TigerEye : wcid == IronBag ? MaterialType.Iron : MaterialType.Unknown;

        // ------------------------------------------------------------------ fixture

        private AccountVaultStore NewStore() => new AccountVaultStore(OwnerAccount, backend, world);

        private string SeedClass(uint wcid, int structure, int iw, int nim, long count) =>
            VaultPartialSalvageCombineTests.SeedRow(backend, OwnerAccount, ref nextRowId, wcid, structure, iw, nim, count, 0);

        private ACE.Server.WorldObjects.Container SeedContainer()
        {
            var container = FakeVaultWorld.MakeContainer(64);

            world.Containers[container.Guid.Full] = container;

            backend.Vaults.Add(new ShardAccountVault
            {
                Id = 9401,
                AccountId = OwnerAccount,
                ContainerGuid = container.Guid.Full,
                CreatedAt = new DateTime(2026, 1, 1),
            });

            return container;
        }

        private WorldObject StoredBag(uint wcid, int structure, int iw, int nim, int value) =>
            Dress(FakeVaultWorld.MakeSalvageBag(wcid, structure, iw, nim, value));

        private void SeedLedger(uint wcid, long count) =>
            backend.Stacks.Add(new AccountVaultStack { Id = 7600 + (uint)backend.Stacks.Count, AccountId = OwnerAccount, Wcid = wcid, Count = count });

        private static Weenie Template(uint wcid, ItemType itemType, MaterialType material) => new Weenie
        {
            WeenieClassId = wcid,
            PropertiesInt = new Dictionary<PropertyInt, int>
            {
                { PropertyInt.ItemType, (int)itemType },
                { PropertyInt.MaterialType, (int)material },
            },
        };

        private static List<VaultSalvageLine> Select(AccountVaultStore store, MaterialType material = MaterialType.TigerEye)
        {
            Assert.IsTrue(store.TryGetFullSalvageLines(material, out var lines, out var reason), $"selection refused: {reason}");
            return lines;
        }

        /// <summary>The market's rule, applied to the fake listings above.</summary>
        private void WireFakeMarket()
        {
            AccountVaultStore.WithdrawWouldDelistHook = (account, guid, wcid, amount, classId) =>
            {
                if (guid != null)
                    return storedListings.ContainsKey(guid.Value) ? 0 : (int?)null;

                if (classId == null || !classListings.TryGetValue(classId, out var listed))
                    return null;

                var held = (int)HeldOn(classId);

                return held - amount < listed ? Math.Max(held - listed, 0) : (int?)null;
            };

            AccountVaultStore.PreWithdrawHook = (account, guid, wcid, amount, classId) =>
            {
                if (guid != null)
                {
                    if (storedListings.ContainsKey(guid.Value))
                        closed.Add(("s:" + guid.Value.ToString("X8"), amount));

                    return;
                }

                if (classId != null && classListings.TryGetValue(classId, out var listed) && HeldOn(classId) - amount < listed)
                    closed.Add(("c:" + classId, amount));
            };
        }

        private AccountVaultStore liveStore;

        private long HeldOn(string classDisplayId) =>
            liveStore.GetEntries(0, -1).Where(e => e.Kind == VaultEntryKind.Class && e.ClassDisplayId == classDisplayId).Sum(e => e.Count);

        private static int Unlisted(AccountVaultStore store, VaultEntry entry, int amount)
        {
            var free = 0;
            Assert.IsTrue(store.Enqueue(() => free = store.SalvageUnlistedAmount(entry, amount)));
            return free;
        }

        // ------------------------------------------------------------------ selection

        [TestMethod]
        public void FullClassLine_IsSelected_PartialClassLine_IsNot()
        {
            SeedClass(TigerEyeBag, 100, 80, 10, 3);
            SeedClass(TigerEyeBag, 60, 80, 10, 2);

            var lines = Select(NewStore());

            Assert.AreEqual(1, lines.Count, "only the full line");
            Assert.AreEqual(3, lines[0].Count);
            Assert.AreEqual(VaultEntryKind.Class, lines[0].Entry.Kind);
            Assert.AreEqual(3, lines[0].Free, "nothing is listed, so the whole line is free");
        }

        [TestMethod]
        public void HammerRows_AndOtherMaterials_AreNotSelected()
        {
            SeedClass(TigerEyeHammer, 100, 80, 10, 4);
            SeedClass(IronBag, 100, 80, 10, 5);
            SeedClass(TigerEyeBag, 100, 80, 10, 1);

            var lines = Select(NewStore());

            Assert.AreEqual(1, lines.Count);
            Assert.AreEqual(TigerEyeBag, lines[0].Entry.Wcid);
        }

        /// <summary>A probe that the forge's own rule refuses (here: it carries a salvage-tool capacity) is not a bag.</summary>
        [TestMethod]
        public void ClassLine_WhoseProbeIsASalvageTool_IsNotSelected()
        {
            SeedClass(TigerEyeBag, 100, 80, 10, 2);

            world.MaterializeTransform = bag =>
            {
                bag.MaterialType = MaterialType.TigerEye;
                bag.SetProperty(PropertyInt.SalvageToolCharges, 10);
                return bag;
            };

            Assert.AreEqual(0, Select(NewStore()).Count);
        }

        [TestMethod]
        public void ClassLine_WhoseProbeIsAnotherMaterial_IsNotSelected()
        {
            SeedClass(TigerEyeBag, 100, 80, 10, 2);

            world.MaterializeTransform = bag => { bag.MaterialType = MaterialType.Iron; return bag; };

            Assert.AreEqual(0, Select(NewStore()).Count);
        }

        [TestMethod]
        public void ProbesAreDestroyed_OnePerClassLine()
        {
            SeedClass(TigerEyeBag, 100, 80, 10, 2);
            SeedClass(TigerEyeBag, 100, 50, 10, 2);

            var store = NewStore();
            world.ResetClassCalls();
            var destroyedBefore = world.Destroyed.Count;

            Select(store);

            Assert.AreEqual(2, world.MaterializeClassCalls, "one probe per class line");
            Assert.AreEqual(destroyedBefore + 2, world.Destroyed.Count, "every probe is destroyed");
        }

        [TestMethod]
        public void StoredGroup_AndLoneStoredBag_AreSelected_PartialStoredBagIsNot()
        {
            VaultClassTestConfig.Seed(classStorageEnabled: false);

            var container = SeedContainer();

            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeBag, 100, 70, 10, 500)));
            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeBag, 100, 70, 10, 501)));
            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeBag, 100, 90, 10, 502)));
            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeBag, 40, 70, 10, 503)));

            var lines = Select(NewStore());

            Assert.AreEqual(2, lines.Count, "the group of two, and the lone full bag; never the partial");
            Assert.IsTrue(lines[0].Entry.IsGroup, "workmanship 7 sorts before 9");
            Assert.AreEqual(2, lines[0].Count);
            Assert.AreEqual(1, lines[1].Count);
            Assert.IsFalse(lines[1].Entry.IsGroup);
        }

        /// <summary>The owner's ruling: lowest workmanship first, ascending, then by key. Mixed class and stored lines.</summary>
        [TestMethod]
        public void Lines_AreSortedByWorkmanshipAscending_ThenByKey()
        {
            VaultClassTestConfig.Seed(classStorageEnabled: true);

            SeedClass(TigerEyeBag, 100, 80, 10, 1);   // 8.00
            SeedClass(TigerEyeBag, 100, 30, 10, 1);   // 3.00
            SeedClass(TigerEyeBag, 100, 55, 10, 1);   // 5.50
            SeedClass(TigerEyeBag, 100, 100, 10, 1);  // 10.00

            var container = SeedContainer();
            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeBag, 100, 41, 10, 500)));   // 4.10

            var lines = Select(NewStore());

            CollectionAssert.AreEqual(new[] { 300, 410, 550, 800, 1000 }, lines.Select(l => l.Workmanship).ToArray());

            var keys = lines.Select(l => l.SortKey).ToList();
            Assert.IsTrue(keys.All(k => k.StartsWith("c:") || k.StartsWith("s:")));
        }

        /// <summary>
        /// Pins the cross-kind tie order: at equal workmanship a class line ("c:") comes before a stored line ("s:"),
        /// although the store enumerates stored lines first. NOT a discriminating pin for the SortKey tie-break on its
        /// own, because the selection collects class lines before stored ones; see
        /// EqualWorkmanship_ClassLines_AreOrderedByDisplayId_NotByClassKey for that.
        /// </summary>
        [TestMethod]
        public void EqualWorkmanship_StoredAndClassLines_AreOrderedByKey_NotByEnumeration()
        {
            var container = SeedContainer();
            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeBag, 100, 50, 10, 500)));   // 5.00, stored
            SeedClass(TigerEyeBag, 100, 50, 10, 1);                                                  // 5.00, class

            var store = NewStore();

            var enumerated = store.GetEntries(0, -1).Where(e => e.Wcid == TigerEyeBag).Select(e => e.Kind).ToList();
            CollectionAssert.AreEqual(new[] { VaultEntryKind.StoredItem, VaultEntryKind.Class }, enumerated,
                "precondition: the store enumerates the stored line first");

            var lines = Select(store);

            Assert.AreEqual(2, lines.Count);
            Assert.IsTrue(lines.All(l => l.Workmanship == 500));
            Assert.AreEqual(VaultEntryKind.Class, lines[0].Entry.Kind, "\"c:\" sorts before \"s:\"");
            Assert.AreEqual(VaultEntryKind.StoredItem, lines[1].Entry.Kind);
        }

        /// <summary>
        /// The discriminating tie-break pin. The store yields class lines in FIRST-MEMBER CLASS-KEY order, while SortKey
        /// is "c:" plus the DISPLAY id, a different hash. The fixture searches for a renamed bag whose two orders
        /// disagree, so the result is in display-id order only if the SortKey tie-break actually runs.
        /// </summary>
        [TestMethod]
        public void EqualWorkmanship_ClassLines_AreOrderedByDisplayId_NotByClassKey()
        {
            var plain = VaultPartialSalvageCombineTests.Shape(100, 50, 10);
            var plainKey = VaultItemClass.ClassKey(TigerEyeBag, plain, VaultItemClass.ValueExcluded);
            var plainId = VaultCollapse.ClassDisplayId(VaultCollapse.ClassDisplayGroupKey(TigerEyeBag, plain));

            string name = null;

            for (var i = 0; i < 200 && name == null; i++)
            {
                var candidate = $"Renamed {i}";
                var shape = VaultPartialSalvageCombineTests.Shape(100, 50, 10, candidate);
                var key = VaultItemClass.ClassKey(TigerEyeBag, shape, VaultItemClass.ValueExcluded);
                var id = VaultCollapse.ClassDisplayId(VaultCollapse.ClassDisplayGroupKey(TigerEyeBag, shape));

                if (Math.Sign(string.CompareOrdinal(key, plainKey)) != Math.Sign(string.CompareOrdinal(id, plainId)))
                    name = candidate;
            }

            Assert.IsNotNull(name, "precondition: no name whose class-key order disagrees with its display-id order");

            SeedClass(TigerEyeBag, 100, 50, 10, 1);
            SeedClass(TigerEyeBag, 100, 50, 10, 1, name);

            var store = NewStore();

            var enumerated = store.GetEntries(0, -1).Select(e => e.ClassDisplayId).ToList();
            var byKey = enumerated.OrderBy(id => id, StringComparer.Ordinal).ToList();
            CollectionAssert.AreNotEqual(byKey, enumerated, "precondition: the store's own order is not display-id order");

            var lines = Select(store);

            CollectionAssert.AreEqual(byKey.Select(id => "c:" + id).ToList(), lines.Select(l => l.SortKey).ToList());
        }

        /// <summary>A bag with no workmanship at all sorts LAST, as the pack-side forge orders it, not first.</summary>
        [TestMethod]
        public void NoWorkmanship_SortsLast()
        {
            var container = SeedContainer();

            var unworked = FakeVaultWorld.MakeSalvageBag(TigerEyeBag, 100, null, null, 500);
            unworked.MaterialType = MaterialType.TigerEye;
            Assert.IsTrue(container.TryAddToInventory(unworked));

            SeedClass(TigerEyeBag, 100, 100, 10, 1);   // 10.00, the highest real workmanship
            SeedClass(TigerEyeBag, 100, 30, 10, 1);    // 3.00

            var lines = Select(NewStore());

            Assert.AreEqual(3, lines.Count);
            CollectionAssert.AreEqual(new[] { 300, 1000, VaultCollapse.WorkmanshipBucketNone }, lines.Select(l => l.Workmanship).ToArray());
        }

        [TestMethod]
        public void EqualWorkmanship_BreaksTiesByKey()
        {
            SeedClass(TigerEyeBag, 100, 50, 10, 1);   // 5.00
            SeedClass(TigerEyeBag, 100, 100, 20, 1);  // 5.00, a different raw pair: same display line
            SeedClass(TigerEyeBag, 100, 50, 10, 1, name: "Renamed");

            var lines = Select(NewStore());

            Assert.AreEqual(2, lines.Count, "the two raw pairs share one display line; the renamed bag is its own line");
            Assert.IsTrue(lines.All(l => l.Workmanship == 500));
            Assert.IsTrue(string.CompareOrdinal(lines[0].SortKey, lines[1].SortKey) < 0, "ties are in ordinal key order");
        }

        private string SeedClass(uint wcid, int structure, int iw, int nim, long count, string name) =>
            VaultPartialSalvageCombineTests.SeedRow(backend, OwnerAccount, ref nextRowId, wcid, structure, iw, nim, count, 0, name);

        [TestMethod]
        public void EmptyVault_IsTrueWithNoLines()
        {
            var lines = Select(NewStore());

            Assert.AreEqual(0, lines.Count);
        }

        [TestMethod]
        public void NotReady_IsRefusedWithTheStoresReason()
        {
            var container = SeedContainer();
            FakeVaultWorld.SetInventoryLoaded(container, false);

            var store = NewStore();

            Assert.IsFalse(store.TryGetFullSalvageLines(MaterialType.TigerEye, out var lines, out var reason));
            Assert.IsNull(lines);
            Assert.AreEqual(AccountVaultStore.StillLoadingMessage, reason);
        }

        // ------------------------------------------------------------------ every weenie of a material

        [TestMethod]
        public void TwoWeeniesOfOneMaterial_AreBothSelected_AndSortedTogether()
        {
            SeedClass(TigerEyeBag, 100, 80, 10, 1);        // 8.00
            SeedClass(SecondTigerEyeBag, 100, 30, 10, 2);  // 3.00
            SeedClass(TigerEyeBag, 100, 55, 10, 1);        // 5.50
            SeedClass(SecondTigerEyeBag, 100, 100, 10, 1); // 10.00

            var container = SeedContainer();
            Assert.IsTrue(container.TryAddToInventory(StoredBag(SecondTigerEyeBag, 100, 41, 10, 500)));   // 4.10

            var lines = Select(NewStore());

            CollectionAssert.AreEqual(new[] { 300, 410, 550, 800, 1000 }, lines.Select(l => l.Workmanship).ToArray());
            CollectionAssert.AreEqual(new[] { SecondTigerEyeBag, SecondTigerEyeBag, TigerEyeBag, TigerEyeBag, SecondTigerEyeBag },
                lines.Select(l => l.Entry.Wcid).ToArray());
            Assert.AreEqual(2, lines[0].Count, "the counted line of the second weenie keeps its count");
            Assert.AreEqual(VaultEntryKind.StoredItem, lines[1].Entry.Kind);
        }

        /// <summary>One good bag per line kind, beside a Hammer, a part bag and another material's bag of that kind.</summary>
        [TestMethod]
        public void EveryLineKind_RefusesAHammer_APartBag_AndAnotherMaterial()
        {
            SeedClass(TigerEyeBag, 100, 80, 10, 1);
            SeedClass(TigerEyeHammer, 100, 80, 10, 1);
            SeedClass(TigerEyeBag, 60, 70, 10, 1);
            SeedClass(IronBag, 100, 80, 10, 1);

            var container = SeedContainer();
            Assert.IsTrue(container.TryAddToInventory(StoredBag(SecondTigerEyeBag, 100, 70, 10, 500)));
            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeHammer, 100, 70, 10, 501)));
            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeBag, 40, 70, 10, 502)));
            Assert.IsTrue(container.TryAddToInventory(StoredBag(IronBag, 100, 70, 10, 503)));

            SeedLedger(SecondTigerEyeBag, 3);
            SeedLedger(TigerEyeHammer, 2);
            SeedLedger(PartialTigerEyeWeenie, 2);
            SeedLedger(IronBag, 2);

            var store = NewStore();
            Assert.AreEqual(12, store.GetEntries(0, -1).Count, "precondition: twelve separate lines in the vault");

            var lines = Select(store);

            var got = lines.Select(l => (l.Entry.Kind, l.Entry.Wcid, l.Count)).OrderBy(x => (int)x.Kind).ToList();

            CollectionAssert.AreEqual(new[]
            {
                (VaultEntryKind.StoredItem, SecondTigerEyeBag, 1),
                (VaultEntryKind.Ledger, SecondTigerEyeBag, 3),
                (VaultEntryKind.Class, TigerEyeBag, 1),
            }, got);
        }

        /// <summary>
        /// A full bag identical to its template is kept in the stack ledger, not as a biota or a class row. The line is
        /// selected, its probe destroyed, and a withdraw that the pack half refuses puts the rest back on the ledger.
        /// </summary>
        [TestMethod]
        public void LedgerLine_OfAFullBagWeenie_IsSelected_AndAWithdrawReturnsWhatThePackRefuses()
        {
            SeedLedger(SecondTigerEyeBag, 3);

            var store = NewStore();
            var destroyedBefore = world.Destroyed.Count;

            var line = Select(store).Single();

            Assert.AreEqual(VaultEntryKind.Ledger, line.Entry.Kind);
            Assert.AreEqual(3, line.Count);
            Assert.AreEqual(3, line.Free);
            Assert.AreEqual(100, line.Burden);
            Assert.AreEqual(destroyedBefore + 1, world.Destroyed.Count, "the ledger probe is destroyed");

            var accepted = 0;
            var result = VaultPackDelivery.WithdrawAllAndDeliver(store, line.Entry, 3, line.Entry.Kind == VaultEntryKind.Ledger, Owner,
                item => ++accepted <= 1, store.SalvageUnlistedAmount);

            Assert.AreEqual(VaultPackBatchStatus.Returned, result.Status, result.FailReason);
            Assert.AreEqual(1, result.Delivered.Count);
            var row = store.GetEntries(0, -1).Single(e => e.Kind == VaultEntryKind.Ledger);
            Assert.AreEqual(SecondTigerEyeBag, row.Wcid, "the units go back to the row they came from");
            Assert.AreEqual(2L, row.Count, "two went back to the row");
        }

        // ------------------------------------------------------------------ Foolproof bags stay

        private void AssertOnlyTheOrdinaryAquamarineIsSelected(VaultEntryKind kind)
        {
            var store = NewStore();
            Assert.AreEqual(2, store.GetEntries(0, -1).Count, "precondition: a Foolproof line and an ordinary one");

            var line = Select(store, MaterialType.Aquamarine).Single();

            Assert.AreEqual(AquamarineBag, line.Entry.Wcid);
            Assert.AreEqual(kind, line.Entry.Kind);
        }

        [TestMethod]
        [DataRow(FoolproofAquamarine)]
        [DataRow(ForkFoolproof)]
        public void FoolproofClassLine_IsNotSelected(uint foolproof)
        {
            SeedClass(foolproof, 100, 80, 10, 2);
            SeedClass(AquamarineBag, 100, 80, 10, 2);

            AssertOnlyTheOrdinaryAquamarineIsSelected(VaultEntryKind.Class);
        }

        [TestMethod]
        [DataRow(FoolproofAquamarine)]
        [DataRow(ForkFoolproof)]
        public void FoolproofStoredBag_IsNotSelected(uint foolproof)
        {
            var container = SeedContainer();
            Assert.IsTrue(container.TryAddToInventory(StoredBag(foolproof, 100, 70, 10, 500)));
            Assert.IsTrue(container.TryAddToInventory(StoredBag(AquamarineBag, 100, 70, 10, 501)));

            AssertOnlyTheOrdinaryAquamarineIsSelected(VaultEntryKind.StoredItem);
        }

        [TestMethod]
        [DataRow(FoolproofAquamarine)]
        [DataRow(ForkFoolproof)]
        public void FoolproofLedgerRow_IsNotSelected(uint foolproof)
        {
            SeedLedger(foolproof, 2);
            SeedLedger(AquamarineBag, 2);

            AssertOnlyTheOrdinaryAquamarineIsSelected(VaultEntryKind.Ledger);
        }

        // ------------------------------------------------------------------ the template pre-check

        [TestMethod]
        public void TemplateOfAnotherMaterialOrType_IsNotProbed_AndIsReadOncePerWeenie()
        {
            const uint MiscWeenie = 1003297;

            SeedClass(TigerEyeBag, 100, 80, 10, 1);
            SeedClass(TigerEyeBag, 100, 30, 10, 1);
            SeedClass(IronBag, 100, 80, 10, 1);
            SeedClass(IronBag, 100, 30, 10, 1);
            SeedClass(MiscWeenie, 100, 80, 10, 1);
            SeedLedger(IronBag, 2);

            world.Templates[TigerEyeBag] = Template(TigerEyeBag, ItemType.TinkeringMaterial, MaterialType.TigerEye);
            world.Templates[IronBag] = Template(IronBag, ItemType.TinkeringMaterial, MaterialType.Iron);
            world.Templates[MiscWeenie] = Template(MiscWeenie, ItemType.Misc, MaterialType.TigerEye);

            var created = new List<uint>();
            var dress = world.CreateTransform;
            world.CreateTransform = made => { created.Add(made.WeenieClassId); return dress(made); };

            var store = NewStore();
            world.ResetClassCalls();
            world.TemplateLookups.Clear();

            var lines = Select(store);

            Assert.AreEqual(2, lines.Count);
            Assert.AreEqual(2, world.MaterializeClassCalls, "only the two Tiger Eye class lines are probed");
            Assert.AreEqual(0, created.Count, "the Iron ledger line is skipped on its template");
            CollectionAssert.AreEquivalent(new[] { TigerEyeBag, IronBag, MiscWeenie }, world.TemplateLookups.ToArray());
        }

        [TestMethod]
        public void TemplateCouldBeSalvageBag_NeedsTheTypeAndTheMaterial_AndPassesWhenThereIsNoTemplate()
        {
            Assert.IsTrue(AccountVaultStore.TemplateCouldBeSalvageBag(null, MaterialType.TigerEye), "cannot say: the probe decides");
            Assert.IsTrue(AccountVaultStore.TemplateCouldBeSalvageBag(Template(1, ItemType.TinkeringMaterial, MaterialType.TigerEye), MaterialType.TigerEye));
            Assert.IsFalse(AccountVaultStore.TemplateCouldBeSalvageBag(Template(1, ItemType.TinkeringMaterial, MaterialType.Iron), MaterialType.TigerEye));
            Assert.IsFalse(AccountVaultStore.TemplateCouldBeSalvageBag(Template(1, ItemType.Misc, MaterialType.TigerEye), MaterialType.TigerEye));
            Assert.IsFalse(AccountVaultStore.TemplateCouldBeSalvageBag(new Weenie { WeenieClassId = 1 }, MaterialType.TigerEye));
        }

        // ------------------------------------------------------------------ capacity

        private static (int Slots, int Burden) Fit(int upTo, int freeSlots, int availableBurden, params (int Count, int Free, int Burden)[] lines)
        {
            MuleSalvageWithdrawPlanner.MeasureFit(lines, upTo, freeSlots, availableBurden, out var slots, out var burden);
            return (slots, burden);
        }

        [TestMethod]
        public void MeasureFit_CountsEachBagAtItsOwnLinesBurden_InTakeOrder()
        {
            // 100, 100, then 300 each: 600 carries the two light bags and one heavy one (500), not a second (800).
            Assert.AreEqual((5, 3), Fit(5, 100, 600, (2, 2, 100), (3, 3, 300)));
            Assert.AreEqual((5, 2), Fit(5, 100, 499, (2, 2, 100), (3, 3, 300)));
            Assert.AreEqual((2, 5), Fit(5, 2, 10000, (2, 2, 100), (3, 3, 300)));

            // Only the unlisted part of a line is taken, so only it is weighed.
            Assert.AreEqual((4, 4), Fit(4, 100, 1000, (3, 1, 100), (3, 3, 300)));

            Assert.AreEqual((0, 0), Fit(0, 100, 600, (2, 2, 100)));
            Assert.AreEqual((2, 0), Fit(2, 100, -1, (2, 2, 100)), "already overburdened");
        }

        /// <summary>The burden on each line comes off that line's own weenie, so a mixed vault does not overfill.</summary>
        [TestMethod]
        public void MixedBurdenVault_LightFirstHeavyLast_IsClampedByWhatWouldReallyBeTaken()
        {
            burdens[TigerEyeBag] = 100;
            burdens[SecondTigerEyeBag] = 300;

            SeedClass(TigerEyeBag, 100, 30, 10, 2);         // lowest workmanship, light
            SeedClass(SecondTigerEyeBag, 100, 80, 10, 3);   // heavy

            var lines = Select(NewStore());

            CollectionAssert.AreEqual(new[] { 100, 300 }, lines.Select(l => l.Burden).ToArray());

            var shapes = lines.Select(l => (l.Count, l.Free)).ToList();
            var fit = Fit(5, 100, 600, lines.Select(l => (l.Count, l.Free, l.Burden)).ToArray());
            var plan = MuleSalvageWithdrawPlanner.Plan(shapes, fit.Slots, fit.Burden, null);

            CollectionAssert.AreEqual(new[] { 2, 1 }, plan.Takes.ToArray());
            Assert.AreEqual(SalvageTakeClamp.Burden, plan.Clamp);
        }

        // ------------------------------------------------------------------ listing clamp

        [TestMethod]
        public void ClassLine_PartlyListed_FreeIsTheUnlistedRemainder()
        {
            SeedClass(TigerEyeBag, 100, 80, 10, 5);

            var store = liveStore = NewStore();
            var classId = store.GetEntries(0, -1).Single().ClassDisplayId;
            classListings[classId] = 2;
            WireFakeMarket();

            var lines = Select(store);

            Assert.AreEqual(5, lines[0].Count);
            Assert.AreEqual(3, lines[0].Free, "two of five are listed");
            Assert.AreEqual(3, Unlisted(store, lines[0].Entry, 5));
            Assert.AreEqual(2, Unlisted(store, lines[0].Entry, 2), "an ask inside the free part is unchanged");
        }

        [TestMethod]
        public void StoredGroup_Listed_FreeIsZero()
        {
            VaultClassTestConfig.Seed(classStorageEnabled: false);

            var container = SeedContainer();
            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeBag, 100, 70, 10, 500)));
            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeBag, 100, 70, 10, 501)));

            var store = liveStore = NewStore();
            var group = store.GetEntries(0, -1).Single();
            storedListings[group.Guid.Full] = 1;
            WireFakeMarket();

            var lines = Select(store);

            Assert.AreEqual(2, lines[0].Count);
            Assert.AreEqual(0, lines[0].Free, "any withdraw from a listed group closes the listing");
        }

        [TestMethod]
        public void StoredGroup_AnyMemberListedOrUnanswerable_HoldsTheWholeGroupBack()
        {
            VaultClassTestConfig.Seed(classStorageEnabled: false);

            var container = SeedContainer();
            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeBag, 100, 70, 10, 500)));
            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeBag, 100, 70, 10, 501)));
            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeBag, 100, 70, 10, 502)));

            var store = NewStore();
            var group = store.GetEntries(0, -1).Single();
            var last = group.Members[2].Guid.Full;
            var middle = group.Members[1].Guid.Full;

            Assert.AreNotEqual(group.Guid.Full, last, "precondition: the listed member is not the one the group is named by");

            AccountVaultStore.WithdrawWouldDelistHook = (a, g, w, n, c) => g == last ? 0 : (int?)null;
            Assert.AreEqual(0, Unlisted(store, group, 3));

            AccountVaultStore.WithdrawWouldDelistHook = (a, g, w, n, c) =>
                g == middle ? 0 : g == last ? AccountVaultStore.WithdrawGuardUnavailable : (int?)null;
            Assert.AreEqual(AccountVaultStore.WithdrawGuardUnavailable, Unlisted(store, group, 3));

            AccountVaultStore.WithdrawWouldDelistHook = (a, g, w, n, c) => g == last ? throw new InvalidOperationException("boom") : (int?)null;
            Assert.AreEqual(AccountVaultStore.WithdrawGuardUnavailable, Unlisted(store, group, 3));

            AccountVaultStore.WithdrawWouldDelistHook = (a, g, w, n, c) => null;
            Assert.AreEqual(3, Unlisted(store, group, 3), "control: no member listed");
        }

        [TestMethod]
        public void UnlistedAmount_HookThrowsOrCannotTell_IsUnavailable()
        {
            SeedClass(TigerEyeBag, 100, 80, 10, 5);
            var store = NewStore();
            var entry = store.GetEntries(0, -1).Single();

            AccountVaultStore.WithdrawWouldDelistHook = (a, g, w, n, c) => throw new InvalidOperationException("boom");
            Assert.AreEqual(AccountVaultStore.WithdrawGuardUnavailable, Unlisted(store, entry, 5));

            AccountVaultStore.WithdrawWouldDelistHook = (a, g, w, n, c) => AccountVaultStore.WithdrawGuardUnavailable;
            Assert.AreEqual(AccountVaultStore.WithdrawGuardUnavailable, Unlisted(store, entry, 5));

            AccountVaultStore.WithdrawWouldDelistHook = null;
            Assert.AreEqual(5, Unlisted(store, entry, 5), "no market running: nothing to protect");
        }

        /// <summary>
        /// The consumer pin for the OWNER, who TryWithdraw would otherwise auto-delist: a bulk withdraw through the clamp
        /// hands PreWithdrawHook an amount that closes nothing, takes only the unlisted bags, and leaves the listed ones.
        /// </summary>
        [TestMethod]
        public void OwnerBulkWithdraw_ThroughTheClamp_TakesOnlyUnlisted_AndClosesNoListing()
        {
            SeedClass(TigerEyeBag, 100, 80, 10, 5);

            var store = liveStore = NewStore();
            var classId = store.GetEntries(0, -1).Single().ClassDisplayId;
            classListings[classId] = 2;
            WireFakeMarket();

            var line = Select(store).Single();
            var delivered = new List<WorldObject>();

            var result = VaultPackDelivery.WithdrawAllAndDeliver(store, line.Entry, line.Count, false, Owner,
                item => { delivered.Add(item); return true; }, store.SalvageUnlistedAmount);

            Assert.AreEqual(VaultPackBatchStatus.AllDelivered, result.Status);
            Assert.AreEqual(3, result.Requested, "clamped on the queue to the unlisted three");
            Assert.AreEqual(3, delivered.Count);
            Assert.AreEqual(0, closed.Count, $"a listing was closed: {string.Join(", ", closed)}");
            Assert.AreEqual(2L, store.GetEntries(0, -1).Single().Count, "the two listed bags stay in the vault");
        }

        [TestMethod]
        public void OwnerBulkWithdraw_OfAListedGroup_TakesNothing()
        {
            VaultClassTestConfig.Seed(classStorageEnabled: false);

            var container = SeedContainer();
            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeBag, 100, 70, 10, 500)));
            Assert.IsTrue(container.TryAddToInventory(StoredBag(TigerEyeBag, 100, 70, 10, 501)));

            var store = liveStore = NewStore();
            storedListings[store.GetEntries(0, -1).Single().Guid.Full] = 1;
            WireFakeMarket();

            var line = Select(store).Single();
            var packCalls = 0;

            var result = VaultPackDelivery.WithdrawAllAndDeliver(store, line.Entry, line.Count, false, Owner,
                item => { packCalls++; return true; }, store.SalvageUnlistedAmount);

            Assert.AreEqual(VaultPackBatchStatus.Refused, result.Status);
            Assert.IsTrue(result.ClampedToNothing);
            Assert.AreEqual(0, packCalls);
            Assert.AreEqual(0, closed.Count, "the owner's group listing must not be closed");
            Assert.AreEqual(2, container.Inventory.Count, "both bags stay in the vault");
        }
    }
}
