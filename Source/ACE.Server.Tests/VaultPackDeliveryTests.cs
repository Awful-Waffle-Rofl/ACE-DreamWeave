using System;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Shard;
using ACE.Entity.Enum;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

using ShardAccountVault = ACE.Database.Models.Shard.AccountVault;

namespace ACE.Server.Tests
{
    /// <summary>
    /// VaultPackDelivery: the withdraw-then-deliver-to-pack core extracted from the facet restore.
    /// Driven through the store's two seams (FakeVaultBackend / FakeVaultWorld) and the core's
    /// deliverToPack parameter, exactly as AccountVaultStoreTests drives the store, so no live Player,
    /// database or network layer is needed. The Player-bound WithdrawToPack wrapper is one line over
    /// this core and is NOT reached here (a Player cannot be constructed in this harness).
    /// </summary>
    [TestClass]
    public class VaultPackDeliveryTests
    {
        private const uint OwnerAccount = 4101;
        private const uint StrangerAccount = 4102;

        private static readonly VaultActor Owner = new VaultActor(OwnerAccount, 0x50000101, "Packowner");
        private static readonly VaultActor Stranger = new VaultActor(StrangerAccount, 0x50000102, "Notowner");

        private FakeVaultBackend backend;
        private FakeVaultWorld world;

        [TestInitialize]
        public void Setup()
        {
            backend = new FakeVaultBackend();
            world = new FakeVaultWorld();

            Assert.IsTrue(PropertyManager.ModifyLong("account_vault_entry_cap", 100000));
            Assert.IsTrue(PropertyManager.ModifyLong("account_vault_landblock",
                DefaultPropertyManager.DefaultLongProperties["account_vault_landblock"].Item));

            VaultClassTestConfig.Seed();
        }

        private AccountVaultStore NewStore() => new AccountVaultStore(OwnerAccount, backend, world);

        private Container SeedVaultWithOneItem()
        {
            var container = FakeVaultWorld.MakeContainer(4);

            world.Containers[container.Guid.Full] = container;

            backend.Vaults.Add(new ShardAccountVault
            {
                Id = 9101,
                AccountId = OwnerAccount,
                ContainerGuid = container.Guid.Full,
                CreatedAt = new DateTime(2026, 1, 1),
            });

            Assert.IsTrue(container.TryAddToInventory(FakeVaultWorld.MakeStack(8000, 1, 100)), "could not seed a vault item");

            return container;
        }

        private static VaultEntry StoredEntry(AccountVaultStore store) =>
            store.GetEntries(0, int.MaxValue).Single(e => e.Kind == VaultEntryKind.StoredItem);

        private int ReturnRows() => backend.Logs.Count(l => l.Action == (int)AccountVaultAction.Return);

        [TestMethod]
        public void Delivered_ToPack_WhenThePackTakesIt()
        {
            var vault = SeedVaultWithOneItem();
            var store = NewStore();
            var entry = StoredEntry(store);

            WorldObject handed = null;

            var result = VaultPackDelivery.WithdrawAndDeliver(store, entry, 1, false, Owner, null, item => { handed = item; return true; });

            Assert.AreEqual(VaultPackDeliveryStatus.Delivered, result.Status);
            Assert.IsTrue(result.DeliveredToPack);
            Assert.IsNotNull(handed, "the pack delivery must have been offered the object");
            Assert.AreSame(handed, result.Item);
            Assert.IsNull(result.ReturnOutcome, "a delivered object is never returned");
            Assert.AreEqual(0, vault.Inventory.Count, "the item left the vault");
            Assert.AreEqual(0, ReturnRows());
        }

        [TestMethod]
        public void Delivered_ByTryDeliverFirst_SkipsThePack()
        {
            SeedVaultWithOneItem();
            var store = NewStore();
            var entry = StoredEntry(store);

            var packCalls = 0;

            var result = VaultPackDelivery.WithdrawAndDeliver(store, entry, 1, false, Owner, item => true, item => { packCalls++; return true; });

            Assert.AreEqual(VaultPackDeliveryStatus.Delivered, result.Status);
            Assert.IsFalse(result.DeliveredToPack);
            Assert.AreEqual(0, packCalls, "a tryDeliverFirst that took the object must skip the pack delivery");
        }

