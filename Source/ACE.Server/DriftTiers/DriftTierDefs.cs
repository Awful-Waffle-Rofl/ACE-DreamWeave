using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

using ACE.Server.ThreadDungeons.Defs;

namespace ACE.Server.DriftTiers;

/// <summary>
/// One Drift Tier: a retail global quest plus its optional harder Drift layer. One file per tier,
/// Content/drift-tiers/&lt;id&gt;.json, loaded and linted by <see cref="DriftTierStore"/>. The file schema is documented there.
/// </summary>
public sealed class DriftTierDef
{
    [JsonPropertyName("version")] public int Version { get; set; }

    /// <summary>Lower-case id; must equal the file name without ".json". Used in the emote message "&lt;id&gt;:arm".</summary>
    [JsonPropertyName("id")] public string Id { get; set; }

    [JsonPropertyName("displayName")] public string DisplayName { get; set; }

    /// <summary>
    /// False = a draft: the tier loads (and shows in /drifttier status) but can never be armed, and its wcids may still be 0
    /// placeholders. Defaults to false, so a tier is live only when its file says so.
    /// </summary>
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }

    /// <summary>
    /// Set by the store (never read from the file) when an ENABLED tier was loaded as not enabled because a wcid its summoner sites spawn has
    /// no world weenie (<see cref="DriftTierStore.HoldMissingWeenies"/>); null otherwise. Shown by /drifttier status.
    /// </summary>
    [JsonIgnore] public string HeldReason { get; set; }

    /// <summary>Tier creatures never target a player (or a combat pet whose owner is) below this level. Read by the level gate.</summary>
    [JsonPropertyName("minPlayerTargetLevel")] public int MinPlayerTargetLevel { get; set; }

    [JsonPropertyName("turnIn")] public DriftTierTurnInDef TurnIn { get; set; }

    /// <summary>
    /// True for a tier with no turnIn (the lint also requires no defense): it only carries summoner sites, so it never arms and
    /// nothing may read TurnIn, DefenseDef, Stamps or Announcements off it without a null check.
    /// </summary>
    [JsonIgnore] public bool IsSummonerOnly => TurnIn == null;

    /// <summary>Optional. The retail world event held OFF (and refused at its start) while the tier is Armed or Active.</summary>
    [JsonPropertyName("retailLock")] public DriftTierRetailLockDef RetailLock { get; set; }

    /// <summary>The summoner sites, consumed by the summoner runtime (DriftSummoner).</summary>
    [JsonPropertyName("summonerSites")] public List<DriftTierSummonerSiteDef> SummonerSites { get; set; } = new List<DriftTierSummonerSiteDef>();

    /// <summary>The raw defense block, as the file has it. Must be a JSON object; its shape is <see cref="DriftDefenseDef"/>.</summary>
    [JsonPropertyName("defense")] public JsonElement Defense { get; set; }

    /// <summary>
    /// The defense block parsed and linted (<see cref="DriftDefenseSchema.Parse"/>), set by the store's lint; never read from
    /// or written to the file. Null only on a tier that never went through the lint.
    /// </summary>
    [JsonIgnore] public DriftDefenseDef DefenseDef { get; set; }

    [JsonPropertyName("announcements")] public DriftTierAnnouncementsDef Announcements { get; set; }

    [JsonPropertyName("stamps")] public DriftTierStampsDef Stamps { get; set; }

    /// <summary>
    /// Optional. How the tier's creatures scale (PinnacleScaling options); absent = <see cref="DriftTierScalingDef.Defaults"/>,
    /// so a tier file needs no edit to get them.
    /// </summary>
    [JsonPropertyName("scaling")] public DriftTierScalingDef Scaling { get; set; }

    /// <summary>The options every PinnacleScaling call for this tier passes: the file's scaling block, or the defaults.</summary>
    [JsonIgnore] public ACE.Server.Pinnacles.PinnacleScalingOptions ScalingOptions => (Scaling ?? DriftTierScalingDef.Defaults).ToOptions();
}

