using System;
using System.Collections.Generic;

using ACE.Entity;

namespace ACE.Server.DriftTiers;

/// <summary>A tier's lifecycle: Idle -> Armed (tomes taken, waiting for the turn-in NPC to despawn) -> Active (defense running) -> Idle.</summary>
public enum DriftTierState
{
    Idle,
    Armed,
    Active,
}

public enum DriftTierEndReason
{
    Success,
    Fail,

    /// <summary>Shutdown, restart, admin abort, a failed start or the armed backstop: the taken tomes are refunded.</summary>
    Abort,
}

/// <summary>The character that armed a tier.</summary>
public sealed record DriftTierStarter(uint CharacterId, string Name);

/// <summary>What arms a tier: the turn-in NPC (or none, for an admin arm), where the defense will stand, and who armed it.</summary>
public sealed class DriftTierArmRequest
{
    /// <summary>The turn-in NPC's guid; 0 for an admin arm.</summary>
    public uint NpcGuid { get; init; }

    /// <summary>
    /// The turn-in NPC itself (opaque to the manager; the environment's NpcGone decides). Null for an admin arm, which goes
    /// Active on the next tick.
    /// </summary>
    public object NpcHandle { get; init; }

    /// <summary>
    /// When the turn-in NPC's lifespan ends (its own Lifespan, else its generator's). Only a destruction at or after this time
    /// (less <see cref="DriftTierSlot.ExpirySlackSeconds"/>) activates the tier; null = no known lifespan, so any destruction aborts.
    /// </summary>
    public DateTime? NpcExpiresAt { get; init; }

    /// <summary>The landblock the NPC stood in at arm (opaque; the environment's AnchorLoaded decides). Null for an admin arm.</summary>
    public object AnchorHandle { get; init; }

    /// <summary>The defense anchor: the turn-in NPC's spot.</summary>
    public Position Position { get; init; }

    public DriftTierStarter Starter { get; init; }
}

/// <summary>What one tick does with an Armed run.</summary>
public enum DriftArmedStep
{
    Wait,
    Activate,

    /// <summary>The NPC disappeared before its lifespan ended, or its landblock is gone (an unload): abort and refund.</summary>
    AbortVanished,

    /// <summary>The NPC is still there after turnIn.maxArmedSeconds: abort and refund.</summary>
    AbortTimedOut,
}

/// <summary>One armed or active run. Immutable except for the tomes taken, which the turn-in records after it arms.</summary>
public sealed class DriftTierRun
{
    public long RunId { get; init; }

    /// <summary>The tier definition this run was armed with (a reload does not change a run in flight).</summary>
    public DriftTierDef Tier { get; init; }

    public DriftTierState State { get; internal set; }
    public DateTime ArmedAt { get; init; }
    public DateTime? ActiveAt { get; internal set; }
    public uint NpcGuid { get; init; }
    public object NpcHandle { get; init; }
    public DateTime? NpcExpiresAt { get; init; }
    public object AnchorHandle { get; init; }
    public Position Position { get; init; }
    public DriftTierStarter Starter { get; init; }

    /// <summary>The retail event this run holds locked (null when the tier has no retailLock).</summary>
    public string LockedEvent { get; init; }

    /// <summary>The tier's retailLock.restartUnlessEvent at arm (null when none).</summary>
    public string RestartUnlessEvent { get; init; }

    /// <summary>The tomes actually taken from the starter (empty for an admin arm). Refunded on Abort.</summary>
    public IReadOnlyList<uint> TakenTomeWcids { get; internal set; } = Array.Empty<uint>();
}

/// <summary>
/// The pure transition rules of one tier slot. Holds no lock: <see cref="DriftTierManager"/> calls every method under the slot's
/// own lock. Illegal transitions return false and change nothing.
/// </summary>
public sealed class DriftTierSlot
{
    public DriftTierSlot(string tierId)
    {
        TierId = tierId;
    }

    public string TierId { get; }