        /// <summary>
        /// The behavioural half of FacetVaultRestoreOrderingTests.VaultRestore_AttemptsTheEquipBeforeItEverAnnouncesAPackDelivery:
        /// the facet's equip is its tryDeliverFirst, and it must run before the pack delivery announces the object.
        /// </summary>
        [TestMethod]
        public void TryDeliverFirst_RunsBeforeThePack_OnTheSameObject()
        {
            SeedVaultWithOneItem();
            var store = NewStore();
            var entry = StoredEntry(store);

            var order = new System.Collections.Generic.List<string>();
            WorldObject offeredFirst = null, offeredPack = null;

            var result = VaultPackDelivery.WithdrawAndDeliver(store, entry, 1, false, Owner,
                item => { order.Add("first"); offeredFirst = item; return false; },
                item => { order.Add("pack"); offeredPack = item; return true; });

            CollectionAssert.AreEqual(new[] { "first", "pack" }, order);
            Assert.AreSame(offeredFirst, offeredPack);
            Assert.AreEqual(VaultPackDeliveryStatus.Delivered, result.Status);
            Assert.IsTrue(result.DeliveredToPack);
        }

        [TestMethod]
        public void Returned_WhenThePackRefuses_TheItemGoesBackToTheVault()
        {
            var vault = SeedVaultWithOneItem();
            var store = NewStore();
            var entry = StoredEntry(store);

            // tryDeliverFirst declining must fall through to the pack, which then also declines.
            var firstCalls = 0;

            var result = VaultPackDelivery.WithdrawAndDeliver(store, entry, 1, false, Owner, item => { firstCalls++; return false; }, item => false);

            Assert.AreEqual(1, firstCalls);
            Assert.AreEqual(VaultPackDeliveryStatus.Returned, result.Status);
            Assert.AreEqual(VaultReturnOutcome.Returned, result.ReturnOutcome);
            Assert.IsNull(result.WithdrawException);
            Assert.IsNull(result.ReturnException);
            Assert.AreEqual(1, vault.Inventory.Count);
            Assert.IsTrue(vault.Inventory.ContainsKey(result.Item.Guid), "the same object must be back in the vault");
            Assert.AreEqual(1, ReturnRows(), "the return must write its audit row");
        }

        /// <summary>
        /// The ledger arm of the plain failed-delivery path (no throw anywhere): isLedger true must route the
        /// object back through TryReturnWithdrawnToLedger, so the unit lands on the ledger again rather than
        /// being filed as a stored biota (AccountVaultStoreTests.LedgerWithdrawalRolledBack_... for why).
        /// </summary>
        [TestMethod]
        public void Returned_ToTheLedger_WhenALedgerWithdrawalsPackDeliveryFails()
        {
            const uint wcid = 1234;

            backend.Stacks.Add(new AccountVaultStack { Id = 7102, AccountId = OwnerAccount, Wcid = wcid, Count = 3 });

            var store = NewStore();
            var entry = store.GetEntries(0, int.MaxValue).Single(e => e.Kind == VaultEntryKind.Ledger);

            var result = VaultPackDelivery.WithdrawAndDeliver(store, entry, 1, true, Owner, null, item => false);

            Assert.AreEqual(VaultPackDeliveryStatus.Returned, result.Status);
            Assert.AreEqual(VaultReturnOutcome.Returned, result.ReturnOutcome);
            Assert.IsNull(result.WithdrawException);
            Assert.IsNull(result.ReturnException);

            var rows = store.GetEntries(0, -1);
            Assert.AreEqual(1, rows.Count, "the return must go back onto the ledger row, not become a stored-biota entry");
            Assert.AreEqual(VaultEntryKind.Ledger, rows.Single().Kind);
            Assert.AreEqual(3L, rows.Single().Count, "every unit must be back on the ledger");

            Assert.AreEqual(1, backend.Logs.Count(l => l.Action == (int)AccountVaultAction.Withdraw));
            Assert.AreEqual(1, ReturnRows(), "exactly one Return audit row pairs with the withdraw");
        }

        [TestMethod]
        public void Refused_WhenTryWithdrawRefuses_NothingIsDelivered()
        {
            var vault = SeedVaultWithOneItem();
            var store = NewStore();
            var entry = StoredEntry(store);

            var packCalls = 0;

            // A stranger has no access to this vault: TryWithdraw refuses cleanly.
            var result = VaultPackDelivery.WithdrawAndDeliver(store, entry, 1, false, Stranger, null, item => { packCalls++; return true; });

            Assert.AreEqual(VaultPackDeliveryStatus.Refused, result.Status);
            Assert.IsFalse(result.StoreUnavailable);
            Assert.IsFalse(string.IsNullOrEmpty(result.FailReason), "a clean refusal carries the store's reason");
            Assert.IsNull(result.Item);
            Assert.AreEqual(0, packCalls);
            Assert.AreEqual(1, vault.Inventory.Count, "a refused withdraw moves nothing");
        }

