using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using log4net;

using ACE.Database;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WorldObjects;

namespace ACE.Server.DriftTiers;

/// <summary>What happens to a pending stamp found at login.</summary>
public enum DriftLoginRefundAction
{
    /// <summary>No pending stamp, or it belongs to a run of this tier that is still armed or active for this character.</summary>
    None,

    /// <summary>The run settled (Success or Fail) while this character was away: the tomes were spent, so only the stamp goes.</summary>
    ErasePending,

    /// <summary>No live run and no settlement on record: the run was aborted (a crash, a restart, an offline abort). Refund, then erase.</summary>
    RefundAndErase,
}

/// <summary>Where one refunded tome ended up.</summary>
public enum DriftTomeDelivery
{
    Pack,

    /// <summary>The pack refused it, so it was put at the character's feet.</summary>
    Ground,

    /// <summary>
    /// The character already holds as many of this wcid as its Unique limit allows (one held at a time), so the returned copy was put at
    /// their feet instead of in the pack: nothing is lost, and they can pick it up once they no longer hold the other.
    /// </summary>
    GroundAlreadyHeld,

    /// <summary>Neither the pack nor the ground took it (logged as an Error for an admin reissue).</summary>
    Lost,
}

/// <summary>The pure decisions of the tome escrow.</summary>
public static class DriftTierRefundRules
{
    // Player-facing text (draft, 2026-12-01; not in TEXT.md). ASCII only, each well under 255 chars.
    public const string ReturnedText = "The Drift recedes before Captain Tulmada could spend your Drifted rituals. They have been returned to you.";
    public const string GroundText = "Your pack is full, so {0} of your returned Drifted rituals lie at your feet.";
    public const string AlreadyHeldText = "You already carry a copy of {0} of your returned Drifted rituals, so those lie at your feet.";
    public const string LostText = "{0} of your Drifted rituals could not be returned. Please tell an admin.";

    /// <summary>The login decision. A live run of this tier started by this character keeps its stamp; otherwise a settlement on record erases it alone, and anything else is refunded. Pure.</summary>
    public static DriftLoginRefundAction AtLogin(bool hasPending, bool liveRunIsMine, bool settled)
    {
        if (!hasPending || liveRunIsMine)
            return DriftLoginRefundAction.None;

        return settled ? DriftLoginRefundAction.ErasePending : DriftLoginRefundAction.RefundAndErase;
    }

    /// <summary>True when <paramref name="run"/> (the tier's current run, armed or active) was started by <paramref name="characterId"/>. Pure.</summary>
    public static bool LiveRunIsMine(DriftTierRun run, uint characterId)
        => run != null && run.Starter != null && run.Starter.CharacterId == characterId;

    /// <summary>
    /// The tomes a login refund returns: every assigned tome of the tier. The pending stamp is written when the FIRST tome is recorded
    /// and the turn-in takes all of them in one synchronous pass, so a stamp that outlived its run stands for the whole set. Pure.
    /// </summary>
    public static IReadOnlyList<uint> LoginTomes(DriftTierDef tier)
        => (tier?.TurnIn?.TomeWcids ?? new List<uint>()).Where(w => w != 0).ToList();

    /// <summary>
    /// One tome: when the character already holds its Unique limit (a positive Unique, the one-held rule) it goes straight to the ground
    /// at their feet (the pack would refuse a second copy); else the pack, else the ground; else lost. Pure apart from its delegates,
    /// which are called only as far as needed.
    /// </summary>
    public static DriftTomeDelivery Deliver(int held, int? uniqueMax, Func<bool> toPack, Func<bool> toGround)
    {
        if (uniqueMax.HasValue && uniqueMax.Value > 0 && held >= uniqueMax.Value)
            return toGround() ? DriftTomeDelivery.GroundAlreadyHeld : DriftTomeDelivery.Lost;

        if (toPack())
            return DriftTomeDelivery.Pack;

        if (toGround())
            return DriftTomeDelivery.Ground;

        return DriftTomeDelivery.Lost;
    }

