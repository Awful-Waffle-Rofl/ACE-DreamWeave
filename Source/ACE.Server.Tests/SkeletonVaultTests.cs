using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Factories;
using ACE.Server.Knots;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    [TestClass]
    public class SkeletonVaultTests
    {
        private static Func<int, int, int> Seeded(int seed)
        {
            var r = new Random(seed);
            return (a, b) => r.Next(a, b + 1);
        }

        private static uint nextGuid = 0x7F000000;

        private static WorldObject Fake(uint wcid)
        {
            if (wcid == SkeletonVaultPayout.MmdWcid || wcid == SkeletonVaultPayout.PromissoryNoteWcid)
            {
                var stack = new Weenie { WeenieClassId = wcid, WeenieType = WeenieType.Stackable };
                return new Stackable(stack, new ObjectGuid(nextGuid++));
            }

            var weenie = new Weenie { WeenieClassId = wcid, WeenieType = WeenieType.Generic };
            return new GenericObject(weenie, new ObjectGuid(nextGuid++));
        }

        private static Key MakeKey(bool opensAnyLock, string keyCode = null)
        {
            var weenie = new Weenie
            {
                WeenieClassId = 30258,
                WeenieType = WeenieType.Key,
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesString = new Dictionary<PropertyString, string>(),
            };
            if (opensAnyLock) weenie.PropertiesBool[PropertyBool.OpensAnyLock] = true;
            if (keyCode != null) weenie.PropertiesString[PropertyString.KeyCode] = keyCode;
            return new Key(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void AnnounceRare_RareGiven_BroadcastsOneRareDiscoveredLine()
        {
            var saved = SkeletonVault.RareBroadcast;
            var sent = new List<string>();
            SkeletonVault.RareBroadcast = (v, text) => sent.Add(text);

            try
            {
                var rare = Fake(12345);
                rare.Name = "Test Rare";
                var items = new List<WorldObject> { Fake(1), rare };
                var roll = new SkeletonVaultPayout.Roll { ReissueRare = 12345 };

                SkeletonVault.AnnounceRare(null, "Finder", roll, items, true);

                CollectionAssert.AreEqual(new[] { "Finder has discovered the Test Rare!" }, sent);
            }
            finally
            {
                SkeletonVault.RareBroadcast = saved;
            }
        }

        [TestMethod]
        public void AnnounceRare_RareStockedWhileAnotherItemFailed_StillBroadcasts()
        {
            var saved = SkeletonVault.RareBroadcast;
            var sent = new List<string>();
            SkeletonVault.RareBroadcast = (v, text) => sent.Add(text);

            try
            {
                var rare = Fake(12345);
                rare.Name = "Test Rare";
                var items = Items(5);
                items.Add(rare);
                var roll = new SkeletonVaultPayout.Roll { ReissueRare = 12345 };

                // item 3 fails to stock; the rare (built last) goes in
                var inVault = new HashSet<WorldObject>();
                var n = 0;
                SkeletonVault.StockCore(items, i => { if (++n == 3) return false; inVault.Add(i); return true; }, () => true, () => { }, _ => { }, out _);

                SkeletonVault.AnnounceRare(null, "Finder", roll, items, inVault.Contains(items[items.Count - 1]));

                CollectionAssert.AreEqual(new[] { "Finder has discovered the Test Rare!" }, sent);
            }
            finally
            {
                SkeletonVault.RareBroadcast = saved;
            }
        }

        [TestMethod]
        public void AnnounceRare_NoRareOrRareNotGiven_BroadcastsNothing()
        {
            var saved = SkeletonVault.RareBroadcast;
            var sent = new List<string>();
            SkeletonVault.RareBroadcast = (v, text) => sent.Add(text);

            try
            {
                var items = new List<WorldObject> { Fake(1), Fake(12345) };

                SkeletonVault.AnnounceRare(null, "Finder", new SkeletonVaultPayout.Roll(), items, true);
                SkeletonVault.AnnounceRare(null, "Finder", new SkeletonVaultPayout.Roll { ReissueRare = 12345 }, items, false);

                Assert.AreEqual(0, sent.Count);
            }
            finally
            {
                SkeletonVault.RareBroadcast = saved;
            }
        }

        [TestMethod]
        public void RollPayout_10000SeededRolls_EveryCountInRangeAndBothEndsReached()
        {
            var next = Seeded(20261206);
            var hammerCounts = new HashSet<int>();
            var hammerWcids = new HashSet<uint>();
            var allowedHammers = new HashSet<uint> { 1008001, 1001912, 1001910, 1001911 };
            var seen = new Dictionary<string, HashSet<int>>();
            var dyes = new HashSet<uint>();

            void Note(string k, int v) { if (!seen.TryGetValue(k, out var s)) seen[k] = s = new HashSet<int>(); s.Add(v); }

            for (var i = 0; i < 10000; i++)
            {
                var r = SkeletonVaultPayout.RollPayout(next);
                Assert.IsTrue(r.Hammers.Count >= 4 && r.Hammers.Count <= 8);
                hammerCounts.Add(r.Hammers.Count);
                foreach (var h in r.Hammers) { Assert.IsTrue(allowedHammers.Contains(h)); hammerWcids.Add(h); }
                Assert.IsTrue(r.Foolproofs.Count >= 1 && r.Foolproofs.Count <= 3);
                foreach (var f in r.Foolproofs) Assert.IsTrue(FoolproofSalvage.Wcids.Contains(f));
                Assert.IsTrue(r.Fibers >= 2 && r.Fibers <= 5);
                Assert.IsTrue(r.Patterns >= 1 && r.Patterns <= 2);
                Assert.IsTrue(r.Mmd >= 10 && r.Mmd <= 50);
                Assert.IsTrue(r.PromissoryNotes >= 10 && r.PromissoryNotes <= 50);
                Assert.IsNotNull(r.Dye, "every roll pays a dye");
                Assert.IsTrue(SkeletonVaultPayout.DyeWcids.Contains(r.Dye.Value));
                dyes.Add(r.Dye.Value);
                Note("fo", r.Foolproofs.Count); Note("fi", r.Fibers); Note("pa", r.Patterns); Note("mmd", r.Mmd); Note("pn", r.PromissoryNotes);
            }

            Assert.IsTrue(hammerCounts.Contains(4) && hammerCounts.Contains(8));
            Assert.AreEqual(4, hammerWcids.Count);
            Assert.AreEqual(25, dyes.Count, "every Perennial dye is reachable");
            Assert.IsTrue(seen["fo"].Contains(1) && seen["fo"].Contains(3));
            Assert.IsTrue(seen["fi"].Contains(2) && seen["fi"].Contains(5));
            Assert.IsTrue(seen["pa"].Contains(1) && seen["pa"].Contains(2));
            Assert.IsTrue(seen["mmd"].Contains(10) && seen["mmd"].Contains(50));
            Assert.IsTrue(seen["pn"].Contains(10) && seen["pn"].Contains(50));
        }

        [TestMethod]
        public void DyeWcids_AreTheNineRetailAndSixteenForkPerennials()
        {
            var expected = new HashSet<uint> { 30082, 30083, 30085, 30086, 30087, 30088, 30089, 30090, 30091 };
            for (uint w = 1008650; w <= 1008665; w++) expected.Add(w);

            Assert.AreEqual(25, SkeletonVaultPayout.DyeWcids.Count);
            Assert.IsTrue(expected.SetEquals(SkeletonVaultPayout.DyeWcids));
            Assert.IsFalse(SkeletonVaultPayout.DyeWcids.Contains(30084u), "Botched has no recipes");
        }

        [TestMethod]
        public void RollPayout_30000SeededRolls_RareRateNearAThird()
        {
            var next = Seeded(7);
            var hits = 0;

            for (var i = 0; i < 30000; i++)
            {
                var r = SkeletonVaultPayout.RollPayout(next);
                if (r.ReissueRare == null) continue;
                hits++;
                Assert.IsTrue(r.ReissueRare >= 1008400 && r.ReissueRare <= 1008427);
                Assert.AreEqual(4, LootGenerationFactory.GetRareTier(r.ReissueRare.Value));
            }

            var rate = hits / 30000.0;
            Assert.IsTrue(rate >= 0.32 && rate <= 0.34, $"rate {rate}");
        }

        [TestMethod]
        public void RollPayout_NeverRollsARetailTier4GearRare()
        {
            var next = Seeded(99);
            for (var i = 0; i < 5000; i++)
            {
                var r = SkeletonVaultPayout.RollPayout(next);
                if (r.ReissueRare != null) Assert.IsTrue(r.ReissueRare >= 1000000);
            }
        }

        [TestMethod]
        public void ResolveKey_OpensAnyLock_IsPay()
            => Assert.AreEqual(SkeletonVault.KeyVerdict.Pay, SkeletonVault.ResolveKey(MakeKey(true)));

        [TestMethod]
        public void ResolveKey_AnythingButOpensAnyLock_IsWrongKey()
        {
            Assert.AreEqual(SkeletonVault.KeyVerdict.WrongKey, SkeletonVault.ResolveKey(MakeKey(false, "_bohemund's_magic_key_")));
            Assert.AreEqual(SkeletonVault.KeyVerdict.WrongKey, SkeletonVault.ResolveKey(MakeKey(false, "skeletonvault-1008900")));
            Assert.AreEqual(SkeletonVault.KeyVerdict.WrongKey, SkeletonVault.ResolveKey(null));
        }

        private static List<WorldObject> Items(int n) => Enumerable.Range(1, n).Select(i => Fake((uint)i)).ToList();

        [TestMethod]
        public void StockCore_AllItemsFailToStock_KeepsTheKeyDestroysTheItemsAndNeverUnlocks()
        {
            var items = Items(5);
            int unlocks = 0, consumes = 0;

            var outcome = SkeletonVault.StockCore(items, _ => false, () => { unlocks++; return true; }, () => consumes++, _ => { }, out var stocked);

            Assert.AreEqual(SkeletonVault.StockOutcome.NothingStocked, outcome);
            Assert.AreEqual(0, unlocks);
            Assert.AreEqual(0, consumes);
            Assert.AreEqual(0, stocked);
            Assert.IsTrue(items.All(i => i.IsDestroyed));
        }

        [TestMethod]
        public void StockCore_WhenTheUnlockIsRefused_UnstocksAndDestroysTheItemsAndKeepsTheKey()
        {
            var items = Items(4);
            var unstocked = new List<WorldObject>();
            var consumes = 0;

            var outcome = SkeletonVault.StockCore(items, _ => true, () => false, () => consumes++, l => unstocked.AddRange(l), out var stocked);

            Assert.AreEqual(SkeletonVault.StockOutcome.UnlockRefused, outcome);
            Assert.AreEqual(0, consumes);
            Assert.AreEqual(0, stocked);
            Assert.AreEqual(4, unstocked.Count);
            Assert.IsTrue(items.All(i => i.IsDestroyed));
        }

        [TestMethod]
        public void StockCore_WhenOneItemFailsToStock_ConsumesTheKeyExactlyOnceAfterTheUnlock()
        {
            var items = Items(5);
            int n = 0, consumes = 0, unlocks = 0;
            var order = new List<string>();

            var outcome = SkeletonVault.StockCore(items, _ => ++n != 3, () => { unlocks++; order.Add("unlock"); return true; },
                () => { consumes++; order.Add("consume"); }, _ => { }, out var stocked);

            Assert.AreEqual(SkeletonVault.StockOutcome.Stocked, outcome);
            Assert.AreEqual(4, stocked);
            Assert.AreEqual(1, unlocks);
            Assert.AreEqual(1, consumes);
            CollectionAssert.AreEqual(new[] { "unlock", "consume" }, order);
            Assert.IsTrue(items[2].IsDestroyed);
            Assert.IsFalse(items[0].IsDestroyed);
        }

        [TestMethod]
        public void StockCore_EmptyList_IsNothingBuiltAndKeepsTheKey()
        {
            int consumes = 0, unlocks = 0;
            var outcome = SkeletonVault.StockCore(new List<WorldObject>(), _ => true, () => { unlocks++; return true; }, () => consumes++, _ => { }, out var stocked);

            Assert.AreEqual(SkeletonVault.StockOutcome.NothingBuilt, outcome);
            Assert.AreEqual(0, consumes);
            Assert.AreEqual(0, unlocks);
            Assert.AreEqual(0, stocked);
        }

        [TestMethod]
        public void StockCore_WhenStockingThrows_UnstocksDestroysEverythingKeepsTheKeyAndRethrows()
        {
            var items = Items(4);
            int n = 0, consumes = 0, unlocks = 0;
            var unstocked = new List<WorldObject>();

            Assert.ThrowsExactly<InvalidOperationException>(() => SkeletonVault.StockCore(items,
                _ => { if (++n == 3) throw new InvalidOperationException(); return true; },
                () => { unlocks++; return true; }, () => consumes++, l => unstocked.AddRange(l), out _));

            Assert.AreEqual(0, consumes);
            Assert.AreEqual(0, unlocks);
            Assert.AreEqual(4, unstocked.Count, "every built item is unstocked, including the one whose add threw");
            Assert.IsTrue(items.All(i => i.IsDestroyed));
        }

        [TestMethod]
        public void StockCore_WhenTheUnlockThrows_UnstocksEverythingKeepsTheKeyAndRethrows()
        {
            var items = Items(3);
            int consumes = 0;
            var unstocked = new List<WorldObject>();

            Assert.ThrowsExactly<InvalidOperationException>(() => SkeletonVault.StockCore(items, _ => true,
                () => throw new InvalidOperationException(), () => consumes++, l => unstocked.AddRange(l), out _));

            Assert.AreEqual(0, consumes);
            Assert.AreEqual(3, unstocked.Count);
            Assert.IsTrue(items.All(i => i.IsDestroyed));
        }

        private static Chest MakeChest(bool vault)
        {
            var weenie = new Weenie
            {
                WeenieClassId = 1008900,
                WeenieType = WeenieType.Chest,
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
            };
            if (vault) weenie.PropertiesBool[PropertyBool.SkeletonVault] = true;
            return new Chest(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void ArmResetTimer_CalledTwice_LeavesTheResetPendingAndDoesNotRearm()
        {
            var chest = MakeChest(true);
            Assert.IsFalse(chest.ResetMessagePending);

            chest.ArmResetTimer();
            Assert.IsTrue(chest.ResetMessagePending);

            chest.ArmResetTimer();
            Assert.IsTrue(chest.ResetMessagePending);
        }

        [TestMethod]
        public void ClearVaultOwner_ClearsAVaultChestAndLeavesAPlainChestStamped()
        {
            var vault = MakeChest(true);
            vault.P_DungeonCacheOwnerGuid = 0x50000001;
            vault.ClearVaultOwner();
            Assert.IsNull(vault.P_DungeonCacheOwnerGuid);

            var plain = MakeChest(false);
            plain.P_DungeonCacheOwnerGuid = 0x50000002;
            plain.ClearVaultOwner();
            Assert.AreEqual(0x50000002u, plain.P_DungeonCacheOwnerGuid);
        }

        [TestMethod]
        public void HandleKeyUse_Source_StampsTheOwnerArmsTheTimerAndUnlocksBeforeConsuming()
        {
            var src = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/Entity/SkeletonVault.cs");
            var body = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.MethodBody(src,
                "public static void HandleKeyUse(Player player, Key key, WorldObject vault)");

            StringAssert.Contains(body, "chest.P_DungeonCacheOwnerGuid = player.Guid.Full");
            StringAssert.Contains(body, "chest.ArmResetTimer()");

            var open = body.IndexOf("YouCannotLockWhatIsOpen", StringComparison.Ordinal);
            var unlocked = body.IndexOf("LockAlreadyUnlocked", StringComparison.Ordinal);
            var roll = body.IndexOf("RollPayout", StringComparison.Ordinal);
            var unlock = body.IndexOf("chest.Unlock(", StringComparison.Ordinal);
            var consume = body.IndexOf("ConsumeKeyUse(player, key)", StringComparison.Ordinal);

            Assert.IsTrue(open >= 0 && open < unlocked && unlocked < roll, "state refusals come before the roll");
            Assert.IsTrue(unlock >= 0 && consume > unlock, "the key is consumed only after the unlock");

            var core = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.MethodBody(src,
                "internal static StockOutcome StockCore(");
            Assert.IsTrue(core.IndexOf("unlock()", StringComparison.Ordinal) < core.IndexOf("consumeKeyUse()", StringComparison.Ordinal));
        }

        [TestMethod]
        public void OpenedText_IsTheSpecifiedString()
            => Assert.AreEqual("The Skeleton Key turns and the vault's lock gives way. Its hoard waits inside for five minutes; whatever is left when it closes is lost.", SkeletonVault.OpenedText);

        [TestMethod]
        public void BuildItems_NoPinnacles_BuildsNothingAndStockCoreKeepsTheKey()
        {
            var roll = SkeletonVaultPayout.RollPayout(Seeded(5));
            var created = 0;

            var items = SkeletonVault.BuildItems(roll, 10, new List<PinnacleDef>(), Seeded(5), w => { created++; return Fake(w); });

            Assert.AreEqual(0, items.Count);
            Assert.AreEqual(0, created);

            var consumes = 0;
            var outcome = SkeletonVault.StockCore(items, _ => true, () => true, () => consumes++, _ => { }, out _);
            Assert.AreEqual(SkeletonVault.StockOutcome.NothingBuilt, outcome);
            Assert.AreEqual(0, consumes);
        }

        [TestMethod]
        public void BuildItems_ReissueRare_CarriesTheRareUnderlay()
        {
            var roll = new SkeletonVaultPayout.Roll { Patterns = 0, ReissueRare = 1008405 };
            var items = SkeletonVault.BuildItems(roll, 10, new List<PinnacleDef>(), Seeded(1), Fake);

            var rare = items.Single(i => i.WeenieClassId == 1008405);
            Assert.AreEqual(0x6005B0Cu, rare.IconUnderlayId);
        }

        [TestMethod]
        public void BuildItems_HappyPath_BuildsEveryRolledObjectWithItsStamps()
        {
            var roll = new SkeletonVaultPayout.Roll
            {
                Hammers = new List<uint> { 1008001, 1001912 },
                Foolproofs = new List<uint> { 36619 },
                Fibers = 3, Patterns = 2, Mmd = 17, PromissoryNotes = 23, ReissueRare = 1008405, Dye = 1008658,
            };
            var pins = new List<PinnacleDef> { new PinnacleDef { Key = "pinkey", Name = "Pin Name" } };

            var items = SkeletonVault.BuildItems(roll, 42, pins, Seeded(3), Fake);

            Assert.AreEqual(2 + 1 + 1 + 3 + 2 + 1 + 1 + 1 + 1, items.Count);
            Assert.AreEqual(1, items.Count(i => i.WeenieClassId == 1008658), "the rolled dye is built");
            Assert.AreEqual(1008405u, items[items.Count - 1].WeenieClassId, "the rare stays last (AnnounceRare reads the last item)");
            Assert.AreEqual(1, items.Count(i => i.WeenieClassId == SkeletonVaultPayout.DriftLockWcid));
            Assert.AreEqual(17, items.Single(i => i.WeenieClassId == SkeletonVaultPayout.MmdWcid).StackSize);
            Assert.AreEqual(23, items.Single(i => i.WeenieClassId == SkeletonVaultPayout.PromissoryNoteWcid).StackSize);

            var fibers = items.Where(i => i.WeenieClassId == KnotItems.FiberWcid).ToList();
            Assert.AreEqual(3, fibers.Count);
            Assert.IsTrue(fibers.All(f => f.GetProperty(ACE.Entity.Enum.Properties.PropertyInt.KnotLevel) == 42));

            var patterns = items.Where(i => i.WeenieClassId == KnotItems.PatternWcid).ToList();
            Assert.AreEqual(2, patterns.Count);
            Assert.IsTrue(patterns.All(p => p.GetProperty(ACE.Entity.Enum.Properties.PropertyString.PinnacleKey) == "pinkey"));
        }

        [TestMethod]
        public void BuildItems_EveryRollPaysExactlyOneDriftLock()
        {
            var next = Seeded(11);
            var pins = new List<PinnacleDef> { new PinnacleDef { Key = "k", Name = "N" } };
            for (var i = 0; i < 50; i++)
            {
                var roll = SkeletonVaultPayout.RollPayout(next);
                var items = SkeletonVault.BuildItems(roll, 10, pins, next, Fake);
                Assert.AreEqual(1, items.Count(x => x.WeenieClassId == SkeletonVaultPayout.DriftLockWcid));
                Assert.AreEqual(1, items.Count(x => SkeletonVaultPayout.DyeWcids.Contains(x.WeenieClassId)), "exactly one dye is built");
                if (roll.ReissueRare != null)
                    Assert.AreEqual(roll.ReissueRare.Value, items[items.Count - 1].WeenieClassId, "the rare stays last");
            }
        }

        [TestMethod]
        public void BuildItems_NullFactoryResult_DestroysEverythingBuiltSoFar()
        {
            var built = new List<WorldObject>();
            var roll = new SkeletonVaultPayout.Roll { Hammers = new List<uint> { 1, 2, 3 }, Patterns = 0, Fibers = 0, Mmd = 0, PromissoryNotes = 0 };

            var items = SkeletonVault.BuildItems(roll, 1, new List<PinnacleDef>(), Seeded(1), w =>
            {
                if (w == 3) return null;
                var wo = Fake(w); built.Add(wo); return wo;
            });

            Assert.AreEqual(0, items.Count);
            Assert.AreEqual(2, built.Count);
            Assert.IsTrue(built.All(b => b.IsDestroyed));
        }

        [TestMethod]
        public void BuildItems_FactoryThrows_DestroysBuiltAndRethrows()
        {
            var built = new List<WorldObject>();
            var roll = new SkeletonVaultPayout.Roll { Hammers = new List<uint> { 1, 2 }, Patterns = 0, Fibers = 0, Mmd = 0, PromissoryNotes = 0 };

            Assert.ThrowsExactly<InvalidOperationException>(() => SkeletonVault.BuildItems(roll, 1, new List<PinnacleDef>(), Seeded(1), w =>
            {
                if (w == 2) throw new InvalidOperationException();
                var wo = Fake(w); built.Add(wo); return wo;
            }));

            Assert.IsTrue(built.All(b => b.IsDestroyed));
        }

        [TestMethod]
        public void KeyStillUsable_RequiresInventoryAndAUseLeft()
        {
            Assert.IsTrue(SkeletonVault.KeyStillUsable(() => true, 1));
            Assert.IsTrue(SkeletonVault.KeyStillUsable(() => true, null));
            Assert.IsFalse(SkeletonVault.KeyStillUsable(() => true, 0));
            Assert.IsFalse(SkeletonVault.KeyStillUsable(() => false, 1));
        }
    }
}