        [TestMethod]
        public void Refused_StoreUnavailable_WhenTheStoreWasRetired()
        {
            SeedVaultWithOneItem();
            var store = NewStore();
            var entry = StoredEntry(store);

            Assert.IsTrue(store.TryEvict(store.LastTouchedUnixTime + AccountVaultStore.IdleEvictionSeconds + 1));

            var result = VaultPackDelivery.WithdrawAndDeliver(store, entry, 1, false, Owner, null, item => true);

            Assert.AreEqual(VaultPackDeliveryStatus.Refused, result.Status);
            Assert.IsTrue(result.StoreUnavailable);
            Assert.IsNull(result.FailReason);
        }

        [TestMethod]
        public void Stranded_WhenThePackRefusesAndTheVaultRefusesTheReturn()
        {
            var vault = SeedVaultWithOneItem();
            var store = NewStore();
            var entry = StoredEntry(store);

            // The vault stops being ready between the withdraw and the return, so TryReturnWithdrawn
            // refuses cleanly (AccountVaultStoreTests.ReturnWithdrawn_WhenRefused_WritesNoAuditRow, refusal 1).
            var result = VaultPackDelivery.WithdrawAndDeliver(store, entry, 1, false, Owner, null, item =>
            {
                FakeVaultWorld.SetInventoryLoaded(vault, false);
                return false;
            });

            Assert.AreEqual(VaultPackDeliveryStatus.Stranded, result.Status);
            Assert.AreEqual(VaultReturnOutcome.Refused, result.ReturnOutcome);
            Assert.IsNull(result.ReturnException);
            Assert.IsNotNull(result.Item, "the stranded object must be handed back so the caller can name it");
            Assert.AreEqual(0, ReturnRows());
        }

        [TestMethod]
        public void Threw_WhenTheReturnThrows()
        {
            SeedVaultWithOneItem();
            var store = NewStore();
            var entry = StoredEntry(store);

            // The non-ledger return saves the item after re-adding it; making that save throw is the
            // runtime/DB split TryReturnWithdrawn's remarks describe.
            var result = VaultPackDelivery.WithdrawAndDeliver(store, entry, 1, false, Owner, null, item =>
            {
                world.ThrowFromSaveBiotaCount = 1;
                return false;
            });

            Assert.AreEqual(VaultPackDeliveryStatus.Threw, result.Status);
            Assert.AreEqual(VaultReturnOutcome.Threw, result.ReturnOutcome);
            Assert.IsNotNull(result.ReturnException, "the return's exception must reach the caller to be logged");
            Assert.IsNull(result.WithdrawException, "the withdraw itself did not throw");
        }

        [TestMethod]
        public void Threw_WhenTryWithdrawThrowsWithNothingRecovered()
        {
            SeedVaultWithOneItem();
            var store = NewStore();
            var entry = StoredEntry(store);

            var packCalls = 0;

            // WithdrawItem saves the vault container BEFORE adding the item to `withdrawn`, so a throw
            // there leaves the caller nothing to return.
            world.ThrowFromSaveBiotaCount = 1;

            var result = VaultPackDelivery.WithdrawAndDeliver(store, entry, 1, false, Owner, null, item => { packCalls++; return true; });

            Assert.AreEqual(VaultPackDeliveryStatus.Threw, result.Status);
            Assert.IsNotNull(result.WithdrawException);
            Assert.IsNull(result.ReturnOutcome, "nothing was recovered, so no return was attempted");
            Assert.IsNull(result.Item);
            Assert.AreEqual(0, packCalls);
        }

