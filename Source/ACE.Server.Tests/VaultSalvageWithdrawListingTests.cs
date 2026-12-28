using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Shard;
using ACE.Entity.Enum;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Managers.Market;
using ACE.Server.WorldObjects;

using AccountVaultStack = ACE.Database.Models.Shard.AccountVaultStack;
using ShardAccountVault = ACE.Database.Models.Shard.AccountVault;
using MarketListing = ACE.Server.Managers.Market.MarketListing;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The owner's 2026-11-28 ruling, against the REAL market: a bulk salvage withdraw leaves market-listed salvage in
    /// the vault and never closes a listing, for the owner (whose plain TryWithdraw auto-delists) and for a grantee
    /// alike. Wired exactly as GranteeListedWithdrawTests wires MarketManager's three vault hooks, and driven through the
    /// same two calls HandleActionMuleWithdrawSalvage makes: TryGetFullSalvageLines, then WithdrawAllAndDeliver with
    /// the store's SalvageUnlistedAmount clamp.
    ///
    /// The vault holds a group of three listed Tiger Eye bags (one listing over the group) and one unlisted lone bag at
    /// a different workmanship.
    /// </summary>
    [TestClass]
    public class VaultSalvageWithdrawListingTests
    {
        private const uint OwnerAccount = 9201;
        private const uint OwnerCharacter = 0x50000921;
        private const uint GranteeAccount = 9202;
        private const uint GranteeCharacter = 0x50000922;

        private const uint TigerEyeBag = 21081;

        /// <summary>A second full-bag weenie of the same material, as the Hea bags are.</summary>
        private const uint HeaTigerEyeBag = 1003299;

        /// <summary>The wcid of every bag <see cref="BulkWithdraw"/> delivered.</summary>
        private readonly List<uint> taken = new List<uint>();

        private static readonly VaultActor Owner = new VaultActor(OwnerAccount, OwnerCharacter, "Bulkowner");
        private static readonly VaultActor Grantee = new VaultActor(GranteeAccount, GranteeCharacter, "Bulkuser");
        private static readonly MarketActor Seller = new MarketActor(OwnerAccount, OwnerCharacter, "Bulkowner");

        private FakeVaultBackend backend;
        private FakeVaultWorld world;
        private AccountVaultStore vault;
        private Container container;

        private Action<uint, uint?, uint, int, string> savedPreWithdrawHook;
        private Func<uint, uint?, uint, string, bool> savedIsListedHook;
        private Func<uint, uint?, uint, int, string, int?> savedWouldDelistHook;
        private Func<uint, ACE.Entity.Models.Weenie> savedWeenieLookup;

        [TestInitialize]
        public void Setup()
        {
            MarketManagerTests.SeedMarketTunables();

            Assert.IsTrue(PropertyManager.ModifyLong("account_vault_entry_cap", 100000));
            Assert.IsTrue(PropertyManager.ModifyLong("account_vault_landblock",
                DefaultPropertyManager.DefaultLongProperties["account_vault_landblock"].Item));

            VaultClassTestConfig.Seed();

            savedPreWithdrawHook = AccountVaultStore.PreWithdrawHook;
            savedIsListedHook = AccountVaultStore.IsListedHook;
            savedWouldDelistHook = AccountVaultStore.WithdrawWouldDelistHook;
            savedWeenieLookup = MarketManager.WeenieLookup;
            MarketManager.WeenieLookup = _ => null;

            backend = new FakeVaultBackend();
            world = new FakeVaultWorld
            {
                // A stack ledger line is judged and withdrawn from objects built off the weenie alone: a full bag.
                CreateTransform = made => Bag(made.WeenieClassId, null, 0),
            };
            taken.Clear();

            container = FakeVaultWorld.MakeContainer(255);
            world.Containers[container.Guid.Full] = container;
            backend.Vaults.Add(new ShardAccountVault
            {
                Id = 9971,
                AccountId = OwnerAccount,
                ContainerGuid = container.Guid.Full,
                CreatedAt = new DateTime(2026, 1, 1),
                Kind = AccountVaultStore.VaultContainerKind,
            });

            for (var i = 0; i < 3; i++)
                Assert.IsTrue(container.TryAddToInventory(Bag(70, 640 + i)), "could not seed a group member");

            Assert.IsTrue(container.TryAddToInventory(Bag(90, 700)), "could not seed the lone bag");

            backend.Grants.Add(new AccountVaultGrant
            {
                OwnerAccountId = OwnerAccount, GranteeCharacterGuid = GranteeCharacter, GranteeCharacterName = "Bulkuser", CanWithdraw = true,
            });

            vault = new AccountVaultStore(OwnerAccount, backend, world);
            Assert.IsTrue(vault.IsLoaded, "the owner's store must load");

            var itemStore = new VaultMarketItemStore(account => account == OwnerAccount ? vault : null);

            MarketManager.Initialize(itemStore, new FakeMarketWallet(), new FakeMarketRepository());

            AccountVaultStore.PreWithdrawHook = MarketManager.OnVaultWithdraw;
            AccountVaultStore.IsListedHook = MarketManager.IsListed;
            AccountVaultStore.WithdrawWouldDelistHook = MarketManager.WithdrawWouldDelist;
        }

        [TestCleanup]
        public void Teardown()
        {
            MarketManager.Shutdown();

            AccountVaultStore.PreWithdrawHook = savedPreWithdrawHook;
            AccountVaultStore.IsListedHook = savedIsListedHook;
            AccountVaultStore.WithdrawWouldDelistHook = savedWouldDelistHook;
            MarketManager.WeenieLookup = savedWeenieLookup;

            PropertyManager.ModifyLong("account_vault_entry_cap", DefaultPropertyManager.DefaultLongProperties["account_vault_entry_cap"].Item);
            PropertyManager.ModifyBool("account_vault_class_storage", DefaultPropertyManager.DefaultBooleanProperties["account_vault_class_storage"].Item);
            PropertyManager.ModifyBool("account_vault_salvage_combine", DefaultPropertyManager.DefaultBooleanProperties["account_vault_salvage_combine"].Item);
        }

        private static WorldObject Bag(int iw, int value) => Bag(TigerEyeBag, iw, value);

        private static WorldObject Bag(uint wcid, int? iw, int value)
        {
            var bag = FakeVaultWorld.MakeSalvageBag(wcid, 100, iw, iw == null ? (int?)null : 10, value);
            bag.MaterialType = MaterialType.TigerEye;
            return bag;
        }

        private VaultEntry Group() => vault.GetEntries(0, -1).Single(e => e.IsGroup);

        private MarketListing ListGroup()
        {
            var group = Group();
            var result = MarketManager.List(Seller, group.Guid.Full, TigerEyeBag, 3, 50, MarketChannel.Web);

            Assert.IsTrue(result.Ok, $"listing refused: {result.Error}");
            Assert.AreEqual(MarketListingStatus.Active, MarketManager.GetListing(result.Value.Id).Status, "precondition: the listing is live");

            return result.Value;
        }

        /// <summary>The two calls the Player handler makes, for every line the selection returns, with a pack that takes everything.</summary>
        private int BulkWithdraw(VaultActor actor)
        {
            Assert.IsTrue(vault.TryGetFullSalvageLines(MaterialType.TigerEye, out var lines, out var reason), reason);

            var delivered = 0;

            foreach (var line in lines)
            {
                var result = VaultPackDelivery.WithdrawAllAndDeliver(vault, line.Entry, line.Count, line.Entry.Kind == VaultEntryKind.Ledger, actor,
                    item => { taken.Add(item.WeenieClassId); return true; }, vault.SalvageUnlistedAmount);

                delivered += result.Delivered.Count;

                Assert.IsTrue(result.Status == VaultPackBatchStatus.AllDelivered || (result.Status == VaultPackBatchStatus.Refused && result.ClampedToNothing),
                    $"unexpected status {result.Status}: {result.FailReason}");
            }

            return delivered;
        }

        [TestMethod]
        public void Owner_BulkWithdraw_LeavesTheListedGroup_AndItsListingStands()
        {
            var listing = ListGroup();

            var delivered = BulkWithdraw(Owner);

            Assert.AreEqual(1, delivered, "only the unlisted lone bag comes out");
            Assert.AreEqual(MarketListingStatus.Active, MarketManager.GetListing(listing.Id).Status, "the owner's listing must not be auto-closed");
            Assert.AreEqual(3, container.Inventory.Count, "the three listed bags stay in the vault");
        }

        [TestMethod]
        public void Grantee_BulkWithdraw_LeavesTheListedGroup_AndItsListingStands()
        {
            var listing = ListGroup();

            var delivered = BulkWithdraw(Grantee);

            Assert.AreEqual(1, delivered);
            Assert.AreEqual(MarketListingStatus.Active, MarketManager.GetListing(listing.Id).Status);
            Assert.AreEqual(3, container.Inventory.Count);
        }

        [TestMethod]
        public void ListedStoredBagOfASecondWeenie_StaysInTheVault_WhileTheRestAreTaken()
        {
            var hea = Bag(HeaTigerEyeBag, 80, 900);
            Assert.IsTrue(container.TryAddToInventory(hea));
            vault = new AccountVaultStore(OwnerAccount, backend, world);

            var listed = MarketManager.List(Seller, hea.Guid.Full, HeaTigerEyeBag, 1, 50, MarketChannel.Web);
            Assert.IsTrue(listed.Ok, $"listing refused: {listed.Error}");

            var delivered = BulkWithdraw(Owner);

            Assert.AreEqual(4, delivered, "the four unlisted bags of the first weenie");
            CollectionAssert.DoesNotContain(taken, HeaTigerEyeBag);
            Assert.AreEqual(1, container.Inventory.Count);
            Assert.AreEqual(MarketListingStatus.Active, MarketManager.GetListing(listed.Value.Id).Status);
        }

        [TestMethod]
        public void ListedLedgerBags_StayInTheVault_AndOnlyTheUnlistedRestOfTheRowIsTaken()
        {
            backend.Stacks.Add(new AccountVaultStack { Id = 7701, AccountId = OwnerAccount, Wcid = HeaTigerEyeBag, Count = 5 });
            vault = new AccountVaultStore(OwnerAccount, backend, world);

            var listed = MarketManager.List(Seller, null, HeaTigerEyeBag, 2, 50, MarketChannel.Web);
            Assert.IsTrue(listed.Ok, $"listing refused: {listed.Error}");

            var delivered = BulkWithdraw(Owner);

            Assert.AreEqual(7, delivered, "four stored bags and three of the five on the row");
            Assert.AreEqual(3, taken.Count(w => w == HeaTigerEyeBag));
            Assert.AreEqual(2L, vault.GetEntries(0, -1).Single(e => e.Kind == VaultEntryKind.Ledger).Count);
            Assert.AreEqual(MarketListingStatus.Active, MarketManager.GetListing(listed.Value.Id).Status);
        }

        /// <summary>A listing names one member of its group; a bag returned to the vault can take the front of it.</summary>
        [TestMethod]
        public void ListedGroup_WithAnotherMemberInFront_IsStillLeftInTheVault()
        {
            var listing = ListGroup();
            var listedGuid = Group().Guid.Full;

            Assert.IsTrue(container.TryAddToInventory(Bag(70, 650), 0), "could not put a member in front");
            vault = new AccountVaultStore(OwnerAccount, backend, world);

            Assert.AreNotEqual(listedGuid, Group().Guid.Full, "precondition: the listed bag is no longer the first member");

            var delivered = BulkWithdraw(Owner);

            Assert.AreEqual(1, delivered, "only the unlisted lone bag comes out");
            Assert.AreEqual(4, container.Inventory.Count, "the whole listed group stays");
            Assert.AreEqual(MarketListingStatus.Active, MarketManager.GetListing(listing.Id).Status);
        }

        /// <summary>Control: with no listing, the same calls take all four bags, so the two tests above are not passing on an empty take.</summary>
        [TestMethod]
        public void Control_NoListing_TakesEveryFullBag()
        {
            var delivered = BulkWithdraw(Owner);

            Assert.AreEqual(4, delivered);
            Assert.AreEqual(0, container.Inventory.Count);
        }
    }
}
