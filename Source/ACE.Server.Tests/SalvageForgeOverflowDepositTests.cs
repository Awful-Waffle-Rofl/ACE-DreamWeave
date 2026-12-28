using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// SalvageForgeBatch.DepositOverflowCore: a Hammer the pack refused goes into the forger's own vault through
    /// VaultPackDeposit.DepositAndDispose, driven against a REAL AccountVaultStore over FakeVaultBackend /
    /// FakeVaultWorld. This settles the design's open question that TryDepositBatch accepts a FRESH, never-saved,
    /// unparented, newly created Hammer, and pins the three-way answer TryForgeHammer acts on: Deposited (the vault
    /// owns it), NotTaken (provably refused, safe to destroy) and Unknown (must not be destroyed).
    /// Every PropertyManager key read is seeded in Setup and restored in Cleanup.
    /// </summary>
    [TestClass]
    public class SalvageForgeOverflowDepositTests
    {
        private const uint OwnerAccount = 7781;
        private const uint OwnerCharacter = 0x50000781;
        private const uint TigerEyeHammerWcid = 1001918;

        private static readonly VaultActor Owner = new VaultActor(OwnerAccount, OwnerCharacter, "Forgeowner");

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

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyLong("account_vault_entry_cap", DefaultPropertyManager.DefaultLongProperties["account_vault_entry_cap"].Item);
            PropertyManager.ModifyLong("account_vault_landblock", DefaultPropertyManager.DefaultLongProperties["account_vault_landblock"].Item);
            PropertyManager.ModifyBool("account_vault_class_storage", DefaultPropertyManager.DefaultBooleanProperties["account_vault_class_storage"].Item);
            PropertyManager.ModifyBool("account_vault_salvage_combine", DefaultPropertyManager.DefaultBooleanProperties["account_vault_salvage_combine"].Item);
        }

        private AccountVaultStore NewStore() => new AccountVaultStore(OwnerAccount, backend, world);

        /// <summary>
        /// A Tiger Eye Hammer exactly as WorldObjectFactory.CreateNewWorldObject hands it over: every property from the
        /// template (Content/sql/weenies/1001918 Tiger Eye Hammer.sql: ItemType TinkeringMaterial, MaterialType Tiger Eye,
        /// 10/10 charges, SalvageToolCharges 10, burden 100), never saved, in no container and on no body.
        /// </summary>
        private static WorldObject FreshHammer()
        {
            var weenie = new Weenie
            {
                WeenieClassId = TigerEyeHammerWcid,
                WeenieType = WeenieType.Stackable,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    { PropertyInt.ItemType, (int)ItemType.TinkeringMaterial },
                    { PropertyInt.MaterialType, (int)MaterialType.TigerEye },
                    { PropertyInt.StackSize, 1 },
                    { PropertyInt.MaxStackSize, 1 },
                    { PropertyInt.EncumbranceVal, 100 },
                    { PropertyInt.StackUnitEncumbrance, 100 },
                    { PropertyInt.MaxStructure, 10 },
                    { PropertyInt.Structure, 10 },
                    { PropertyInt.SalvageToolCharges, 10 },
                    { PropertyInt.Value, 0 },
                },
                PropertiesString = new Dictionary<PropertyString, string>
                {
                    { PropertyString.Name, "Tiger Eye Hammer" },
                },
            };

            var hammer = new Stackable(weenie, new ObjectGuid(FakeVaultWorld.NextGuid()));

            Assert.IsNull(hammer.ContainerId, "sanity: a fresh Hammer is in no container");
            Assert.IsNull(hammer.WielderId, "sanity: and on no body");
            Assert.IsTrue(SalvageTool.IsSalvageTool(hammer), "sanity: it reads as a Hammer, not a bag");

            return hammer;
        }

        private SalvageForge.HammerOverflowResult Deposit(AccountVaultStore store, WorldObject hammer) =>
            SalvageForgeBatch.DepositOverflowCore(store, () => null, hammer, Owner);

        [TestMethod]
        public void FreshPristineHammer_DepositsToTheLedger()
        {
            world.PristineResult = true;

            var store = NewStore();
            var hammer = FreshHammer();

            Assert.AreEqual(SalvageForge.HammerOverflowResult.Deposited, Deposit(store, hammer));
            Assert.AreEqual(1L, backend.Stacks.Where(s => s.AccountId == OwnerAccount && s.Wcid == TigerEyeHammerWcid).Sum(s => s.Count), "one Hammer on the ledger");
            CollectionAssert.Contains(world.Destroyed, hammer, "a ledgered Hammer is destroyed by the vault, not by the forge");
        }

        [TestMethod]
        public void FreshNonPristineHammer_DepositsAsAStoredItem()
        {
            world.PristineResult = false;

            var store = NewStore();
            var hammer = FreshHammer();

            Assert.AreEqual(SalvageForge.HammerOverflowResult.Deposited, Deposit(store, hammer));
            CollectionAssert.DoesNotContain(world.Destroyed, hammer, "a stored Hammer keeps its biota");
            Assert.IsTrue(store.GetEntries(0, -1).Any(), "the vault holds it");
        }

        [TestMethod]
        public void FullVault_IsNotTaken_AndTheHammerIsLeftForTheForgeToDestroy()
        {
            world.PristineResult = true;

            backend.Stacks.Add(new AccountVaultStack { Id = 9901, AccountId = OwnerAccount, Wcid = 7790, Count = 1 });
            backend.Stacks.Add(new AccountVaultStack { Id = 9902, AccountId = OwnerAccount, Wcid = 7791, Count = 1 });
            Assert.IsTrue(PropertyManager.ModifyLong("account_vault_entry_cap", 2));

            var store = NewStore();
            var hammer = FreshHammer();

            Assert.AreEqual(SalvageForge.HammerOverflowResult.NotTaken, Deposit(store, hammer));
            CollectionAssert.DoesNotContain(world.Destroyed, hammer);
            Assert.AreEqual(0L, backend.Stacks.Where(s => s.Wcid == TigerEyeHammerWcid).Sum(s => s.Count));
            Assert.IsNull(hammer.ContainerId, "still unparented, so TryForgeHammer's destroy is the right disposal");
        }

        [TestMethod]
        public void NoStore_IsNotTaken()
        {
            var hammer = FreshHammer();

            Assert.AreEqual(SalvageForge.HammerOverflowResult.NotTaken, SalvageForgeBatch.DepositOverflowCore(null, () => null, hammer, Owner));
            CollectionAssert.DoesNotContain(world.Destroyed, hammer);
        }

        /// <summary>
        /// Review fix 1: a credit that FAILS partway (not a throw) hands the Hammer back with Commit Unknown, and the
        /// declining hand-back makes that HandBackFailed. Only a provable None may read as NotTaken, or TryForgeHammer
        /// destroys a Hammer the vault may already hold.
        /// </summary>
        [TestMethod]
        public void CreditFailsWithUnknownCommit_IsUnknown_NotNotTaken()
        {
            world.PristineResult = true;
            backend.FailStackBatchAfterGroups = 0;

            var store = NewStore();
            var hammer = FreshHammer();

            Assert.AreEqual(SalvageForge.HammerOverflowResult.Unknown, Deposit(store, hammer));
            CollectionAssert.DoesNotContain(world.Destroyed, hammer);
        }

        [TestMethod]
        public void CreditThrows_IsUnknown_SoTheForgeMustNotDestroyIt()
        {
            world.PristineResult = true;
            backend.ThrowFromStackBatchAfterGroups = 0;

            var store = NewStore();
            var hammer = FreshHammer();

            Assert.AreEqual(SalvageForge.HammerOverflowResult.Unknown, Deposit(store, hammer));
        }
    }
}