        [TestMethod]
        public void Returned_WhenTryWithdrawThrowsAfterProducingALedgerObject()
        {
            const uint wcid = 1234;

            backend.Stacks.Add(new AccountVaultStack { Id = 7101, AccountId = OwnerAccount, Wcid = wcid, Count = 1 });

            var store = NewStore();
            var entry = store.GetEntries(0, int.MaxValue).Single(e => e.Kind == VaultEntryKind.Ledger);

            // WithdrawFromLedger debits the ledger and builds the object, THEN reaps the empty row; a
            // throw from the reap leaves a real object in `withdrawn` with TryWithdraw's result unset.
            backend.ThrowFromDeleteEmptyStacksCount = 1;

            var packCalls = 0;

            var result = VaultPackDelivery.WithdrawAndDeliver(store, entry, 1, true, Owner, null, item => { packCalls++; return true; });

            Assert.IsNotNull(result.WithdrawException, "the fixture must reach the throw-after-produce path, or this test proves nothing");
            Assert.AreEqual(VaultReturnOutcome.Returned, result.ReturnOutcome, "the recovered object must go back through the ledger return");
            Assert.AreEqual(VaultPackDeliveryStatus.Returned, result.Status);
            Assert.IsNotNull(result.Item);
            Assert.AreEqual(0, packCalls, "a throwing withdraw must never deliver");
            Assert.AreEqual(1L, store.GetEntries(0, -1).Single(e => e.Kind == VaultEntryKind.Ledger).Count, "the unit must be back on the ledger");
        }

        /// <summary>
        /// A withdraw that produces MORE than one object (a ledger amount above one stack) delivers only the
        /// first, and must send every other one straight back rather than leave it unreferenced. Before the
        /// extras path existed the two extra stacks here were out of the vault and in nobody's hands.
        /// </summary>
        [TestMethod]
        public void Extras_BeyondTheFirstObject_AreReturnedToTheLedger_AndReported()
        {
            const uint wcid = 1235;

            backend.Stacks.Add(new AccountVaultStack { Id = 7103, AccountId = OwnerAccount, Wcid = wcid, Count = 5 });
            world.ItemMaxStackSize = 1;

            var store = NewStore();
            var entry = store.GetEntries(0, int.MaxValue).Single(e => e.Kind == VaultEntryKind.Ledger);

            var packCalls = 0;

            var result = VaultPackDelivery.WithdrawAndDeliver(store, entry, 3, true, Owner, null, item => { packCalls++; return true; });

            Assert.AreEqual(VaultPackDeliveryStatus.Delivered, result.Status);
            Assert.AreEqual(1, packCalls, "only the first object is ever offered for delivery");
            Assert.AreEqual(2, result.ExtraReturns.Count, "both extra stacks must be reported");
            Assert.IsTrue(result.ExtraReturns.All(e => e.Outcome == VaultReturnOutcome.Returned));
            Assert.IsTrue(result.ExtraReturns.All(e => !ReferenceEquals(e.Item, result.Item)));
            Assert.AreEqual(4L, store.GetEntries(0, -1).Single(e => e.Kind == VaultEntryKind.Ledger).Count,
                "5 - 3 withdrawn + 2 returned: exactly the one delivered unit left the ledger");
            Assert.AreEqual(2, ReturnRows(), "one Return audit row per extra");
        }

        [TestMethod]
        public void Extras_AreEmpty_ForASingleObjectWithdraw()
        {
            SeedVaultWithOneItem();
            var store = NewStore();

            var result = VaultPackDelivery.WithdrawAndDeliver(store, StoredEntry(store), 1, false, Owner, null, item => true);

            Assert.AreEqual(VaultPackDeliveryStatus.Delivered, result.Status);
            Assert.AreEqual(0, result.ExtraReturns.Count);
        }

        /// <summary>
        /// A CLASS line's undeliverable object goes back through TryReturnWithdrawnToClass: the class row is
        /// whole again and no stored biota appears. Without the class dispatch (isLedger false routes it to
        /// TryReturnWithdrawn) the item lands as a separate stored entry beside a class row one short.
        /// </summary>
        [TestMethod]
        public void Returned_ToTheClassRow_WhenAClassWithdrawalsPackDeliveryFails()
        {
            SeedVaultWithNoItems();
            world.PristineResult = false;
            world.ClassifyResult = true;

            var store = NewStore();

            for (var i = 0; i < 3; i++)
                DepositOnQueue(store, FakeVaultWorld.MakeSalvageBag(21014, 100, 77, 12, 640));

            var classEntry = store.GetEntries(0, -1).Single();
            Assert.AreEqual(VaultEntryKind.Class, classEntry.Kind, "precondition: the bags folded into one class row");
            Assert.AreEqual(3L, classEntry.Count);

            var result = VaultPackDelivery.WithdrawAndDeliver(store, classEntry, 1, false, Owner, null, item => false);

            Assert.AreEqual(VaultPackDeliveryStatus.Returned, result.Status);
            Assert.AreEqual(VaultReturnOutcome.Returned, result.ReturnOutcome);

            var rows = store.GetEntries(0, -1);
            Assert.AreEqual(1, rows.Count, "the return must go back onto the class row, not become a stored biota");
            Assert.AreEqual(VaultEntryKind.Class, rows.Single().Kind);
            Assert.AreEqual(3L, rows.Single().Count, "the class row must be whole again");
        }