/// <summary>
/// The "scaling" block of a tier file. Every field is optional and defaults to the value below (owner ruling 2026-12-01, WP9
/// power pass: Drift creatures above 275 measure the Threads level curve, Elites raise their attributes, boss band ratios
/// as dials). The store's lint range-checks the ratios.
/// </summary>
public sealed class DriftTierScalingDef
{
    public const bool DefaultThreadsCurve = true;
    public const bool DefaultEliteRaiseAttributes = true;
    public const bool DefaultThreadsCeilings = true;
    public const double DefaultBossOffenseBandRatio = 1.0;
    public const double DefaultBossDefenseBandRatio = 1.0;

    /// <summary>The lint's range for both boss band ratios (inclusive).</summary>
    public const double MinBandRatio = 0.5;
    public const double MaxBandRatio = 2.0;

    public static readonly DriftTierScalingDef Defaults = new DriftTierScalingDef();

    /// <summary>Above level 275, use the Threads level curve's standard (PinnacleScalingOptions.ThreadsCurveAboveBandEdge).</summary>
    [JsonPropertyName("threadsCurve")] public bool ThreadsCurve { get; set; } = DefaultThreadsCurve;

    /// <summary>Elite tier: raise attributes to the standard's medians, upward only (PinnacleScalingOptions.EliteRaiseAttributes).</summary>
    [JsonPropertyName("eliteRaiseAttributes")] public bool EliteRaiseAttributes { get; set; } = DefaultEliteRaiseAttributes;

    /// <summary>Boss tier offense band ratio, in [0.5, 2.0].</summary>
    [JsonPropertyName("bossOffenseBandRatio")] public double BossOffenseBandRatio { get; set; } = DefaultBossOffenseBandRatio;

    /// <summary>Boss tier defense band ratio, in [0.5, 2.0].</summary>
    [JsonPropertyName("bossDefenseBandRatio")] public double BossDefenseBandRatio { get; set; } = DefaultBossDefenseBandRatio;

    /// <summary>
    /// Give every Drift creature the Threads runtime skill ceilings (PinnacleScalingOptions.ApplyThreadsCeilings; owner ruling
    /// 2026-12-01): magic attack and missile defense on every tier, the defense-skill ceilings on Elites. The cap VALUES are the
    /// live Threads dials, not a field here.
    /// </summary>
    [JsonPropertyName("threadsCeilings")] public bool ThreadsCeilings { get; set; } = DefaultThreadsCeilings;

    public ACE.Server.Pinnacles.PinnacleScalingOptions ToOptions() => new ACE.Server.Pinnacles.PinnacleScalingOptions
    {
        ThreadsCurveAboveBandEdge = ThreadsCurve,
        EliteRaiseAttributes = EliteRaiseAttributes,
        BossOffenseBandRatio = BossOffenseBandRatio,
        BossDefenseBandRatio = BossDefenseBandRatio,
        ApplyThreadsCeilings = ThreadsCeilings,
    };
}

public sealed class DriftTierTurnInDef
{
    public const int DefaultMaxArmedSeconds = 600;

    /// <summary>The NPC whose DriftTier emote arms this tier (the emote refuses on any other wcid).</summary>
    [JsonPropertyName("npcWcid")] public uint NpcWcid { get; set; }

    /// <summary>One of each is taken on a successful turn-in.</summary>
    [JsonPropertyName("tomeWcids")] public List<uint> TomeWcids { get; set; } = new List<uint>();

    [JsonPropertyName("texts")] public DriftTierTurnInTextsDef Texts { get; set; }

    /// <summary>
    /// Backstop: an Armed tier whose turn-in NPC is still present after this many seconds is aborted (and refunded), so a
    /// lifespan that never fires cannot hold the retail event locked forever.
    /// </summary>
    [JsonPropertyName("maxArmedSeconds")] public int MaxArmedSeconds { get; set; } = DefaultMaxArmedSeconds;
}

public sealed class DriftTierTurnInTextsDef
{
    [JsonPropertyName("accepted")] public string Accepted { get; set; }
    [JsonPropertyName("missingTomes")] public string MissingTomes { get; set; }
    [JsonPropertyName("busy")] public string Busy { get; set; }
}

public sealed class DriftTierRetailLockDef
{
    [JsonPropertyName("eventName")] public string EventName { get; set; }