    /// <summary>The tier ids in a <c>PropertyString.DriftTierSettled</c> value (comma-separated, case-insensitive, blanks dropped). Pure.</summary>
    public static IReadOnlyList<string> ParseSettled(string value)
        => (value ?? "").Split(',').Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The marker with <paramref name="tierId"/> added (once). Pure.</summary>
    public static string AddSettled(string value, string tierId)
        => string.Join(",", ParseSettled(value).Append(tierId).Distinct(StringComparer.OrdinalIgnoreCase));

    /// <summary>The marker without <paramref name="tierId"/>; null when nothing is left (the property is then removed). Pure.</summary>
    public static string RemoveSettled(string value, string tierId)
    {
        var rest = ParseSettled(value).Where(t => !string.Equals(t, tierId, StringComparison.OrdinalIgnoreCase)).ToList();
        return rest.Count == 0 ? null : string.Join(",", rest);
    }

    /// <summary>The lines a refund tells the character, in order. Empty when nothing was refunded. Pure.</summary>
    public static IReadOnlyList<string> Lines(IReadOnlyList<DriftTomeDelivery> outcomes)
    {
        var lines = new List<string>();

        if (outcomes == null || outcomes.Count == 0)
            return lines;

        var ground = outcomes.Count(o => o == DriftTomeDelivery.Ground);
        var held = outcomes.Count(o => o == DriftTomeDelivery.GroundAlreadyHeld);
        var lost = outcomes.Count(o => o == DriftTomeDelivery.Lost);

        if (outcomes.Any(o => o != DriftTomeDelivery.Lost))
            lines.Add(ReturnedText);

        if (ground > 0)
            lines.Add(string.Format(GroundText, ground));

        if (held > 0)
            lines.Add(string.Format(AlreadyHeldText, held));

        if (lost > 0)
            lines.Add(string.Format(LostText, lost));

        return lines;
    }
}

/// <summary>One character, as the escrow sees it. The live one is <see cref="DriftTierRefund.LivePlayer"/>; tests build their own.</summary>
public sealed class DriftRefundPlayer
{
    public uint CharacterId { get; init; }
    public string Name { get; init; }
    public Func<uint, int> Held { get; init; } = _ => 0;

    /// <summary>The wcid's Unique limit (PropertyInt.Unique), or null when it has none.</summary>
    public Func<uint, int?> UniqueOf { get; init; } = _ => null;

    /// <summary>Makes one of the wcid in the pack. False (nothing made) when the pack refuses it.</summary>
    public Func<uint, bool> ToPack { get; init; } = _ => false;

    /// <summary>Makes one of the wcid at the character's feet. False when there is no ground to put it on.</summary>
    public Func<uint, bool> ToGround { get; init; } = _ => false;

    public Action<string> Tell { get; init; } = _ => { };
    public Func<string, bool> HasQuest { get; init; } = _ => false;
    public Action<string> Stamp { get; init; } = _ => { };
    public Action<string> Erase { get; init; } = _ => { };

    /// <summary>The durable settlement marker (PropertyString.DriftTierSettled), or null.</summary>
    public Func<string> SettledMarker { get; init; } = () => null;

    /// <summary>Writes the marker; null removes it.</summary>
    public Action<string> SetSettledMarker { get; init; } = _ => { };
}

