using System;
using System.Collections.Generic;

using ACE.Server.ThreadDungeons.Defs;

namespace ACE.Server.DriftTiers;

/// <summary>
/// A pedestal window's state, per site and landblock instance: Closed -> Open (a retail death) -> Fighting (a summon) ->
/// Afterglow (the set ended) -> Closed (its timer), or Closed -> Open -> Closed when nobody summons.
/// </summary>
public enum DriftWindowState
{
    Closed,
    Open,
    Fighting,
    Afterglow,
}

/// <summary>The window's pure transitions. One Drift fight per retail kill (owner, 2026-12-02): a death only opens a Closed window.</summary>
public static class DriftSummonerWindowRules
{
    /// <summary>Closed -> Open; any other state is unchanged (no chaining, no timer refresh).</summary>
    public static DriftWindowState OnRetailDeath(DriftWindowState s) => s == DriftWindowState.Closed ? DriftWindowState.Open : s;

    /// <summary>Open -> Fighting; any other state is unchanged.</summary>
    public static DriftWindowState OnSummoned(DriftWindowState s) => s == DriftWindowState.Open ? DriftWindowState.Fighting : s;

    /// <summary>Fighting -> Afterglow; any other state is unchanged.</summary>
    public static DriftWindowState OnSetEnded(DriftWindowState s) => s == DriftWindowState.Fighting ? DriftWindowState.Afterglow : s;

    /// <summary>True once an Open or Afterglow window's timer has run out (at or past <paramref name="expiresAt"/>). Fighting never expires.</summary>
    public static bool Expired(DriftWindowState s, DateTime? expiresAt, DateTime now)
        => (s == DriftWindowState.Open || s == DriftWindowState.Afterglow) && expiresAt.HasValue && now >= expiresAt.Value;
}

/// <summary>
/// A window that just opened (DriftSummoner.OnRetailDeath): the caller spawns the egg and pedestal at these points in
/// <see cref="Instance"/>, then hands them to DriftSummoner.AttachAndAnnounce with <see cref="Generation"/>.
/// <see cref="AppearedText"/> (the site's template) and <see cref="OpenSeconds"/> make the line told once the egg is attached.
/// </summary>
public sealed record DriftWindowOpening(string TierId, string SiteId, uint Instance, long Generation, DungeonSpawnPointDef EggPosition, DungeonSpawnPointDef PedestalPosition, object Anchor, string AppearedText, int OpenSeconds);

/// <summary>A held local signal to send again once a window released: the recorded emitter and signal, exactly as dropped.</summary>
public sealed record DriftSignalReplay(ushort Landblock, uint Instance, uint EmitterGuid, string Signal, object Anchor);

/// <summary>
/// The effects of one window pass, decided under the summoner's lock and run by the caller after it: the objects to despawn
/// (each on its own landblock) and the signals to replay.
/// </summary>
public sealed class DriftWindowTick
{
    public List<object> Despawn { get; } = new List<object>();

    public List<DriftSignalReplay> Replays { get; } = new List<DriftSignalReplay>();

    public bool IsEmpty => Despawn.Count == 0 && Replays.Count == 0;
}