    /// <summary>
    /// Optional. On End the held event is started again only when retail wanted it running (it was On at arm, or a start was
    /// refused while held) AND this event is not running. For the Summoning: "SummoningTthuunStarted" (a retail run in progress
    /// keeps Ready off itself).
    /// </summary>
    [JsonPropertyName("restartUnlessEvent")] public string RestartUnlessEvent { get; set; }
}

public sealed class DriftTierSummonerSiteDef
{
    [JsonPropertyName("siteId")] public string SiteId { get; set; }

    /// <summary>The outdoor/dungeon point shape (cell, x, y, z, optional qw/qx/qy/qz).</summary>
    [JsonPropertyName("position")] public DungeonSpawnPointDef Position { get; set; }

    [JsonPropertyName("bossWcid")] public uint BossWcid { get; set; }
    [JsonPropertyName("bossLevel")] public int BossLevel { get; set; }

    /// <summary>
    /// Optional. The level the boss SHOWS (1..1000, at least bossLevel). Only the displayed Level changes; stats, bands, XP and
    /// loot all come from bossLevel.
    /// </summary>
    [JsonPropertyName("bossDisplayLevel")] public int? BossDisplayLevel { get; set; }

    /// <summary>
    /// Optional. The boss's max health, set exactly (current = max) AFTER the scaling, which would otherwise set it from the level
    /// curve (DriftSummoner.ScaleToSpawnLevel). 1..<see cref="DriftTierStore.MaxBossMaxHealth"/>. Absent = the scaled health, as
    /// before. Stats, bands, XP and loot still come from bossLevel; only the health pool changes.
    /// </summary>
    [JsonPropertyName("bossMaxHealth")] public int? BossMaxHealth { get; set; }

    [JsonPropertyName("addWcid")] public uint AddWcid { get; set; }
    [JsonPropertyName("addCount")] public int AddCount { get; set; }

    /// <summary>
    /// Optional. One wcid per add (Count must equal addCount, every entry non-zero on an enabled tier), for a mixed room: add i
    /// spawns <c>AddWcids[i]</c>. When present <see cref="AddWcid"/> is ignored and may be 0. Absent (null) = every add is
    /// <see cref="AddWcid"/>, as before. Read it only through <see cref="AddWcidAt"/> / <see cref="AllAddWcids"/>.
    /// </summary>
    [JsonPropertyName("addWcids")] public List<uint> AddWcids { get; set; }

    /// <summary>The wcid of add <paramref name="i"/>: <c>AddWcids[i]</c> when the list is present, else <see cref="AddWcid"/>.</summary>
    public uint AddWcidAt(int i) => AddWcids != null && i >= 0 && i < AddWcids.Count ? AddWcids[i] : AddWcid;

    /// <summary>Every wcid the site's adds can spawn (the list when present, else the single wcid when there are adds).</summary>
    public IEnumerable<uint> AllAddWcids() => AddWcids != null ? AddWcids : (AddCount > 0 ? new[] { AddWcid } : System.Array.Empty<uint>());
    [JsonPropertyName("addLevel")] public int AddLevel { get; set; }

    /// <summary>
    /// Optional. One fixed point per add (Count must equal addCount), in the site's landblock. Absent = the adds stand on a ring
    /// around the site position.
    /// </summary>
    [JsonPropertyName("addPositions")] public List<DungeonSpawnPointDef> AddPositions { get; set; }
    [JsonPropertyName("tetherRadius")] public double TetherRadius { get; set; }
    [JsonPropertyName("ttlSeconds")] public int TtlSeconds { get; set; }
    /// <summary>The site re-arms this long after its boss dies, or after the set despawns (idle, TTL, or a landblock unload).</summary>
    [JsonPropertyName("rearmSeconds")] public int RearmSeconds { get; set; }

    public const int DefaultIdleDespawnSeconds = 120;
    public const int DefaultAddsLingerSeconds = 60;

    /// <summary>
    /// Optional, default 120. Anti-grief: while the boss lives, the whole set despawns once no member has taken damage for this
    /// long (counted from the spawn or the latest hit). 0 turns it off.
    /// </summary>
    [JsonPropertyName("idleDespawnSeconds")] public int IdleDespawnSeconds { get; set; } = DefaultIdleDespawnSeconds;

