using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using log4net;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.WorldObjects;

namespace ACE.Server.DriftTiers;

public enum DriftTomeTake
{
    Taken,
    Missing,
    RunEnded,
}

public enum DriftTurnInDecision
{
    /// <summary>The tier cannot take tomes now (switch off, draft, not Idle, or the NPC is gone): Tell busy, touch nothing.</summary>
    Busy,

    /// <summary>The player lacks at least one tome: Tell missingTomes, touch nothing.</summary>
    MissingTomes,

    /// <summary>Take one of each tome, Tell accepted, arm.</summary>
    Accepted,
}

/// <summary>The player side of a turn-in, as seams (the live one is <see cref="Of"/>).</summary>
internal sealed class DriftTurnInPlayer
{
    public DriftTierStarter Starter { get; init; }
    public Func<uint, int> Held { get; init; }
    public Func<uint, bool> Consume { get; init; }
    public Action<string> Tell { get; init; }

    /// <summary>True while the player has a trade window open (null = never).</summary>
    public Func<bool> Trading { get; init; }

    public static DriftTurnInPlayer Of(WorldObject npc, Player player) => new DriftTurnInPlayer
    {
        Starter = new DriftTierStarter(player.Guid.Full, player.Name),
        Held = player.GetNumInventoryItemsOfWCID,
        Consume = wcid => player.TryConsumeFromInventoryWithNetworking(wcid, 1),
        Tell = text => DriftTierTurnIn.TellFrom(npc, player, text),
        Trading = () => player.IsTrading,
    };
}

/// <summary>
/// The Drift Tier turn-in. Two entry points run the same <see cref="RunArm"/>:
/// <list type="bullet">
/// <item>The GIVE INTERCEPT (<see cref="HandleGive"/>), the normal route: Player.GiveObjectToNPC hands it a give of one of an
/// enabled tier's tomes to that tier's turn-in NPC BEFORE its busy-NPC guard and the emote lookup, with the tome bounced back to the
/// pack. It does not go through the NPC's emotes, so it works while the NPC is busy (EmoteManager.ExecuteEmoteSet drops any set fired on a busy NPC,
/// which is exactly when a raid is clicking the reward Tulmada for the retail reward).</item>
/// <item>The emote verb (EmoteType.DriftTier, Message "&lt;tierId&gt;:arm") for other content uses. It runs only when its emote set
/// runs, so on a busy NPC it does nothing at all; do not rely on it from a Refuse set.</item>
/// </list>
/// Every refusal only Tells; only the Accepted branch takes anything. A player with an open trade is refused (nothing taken).
/// </summary>
public static class DriftTierTurnIn
{
    private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

    public const string ArmVerb = "arm";

    /// <summary>Told instead of any turn-in while the player has a trade open.</summary>
    public const string FinishTradeText = "Finish your trade first.";

    /// <summary>Splits "&lt;tierId&gt;:&lt;verb&gt;". False on anything else. Pure.</summary>
    public static bool TryParseMessage(string message, out string tierId, out string verb)
    {
        tierId = null;
        verb = null;

        if (string.IsNullOrWhiteSpace(message))
            return false;

        var parts = message.Trim().Split(':');

        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
            return false;

        tierId = parts[0].Trim();
        verb = parts[1].Trim().ToLowerInvariant();
        return true;
    }

    /// <summary>
    /// The turn-in decision. Busy wins over MissingTomes, so a player is never told to fetch tomes for a tier that could not
    /// take them anyway. Pure.
    /// </summary>
    public static DriftTurnInDecision Decide(bool masterSwitch, DriftTierDef tier, DriftTierState state, bool npcPresent, Func<uint, int> heldCount)
    {
        if (!masterSwitch || tier == null || tier.IsSummonerOnly || !tier.Enabled || state != DriftTierState.Idle || !npcPresent)
            return DriftTurnInDecision.Busy;

        foreach (var wcid in tier.TurnIn.TomeWcids)
            if (wcid == 0 || heldCount == null || heldCount(wcid) < 1)
                return DriftTurnInDecision.MissingTomes;

        return DriftTurnInDecision.Accepted;
    }