        // ------------------------------------------------------------------ WithdrawAllAndDeliver (bulk salvage)

        /// <summary>Five full bags folded into one class row, for the many-object core.</summary>
        private (AccountVaultStore Store, VaultEntry Line) SeedClassLineOfFive()
        {
            SeedVaultWithNoItems();
            world.PristineResult = false;
            world.ClassifyResult = true;

            var store = NewStore();

            for (var i = 0; i < 5; i++)
                DepositOnQueue(store, FakeVaultWorld.MakeSalvageBag(21014, 100, 77, 12, 640));

            var line = store.GetEntries(0, -1).Single();
            Assert.AreEqual(VaultEntryKind.Class, line.Kind, "precondition: the bags folded into one class row");
            Assert.AreEqual(5L, line.Count);

            return (store, line);
        }

        private static long ClassCount(AccountVaultStore store) =>
            store.GetEntries(0, -1).Where(e => e.Kind == VaultEntryKind.Class).Sum(e => e.Count);

        /// <summary>A stored (unclassed) group of five, so a return can be made to refuse by unloading the vault.</summary>
        private (Container Vault, AccountVaultStore Store, VaultEntry Line) SeedStoredGroupOfFive()
        {
            var container = FakeVaultWorld.MakeContainer(16);

            world.Containers[container.Guid.Full] = container;

            backend.Vaults.Add(new ShardAccountVault
            {
                Id = 9103,
                AccountId = OwnerAccount,
                ContainerGuid = container.Guid.Full,
                CreatedAt = new DateTime(2026, 1, 1),
            });

            for (var i = 0; i < 5; i++)
                Assert.IsTrue(container.TryAddToInventory(FakeVaultWorld.MakeSalvageBag(21014, 100, 77, 12, 640 + i)), "could not seed a group member");

            var store = NewStore();
            var line = store.GetEntries(0, -1).Single();
            Assert.IsTrue(line.IsGroup, "precondition: five equivalent bags are one group row");

            return (container, store, line);
        }

        [TestMethod]
        public void All_DeliversEveryObject_OfAClassLine()
        {
            var (store, line) = SeedClassLineOfFive();
            var delivered = new System.Collections.Generic.List<WorldObject>();

            var result = VaultPackDelivery.WithdrawAllAndDeliver(store, line, 5, false, Owner, item => { delivered.Add(item); return true; });

            Assert.AreEqual(VaultPackBatchStatus.AllDelivered, result.Status);
            Assert.AreEqual(5, result.Requested);
            Assert.AreEqual(5, result.Delivered.Count);
            Assert.AreEqual(5, delivered.Distinct().Count(), "five distinct objects");
            Assert.AreEqual(0, result.Returns.Count);
            Assert.AreEqual(0L, ClassCount(store));
        }

        /// <summary>
        /// The pack refuses the THIRD of five: objects 1-2 are delivered, and 3, 4 and 5 go back to the class row. Bags
        /// are conserved: delivered plus left on the row is five, and nothing is destroyed.
        /// </summary>
        [TestMethod]
        public void PackRefusesTheThird_TheThirdToFifthGoBackToTheClassRow_CountsConserved()
        {
            var (store, line) = SeedClassLineOfFive();
            var offered = 0;

            var result = VaultPackDelivery.WithdrawAllAndDeliver(store, line, 5, false, Owner, item => ++offered <= 2);

            Assert.AreEqual(VaultPackBatchStatus.Returned, result.Status);
            Assert.AreEqual(3, offered, "delivery stops at the first refusal; the 4th and 5th are never offered");
            Assert.AreEqual(2, result.Delivered.Count);
            Assert.AreEqual(3, result.Returns.Count, "the refused object and every one after it");
            Assert.IsTrue(result.Returns.All(r => r.Outcome == VaultReturnOutcome.Returned));
            Assert.AreEqual(3L, ClassCount(store), "three are back on the row");
            Assert.AreEqual(5L, result.Delivered.Count + ClassCount(store), "conservation: delivered + vault = 5");
        }

