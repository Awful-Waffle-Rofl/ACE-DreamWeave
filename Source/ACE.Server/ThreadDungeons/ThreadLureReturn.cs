using System;
using System.Reflection;

using log4net;

using ACE.Entity.Enum;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WorldObjects;

namespace ACE.Server.ThreadDungeons
{
    /// <summary>
    /// Gives a refused Lure's ITEM back to its creator (Docs/Threads/ENCOUNTER-LURES-DESIGN.md section 5.3, "kill switches
    /// win over a Lure"). Called only from the start's success tail (ThreadDungeonGemHandler.ApplyLureReturn), so a start
    /// refused after the run object exists never returns anything.
    ///
    /// Pack only (rulings, Task 7 fix rounds 1 and 2): no burden check, and never onto the ground. When the pack refuses,
    /// or the item cannot be created, delivery reports it; the start then credits the Lure's price to the creator's banked
    /// notes at once (ThreadLureRefund). The returned line is sent only after the pack took the item. Never throws.
    /// </summary>
    public static class ThreadLureReturn
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>Test seam: creates the Lure item from its wcid.</summary>
        internal static Func<uint, WorldObject> CreateObject = WorldObjectFactory.CreateNewWorldObject;

        /// <summary>
        /// Test seam: runs <c>work</c> on the run owner's OWN action queue (another player's inventory and bank are mutated
        /// only on its holder's queue; see ThreadDungeonManager.EnqueueGemConsume). ThreadLureRefund queues the online bank
        /// credit through it. False when the owner is offline. Production
        /// resolves the online owner and enqueues an ActionEventDelegate; tests run the work inline.
        /// </summary>
        internal static Func<ThreadDungeonRun, Action<Player>, bool> EnqueueOnOwner = ProductionEnqueueOnOwner;

        private static bool ProductionEnqueueOnOwner(ThreadDungeonRun run, Action<Player> work)
        {
            var owner = PlayerManager.GetOnlinePlayer(run.OwnerGuid);

            if (owner == null)
                return false;

            owner.EnqueueAction(new ActionEventDelegate(() => work(owner)));
            return true;
        }

        /// <summary>
        /// The pack-only delivery. <paramref name="refusedLine"/> is told on a pack refusal (null: say nothing; the start
        /// path tells its own line).
        /// </summary>
        public static LureDeliveryResult Deliver(Player player, uint wcid, string line, string refusedLine)
        {
            if (player == null)
                return LureDeliveryResult.PackRefused;

            return DeliverCore($"{player.Name} (0x{player.Guid.Full:X8})", wcid, line, refusedLine,
                item => player.TryCreateInInventoryWithNetworking(item, out _, burdenCheck: false),
                text => player.Session?.Network.EnqueueSend(new GameMessageSystemChat(text, ChatMessageType.Broadcast)));
        }

        /// <summary>
        /// <see cref="Deliver"/> over seams: <paramref name="pack"/> adds the item to the pack, <paramref name="say"/> tells
        /// the player a line. One item, stack size 1. On a pack refusal the item is destroyed, a warning names the player
        /// and wcid, and the player hears <paramref name="refusedLine"/>. An item that cannot be created is NotCreated.
        /// </summary>
        internal static LureDeliveryResult DeliverCore(string who, uint wcid, string line, string refusedLine, Func<WorldObject, bool> pack, Action<string> say)
        {
            WorldObject item = null;
            var packed = false;

            try
            {
                item = wcid == 0 ? null : CreateObject(wcid);

                if (item == null)
                {
                    log.Error($"[DYNDUNGEON] Lure return for {who}: wcid {wcid} could not be created");
                    return LureDeliveryResult.NotCreated;
                }

                // A Lure weenie is a Stackable: exactly one comes back, whatever the weenie's default stack.
                if (item is Stackable && item.StackSize != 1)
                    item.SetStackSize(1);

                packed = pack(item);

                if (packed)
                {
                    Say(say, who, line);
                    log.Info($"[DYNDUNGEON] Lure returned to {who}: wcid {wcid} into the pack");
                    return LureDeliveryResult.Delivered;
                }

                log.Warn($"[DYNDUNGEON] Lure return for {who}: pack refused wcid {wcid}");
                Say(say, who, refusedLine);
                DestroyUnplaced(item, who, wcid);
                return LureDeliveryResult.PackRefused;
            }
            catch (Exception ex)
            {
                log.Error($"[DYNDUNGEON] Lure return for {who}: wcid {wcid} threw", ex);

                // An item that reached a container was delivered; one never created is NotCreated; anything else is
                // destroyed and treated as a refusal (the start then refunds the price to the bank).
                if (packed || item?.ContainerId != null)
                    return LureDeliveryResult.Delivered;

                if (item == null)
                    return LureDeliveryResult.NotCreated;

                DestroyUnplaced(item, who, wcid);
                return LureDeliveryResult.PackRefused;
            }
        }

        /// <summary>Destroys an item that reached no container and no landblock, so nothing is orphaned. Never throws.</summary>
        private static void DestroyUnplaced(WorldObject item, string who, uint wcid)
        {
            try
            {
                if (item != null && !item.IsDestroyed && item.ContainerId == null && item.CurrentLandblock == null)
                    item.Destroy();
            }
            catch (Exception ex)
            {
                log.Error($"[DYNDUNGEON] Lure return for {who}: destroying the unplaced wcid {wcid} threw", ex);
            }
        }

        private static void Say(Action<string> say, string who, string line)
        {
            if (string.IsNullOrEmpty(line))
                return;

            try
            {
                say?.Invoke(line);
            }
            catch (Exception ex)
            {
                log.Error($"[DYNDUNGEON] Lure return line for {who} threw", ex);
            }
        }
    }

    /// <summary>How a Lure return went: into the pack, refused by the pack, or the item could not be created.</summary>
    public enum LureDeliveryResult
    {
        Delivered,
        PackRefused,
        NotCreated,
    }
}
