using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using log4net;

using ACE.Entity;

namespace ACE.Server.DriftTiers;

/// <summary>
/// Runs a tier's defense (<see cref="DriftDefenseRunner"/>, on the Hold engine). Called by <see cref="DriftTierManager"/> OUTSIDE the tier
/// lock, on the world thread. The runner reports its own outcome through DriftTierManager.End(tierId, Success|Fail).
/// </summary>
public interface IDriftDefenseRunner
{
    /// <summary>Armed -> Active: start the defense at <paramref name="position"/> (the despawned turn-in NPC's spot). A throw aborts the run.</summary>
    void Start(DriftTierDef tier, Position position, DriftTierStarter starter);

    /// <summary>
    /// The run ended (any reason, including one the runner reported itself): tear down whatever is still standing. Called once
    /// per Active run that ends. Must be idempotent and must not call End.
    /// </summary>
    void Stop(DriftTierDef tier, DriftTierEndReason reason);

    /// <summary>The manager's world-thread tick (once a second), after its own pass, outside every lock. Default: nothing.</summary>
    void Tick(DateTime now) { }

    /// <summary>Extra /drifttier status lines for a tier's running defense (none when it is not running). Any thread.</summary>
    IReadOnlyList<string> StatusLines(string tierId) => Array.Empty<string>();

    /// <summary>
    /// True once the tier's running defense was won and is in its claim window: the manager then ends an Abort as Success, so
    /// a shutdown or admin abort after a win never refunds the tomes the rewards were already stamped for. Default: false.
    /// </summary>
    bool HasWon(string tierId) => false;
}

/// <summary>
/// The tome escrow (<see cref="DriftTierRefund"/> is the live one). The tier's <c>stamps.pending</c> quest stamp on the starter marks
/// tomes taken for a run that has not settled yet; it is what survives a crash, and the next login refunds it.
/// </summary>
public interface IDriftTierRefund
{
    /// <summary>Returns the taken tomes on an Abort and clears the pending stamp. Called OUTSIDE the tier lock.</summary>
    void Refund(DriftTierDef tier, DriftTierStarter starter, IReadOnlyList<uint> tomeWcids, string reason);

    /// <summary>
    /// The turn-in recorded tomes for the CURRENT run (DriftTierManager.NoteTomesTaken): stamp the pending stamp on the starter. Called
    /// INSIDE the tier lock, so it is ordered before any End of that run; must never call back into the manager. Default: nothing.
    /// </summary>
    void OnTomesTaken(DriftTierDef tier, DriftTierStarter starter) { }

    /// <summary>
    /// The run ended Success or Fail: the tomes were legitimately spent, so the pending stamp goes WITHOUT a refund. Called OUTSIDE the
    /// tier lock, after Refund would have been. Default: nothing.
    /// </summary>
    void OnSettled(DriftTierDef tier, DriftTierStarter starter, DriftTierEndReason reason) { }
}

/// <summary>A runner that logs and does nothing (the WP2 stub; the live runner is <see cref="DriftDefenseRunner"/>). Kept for tests.</summary>
public sealed class LoggingDriftDefenseRunner : IDriftDefenseRunner
{
    private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

    public void Start(DriftTierDef tier, Position position, DriftTierStarter starter)
        => log.Info($"[DRIFTTIER] {tier?.Id}: defense start requested at {position} by {starter?.Name} (stub runner: nothing spawns)");

    public void Stop(DriftTierDef tier, DriftTierEndReason reason)
        => log.Info($"[DRIFTTIER] {tier?.Id}: defense stop ({reason}) (stub runner)");
}

/// <summary>A refund that only logs (the WP2 stub; the live one is <see cref="DriftTierRefund"/>). Kept for tests.</summary>
public sealed class LoggingDriftTierRefund : IDriftTierRefund
{
    private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

    public void Refund(DriftTierDef tier, DriftTierStarter starter, IReadOnlyList<uint> tomeWcids, string reason)
        => log.Warn($"[DRIFTTIER] {tier?.Id}: refund owed to {starter?.Name} (character {starter?.CharacterId}) of tomes [{string.Join(", ", (tomeWcids ?? new List<uint>()).Select(w => w.ToString()))}] ({reason}) - stub refund, nothing returned");
}