    /// <summary>The live verb, from EmoteManager.ExecuteEmote. Never throws.</summary>
    public static void Execute(WorldObject npc, Player player, string message)
    {
        try
        {
            ExecuteCore(DriftTierManager.Live, npc, player, message);
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] DriftTier emote '{message}' on 0x{npc?.Guid}:{npc?.WeenieClassId} threw", ex);
        }
    }

    private static void ExecuteCore(DriftTierManager manager, WorldObject npc, Player player, string message)
    {
        if (npc == null || player == null)
            return;

        if (!TryParseMessage(message, out var tierId, out var verb) || verb != ArmVerb)
        {
            log.Warn($"[DRIFTTIER] {npc.Name} ({npc.WeenieClassId}): DriftTier emote message '{message}' is not '<tierId>:arm'");
            return;
        }

        var tier = manager?.Store.Get(tierId);

        if (tier == null)
        {
            log.Warn($"[DRIFTTIER] {npc.Name} ({npc.WeenieClassId}): DriftTier emote names unknown tier '{tierId}'");
            return;
        }

        if (tier.IsSummonerOnly)
        {
            log.Warn($"[DRIFTTIER] {npc.Name} ({npc.WeenieClassId}): DriftTier emote names summoner-only tier '{tier.Id}', which has no turn-in; ignored");
            return;
        }

        if (npc.WeenieClassId != tier.TurnIn.NpcWcid)
        {
            log.Warn($"[DRIFTTIER] {npc.Name} ({npc.WeenieClassId}): DriftTier emote for '{tier.Id}' fired by a wcid other than its turnIn.npcWcid {tier.TurnIn.NpcWcid}; ignored");
            return;
        }

        RunArm(manager, tier, npc, DriftTurnInPlayer.Of(npc, player));
    }

    /// <summary>
    /// The turn-in itself, shared by the emote verb and the give intercept: decide, ARM, take the tomes, Tell. Arming first means a
    /// lost race takes nothing. It never looks at the NPC's emote state, so a busy NPC does not stop it. Returns Accepted only when
    /// the tier armed and every tome was taken.
    /// </summary>
    internal static DriftTurnInDecision RunArm(DriftTierManager manager, DriftTierDef tier, WorldObject npc, DriftTurnInPlayer p)
    {
        // A summoner-only tier has no turn-in texts and nothing to arm (MatchGive and ExecuteCore already keep it out).
        if (tier.IsSummonerOnly)
            return DriftTurnInDecision.Busy;

        // Tomes are counted and taken by wcid, which cannot tell a tome in an open trade window from one in the pack.
        if (p.Trading?.Invoke() == true)
        {
            p.Tell(FinishTradeText);
            return DriftTurnInDecision.Busy;
        }

        var decision = Decide(manager.MasterSwitch(), tier, manager.StateOf(tier.Id), !npc.IsDestroyed, p.Held);

        switch (decision)
        {
            case DriftTurnInDecision.Busy:
                p.Tell(tier.TurnIn.Texts.Busy);
                return decision;

            case DriftTurnInDecision.MissingTomes:
                p.Tell(tier.TurnIn.Texts.MissingTomes);
                return decision;
        }

        var request = new DriftTierArmRequest
        {
            NpcGuid = npc.Guid.Full,
            NpcHandle = npc,
            NpcExpiresAt = ExpiryOf(npc),
            AnchorHandle = npc.CurrentLandblock,
            Position = new Position(npc.Location),
            Starter = p.Starter,
        };

        // Arm first: a refused arm (another arm won the slot) has taken nothing.
        if (manager.Arm(tier.Id, request, out var run) != DriftTierArmRefusal.None)
        {
            p.Tell(tier.TurnIn.Texts.Busy);
            return DriftTurnInDecision.Busy;
        }

        switch (TakeTomes(manager, tier, run, p.Consume))
        {
            case DriftTomeTake.Taken:
                p.Tell(tier.TurnIn.Texts.Accepted);
                AnnounceArmed(manager, tier, p.Starter);
                return DriftTurnInDecision.Accepted;

            case DriftTomeTake.Missing:
                p.Tell(tier.TurnIn.Texts.MissingTomes);
                return DriftTurnInDecision.MissingTomes;

            default:
                p.Tell(tier.TurnIn.Texts.Busy);
                return DriftTurnInDecision.Busy;
        }
    }

    /// <summary>
    /// The tier's announcements.armed line, filled ({tier}, {player}) and sent through the manager's Announce seam (live: the same
    /// server-wide channel and Discord relay as announcements.start). Only RunArm's Accepted branch calls it, so a refusal or a
    /// lost race never announces. A tier without the line announces nothing. Never throws.
    /// </summary>
    internal static void AnnounceArmed(DriftTierManager manager, DriftTierDef tier, DriftTierStarter starter)
    {
        var line = tier?.Announcements?.Armed;

        if (string.IsNullOrWhiteSpace(line))
            return;

        try
        {
            manager.Environment.Announce(DriftDefenseRules.Fill(line, tier.DisplayName, starter?.Name));
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] {tier.Id}: the armed announcement threw", ex);
        }
    }

    // ---- the give intercept --------------------------------------------------------------------------------------------

    /// <summary>
    /// The enabled tier a give of <paramref name="itemWcid"/> to <paramref name="npcWcid"/> turns in to: the item is one of the
    /// tier's tomes and the NPC is its turn-in NPC. Null otherwise (a draft tier never intercepts, so its NPC keeps its retail
    /// behaviour). First match in id order. Pure.
    /// </summary>
    public static DriftTierDef MatchGive(DriftTierStore store, uint npcWcid, uint itemWcid)
    {
        if (store == null || npcWcid == 0 || itemWcid == 0)
            return null;

        foreach (var tier in store.Tiers)
            if (tier.Enabled && !tier.IsSummonerOnly && tier.TurnIn.NpcWcid == npcWcid && tier.TurnIn.TomeWcids.Contains(itemWcid))
                return tier;

        return null;
    }

    /// <summary>True when Player.GiveObjectToNPC must hand this give to <see cref="HandleGive"/> instead of the NPC's emotes.</summary>
    public static bool IsTurnInGive(WorldObject npc, WorldObject item)
        => npc != null && item != null && MatchGive(DriftTierManager.Live?.Store, npc.WeenieClassId, item.WeenieClassId) != null;

    /// <summary>
    /// The give intercept (Player.GiveObjectToNPC, ahead of the emote lookup). The caller has already bounced the tome back to the
    /// pack. Runs the turn-in directly, so it works while the NPC is busy with other players' emotes (a Refuse emote set fired then
    /// is dropped by EmoteManager.ExecuteEmoteSet). Never throws.
    /// </summary>
    public static void HandleGive(Player player, WorldObject npc, WorldObject item)
    {
        try
        {
            if (player != null && npc != null && item != null)
                HandleGiveCore(DriftTierManager.Live, npc, item.WeenieClassId, DriftTurnInPlayer.Of(npc, player));
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] give of {item?.WeenieClassId} to 0x{npc?.Guid}:{npc?.WeenieClassId} threw", ex);
        }
    }

    /// <summary>The give intercept below the Player: null when the give is not a turn-in, else the turn-in's result.</summary>
    internal static DriftTurnInDecision? HandleGiveCore(DriftTierManager manager, WorldObject npc, uint itemWcid, DriftTurnInPlayer p)
    {
        var tier = MatchGive(manager?.Store, npc?.WeenieClassId ?? 0, itemWcid);

        return tier == null ? null : RunArm(manager, tier, npc, p);
    }

    /// <summary>
    /// Takes one of each tome for the run just armed, recording each tome on the run the moment it is consumed, so an Abort that
    /// lands between two takes refunds what was already taken. A consume that fails aborts the run (refunding what was taken).
    /// A tome consumed after the run was ended elsewhere is refunded on its own and taking stops. Pure apart from its delegates.
    /// </summary>
    internal static DriftTomeTake TakeTomes(DriftTierManager manager, DriftTierDef tier, DriftTierRun run, Func<uint, bool> consume)
    {
        var taken = new List<uint>();

        if (tier.IsSummonerOnly)
            return DriftTomeTake.Missing;

        foreach (var wcid in tier.TurnIn.TomeWcids)
        {
            if (!consume(wcid))
            {
                // Counted a moment ago on this same thread, so this should not happen; undo the arm and refund what was taken.
                manager.End(tier.Id, DriftTierEndReason.Abort, $"could not take tome {wcid} from {run.Starter?.Name}", run.RunId);
                return DriftTomeTake.Missing;
            }

            taken.Add(wcid);

            if (!manager.NoteTomesTaken(tier.Id, run.RunId, taken))
            {
                // The run ended between the previous note and this consume: its refund could not include this tome.
                manager.Environment.Refund.Refund(tier, run.Starter, new[] { wcid }, "run ended during the turn-in");
                return DriftTomeTake.RunEnded;
            }
        }

        return DriftTomeTake.Taken;
    }

    /// <summary>
    /// When <paramref name="npc"/>'s lifespan ends: its own Lifespan from its creation, else its generator's (the Summoning's
    /// reward Tulmada 39387 has none; its Rewards generator 72832 has Lifespan 180 and GeneratorDestructionType Destroy). Null when
    /// neither has one.
    /// </summary>
    internal static DateTime? ExpiryOf(WorldObject npc)
        => LifespanEnd(npc?.CreationTimestamp, npc?.Lifespan) ?? LifespanEnd(npc?.Generator?.CreationTimestamp, npc?.Generator?.Lifespan);

    /// <summary>creation + lifespan, as WorldObject.GetRemainingLifespan computes it. Null unless both are set. Pure.</summary>
    internal static DateTime? LifespanEnd(int? creationTimestamp, int? lifespan)
        => creationTimestamp.HasValue && lifespan.HasValue
            ? ACE.Common.Time.GetDateTimeFromTimestamp(creationTimestamp.Value).AddSeconds(lifespan.Value)
            : null;

    internal static void TellFrom(WorldObject npc, Player player, string text)
    {
        if (!string.IsNullOrEmpty(text))
            player.Session?.Network.EnqueueSend(new GameEventTell(npc, text, player, ChatMessageType.Tell));
    }
}