/// <summary>
/// The live tome escrow (implements <see cref="IDriftTierRefund"/>; DriftTierManager.LiveEnvironment wires <see cref="Live"/>).
///
/// THE PENDING STAMP. The tier's <c>stamps.pending</c> quest stamp is written on the starter the moment the turn-in records its first
/// tome (OnTomesTaken, inside the tier lock, on the turn-in's own thread, so it is ordered before any End of that run). It goes away
/// when the run settles (Success or Fail: the tomes were spent, no refund) or after an Abort's refund. A stamp that outlives its run
/// (a crash, a restart, an Abort while the starter was offline) is refunded at the next login (<see cref="ScheduleOnLogin"/>), unless
/// a live run of that tier is still theirs.
///
/// ONLINE vs OFFLINE. Every write to an online character runs on that character's own action queue and does its refund AND its erase
/// in one action, so a queue that never runs (a logout) leaves the stamp for the login to settle and nothing is paid twice. An offline
/// character (or one logging out, or any during a server shutdown) gets NO write here at all: an edit to an offline character is
/// overwritten at its login, so the stamp itself is the deferred record.
///
/// SETTLED WHILE AWAY. A run that settles while its starter cannot take a queued write (offline, logging out, or a shutdown: a deploy
/// inside the claim window ends the won run as Success) is remembered twice: in memory (<see cref="IsSettled"/>) and DURABLY, as the
/// tier id in the character's PropertyString.DriftTierSettled, written on the stored record the way Player.GrantArenaBloodOffline
/// writes Blood (OfflinePlayer.SetProperty + save), or on the still-loaded Player during a shutdown (saved by the logout). The login
/// pass reads either, erases the pending stamp WITHOUT a refund, and clears both. A restart therefore cannot turn spent tomes into a
/// refund.
/// </summary>
public sealed class DriftTierRefund : IDriftTierRefund
{
    private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

    /// <summary>Seconds after entering the world before a pending stamp is looked at (the delay the owed-Blood and Knot login passes use).</summary>
    public const float LoginDelaySeconds = 5.0f;

    public static DriftTierRefund Live { get; } = new DriftTierRefund();

    private readonly object gate = new object();
    private readonly HashSet<(string TierId, uint CharacterId)> settled = new HashSet<(string, uint)>();

    /// <summary>The character if it can take a write now (online, not logging out, no shutdown); else null. Test seam.</summary>
    internal Func<uint, DriftRefundPlayer> Online { get; init; } = LiveOnline;

    /// <summary>Runs an action on the character's own action queue. Test seam (tests run it inline).</summary>
    internal Action<uint, Action> RunOnPlayer { get; init; } = LiveRunOnPlayer;

    /// <summary>The tier's current run (armed or active), or null. Test seam.</summary>
    internal Func<string, DriftTierRun> RunOf { get; init; } = id => DriftTierManager.Live?.RunOf(id);

    /// <summary>
    /// Adds the tier to the character's durable settlement marker when no queued write can reach them. False when no record could be
    /// written (logged). Test seam; production is <see cref="LiveMarkSettledDurable"/>.
    /// </summary>
    internal Func<uint, string, bool> MarkSettledDurable { get; init; } = LiveMarkSettledDurable;

    // ---- IDriftTierRefund ---------------------------------------------------------------------------------------------

    /// <summary>Inside the tier lock, on the turn-in's thread: stamp pending on the (online) starter, and drop any old settlement for them.</summary>
    public void OnTomesTaken(DriftTierDef tier, DriftTierStarter starter)
    {
        var pending = tier?.Stamps?.Pending;

        if (string.IsNullOrEmpty(pending) || starter == null)
            return;

        lock (gate)
            settled.Remove((tier.Id, starter.CharacterId));

        var p = Online(starter.CharacterId);

        // A new run's escrow must not be erased by an older run's durable settlement.
        if (p != null)
            ClearMarker(p, tier.Id);

        if (p == null)
        {
            log.Warn($"[DRIFTTIER] {tier.Id}: {starter.Name} took no pending stamp (not online at the turn-in); a crash before this run settles strands their tomes");
            return;
        }

        if (!p.HasQuest(pending))
            p.Stamp(pending);
    }