        [TestMethod]
        public void PackRefusesTheFirst_NothingIsDelivered_AndTheRowIsWhole()
        {
            var (store, line) = SeedClassLineOfFive();

            var result = VaultPackDelivery.WithdrawAllAndDeliver(store, line, 5, false, Owner, item => false);

            Assert.AreEqual(VaultPackBatchStatus.Returned, result.Status);
            Assert.AreEqual(0, result.Delivered.Count);
            Assert.AreEqual(5, result.Returns.Count);
            Assert.AreEqual(5L, ClassCount(store));
        }

        [TestMethod]
        public void GroupLine_PackRefusesTheThird_StoredMembersGoBackToTheVault()
        {
            var (vault, store, line) = SeedStoredGroupOfFive();
            var offered = 0;

            var result = VaultPackDelivery.WithdrawAllAndDeliver(store, line, 5, false, Owner, item => ++offered <= 2);

            Assert.AreEqual(VaultPackBatchStatus.Returned, result.Status);
            Assert.AreEqual(2, result.Delivered.Count);
            Assert.AreEqual(3, vault.Inventory.Count, "three members are back in the vault container");
        }

        [TestMethod]
        public void ReturnRefused_IsStranded()
        {
            var (vault, store, line) = SeedStoredGroupOfFive();
            var offered = 0;

            var result = VaultPackDelivery.WithdrawAllAndDeliver(store, line, 5, false, Owner, item =>
            {
                if (++offered <= 2)
                    return true;

                // The vault stops being ready, so every return refuses cleanly.
                FakeVaultWorld.SetInventoryLoaded(vault, false);
                return false;
            });

            Assert.AreEqual(VaultPackBatchStatus.Stranded, result.Status);
            Assert.AreEqual(2, result.Delivered.Count);
            Assert.AreEqual(3, result.Returns.Count);
            Assert.IsTrue(result.Returns.All(r => r.Outcome == VaultReturnOutcome.Refused));
        }

        [TestMethod]
        public void ReturnThrows_IsThrew_AndLaterObjectsAreStillReturned()
        {
            var (vault, store, line) = SeedStoredGroupOfFive();
            var offered = 0;

            var result = VaultPackDelivery.WithdrawAllAndDeliver(store, line, 5, false, Owner, item =>
            {
                if (++offered <= 2)
                    return true;

                // The first return's trailing save throws; the later ones behave.
                world.ThrowFromSaveBiotaCount = 1;
                return false;
            });

            Assert.AreEqual(VaultPackBatchStatus.Threw, result.Status);
            Assert.AreEqual(3, result.Returns.Count, "a throw on one return does not stop the others");
            Assert.AreEqual(VaultReturnOutcome.Threw, result.Returns[0].Outcome);
            Assert.IsNotNull(result.Returns[0].Thrown);
            Assert.IsTrue(result.Returns.Skip(1).All(r => r.Outcome == VaultReturnOutcome.Returned));
        }

        /// <summary>
        /// A THROW from the pack delivery: the throwing object's state is unknown (it may already be in the pack), so it
        /// is neither delivered nor returned; every later object goes back.
        /// </summary>
        [TestMethod]
        public void PackDeliveryThrows_IsThrew_TheThrowingObjectIsNotReturned_LaterOnesAre()
        {
            var (store, line) = SeedClassLineOfFive();
            var offered = 0;

            var result = VaultPackDelivery.WithdrawAllAndDeliver(store, line, 5, false, Owner, item =>
            {
                if (++offered == 2)
                    throw new InvalidOperationException("fake pack delivery failure");

                return true;
            });

            Assert.AreEqual(VaultPackBatchStatus.Threw, result.Status);
            Assert.IsNotNull(result.DeliverException);
            Assert.IsNotNull(result.DeliverThrewItem);
            Assert.AreEqual(1, result.Delivered.Count);
            Assert.AreEqual(3, result.Returns.Count, "objects 3 to 5");
            Assert.IsFalse(result.Returns.Any(r => ReferenceEquals(r.Item, result.DeliverThrewItem)), "the throwing object must not be returned");
            Assert.AreEqual(3L, ClassCount(store));
        }

