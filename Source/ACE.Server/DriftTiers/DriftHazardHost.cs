using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.HazardMechanics;

namespace ACE.Server.DriftTiers;

/// <summary>
/// Where a Drift hazard driver starts and stops runs (Drift difficulty step 8). Live: <see cref="LiveDriftHazardPort"/> over
/// HazardManager; tests: a fake that records the regions and args it was handed.
/// </summary>
public interface IDriftHazardPort
{
    /// <summary>Starts one run; its id (above 0), or 0 with <paramref name="error"/> when refused.</summary>
    int Start(HazardRegion region, string kind, HazardArgs args, IHazardHost host, out string error);

    /// <summary>Stops the run <paramref name="runId"/> when it is still live. Idempotent.</summary>
    void Stop(int runId, string reason);
}

/// <summary>The ports every seam defaults to.</summary>
public static class DriftHazardPorts
{
    /// <summary>Inert: every start is refused, every stop ignored (the default of every environment but the live one).</summary>
    public static readonly IDriftHazardPort None = new NonePort();

    private sealed class NonePort : IDriftHazardPort
    {
        public int Start(HazardRegion region, string kind, HazardArgs args, IHazardHost host, out string error)
        {
            error = "no hazard port wired";
            return 0;
        }

        public void Stop(int runId, string reason) { }
    }
}

/// <summary>The live port: HazardManager.Start with the hazard_mech_&lt;kind&gt; row as the settings layer, no seed, the pattern from args.</summary>
public sealed class LiveDriftHazardPort : IDriftHazardPort
{
    public static readonly LiveDriftHazardPort Instance = new LiveDriftHazardPort();

    private LiveDriftHazardPort() { }

    public int Start(HazardRegion region, string kind, HazardArgs args, IHazardHost host, out string error)
    {
        var run = HazardManager.Start(region, kind, args, host, null, null, null, out error);

        return run?.Id ?? 0;
    }

    public void Stop(int runId, string reason)
    {
        var run = HazardManager.Find(runId);

        if (run != null)
            HazardManager.Stop(run, HazardOutcome.Stopped, reason);
    }
}

/// <summary>
/// The host of one Drift hazard owner's runs (one summoner set, or one defense session): player-facing (no developer-channel
/// lines), gated at the tier's minPlayerTargetLevel in hits AND targeting, and the tracker of its own live run ids. OnEnded may
/// arrive on any thread, even before the driver has tracked the id it was just handed, so an early end is remembered and the
/// late TrackRun ignores it.
/// </summary>
public sealed class DriftHazardHost : IHazardHost
{
    private readonly ConcurrentDictionary<int, byte> live = new ConcurrentDictionary<int, byte>();
    private readonly ConcurrentDictionary<int, byte> endedEarly = new ConcurrentDictionary<int, byte>();

    /// <summary>Runs this host stopped whose OnEnded has not arrived yet: their end is expected, not early.</summary>
    private readonly ConcurrentDictionary<int, byte> stopping = new ConcurrentDictionary<int, byte>();

    public DriftHazardHost(string tierId, int minPlayerLevel)
    {
        TierId = tierId;
        MinPlayerLevel = minPlayerLevel;
    }

    public string TierId { get; }

    public bool PlayerFacing => true;

    public int MinPlayerLevel { get; }

    /// <summary>Live runs of this host.</summary>
    public int LiveCount => live.Count;

    /// <summary>The live run ids (a snapshot).</summary>
    public IReadOnlyList<int> LiveRuns => live.Keys.ToList();

    /// <summary>Records a run the port just started (no-op for 0, or for a run that already ended).</summary>
    public void TrackRun(int runId)
    {
        if (runId <= 0)
            return;

        if (endedEarly.TryRemove(runId, out _))
            return;

        live[runId] = 0;
    }

    public void OnEnded(HazardRun run, HazardOutcome outcome)
    {
        if (run != null)
            Ended(run.Id);
    }

    /// <summary>A run of this host ended (the id form OnEnded uses; a fake port calls it directly).</summary>
    internal void Ended(int runId)
    {
        if (live.TryRemove(runId, out _) || stopping.TryRemove(runId, out _))
            return;

        endedEarly[runId] = 0;
    }

    /// <summary>Pending bookkeeping (test seam): early ends not yet matched, and stops whose end has not arrived.</summary>
    internal (int EndedEarly, int Stopping) Pending => (endedEarly.Count, stopping.Count);

    /// <summary>Stops every live run of this host through <paramref name="port"/>; the count stopped.</summary>
    public int StopAll(IDriftHazardPort port, string reason)
    {
        var ids = live.Keys.ToList();

        foreach (var id in ids)
        {
            // marked before the stop, which can fire OnEnded synchronously on this thread
            if (live.TryRemove(id, out _))
                stopping[id] = 0;

            port.Stop(id, reason);
        }

        return ids.Count;
    }
}