    /// <summary>Abort: refund <paramref name="tomeWcids"/> to an online starter now; an offline one is refunded at login by the pending stamp.</summary>
    public void Refund(DriftTierDef tier, DriftTierStarter starter, IReadOnlyList<uint> tomeWcids, string reason)
    {
        if (tier == null || starter == null)
            return;

        var tomes = (tomeWcids ?? Array.Empty<uint>()).Where(w => w != 0).ToList();

        if (Online(starter.CharacterId) == null)
        {
            log.Warn($"[DRIFTTIER] {tier.Id}: refund of [{string.Join(", ", tomes)}] to {starter.Name} (0x{starter.CharacterId:X8}) deferred to their next login through {tier.Stamps?.Pending} ({reason}); if they hold no such stamp, reissue by hand");
            return;
        }

        RunOnPlayer(starter.CharacterId, () =>
        {
            // Re-read on the player's own thread: the queue may run after a logout began.
            var p = Online(starter.CharacterId);

            if (p == null)
            {
                log.Warn($"[DRIFTTIER] {tier.Id}: {starter.Name} went offline before the refund ran; their next login refunds through {tier.Stamps?.Pending} ({reason})");
                return;
            }

            Grant(tier, p, tomes, reason);
        });
    }

    /// <summary>Success or Fail: the tomes were spent. Record the settlement, and erase an online starter's stamp on their queue.</summary>
    public void OnSettled(DriftTierDef tier, DriftTierStarter starter, DriftTierEndReason reason)
    {
        var pending = tier?.Stamps?.Pending;

        if (string.IsNullOrEmpty(pending) || starter == null)
            return;

        lock (gate)
            settled.Add((tier.Id, starter.CharacterId));

        if (Online(starter.CharacterId) == null)
        {
            var durable = MarkSettledDurable(starter.CharacterId, tier.Id);
            log.Info($"[DRIFTTIER] {tier.Id}: run settled {reason} while {starter.Name} is away; their login erases {pending} without a refund ({(durable ? "durable marker written" : "IN MEMORY ONLY: no record to write")})");
            return;
        }

        RunOnPlayer(starter.CharacterId, () =>
        {
            var p = Online(starter.CharacterId);

            if (p == null)
            {
                // Went offline before the queue ran: the durable marker carries the settlement to the login.
                MarkSettledDurable(starter.CharacterId, tier.Id);
                return;
            }

            ErasePendingUnlessLive(tier, p);
            ClearMarker(p, tier.Id);

            lock (gate)
                settled.Remove((tier.Id, starter.CharacterId));
        });
    }

    // ---- the login pass -----------------------------------------------------------------------------------------------

    /// <summary>True while a settlement for (tier, character) is waiting for that character's login.</summary>
    public bool IsSettled(string tierId, uint characterId)
    {
        lock (gate)
            return settled.Contains((tierId, characterId));
    }

    /// <summary>
    /// On the character's own thread: every tier in <paramref name="store"/> with a pending stamp is settled per
    /// <see cref="DriftTierRefundRules.AtLogin"/>. Returns what was done per tier id (tiers with no stamp are left out).
    /// </summary>
    public IReadOnlyDictionary<string, DriftLoginRefundAction> ApplyAtLogin(DriftTierStore store, DriftRefundPlayer p)
    {
        var done = new Dictionary<string, DriftLoginRefundAction>(StringComparer.OrdinalIgnoreCase);

        if (store == null || p == null)
            return done;

        foreach (var tier in store.Tiers)
        {
            var pending = tier?.Stamps?.Pending;

            if (string.IsNullOrEmpty(pending))
                continue;

            var hasPending = p.HasQuest(pending);
            var mine = DriftTierRefundRules.LiveRunIsMine(RunOf(tier.Id), p.CharacterId);

            bool wasSettled;

            lock (gate)
            {
                wasSettled = settled.Contains((tier.Id, p.CharacterId));

                if (!mine)
                    settled.Remove((tier.Id, p.CharacterId));
            }

            // The durable marker survives a restart the in-memory set does not.
            wasSettled |= DriftTierRefundRules.ParseSettled(p.SettledMarker()).Contains(tier.Id, StringComparer.OrdinalIgnoreCase);

            if (!mine)
                ClearMarker(p, tier.Id);

            var action = DriftTierRefundRules.AtLogin(hasPending, mine, wasSettled);

            switch (action)
            {
                case DriftLoginRefundAction.ErasePending:
                    p.Erase(pending);
                    log.Info($"[DRIFTTIER] {tier.Id}: {p.Name} logged in after their run settled; {pending} erased, no refund");
                    break;

                case DriftLoginRefundAction.RefundAndErase:
                    Grant(tier, p, DriftTierRefundRules.LoginTomes(tier), "pending stamp at login");
                    break;
            }

            if (hasPending)
                done[tier.Id] = action;
        }

        return done;
    }

