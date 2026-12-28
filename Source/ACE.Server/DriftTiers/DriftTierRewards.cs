using System;
using System.Reflection;

using log4net;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Factories;
using ACE.Server.Knots;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Pvp.Templates;
using ACE.Server.WorldObjects;

namespace ACE.Server.DriftTiers;

/// <summary>Where a reward Fiber ended up.</summary>
public enum DriftFiberDelivery
{
    Pack,

    /// <summary>No pack room even without the burden check: it was put at the player's feet.</summary>
    Ground,

    /// <summary>The PvP template gate refuses gives to this player (the same gate EmoteType.Give applies).</summary>
    Refused,

    /// <summary>Neither the pack nor the ground took it (logged as an Error for an admin reissue).</summary>
    Lost,
}

/// <summary>
/// The Drift Tier completion reward's code half: the <c>GiveFiber</c> emote verb (EmoteType 9005). The rest of the claim (the owed
/// stamp, the 20 h timer, XP, luminance) is ordinary emote content on the claim NPCs: Content/sql/weenies/1008758 (Defense Captain
/// Tulmada) and Content/sql/patches/drift_summoning_late_claim.sql (retail start Tulmada 39420).
/// </summary>
public static class DriftTierRewards
{
    private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

    /// <summary>Told when the Fiber had to go to the ground. {0} = the NPC, {1} = the Fiber's name. Draft text.</summary>
    public const string GroundText = "{0} gives you {1}, but you have no room to carry it. It lies at your feet.";

    /// <summary>The level a reward Fiber is stamped at: the player's current level, never below 1. Pure.</summary>
    public static int FiberLevel(int? playerLevel) => Math.Max(1, playerLevel ?? 1);

    /// <summary>
    /// The delivery order. The claim chain has already erased the owed stamp, so the Fiber must not be lost to a refusal the
    /// InqPackSpace check cannot see (burden: a normal give refuses at 3x burden capacity). Template gate first (refused, exactly as
    /// EmoteType.Give is), then the normal pack add, then the pack without the burden check, then the ground. Pure apart from its
    /// delegates, which are called only as far as needed.
    /// </summary>
    public static DriftFiberDelivery Deliver(Func<string> templateRefusal, Func<bool> toPack, Func<bool> toPackNoBurden, Func<bool> toGround)
    {
        if (templateRefusal() != null)
            return DriftFiberDelivery.Refused;

        if (toPack() || toPackNoBurden())
            return DriftFiberDelivery.Pack;

        return toGround() ? DriftFiberDelivery.Ground : DriftFiberDelivery.Lost;
    }

    /// <summary>
    /// EmoteType.GiveFiber: one Fiber (KnotItems.FiberWcid) stamped by KnotDrops.StampFiber at <see cref="FiberLevel"/> of the player,
    /// delivered by <see cref="Deliver"/>: pack (with, then without the burden check), else at the player's feet with a Tell. Never throws.
    /// </summary>
    public static void GiveFiber(WorldObject emoter, Player player)
    {
        if (emoter == null || player == null)
            return;

        try
        {
            var fiber = WorldObjectFactory.CreateNewWorldObject(KnotItems.FiberWcid);

            if (fiber == null)
            {
                log.Error($"[DRIFTTIER] GiveFiber on {emoter.Name} ({emoter.WeenieClassId}): Fiber wcid {KnotItems.FiberWcid} could not be created for {player.Name}");
                return;
            }

            var level = FiberLevel(player.Level);

            KnotDrops.StampFiber(fiber, level);

            var name = fiber.GetNameWithMaterial(1);
            string refusal = null;

            var outcome = Deliver(
                () => refusal = player.PvpTemplateBlocked(PvpTemplateAction.ReceiveGive, fiber),
                () => player.TryCreateInInventoryWithNetworking(fiber),
                () => player.TryCreateInInventoryWithNetworking(fiber, out _, burdenCheck: false),
                () => player.Location != null && Creature.DropLootInWorld(new[] { fiber }, player.Location, player.Guid));

            switch (outcome)
            {
                case DriftFiberDelivery.Pack:
                    if (!(emoter.GetProperty(PropertyBool.NpcInteractsSilently) ?? false))
                    {
                        player.Session?.Network.EnqueueSend(new GameMessageSystemChat($"{emoter.Name} gives you {name}.", ChatMessageType.Broadcast));
                        player.EnqueueBroadcast(new GameMessageSound(player.Guid, Sound.ReceiveItem));
                    }

                    if (PropertyManager.GetBool("player_receive_immediate_save").Item)
                        player.RushNextPlayerSave(5);
                    break;

                case DriftFiberDelivery.Ground:
                    player.Session?.Network.EnqueueSend(new GameMessageSystemChat(string.Format(GroundText, emoter.Name, name), ChatMessageType.Broadcast));
                    log.Info($"[DRIFTTIER] GiveFiber on {emoter.Name}: {player.Name}'s pack refused a level {level} Fiber; placed at their feet");
                    break;

                case DriftFiberDelivery.Refused:
                    player.SendPvpTemplateRefusal(refusal);
                    log.Warn($"[DRIFTTIER] GiveFiber on {emoter.Name}: the PvP template gate refused {player.Name} a level {level} Fiber");
                    break;

                default:
                    if (!fiber.IsDestroyed)
                        fiber.Destroy();

                    player.Session?.Network.EnqueueSend(new GameMessageSystemChat($"{emoter.Name} tries to give you {name}.", ChatMessageType.Broadcast));
                    log.Error($"[DRIFTTIER] GiveFiber on {emoter.Name} ({emoter.WeenieClassId}): a level {level} Fiber for {player.Name} (0x{player.Guid.Full:X8}) fit neither the pack nor the ground; reissue by hand");
                    break;
            }
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] GiveFiber on {emoter.Name} ({emoter.WeenieClassId}) for {player.Name} threw", ex);
        }
    }
}