        [TestMethod]
        public void WithdrawRefused_NothingMoves()
        {
            var (store, line) = SeedClassLineOfFive();
            var packCalls = 0;

            var result = VaultPackDelivery.WithdrawAllAndDeliver(store, line, 5, false, Stranger, item => { packCalls++; return true; });

            Assert.AreEqual(VaultPackBatchStatus.Refused, result.Status);
            Assert.AreEqual("You do not have permission to use this vault.", result.FailReason);
            Assert.AreEqual(0, packCalls);
            Assert.AreEqual(5L, ClassCount(store));
        }

        [TestMethod]
        public void ClampOnQueue_TakesTheClampedAmount()
        {
            var (store, line) = SeedClassLineOfFive();
            var asked = 0;

            var result = VaultPackDelivery.WithdrawAllAndDeliver(store, line, 5, false, Owner, item => true, (e, a) =>
            {
                Assert.IsTrue(store.IsOnMutationQueue, "the clamp must run inside the withdraw's own queue work item");
                asked = a;
                return 2;
            });

            Assert.AreEqual(5, asked);
            Assert.AreEqual(VaultPackBatchStatus.AllDelivered, result.Status);
            Assert.AreEqual(2, result.Requested);
            Assert.AreEqual(2, result.Delivered.Count);
            Assert.AreEqual(3L, ClassCount(store));
        }

        [TestMethod]
        public void ClampOnQueue_NeverRaisesTheAmount()
        {
            var (store, line) = SeedClassLineOfFive();

            var result = VaultPackDelivery.WithdrawAllAndDeliver(store, line, 2, false, Owner, item => true, (e, a) => 99);

            Assert.AreEqual(2, result.Requested);
            Assert.AreEqual(3L, ClassCount(store));
        }

        [TestMethod]
        public void ClampOnQueue_ZeroOrNegative_NeverCallsTryWithdraw()
        {
            var (store, line) = SeedClassLineOfFive();
            var packCalls = 0;

            var zero = VaultPackDelivery.WithdrawAllAndDeliver(store, line, 5, false, Owner, item => { packCalls++; return true; }, (e, a) => 0);

            Assert.AreEqual(VaultPackBatchStatus.Refused, zero.Status);
            Assert.IsTrue(zero.ClampedToNothing);
            Assert.IsFalse(zero.GuardUnavailable);

            var negative = VaultPackDelivery.WithdrawAllAndDeliver(store, line, 5, false, Owner, item => { packCalls++; return true; }, (e, a) => AccountVaultStore.WithdrawGuardUnavailable);

            Assert.AreEqual(VaultPackBatchStatus.Refused, negative.Status);
            Assert.IsTrue(negative.GuardUnavailable);
            Assert.IsFalse(negative.ClampedToNothing);

            Assert.AreEqual(0, packCalls);
            Assert.AreEqual(5L, ClassCount(store));
            Assert.AreEqual(0, backend.Logs.Count(l => l.Action == (int)AccountVaultAction.Withdraw), "no withdraw was attempted");
        }

        [TestMethod]
        public void StoreRetired_IsUnavailable()
        {
            var (store, line) = SeedClassLineOfFive();

            Assert.IsTrue(store.TryEvict(store.LastTouchedUnixTime + AccountVaultStore.IdleEvictionSeconds + 1), "precondition: the store must retire");

            var result = VaultPackDelivery.WithdrawAllAndDeliver(store, line, 5, false, Owner, item => true);

            Assert.AreEqual(VaultPackBatchStatus.Refused, result.Status);
            Assert.IsTrue(result.StoreUnavailable);
        }

        private void SeedVaultWithNoItems()
        {
            var container = FakeVaultWorld.MakeContainer(16);

            world.Containers[container.Guid.Full] = container;

            backend.Vaults.Add(new ShardAccountVault
            {
                Id = 9102,
                AccountId = OwnerAccount,
                ContainerGuid = container.Guid.Full,
                CreatedAt = new DateTime(2026, 1, 1),
            });
        }

        private static void DepositOnQueue(AccountVaultStore store, WorldObject item)
        {
            var ok = false;
            string failReason = null;

            store.Enqueue(() => ok = store.TryDeposit(item, Owner, out failReason));

            Assert.IsTrue(ok, $"seed deposit refused: {failReason}");
        }
    }
}