    /// <summary>Login (WorldManager): a few seconds in, on the player's own chain, settle any pending stamp. No-op without a live manager.</summary>
    public static void ScheduleOnLogin(Player player)
    {
        if (player == null || DriftTierManager.Live == null)
            return;

        var chain = new ActionChain();
        chain.AddDelaySeconds(LoginDelaySeconds);
        chain.AddAction(player, () =>
        {
            try
            {
                var manager = DriftTierManager.Live;

                if (manager?.Environment.Refund is DriftTierRefund escrow && !player.IsLoggingOut)
                    escrow.ApplyAtLogin(manager.Store, LivePlayer(player));
            }
            catch (Exception ex)
            {
                log.Error($"[DRIFTTIER] {player.Name} (0x{player.Guid.Full:X8}): the login tome escrow pass threw", ex);
            }
        });
        chain.EnqueueChain();
    }

    // ---- shared -------------------------------------------------------------------------------------------------------

    /// <summary>On the character's own thread: deliver each tome, tell the character, and erase the stamp unless a live run is theirs.</summary>
    private void Grant(DriftTierDef tier, DriftRefundPlayer p, IReadOnlyList<uint> tomes, string reason)
    {
        var outcomes = new List<DriftTomeDelivery>();

        foreach (var wcid in tomes)
        {
            var outcome = DriftTierRefundRules.Deliver(p.Held(wcid), p.UniqueOf(wcid), () => p.ToPack(wcid), () => p.ToGround(wcid));
            outcomes.Add(outcome);

            if (outcome == DriftTomeDelivery.Lost)
                log.Error($"[DRIFTTIER] {tier.Id}: tome {wcid} for {p.Name} (0x{p.CharacterId:X8}) could not be made in their pack or at their feet; reissue by hand ({reason})");
        }

        foreach (var line in DriftTierRefundRules.Lines(outcomes))
            p.Tell(line);

        ErasePendingUnlessLive(tier, p);

        log.Info($"[DRIFTTIER] {tier.Id}: refunded {p.Name} (0x{p.CharacterId:X8}) [{string.Join(", ", tomes.Zip(outcomes, (w, o) => $"{w}:{o}"))}] ({reason})");
    }

    private static void ClearMarker(DriftRefundPlayer p, string tierId)
    {
        var marker = p.SettledMarker();

        if (marker != null && DriftTierRefundRules.ParseSettled(marker).Contains(tierId, StringComparer.OrdinalIgnoreCase))
            p.SetSettledMarker(DriftTierRefundRules.RemoveSettled(marker, tierId));
    }

    private void ErasePendingUnlessLive(DriftTierDef tier, DriftRefundPlayer p)
    {
        var pending = tier?.Stamps?.Pending;

        if (string.IsNullOrEmpty(pending) || DriftTierRefundRules.LiveRunIsMine(RunOf(tier.Id), p.CharacterId))
            return;

        if (p.HasQuest(pending))
            p.Erase(pending);
    }

    // ---- live seams ---------------------------------------------------------------------------------------------------

    private static DriftRefundPlayer LiveOnline(uint characterId)
    {
        var player = PlayerManager.GetOnlinePlayer(characterId);

        // Logging out (its queue may never run again) and a shutdown (the world thread is stopping) count as offline.
        if (player == null || player.IsLoggingOut || ServerManager.ShutdownInProgress)
            return null;

        return LivePlayer(player);
    }