    /// <summary>The slot's own lock (the manager's per-tier lock).</summary>
    internal object Sync { get; } = new object();

    /// <summary>The armed or active run; null while Idle.</summary>
    public DriftTierRun Run { get; private set; }

    public DriftTierState State => Run?.State ?? DriftTierState.Idle;

    /// <summary>Seconds before the recorded expiry at which a destroyed NPC still counts as its lifespan ending (whole-second timestamps).</summary>
    public const int ExpirySlackSeconds = 5;

    /// <summary>
    /// One tick's decision for an Armed run. An admin arm (no NPC) activates at once. Otherwise the run activates only when the
    /// NPC is destroyed at or after its recorded expiry (less the slack) AND the arm landblock is still the loaded one; any
    /// other disappearance (a landblock unload or reload, a kill, an admin delete) aborts. Pure.
    /// </summary>
    public static DriftArmedStep ArmedStep(bool adminArm, bool npcGone, DateTime now, DateTime armedAt, int maxArmedSeconds, DateTime? npcExpiresAt, bool anchorLoaded)
    {
        if (adminArm)
            return DriftArmedStep.Activate;

        if (!npcGone)
            return (now - armedAt).TotalSeconds > maxArmedSeconds ? DriftArmedStep.AbortTimedOut : DriftArmedStep.Wait;

        if (npcExpiresAt.HasValue && now >= npcExpiresAt.Value.AddSeconds(-ExpirySlackSeconds) && anchorLoaded)
            return DriftArmedStep.Activate;

        return DriftArmedStep.AbortVanished;
    }

    /// <summary>The only legal edges: Idle->Armed, Armed->Active, Armed->Idle (abort), Active->Idle (end).</summary>
    public static bool IsLegal(DriftTierState from, DriftTierState to) =>
        (from, to) switch
        {
            (DriftTierState.Idle, DriftTierState.Armed) => true,
            (DriftTierState.Armed, DriftTierState.Active) => true,
            (DriftTierState.Armed, DriftTierState.Idle) => true,
            (DriftTierState.Active, DriftTierState.Idle) => true,
            _ => false,
        };

    /// <summary>Idle -> Armed. False (nothing changes) from any other state.</summary>
    public bool TryArm(DriftTierDef tier, DriftTierArmRequest request, long runId, DateTime now, out DriftTierRun run)
    {
        run = null;

        if (tier == null || request == null || !IsLegal(State, DriftTierState.Armed))
            return false;

        run = new DriftTierRun
        {
            RunId = runId,
            Tier = tier,
            State = DriftTierState.Armed,
            ArmedAt = now,
            NpcGuid = request.NpcGuid,
            NpcHandle = request.NpcHandle,
            NpcExpiresAt = request.NpcExpiresAt,
            AnchorHandle = request.AnchorHandle,
            Position = request.Position,
            Starter = request.Starter,
            LockedEvent = string.IsNullOrWhiteSpace(tier.RetailLock?.EventName) ? null : tier.RetailLock.EventName,
            RestartUnlessEvent = string.IsNullOrWhiteSpace(tier.RetailLock?.RestartUnlessEvent) ? null : tier.RetailLock.RestartUnlessEvent,
        };

        Run = run;
        return true;
    }

    /// <summary>Armed -> Active. False from any other state.</summary>
    public bool TryActivate(DateTime now)
    {
        if (!IsLegal(State, DriftTierState.Active))
            return false;

        Run.State = DriftTierState.Active;
        Run.ActiveAt = now;
        return true;
    }

    /// <summary>Armed or Active -> Idle; returns the ended run. False from Idle, or when <paramref name="runId"/> is given and is not the current run.</summary>
    public bool TryEnd(long? runId, out DriftTierRun ended)
    {
        ended = null;

        if (!IsLegal(State, DriftTierState.Idle) || (runId.HasValue && Run.RunId != runId.Value))
            return false;

        ended = Run;
        Run = null;
        return true;
    }
}