    /// <summary>Optional, default 60. The adds still standing this long after the boss dies are despawned (0 = at once).</summary>
    [JsonPropertyName("addsLingerSeconds")] public int AddsLingerSeconds { get; set; } = DefaultAddsLingerSeconds;

    /// <summary>Optional. The summoner's replies at this site; a missing block or field falls back to <see cref="DriftSummonerTextsDef"/>'s defaults.</summary>
    [JsonPropertyName("texts")] public DriftSummonerTextsDef Texts { get; set; }

    /// <summary>
    /// Optional. The pedestal window: the site's egg exists, and can summon, only while a retail death has opened it
    /// (<see cref="DriftSummonerWindowDef"/>). Absent = the egg is a static object usable at any time, as before.
    /// </summary>
    [JsonPropertyName("window")] public DriftSummonerWindowDef Window { get; set; }

    /// <summary>
    /// Optional. The site's hazard (<see cref="DriftSiteHazardDef"/>): wisps from the standing adds (random points of the area once none stands) while the boss fights, under the
    /// tier's hazard dials. Absent = no hazard.
    /// </summary>
    [JsonPropertyName("hazard")] public DriftSiteHazardDef Hazard { get; set; }

    /// <summary>Optional. Mid-fight minion waves at boss health thresholds (<see cref="DriftSiteReinforcementsDef"/>). Absent = none.</summary>
    [JsonPropertyName("reinforcements")] public DriftSiteReinforcementsDef Reinforcements { get; set; }
}

/// <summary>
/// A summoner site's mid-fight waves. A wave is the site's own add list (addCount, addWcid or addWcids, addLevel, addPositions),
/// called again when the boss's health falls to each fraction in <see cref="AtBossHealth"/>, once per fight. Linted by
/// DriftTierStore.Lint.
/// </summary>
public sealed class DriftSiteReinforcementsDef
{
    /// <summary>1 to 8 boss health fractions, each strictly between 0 and 1, strictly descending.</summary>
    [JsonPropertyName("atBossHealth")] public List<double> AtBossHealth { get; set; }

    /// <summary>The most minions that stand at once, from addCount to 24. A wave fills only the free places.</summary>
    [JsonPropertyName("maxStanding")] public int MaxStanding { get; set; }

    /// <summary>Optional, 1 to 255 characters: told to players near the boss when a wave arrives.</summary>
    [JsonPropertyName("text")] public string Text { get; set; }
}

/// <summary>
/// A summoner site's pedestal window (DriftSummoner, DriftSummonerWindowRules). A retail death of
/// <see cref="OpenOnDeathOfWcid"/> in the site's landblock instance opens it: the egg and pedestal are spawned, the retail
/// <see cref="HoldEvents"/> are locked off and the <see cref="HoldSignals"/> are held in that instance, for
/// <see cref="OpenSeconds"/>, or through a Drift fight and then <see cref="OpenSeconds"/> more. Release restarts what retail
/// asked for and replays the held signals.
/// </summary>
public sealed class DriftSummonerWindowDef
{
    public const int DefaultOpenSeconds = 300;

    /// <summary>
    /// Optional. The static guid of a door in the site's landblock (decimal, like the cells). When a Fighting window's set ends,
    /// for any reason, the door is opened (never closed or toggled) and closes itself its own ResetInterval later. 0 or absent = none.
    /// </summary>
    [JsonPropertyName("exitDoorGuid")] public uint ExitDoorGuid { get; set; }

    /// <summary>The retail creature whose death opens the window (the Curator: 51992). 0 is a draft placeholder.</summary>
    [JsonPropertyName("openOnDeathOfWcid")] public uint OpenOnDeathOfWcid { get; set; }

    /// <summary>How long the window stays open with no Drift fight running (30..3600, default 300, the retail door time).</summary>
    [JsonPropertyName("openSeconds")] public int OpenSeconds { get; set; } = DefaultOpenSeconds;