    /// <summary>
    /// The durable settlement write. The stored (offline) record first, as Player.GrantArenaBloodOffline does (OfflinePlayer takes its
    /// own biota lock per property, then saves). A character still loaded (logging out, or every player during a shutdown) gets the
    /// property on its Player instead and is saved; its logout save carries it too. False when neither exists.
    /// </summary>
    private static bool LiveMarkSettledDurable(uint characterId, string tierId)
    {
        var offline = PlayerManager.GetOfflinePlayer(characterId);

        if (offline != null)
        {
            offline.SetProperty(PropertyString.DriftTierSettled, DriftTierRefundRules.AddSettled(offline.GetProperty(PropertyString.DriftTierSettled), tierId));
            offline.SaveBiotaToDatabase();
            return true;
        }

        var online = PlayerManager.GetOnlinePlayer(characterId);

        if (online != null)
        {
            online.SetProperty(PropertyString.DriftTierSettled, DriftTierRefundRules.AddSettled(online.GetProperty(PropertyString.DriftTierSettled), tierId));
            online.SaveBiotaToDatabase();
            return true;
        }

        log.Error($"[DRIFTTIER] {tierId}: no online or offline record for 0x{characterId:X8}; the settlement is held in memory only, and a restart before their login refunds spent tomes");
        return false;
    }

    private static void LiveRunOnPlayer(uint characterId, Action action)
    {
        var player = PlayerManager.GetOnlinePlayer(characterId);

        if (player == null)
            return;

        player.EnqueueAction(new ActionEventDelegate(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                log.Error($"[DRIFTTIER] {player.Name} (0x{characterId:X8}): a tome escrow action threw", ex);
            }
        }));
    }

    /// <summary>The live character seams. Writes happen on whatever thread calls them; callers keep them on the player's own thread.</summary>
    internal static DriftRefundPlayer LivePlayer(Player player) => new DriftRefundPlayer
    {
        CharacterId = player.Guid.Full,
        Name = player.Name,
        Held = player.GetNumInventoryItemsOfWCID,
        UniqueOf = wcid => DatabaseManager.World.GetCachedWeenie(wcid)?.GetProperty(PropertyInt.Unique),
        ToPack = wcid => MakeInPack(player, wcid),
        ToGround = wcid => MakeAtFeet(player, wcid),
        Tell = text => player.Session?.Network.EnqueueSend(new GameMessageSystemChat(text, ChatMessageType.Broadcast)),
        HasQuest = name => player.QuestManager.HasQuest(name),
        Stamp = name => player.QuestManager.Stamp(name),
        Erase = name => player.QuestManager.Erase(name),
        SettledMarker = () => player.GetProperty(PropertyString.DriftTierSettled),
        SetSettledMarker = value =>
        {
            if (value == null)
                player.RemoveProperty(PropertyString.DriftTierSettled);
            else
                player.SetProperty(PropertyString.DriftTierSettled, value);
        },
    };

    private static bool MakeInPack(Player player, uint wcid)
    {
        var item = WorldObjectFactory.CreateNewWorldObject(wcid);

        if (item == null)
            return false;

        // No burden check: a returned item must not be refused for weight while a slot is free (ThreadEncounterPrize ruling 2026-11-09).
        if (player.TryCreateInInventoryWithNetworking(item, out _, burdenCheck: false))
            return true;

        item.Destroy();
        return false;
    }

    private static bool MakeAtFeet(Player player, uint wcid)
    {
        if (player.Location == null)
            return false;

        var item = WorldObjectFactory.CreateNewWorldObject(wcid);

        if (item == null)
            return false;

        // The corpse-overflow helper the Thread prize and the Relaria trophy use for a full pack.
        if (Creature.DropLootInWorld(new[] { item }, player.Location, player.Guid))
            return true;

        if (!item.IsDestroyed)
            item.Destroy();

        return false;
    }
}
