using System;
using System.Collections.Generic;
using System.Linq;

using log4net;

using ACE.Common;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.DriftTiers;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.Knots;
using ACE.Server.Managers;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity
{
    /// <summary>
    /// The Skeleton Vault: a Chest flagged PropertyBool.SkeletonVault that a Skeleton Key (OpensAnyLock) unlocks. The rolled hoard
    /// is placed inside the vault, which only the unlocker may open (Chest.P_DungeonCacheOwnerGuid) until the normal Chest reset
    /// relocks and empties it (on close, or ChestResetInterval seconds after the unlock). The key is spent only once the vault
    /// was unlocked with at least one item stocked.
    /// </summary>
    public static class SkeletonVault
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const string OpenedText = "The Skeleton Key turns and the vault's lock gives way. Its hoard waits inside for five minutes; whatever is left when it closes is lost.";
        public const string RefusedText = "The vault's lock resists. Try again later.";

        /// <summary>Test seam: how a wcid becomes an object.</summary>
        internal static Func<uint, WorldObject> Factory = WorldObjectFactory.CreateNewWorldObject;

        /// <summary>Test seam: the inclusive random draw.</summary>
        internal static Func<int, int, int> NextInclusive = ThreadSafeRandom.Next;

        /// <summary>Test seam: how the rare-find line reaches the world (default: broadcast from the vault).</summary>
        internal static Action<WorldObject, string> RareBroadcast = (vault, text) =>
            vault.EnqueueBroadcast(new GameMessageSystemChat(text, ChatMessageType.System));

        /// <summary>
        /// The existing rare-find convention (Corpse.RareDiscoveredFormat). Only when the roll included the reissued rare and it
        /// actually stocked: the rare is built last, and the caller says whether that last item is in the vault's inventory.
        /// </summary>
        internal static void AnnounceRare(WorldObject vault, string finder, SkeletonVaultPayout.Roll roll, List<WorldObject> items, bool rareStocked)
        {
            if (roll.ReissueRare == null || items.Count == 0 || !rareStocked)
                return;

            var rare = items[items.Count - 1];

            if (rare.WeenieClassId != roll.ReissueRare.Value)
                return;

            RareBroadcast(vault, string.Format(Corpse.RareDiscoveredFormat, finder, rare.Name));
        }

        public static bool IsVault(WorldObject wo) => wo is Chest && wo.GetProperty(PropertyBool.SkeletonVault) == true;

        public enum KeyVerdict { Pay, WrongKey }

        public static KeyVerdict ResolveKey(Key key) => key?.OpensAnyLock == true ? KeyVerdict.Pay : KeyVerdict.WrongKey;

        public enum StockOutcome { Stocked, NothingBuilt, NothingStocked, UnlockRefused }

        private static void DestroyAll(List<WorldObject> items)
        {
            foreach (var item in items)
                item.Destroy();
        }

        /// <summary>
        /// Creates every object of the roll. A null factory result destroys everything built so far and returns an empty list.
        /// With no pinnacle to stamp a Pattern with, nothing is built: the caller refuses the opening and keeps the key.
        /// </summary>
        internal static List<WorldObject> BuildItems(SkeletonVaultPayout.Roll roll, int fiberLevel, IReadOnlyList<PinnacleDef> pinnacles,
            Func<int, int, int> nextInclusive, Func<uint, WorldObject> factory)
        {
            var items = new List<WorldObject>();

            if (roll.Patterns > 0 && (pinnacles == null || pinnacles.Count == 0))
                return items;

            try
            {
                BuildInto(items, roll, fiberLevel, pinnacles, nextInclusive, factory);
            }
            catch
            {
                DestroyAll(items);
                throw;
            }

            return items;
        }

        private static void BuildInto(List<WorldObject> items, SkeletonVaultPayout.Roll roll, int fiberLevel, IReadOnlyList<PinnacleDef> pinnacles,
            Func<int, int, int> nextInclusive, Func<uint, WorldObject> factory)
        {

            bool Add(uint wcid, Action<WorldObject> stamp = null)
            {
                var wo = factory(wcid);

                if (wo == null)
                {
                    log.Error($"[SKELETONVAULT] wcid {wcid} would not create; the opening is refused");
                    DestroyAll(items);
                    items.Clear();
                    return false;
                }

                stamp?.Invoke(wo);
                items.Add(wo);
                return true;
            }

            foreach (var wcid in roll.Hammers)
                if (!Add(wcid)) return;

            foreach (var wcid in roll.Foolproofs)
                if (!Add(wcid)) return;

            for (var i = 0; i < roll.DriftLocks; i++)
                if (!Add(SkeletonVaultPayout.DriftLockWcid)) return;

            for (var i = 0; i < roll.Fibers; i++)
                if (!Add(KnotItems.FiberWcid, wo => KnotDrops.StampFiber(wo, fiberLevel))) return;

            for (var i = 0; i < roll.Patterns; i++)
            {
                var def = pinnacles[nextInclusive(0, pinnacles.Count - 1)];
                if (!Add(KnotItems.PatternWcid, wo => KnotDrops.StampPattern(wo, def))) return;
            }

            if (roll.Dye != null && !Add(roll.Dye.Value)) return;

            if (roll.Mmd > 0 && !Add(SkeletonVaultPayout.MmdWcid, wo => wo.SetStackSize(roll.Mmd))) return;

            if (roll.PromissoryNotes > 0 && !Add(SkeletonVaultPayout.PromissoryNoteWcid, wo => wo.SetStackSize(roll.PromissoryNotes))) return;

            if (roll.ReissueRare != null && !Add(roll.ReissueRare.Value, wo => wo.IconUnderlayId = 0x6005B0C)) return;
        }

        /// <summary>
        /// Stocks the built items into the vault, then unlocks it. An empty list, an all-failed stock or a refused unlock consumes
        /// nothing and leaves no item behind; otherwise the key use is consumed exactly once, after the unlock.
        /// </summary>
        internal static StockOutcome StockCore(List<WorldObject> items, Func<WorldObject, bool> tryStock, Func<bool> unlock,
            Action consumeKeyUse, Action<List<WorldObject>> unstock, out int stocked)
        {
            stocked = 0;

            if (items.Count == 0)
                return StockOutcome.NothingBuilt;

            var inside = new List<WorldObject>();

            try
            {
                foreach (var item in items)
                {
                    if (tryStock(item))
                    {
                        inside.Add(item);
                        continue;
                    }

                    log.Error($"[SKELETONVAULT] {item.Name} (wcid {item.WeenieClassId}) could not be stocked into the vault; destroyed");
                    item.Destroy();
                }

                stocked = inside.Count;

                if (inside.Count == 0)
                    return StockOutcome.NothingStocked;

                if (!unlock())
                {
                    stocked = 0;
                    unstock(inside);
                    DestroyAll(inside);
                    return StockOutcome.UnlockRefused;
                }
            }
            catch
            {
                // Nothing was unlocked or paid for: take back what went in and destroy everything, the key is kept.
                // Every built item, not just those that reported success: an add that threw may already sit in the inventory.
                stocked = 0;
                unstock(items);
                DestroyAll(items);
                throw;
            }

            consumeKeyUse();
            return StockOutcome.Stocked;
        }

        /// <summary>Double-payout guard: the key must still be in the pack and have a use left when the queued action runs.</summary>
        internal static bool KeyStillUsable(Func<bool> inInventory, int? structure)
            => inInventory() && (structure ?? 1) > 0;

        public static void HandleKeyUse(Player player, Key key, WorldObject vault)
        {
            var chain = new ActionChain();

            chain.AddAction(player, () =>
            {
                var error = WeenieError.None;

                try
                {
                    if (ResolveKey(key) == KeyVerdict.WrongKey)
                    {
                        error = WeenieError.KeyDoesntFitThisLock;
                        return;
                    }

                    // Same refusal DriftLockApplicator sends: a key sitting in an open trade window is not spent.
                    if (GreenJadeManager.InTradeWindow(player, key, vault))
                    {
                        error = WeenieError.TradeItemBeingTraded;
                        return;
                    }

                    if (!KeyStillUsable(() => player.FindObject(key.Guid.Full, Player.SearchLocations.MyInventory, out _, out _, out _) != null, (int?)key.Structure))
                    {
                        error = WeenieError.YouCannotUseThatItem;
                        return;
                    }

                    var chest = vault as Chest;

                    if (chest == null)
                    {
                        error = WeenieError.YouCannotUseThatItem;
                        return;
                    }

                    if (chest.IsOpen)
                    {
                        error = WeenieError.YouCannotLockWhatIsOpen;
                        return;
                    }

                    if (!chest.IsLocked)
                    {
                        error = WeenieError.LockAlreadyUnlocked;
                        return;
                    }

                    var roll = SkeletonVaultPayout.RollPayout(NextInclusive);
                    var pinnacles = KnotPinnacles.Available(ThreadDungeonManager.Store);
                    var items = BuildItems(roll, DriftTierRewards.FiberLevel(player.Level), pinnacles, NextInclusive, Factory);

                    var placement = 0;

                    var outcome = StockCore(items,
                        item =>
                        {
                            if (!chest.TryAddToInventory(item, placement))
                                return false;

                            placement++;
                            return true;
                        },
                        () =>
                        {
                            if (chest.Unlock(player.Guid.Full, key) != UnlockResults.UnlockSuccess)
                                return false;

                            try
                            {
                                // Only the unlocker may open the vault while it holds their hoard; Chest.Reset clears this.
                                chest.P_DungeonCacheOwnerGuid = player.Guid.Full;

                                // Covers an unlock that is never followed by an open; Chest.Open sees the pending flag and skips its own.
                                chest.ArmResetTimer();
                                return true;
                            }
                            catch
                            {
                                // Unlocked but not set up: relock like Chest.Reset does and drop the owner stamp.
                                chest.IsLocked = true;
                                chest.P_DungeonCacheOwnerGuid = null;
                                if (!PropertyManager.GetBool("fix_chest_missing_inventory_window").Item)
                                    chest.EnqueueBroadcast(new GameMessagePublicUpdatePropertyBool(chest, PropertyBool.Locked, true));
                                throw;
                            }
                        },
                        () => ConsumeKeyUse(player, key),
                        l =>
                        {
                            foreach (var item in l)
                                chest.TryRemoveFromInventory(item.Guid);
                        },
                        out var stocked);

                    switch (outcome)
                    {
                        case StockOutcome.Stocked:
                            Chat(player, OpenedText);
                            AnnounceRare(vault, player.Name, roll, items, items.Count > 0 && chest.Inventory.ContainsKey(items[items.Count - 1].Guid));
                            log.Info($"[SKELETONVAULT] unlock player={player.Name} stocked={stocked}/{items.Count} items={string.Join(",", items.Select(i => i.WeenieClassId))}");
                            break;
                        default:
                            log.Error($"[SKELETONVAULT] unlock refused for {player.Name}: {outcome} (no available pinnacle for the Pattern, a wcid that would not create, nothing that would stock, or a refused unlock); the key is kept");
                            Chat(player, RefusedText);
                            break;
                    }
                }
                finally
                {
                    // Exactly one UseDone per exit.
                    player.SendUseDoneEvent(error);
                }
            });

            chain.EnqueueChain();
        }

        private static void Chat(Player player, string text)
            => player.Session.Network.EnqueueSend(new GameMessageSystemChat(text, ChatMessageType.Broadcast));

        /// <summary>The Structure arithmetic of UnlockerHelper.ConsumeUnlocker without its "has been unlocked" message.</summary>
        internal static void ConsumeKeyUse(Player player, Key key)
        {
            var unlimitedUses = key.Structure == null || (key.GetProperty(PropertyBool.UnlimitedUse) ?? false);

            if (unlimitedUses)
                return;

            if (key.Structure > 0)
                key.Structure--;
            else
                key.Structure = 0;

            key.Value -= key.StructureUnitValue;

            if (key.Value < 0)
                key.Value = 0;

            if (key.Structure == 0)
            {
                if (!player.TryConsumeFromInventoryWithNetworking(key, 1))
                    log.Warn($"[SKELETONVAULT] TryConsumeFromInventoryWithNetworking failed for {key.Name} (0x{key.Guid}:{key.WeenieClassId}) used by {player.Name} (0x{player.Guid})");
            }
            else
            {
                player.Session.Network.EnqueueSend(new GameMessagePublicUpdatePropertyInt(key, PropertyInt.Structure, (int)key.Structure));
            }
        }
    }
}