    /// <summary>Where the egg spawns (in the site landblock, within DriftSummonerLogic.SiteRadiusMetres of the site position).</summary>
    [JsonPropertyName("eggPosition")] public DungeonSpawnPointDef EggPosition { get; set; }

    /// <summary>Where the pedestal spawns (in the site landblock).</summary>
    [JsonPropertyName("pedestalPosition")] public DungeonSpawnPointDef PedestalPosition { get; set; }

    /// <summary>Retail world events held off while the window is not Closed (DriftTierEventLock, under DriftWindowKeys.Holder).</summary>
    [JsonPropertyName("holdEvents")] public List<string> HoldEvents { get; set; } = new List<string>();

    /// <summary>Local signal names held back in the site's landblock instance while the window is not Closed (DriftSignalHold).</summary>
    [JsonPropertyName("holdSignals")] public List<string> HoldSignals { get; set; } = new List<string>();
}

/// <summary>
/// The Drift Summoner's replies to the player who used it (DriftSummoner), and <see cref="Appeared"/>, told to the players near
/// a window's stone as it rises. Every field is optional: null takes the default below. Tokens: {player} = the user's name
/// (summoned), {time} = the time left before the site re-arms (cooldown) or how long the window stays open (appeared).
/// </summary>
public sealed class DriftSummonerTextsDef
{
    public const string DefaultSummoned = "The stone splits with a sound like tearing silk. Something answers from the Drift.";
    public const string DefaultBusy = "The stone is dark. Whatever it called is still here.";
    public const string DefaultCooldown = "The stone is still cooling. It will stir again in {time}.";
    public const string DefaultDisabled = "The stone is cold and silent.";
    public const string DefaultAppeared = "A Drift Summon Stone rises nearby. It will fade in {time}.";

    /// <summary>Told near a watched retail boss that fell while its window's Drift fight is on: that kill brings no stone. The same at every site.</summary>
    public const string NoStoneFighting = "The Drift is already open here, so no new stone rises.";

    /// <summary>The same in the window's afterglow. {time} = until the window closes, after which a kill opens it again.</summary>
    public const string NoStoneClosing = "The Drift here is still closing, so no new stone rises. Another kill after {time} will call one.";

    [JsonPropertyName("summoned")] public string Summoned { get; set; }
    [JsonPropertyName("busy")] public string Busy { get; set; }
    [JsonPropertyName("cooldown")] public string Cooldown { get; set; }
    [JsonPropertyName("disabled")] public string Disabled { get; set; }
    [JsonPropertyName("appeared")] public string Appeared { get; set; }

    public static string SummonedOf(DriftTierSummonerSiteDef site) => site?.Texts?.Summoned ?? DefaultSummoned;
    public static string BusyOf(DriftTierSummonerSiteDef site) => site?.Texts?.Busy ?? DefaultBusy;
    public static string CooldownOf(DriftTierSummonerSiteDef site) => site?.Texts?.Cooldown ?? DefaultCooldown;
    public static string DisabledOf(DriftTierSummonerSiteDef site) => site?.Texts?.Disabled ?? DefaultDisabled;
    public static string AppearedOf(DriftTierSummonerSiteDef site) => site?.Texts?.Appeared ?? DefaultAppeared;
}

/// <summary>Broadcast templates. Tokens: {tier} = displayName, {player} = the starter's name.</summary>
public sealed class DriftTierAnnouncementsDef
{
    [JsonPropertyName("start")] public string Start { get; set; }
    [JsonPropertyName("endSuccess")] public string EndSuccess { get; set; }
    [JsonPropertyName("endFail")] public string EndFail { get; set; }

    /// <summary>
    /// Optional. Broadcast server-wide (the same channel as <see cref="Start"/>, with the Discord relay) once, when a turn-in is
    /// accepted and the tomes are taken (DriftTierTurnIn.RunArm returns Accepted). Never on a refusal or a lost race.
    /// </summary>
    [JsonPropertyName("armed")] public string Armed { get; set; }
}

/// <summary>Quest stamp names (WP4/WP6 write them).</summary>
public sealed class DriftTierStampsDef
{
    [JsonPropertyName("rewardOwed")] public string RewardOwed { get; set; }
    [JsonPropertyName("pending")] public string Pending { get; set; }
}
