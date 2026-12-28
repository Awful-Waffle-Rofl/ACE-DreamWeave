using System;
using System.Collections.Generic;
using System.Linq;

using log4net;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldObjects;

namespace ACE.Server.Avatars.Gauntlet;

/// <summary>
/// What a placed fighter needs from its run: whether the run's copy is live (the beneficial-spell opt-in), and where to
/// report a death. Implemented by the fighter hooks' per-run slot; any thread.
/// </summary>
public interface IGauntletFighterOwner
{
    /// <summary>True while the run is in Staging, Active or Intermission: members may heal and buff the fighter.</summary>
    bool IsLiveCopy { get; }

    /// <summary>The fighter died (its landblock thread). Reported once per fighter.</summary>
    void OnFighterDied(GauntletAvatarFighter fighter);
}

/// <summary>
/// The Allegiance Avatar's in-fight body (plan Task 8, per the Task 1A spike): a CombatPet with NO player owner and NO pet
/// device, built by WorldObjectFactory from PropertyBool.AllegianceGauntletFighter (9102) on wcid 1008504.
///
/// Being a CombatPet is the point. The physics layer reads it as a combat pet (WeenieObject.IsCombatPet true, IsMonster
/// false), so monsters admit it as a target, it admits only monsters, a player's own combat pet never admits it,
/// Player.CanDamage refuses it for every player attack (NPK and PK), and no target is ever taken across an instance
/// boundary, so the copy is the run's scope. WeenieType CombatPet also keeps it out of the shard
/// (WorldObject_Database IsDynamicThatShouldPersistToShard).
///
/// What replaces the owner-dependent paths:
/// <list type="bullet">
/// <item>Lifespan, the real killer (WorldObject_Tick deletes a spent one, and every retail CombatPet weenie carries one), is
/// stripped twice: from the weenie (<see cref="BuildFighterWeenie"/>) and in the constructor.</item>
/// <item>Pet.SlowTick (the owner-lost destroy) is a no-op. Monster_Tick only reaches it for a passive pet, so this is the
/// guard against a weenie typo.</item>
/// <item>No owner to follow, and it follows no player (owner ruling 2026-12-03): it holds its <see cref="Anchor"/> (the
/// Gauntlet arena's centre, or a private event's anchor). It takes the nearest admitted monster within <see cref="EngageRadius"/>
/// of the anchor (measured from the anchor, not from itself; <see cref="FindNextTarget"/>), drops a target that leaves that
/// circle or a chase that carries it past <see cref="LeashRadius"/> (<see cref="ShouldDropTarget"/>), and with nothing to fight
/// walks back to the anchor and stands there (<see cref="TickFollowOwner"/>). It still tracks a <see cref="Leader"/>, the
/// highest-level living participant (<see cref="ChooseLeader"/>), but only for its voice (the all-down line).</item>
/// <item>Placement does CombatPet.Init's world half by hand (combat mode, Awake, IsAwake); see LiveGauntletFighterHooks.</item>
/// <item>The Revenant Warden's (Tank) taunt pulse defends the run's side instead of an owner's (<see cref="TauntPulseSide"/>),
/// armed at placement in the Gauntlet only (<see cref="ArmTauntPulse"/>).</item>
/// </list>
///
/// Damage intake is capped through WorldEventHoldRules.CapProtectedHit (via WorldEventHooks) (<see cref="CapIncomingHit"/>), called on all three
/// damage paths beside the Hold knight's: Creature.TakeDamage, SpellProjectile.DamageTarget and the life-magic Harm.
/// Members may heal and buff it only while its run's copy is live (<see cref="IsInvalidFighterSpellTarget"/>); a beneficial
/// cast or kit on it counts toward the caster's crate through GauntletHooks.OnBeneficialAct. Its kills credit no player: it has
/// no P_PetOwner, so every kill hook that resolves the killer through the pet owner gets the fighter itself.
/// </summary>
public class GauntletAvatarFighter : CombatPet, IAvatarFigure
{
    private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

    /// <summary>The fighter weenie (Content, Task 14). Reserved in Content/wcid-registry.d/wcid-1008500.tsv.</summary>
    public const uint FighterWcid = 1008504;

    public const string FighterName = "Allegiance Avatar";

    /// <summary>
    /// Metres from the anchor the fighter itself may be carried by a chase before it gives the target up (a safety bound: a
    /// target is already dropped at <see cref="EngageRadius"/>).
    /// </summary>
    public const float DefaultLeashRadius = 60.0f;

    /// <summary>
    /// Metres from the ANCHOR (not from the fighter) inside which a monster is a target (owner ruling 2026-12-03: "anchor to
    /// the center, still moving to attack mobs up to 30m away"). A target that leaves this circle is dropped.
    /// </summary>
    public const float EngageRadius = 30.0f;

    /// <summary>
    /// Metres past <see cref="EngageRadius"/> a HELD target may stray before it is dropped (hysteresis): a target is picked
    /// within 30 m of the anchor and kept until it is more than 35 m out, so one walking along the edge is not dropped and
    /// re-taken every tick.
    /// </summary>
    public const float DropMargin = 5.0f;

    /// <summary>
    /// The point the fighter holds (owner ruling 2026-12-03): the Gauntlet arena's centre (LiveGauntletFighterHooks) or a
    /// private event's anchor (AvatarEventFighterHost). Null only for an unplaced fighter: it then picks targets as a plain
    /// combat pet would and, having no leader to follow, stands where it is when idle.
    /// </summary>
    public Position Anchor { get; set; }

    public float LeashRadius { get; set; } = DefaultLeashRadius;

    /// <summary>The run's side. Null outside a run: the fighter then refuses every beneficial spell and reports nothing.</summary>
    public IGauntletFighterOwner Owner
    {
        get => System.Threading.Volatile.Read(ref owner);
        set
        {
            var was = System.Threading.Interlocked.Exchange(ref owner, value);

            // This fighter counts once while it has a side: counted flips 0 to 1 with the increment and back with the release,
            // so a fighter that dies (ReportDeathOnce) and is then cleared is released once, never twice.
            if (was == null && value != null)
            {
                if (System.Threading.Interlocked.Exchange(ref counted, 1) == 0)
                    System.Threading.Interlocked.Increment(ref ownedCount);
            }
            else if (was != null && value == null)
                ReleaseOwnedCount();
        }
    }

    private IGauntletFighterOwner owner;
    private static int ownedCount;
    private int counted;

    /// <summary>Takes this fighter out of the owned count, once (a death or an owner cleared, whichever comes first).</summary>
    private void ReleaseOwnedCount()
    {
        if (System.Threading.Interlocked.Exchange(ref counted, 0) == 1)
            System.Threading.Interlocked.Decrement(ref ownedCount);
    }

    /// <summary>The number of fighters that currently have a side and have not died (any thread).</summary>
    internal static int OwnedCount => System.Threading.Volatile.Read(ref ownedCount);

    /// <summary>Test seam: zeroes the owned count between tests.</summary>
    internal static void ResetOwnedCountForTests() => System.Threading.Volatile.Write(ref ownedCount, 0);

    /// <summary>
    /// True while at least one fighter belongs to a run or an event (any thread). The cheap gate for Blood Mage Transfusion, so
    /// an ordinary Drain never pays for the visible-creature scan (<see cref="TransfusionFighters"/>). A death releases its fighter;
    /// it may still err high for a fighter destroyed with its owner set (WorldObject.Destroy is not virtual, so there is no hook;
    /// the run and event slots clear Owner before they destroy), never low.
    /// </summary>
    internal static bool AnyOwned => System.Threading.Volatile.Read(ref ownedCount) > 0;

    /// <summary>The last stamp applied (null before the first).</summary>
    public GauntletFighterStamp Stamp { get; private set; }

    /// <summary>The Avatar this body fights for (set by AvatarFighterFactory.Dress). 0 when unbound.</summary>
    public uint AvatarId { get; internal set; }

    /// <summary>The dressed hair texture pair (old, new), or null. Read by WorldObject.AddBaseModelData (see IAvatarFigure).</summary>
    internal (uint, uint)? HairTextureOverride { get; set; }

    (uint, uint)? IAvatarFigure.HairTextureOverride { get => HairTextureOverride; set => HairTextureOverride = value; }

    private int deathReported;

    public GauntletAvatarFighter(Weenie weenie, ObjectGuid guid) : base(weenie, guid)
    {
        SetEphemeralValues();
    }

    public GauntletAvatarFighter(Biota biota) : base(biota)
    {
        SetEphemeralValues();
    }

    private void SetEphemeralValues()
    {
        // Pet.Init sets this for every summon; this fighter never runs Pet.Init
        NoCorpse = true;

        // the second Lifespan strip (the first is BuildFighterWeenie): WorldObject.Heartbeat deletes a spent one
        Lifespan = null;

        authoredBodyParts = Biota.PropertiesBodyPart;
    }

    // ---- NPC presentation ---------------------------------------------------------------------------------------------

    /// <summary>
    /// WorldObject_Networking: the Attackable bit sent to the CLIENT. A fighter is always sent as attackable (owner ruling
    /// 2026-12-03, the Hold knights' way): the retail client refuses to cast any spell on a non-player creature whose create
    /// lacks the bit and sends nothing, so without it no heal, Infuse or other support spell could reach the fighter. The
    /// server still refuses every player attack on it: Player.CanDamage (it is a CombatPet) and Player.CheckPKStatusVsTarget
    /// (<see cref="RefusesPlayerHarm"/>, which the cleave, multi-shot, AoE and projectile paths ask). <paramref name="attackable"/>
    /// unchanged for every other object after one type test.
    /// </summary>
    public static bool ClientAttackable(WorldObject wo, bool attackable) => attackable || wo is GauntletAvatarFighter;

    // ---- the leader (pure) -----------------------------------------------------------------------------------------------

    /// <summary>One participant as the leader choice sees it.</summary>
    public readonly record struct LeaderCandidate(uint Guid, int Level, bool Alive, bool Present);

    /// <summary>
    /// The leader: the highest-level participant who is alive and present (in the world, on the fighter's side of the
    /// instance and landblock, and inside the leash when there is one). A tie keeps <paramref name="current"/> when it is
    /// among the tied, so two equal members never trade the lead back and forth; otherwise the lowest guid, so the choice
    /// is the same on every tick. Null when nobody qualifies.
    /// </summary>
    public static uint? ChooseLeader(IEnumerable<LeaderCandidate> candidates, uint? current)
    {
        if (candidates == null)
            return null;

        var eligible = candidates.Where(c => c.Alive && c.Present).ToList();

        if (eligible.Count == 0)
            return null;

        var top = eligible.Max(c => c.Level);
        var tied = eligible.Where(c => c.Level == top).Select(c => c.Guid).ToList();

        if (current.HasValue && tied.Contains(current.Value))
            return current.Value;

        return tied.Min();
    }

    /// <summary>
    /// True when a held target must be dropped: the target is farther than <paramref name="engageRadius"/> plus
    /// <paramref name="dropMargin"/> from the anchor (a target is PICKED within <paramref name="engageRadius"/>; the margin is
    /// the hysteresis), or the chase has carried the fighter itself past <paramref name="leashRadius"/>. Both edges are inside.
    /// </summary>
    public static bool ShouldDropTarget(double selfFromAnchor, double targetFromAnchor, float leashRadius, float engageRadius, float dropMargin)
    {
        return selfFromAnchor > leashRadius || targetFromAnchor > engageRadius + dropMargin;
    }

    /// <summary>One admitted monster as the anchored target pick sees it.</summary>
    public readonly record struct AnchoredCandidate(int Index, double FromSelf, double FromAnchor);

    /// <summary>
    /// The anchored target pick (pure): among the candidates within <paramref name="engageRadius"/> of the anchor (the edge is
    /// inside), the one nearest the fighter; a tie keeps the earlier index. -1 when none qualifies. Distance from the fighter
    /// only orders the qualifying candidates: a monster far from the fighter but inside the circle is still taken.
    /// </summary>
    public static int PickAnchoredTarget(IEnumerable<AnchoredCandidate> candidates, float engageRadius)
    {
        var best = -1;
        var bestFromSelf = double.MaxValue;

        if (candidates == null)
            return best;

        foreach (var c in candidates)
        {
            if (!(c.FromAnchor <= engageRadius) || !(c.FromSelf < bestFromSelf))
                continue;

            best = c.Index;
            bestFromSelf = c.FromSelf;
        }

        return best;
    }

    /// <summary>What an idle anchored fighter does this tick (<see cref="DecideAnchorReturn"/>).</summary>
    public enum AnchorReturnStep
    {
        /// <summary>Standing at the anchor, or a return already under way: nothing to issue.</summary>
        None,

        /// <summary>Walk to the anchor: a new return, or a re-issue of one whose MoveTo ended short.</summary>
        Issue,

        /// <summary>The return's MoveTo ended inside the start band: the return is over.</summary>
        Arrived,
    }

    /// <summary>Metres from the anchor beyond which an idle fighter walks back (the band below it is "at the anchor").</summary>
    public const float AnchorReturnStartDistance = 4.0f;

    /// <summary>How close the return MoveTo aims to get to the anchor.</summary>
    public const float AnchorArriveDistance = 1.0f;

    /// <summary>Seconds before a return whose MoveTo ended short is issued again.</summary>
    public const double AnchorReissueSeconds = 1.0;

    /// <summary>
    /// The idle return (pure): an idle fighter more than <see cref="AnchorReturnStartDistance"/> from the anchor walks back;
    /// while the walk's MoveTo runs nothing is issued; once it has ended the return is over inside the band, else it is issued
    /// again (no sooner than <paramref name="reissueAllowed"/>).
    /// </summary>
    public static AnchorReturnStep DecideAnchorReturn(double fromAnchor, bool returning, bool isMoving, bool reissueAllowed)
    {
        var outside = fromAnchor > AnchorReturnStartDistance;

        if (!returning)
            return outside ? AnchorReturnStep.Issue : AnchorReturnStep.None;

        if (isMoving)
            return AnchorReturnStep.None;

        if (!outside)
            return AnchorReturnStep.Arrived;

        return reissueAllowed ? AnchorReturnStep.Issue : AnchorReturnStep.None;
    }

    // ---- the leader (live) ------------------------------------------------------------------------------------------------

    /// <summary>Seconds between leader re-checks while the current leader stays eligible. A dead or gone leader is replaced at once.</summary>
    public const double LeaderRecheckSeconds = 1.0;

    /// <summary>
    /// The players this fighter fights beside (the Gauntlet copy's members, or the event's participants), read on the
    /// fighter's landblock thread. Must return a snapshot. Null: no participants, so no leader.
    /// </summary>
    public Func<IEnumerable<Player>> Participants { get; set; }

    /// <summary>
    /// Who hears the fighter's voice (AvatarFighterVoice): the Gauntlet copy's members inside, or the private event's
    /// participants, dead ones included. Must return a snapshot. Null: it speaks to nobody.
    /// </summary>
    public Func<IEnumerable<Player>> Audience { get; set; }

    /// <summary>Called on the fighter's landblock thread when the leader changes (old, new; either may be null). Never throws into the tick.</summary>
    public Action<GauntletAvatarFighter, Player, Player> LeaderChanged { get; set; }

    private Player leader;
    private double nextLeaderCheck;

    /// <summary>The highest-level living participant, or null. Read only by the voice: the fighter never follows or assists it.</summary>
    public Player Leader => leader;

    /// <summary>
    /// CombatPet's idle follow and summon assist read this: null, so the fighter follows no player and assists no player's
    /// target (owner ruling 2026-12-03). It holds its anchor instead (<see cref="TickFollowOwner"/>). It never has a PetOwner.
    /// </summary>
    protected override Player FollowLeader => null;

    /// <summary>
    /// A placed fighter (one with an <see cref="Anchor"/>) never takes a live World Event objective source (a Destroy the
    /// Source rift or pillar), so a private event's fighter can never complete or break that objective by itself. A Gauntlet
    /// copy holds no World Event objective, so the test never matches there.
    /// </summary>
    protected override bool RefusesPetTarget(Creature creature) => Anchor != null && (IsObjectiveSource ?? WorldEventHooks.IsLiveEventSource)(creature);

    /// <summary>Test seam: the objective-source test (WorldEventHooks.IsLiveEventSource when null).</summary>
    internal Func<Creature, bool> IsObjectiveSource { get; set; }

    /// <summary>
    /// Re-chooses the leader: at once when the current one is no longer eligible, else every <see cref="LeaderRecheckSeconds"/>
    /// (so a higher-level member who arrives takes the lead). Returns true when the leader changed.
    /// </summary>
    internal bool RefreshLeader(double now)
    {
        var current = leader;

        // between checks: nothing to do while the leader stays eligible, or while there is none (no participant read per tick)
        if (now < nextLeaderCheck && (current == null || IsEligible(current)))
            return false;

        nextLeaderCheck = now + LeaderRecheckSeconds;

        var players = new Dictionary<uint, Player>();
        var candidates = new List<LeaderCandidate>();

        IEnumerable<Player> snapshot = null;

        try
        {
            snapshot = Participants?.Invoke();
        }
        catch (Exception ex)
        {
            log.Error($"[AVATAR] fighter 0x{Guid}: the participant read threw; no leader this check", ex);
        }

        if (snapshot != null)
        {
            foreach (var p in snapshot)
            {
                if (p == null || !players.TryAdd(p.Guid.Full, p))
                    continue;

                candidates.Add((Describe ?? DescribeLive)(p));
            }
        }

        var currentListed = current != null && players.ContainsKey(current.Guid.Full);
        var chosen = ChooseLeader(candidates, currentListed ? current.Guid.Full : null);
        var next = chosen.HasValue ? players[chosen.Value] : null;

        if (ReferenceEquals(next, current))
            return false;

        leader = next;

        // the voice. The first pick is the spawn line's moment; a higher-level arrival or a member back from the pen taking
        // the lead over a leader who still stands says nothing. Only a LOST leader (down, or gone) speaks.
        var currentLost = current != null && !(currentListed && candidates.Any(c => c.Guid == current.Guid.Full && c.Alive && c.Present));

        // A new leader says nothing: the fighter holds its anchor and follows nobody (owner ruling 2026-12-03). All down
        // is the one leader-driven line.
        try
        {
            if (currentLost && next == null && candidates.Count > 0 && candidates.All(c => !c.Alive))
                AvatarFighterVoice.Say(this, FighterVoiceTrigger.AllDown);
        }
        catch (Exception ex)
        {
            log.Error($"[AVATAR] fighter 0x{Guid}: the leader voice line threw", ex);
        }

        try
        {
            LeaderChanged?.Invoke(this, current, next);
        }
        catch (Exception ex)
        {
            log.Error($"[AVATAR] fighter 0x{Guid}: the leader-change callback threw", ex);
        }

        return true;
    }

    /// <summary>Test seam: how a participant is described to <see cref="ChooseLeader"/>. Null: the live reads (<see cref="DescribeLive"/>).</summary>
    internal Func<Player, LeaderCandidate> Describe { get; set; }

    // a hidden or cloaked admin is never present: never the leader the voice tracks, so never named in a line
    private LeaderCandidate DescribeLive(Player p) => new LeaderCandidate(p.Guid.Full, p.Level ?? 0, !(IsDown ?? DefaultIsDown)(p), (IsPresentSeam ?? IsPresent)(p) && !AvatarFighterVoice.IsHidden(p));

    /// <summary>
    /// Whether a participant counts as down (never a leader; all of them down is the all-down line). Null: dead. The Gauntlet
    /// sets dead OR held in the death pen, so a held member stays a candidate who is down, not one who left.
    /// </summary>
    public Func<Player, bool> IsDown { get; set; }

    private static bool DefaultIsDown(Player p) => p.IsDead;

    /// <summary>Test seam: the presence read (<see cref="IsPresent"/> when null).</summary>
    internal Func<Player, bool> IsPresentSeam { get; set; }

    private bool IsEligible(Player p)
    {
        var c = (Describe ?? DescribeLive)(p);
        return c.Alive && c.Present;
    }

    /// <summary>
    /// In the world, not mid-teleport, in this fighter's instance and on its tick thread (CombatPet's own follow rule, so a
    /// member who left the landblock is never chosen). A private event's participants are already only those near its anchor
    /// (AvatarEventFighterHost.People); the Gauntlet's are the copy's members.
    /// </summary>
    private bool IsPresent(Player p)
    {
        if (p.PhysicsObj == null || p.Location == null || p.Teleporting || Location == null)
            return false;

        return p.Location.Instance == Location.Instance && SharesTickThreadWith(p);
    }

    // ---- overrides ----------------------------------------------------------------------------------------------------

    /// <summary>No owner, so no owner-lost destroy and no owner leash (see the class summary).</summary>
    public override void SlowTick(double currentUnixTime)
    {
    }

    /// <summary>
    /// The leader (for the voice), the aura and the voice, then CombatPet.HandleFindTarget, which keeps a valid target or
    /// picks one (<see cref="FindNextTarget"/>: the nearest admitted monster within <see cref="EngageRadius"/> of the anchor,
    /// none while the fighter is past <see cref="LeashRadius"/>). A held target more than <see cref="EngageRadius"/> +
    /// <see cref="DropMargin"/> from the anchor, or a chase that carries the fighter past <see cref="LeashRadius"/>, is dropped,
    /// so the next idle tick walks it home. Only a target that survives that check ends a walk home.
    /// </summary>
    public override void HandleFindTarget()
    {
        RefreshLeader(Timers.RunningTime);
        TickAura(Timers.RunningTime);
        TickVoice(Timers.RunningTime);

        base.HandleFindTarget();

        var anchor = Anchor;

        if (anchor != null && Location != null && AttackTarget is Creature target && target.Location != null
            && ShouldDropTarget(Location.DistanceTo(anchor), target.Location.DistanceTo(anchor), LeashRadius, EngageRadius, DropMargin))
        {
            StopMovingForTeleport();
            PhysicsObj?.unstick_from_object();
            ResetAttack();
            AttackTarget = null;
        }

        // the attack branch continues an IsMoving MoveTo (Monster_Tick calls Movement()), which would carry the fighter on to
        // the anchor instead of turning toward the new target. After the drop check: a target dropped this tick must not
        // cancel the walk, or a fighter past the leash would stop, drop, re-issue and stop again every tick.
        if (AttackTarget != null && returningToAnchor)
            EndAnchorReturn(cancelMove: true);
    }

    /// <summary>
    /// The anchored target pick: the nearest admitted monster (CombatPet's own admission, GetNearbyMonsters) whose distance
    /// from the ANCHOR is within <see cref="EngageRadius"/> (<see cref="PickAnchoredTarget"/>). It replaces the pet pick's
    /// own awareness-range test, which measures from the fighter. Nothing while the fighter itself is past
    /// <see cref="LeashRadius"/>. Without an anchor, the pet pick as before.
    /// </summary>
    public override bool FindNextTarget()
    {
        var anchor = Anchor;

        if (anchor == null || Location == null)
            return base.FindNextTarget();

        // past the leash it takes nothing: it is walking home, and a pick here would only be dropped by the leash check
        if (Location.DistanceTo(anchor) > LeashRadius)
            return false;

        var monsters = GetNearbyMonsters(NeverInitiates);
        var candidates = new List<AnchoredCandidate>(monsters.Count);

        for (var i = 0; i < monsters.Count; i++)
        {
            var m = monsters[i];

            if (m.Location == null || m.Location.Instance != anchor.Instance)
                continue;

            candidates.Add(new AnchoredCandidate(i, Location.DistanceTo(m.Location), m.Location.DistanceTo(anchor)));
        }

        var picked = PickAnchoredTarget(candidates, EngageRadius);

        if (picked < 0)
            return false;

        AttackTarget = monsters[picked];
        return true;
    }

    // ---- holding the anchor (owner ruling 2026-12-03) ------------------------------------------------------------------------

    private bool returningToAnchor;
    private double nextAnchorIssueAt;

    /// <summary>Seconds a walk home may go without closing on the anchor before the fighter is teleported there.</summary>
    public const double AnchorStuckSeconds = 10.0;

    /// <summary>Seconds between teleport attempts after one is refused.</summary>
    public const double AnchorTeleportRetrySeconds = 5.0;

    /// <summary>Seconds between the "walk home blocked" warnings of one fighter.</summary>
    public const double AnchorStuckLogIntervalSeconds = 60.0;

    private readonly PetFollowProgressTracker anchorProgress = new PetFollowProgressTracker();
    private double nextAnchorTeleportAt;
    private double? lastAnchorStuckLogAt;

    /// <summary>Test seam: the clock the walk home reads (Timers.RunningTime when null).</summary>
    internal Func<double> NowSeam { get; set; }

    private double AnchorNow() => NowSeam?.Invoke() ?? Timers.RunningTime;

    /// <summary>Test seam: puts the fighter at the anchor (<see cref="TeleportToAnchor"/> when null). True when placed.</summary>
    internal Func<Position, bool> TeleportToAnchorSeam { get; set; }

    /// <summary>Test seam: where the stuck warning goes (log.Warn when null).</summary>
    internal Action<string> StuckLogSeam { get; set; }

    /// <summary>True while the fighter is walking back to its anchor.</summary>
    internal bool ReturningToAnchor => returningToAnchor;

    /// <summary>
    /// Monster_Tick's idle step (no target): walk back to the anchor and stand there. In place of CombatPet's follow, which
    /// would follow a player. Without an anchor (never placed) it stands still, as the pet follow does with no one to follow.
    /// </summary>
    public override void TickFollowOwner()
    {
        var anchor = Anchor;

        if (anchor == null || PhysicsObj == null || Location == null || Location.Instance != anchor.Instance)
        {
            if (returningToAnchor)
                EndAnchorReturn(cancelMove: true);
            return;
        }

        // advance the physics MoveTo and broadcast the new position; in State.Awake this also clears IsMoving once
        // MoveToManager has no pending actions (Monster_Navigation.UpdatePosition), which the decision reads
        if (IsMoving)
            UpdatePosition();

        var now = AnchorNow();

        // stuck: a walk home (however many re-issues) that has not closed on the anchor for AnchorStuckSeconds - geometry in
        // the way, or a MoveTo that keeps ending short - is ended by a teleport (the pet follow's stuck rule, same tracker)
        if (returningToAnchor && anchorProgress.Update(now, Location.ToGlobal(), anchor.ToGlobal(), AnchorStuckSeconds) && now >= nextAnchorTeleportAt)
        {
            TryTeleportHome(anchor, now);
            return;
        }

        switch (DecideAnchorReturn(Location.DistanceTo(anchor), returningToAnchor, IsMoving, now >= nextAnchorIssueAt))
        {
            case AnchorReturnStep.Issue:
                if ((IssueAnchorMoveSeam ?? IssueAnchorMove)(anchor, now) && !returningToAnchor)
                {
                    returningToAnchor = true;
                    anchorProgress.Reset();
                    anchorProgress.Update(now, Location.ToGlobal(), anchor.ToGlobal(), AnchorStuckSeconds);
                }
                break;

            case AnchorReturnStep.Arrived:
                EndAnchorReturn(cancelMove: false);
                break;
        }
    }

    /// <summary>A walk home that made no progress: teleport to the anchor, with one rate-limited warning.</summary>
    private void TryTeleportHome(Position anchor, double now)
    {
        if (!lastAnchorStuckLogAt.HasValue || now - lastAnchorStuckLogAt.Value >= AnchorStuckLogIntervalSeconds)
        {
            lastAnchorStuckLogAt = now;
            var text = $"[AVATAR] fighter 0x{Guid}: the walk to its anchor made no progress for {AnchorStuckSeconds} s (at 0x{Location.Cell:X8} {Location.Pos}, anchor 0x{anchor.Cell:X8} {anchor.Pos}); teleporting it there (this warning at most every {AnchorStuckLogIntervalSeconds} s)";

            if (StuckLogSeam != null)
                StuckLogSeam(text);
            else
                log.Warn(text);
        }

        bool placed;

        try
        {
            placed = (TeleportToAnchorSeam ?? TeleportToAnchor)(anchor);
        }
        catch (Exception ex)
        {
            log.Error($"[AVATAR] fighter 0x{Guid}: the teleport to its anchor threw", ex);
            placed = false;
        }

        if (placed)
        {
            EndAnchorReturn(cancelMove: false);
            return;
        }

        // refused: keep walking, try again after the retry interval
        nextAnchorTeleportAt = now + AnchorTeleportRetrySeconds;
    }

    /// <summary>The live teleport to the anchor (the pet follow's physics teleport, then a position sync to clients).</summary>
    private bool TeleportToAnchor(Position anchor)
    {
        if (IsMoving)
            CancelPhysicsMoveTo();

        if (PhysicsTeleport(anchor) != ACE.Server.Physics.Common.SetPositionError.OK)
            return false;

        SyncTeleportedPosition();
        return true;
    }

    /// <summary>Test seam: issues the walk to the anchor (<see cref="IssueAnchorMove"/> when null). True when it went out.</summary>
    internal Func<Position, double, bool> IssueAnchorMoveSeam { get; set; }

    /// <summary>
    /// Starts a run to the anchor (the wire MoveToPosition and the server MoveTo carry the same speed, as the pet follow's do).
    /// False, issuing nothing, while the fighter is not ready to move (an attack's recovery, mid-animation).
    /// </summary>
    private bool IssueAnchorMove(Position anchor, double now)
    {
        if (!MoveReady())
            return false;

        if (MoveSpeed == 0.0f)
            GetMovementSpeed();

        var speed = MovementSpeedFactor;

        var motion = GetMoveToPosition(anchor, RunRate, 0.0f, speed);
        motion.MoveToParameters.DistanceToObject = AnchorArriveDistance;
        motion.RunRate = RunRate;

        CurrentMotionState = motion;
        EnqueueBroadcastMotion(motion);

        var mvp = new ACE.Server.Physics.Animation.MovementParameters
        {
            DistanceToObject = AnchorArriveDistance,
            WalkRunThreshold = 0.0f,
            Speed = speed,
        };

        PhysicsObj.MoveToPosition(new ACE.Server.Physics.Common.Position(anchor), mvp);

        // prevent snap forward
        PhysicsObj.UpdateTime = ACE.Server.Physics.Common.PhysicsTimer.CurrentTime;

        IsMoving = true;
        LastMoveTime = now;
        nextAnchorIssueAt = now + AnchorReissueSeconds;

        return true;
    }

    /// <summary>
    /// Ends a walk back to the anchor. <paramref name="cancelMove"/> also cancels a MoveTo still in flight and stops the run on
    /// the clients (as CombatPet's StopFollowingOwner does); the attack branch broadcasts its own MoveTo toward a new target.
    /// </summary>
    private void EndAnchorReturn(bool cancelMove)
    {
        returningToAnchor = false;
        anchorProgress.Reset();

        if (!cancelMove)
            return;

        if (IsMoving)
            CancelPhysicsMoveTo();

        EnqueueBroadcastMotion(new Motion(CurrentMotionState.Stance, MotionCommand.Ready));
    }

    // ---- the Warden taunt (owner ruling 2026-11-25) -----------------------------------------------------------------------

    /// <summary>
    /// The run whose creatures this fighter's taunt pulse may pull, or null: no pulse at all. Set together with the pulse
    /// interval by <see cref="ArmTauntPulse"/> each time the Gauntlet places the fighter (a respawn included), from the run's tuning snapshot; a private event's fighter is never armed.
    /// </summary>
    public IGauntletCreatureOwner TauntScope { get; private set; }

    /// <summary>
    /// Gives the fighter the Revenant Warden's (Tank) taunt pulse (CombatPet.TickTauntPulse): every
    /// <paramref name="intervalSeconds"/> (allegiance_gauntlet_fighter_taunt_seconds), the same 15 m reach, line of sight,
    /// the player Taunt's base hold and the cap of three held at once, over <see cref="TauntPulseSide"/>. A null scope, or
    /// an interval that is not a positive number, leaves the pulse off.
    /// </summary>
    internal void ArmTauntPulse(IGauntletCreatureOwner scope, double intervalSeconds)
    {
        TauntScope = scope;
        SummonTauntInterval = scope != null && double.IsFinite(intervalSeconds) && intervalSeconds > 0.0 ? intervalSeconds : 0.0;
    }

    /// <summary>
    /// The fighter has no owner, so "the owner's side" a Tank pet defends becomes its run's side: a creature of THIS run
    /// (Creature.P_Gauntlet is <see cref="TauntScope"/>) whose current target is this fighter, a participant
    /// (<see cref="Participants"/>, read once per pulse), or a participant's pet. Null - no pulse - when unarmed or once the
    /// run is no longer live.
    /// </summary>
    protected override Func<Creature, bool> TauntPulseSide()
    {
        var scope = TauntScope;

        if (scope == null || !scope.IsLive)
            return null;

        var participants = ParticipantGuids();

        return monster => IsRunTauntCandidate(monster, scope, this, participants);
    }

    /// <summary>The engagement rule of the fighter's pulse, pure over its inputs: a creature of <paramref name="scope"/> engaged with the run's side.</summary>
    internal static bool IsRunTauntCandidate(Creature monster, IGauntletCreatureOwner scope, GauntletAvatarFighter fighter, ISet<uint> participants)
    {
        if (monster == null || scope == null || !ReferenceEquals(monster.P_Gauntlet, scope))
            return false;

        // read once: a second read could observe a different target (PetEngagement's rule)
        return IsOnRunSide(monster.AttackTarget, fighter, participants);
    }

    /// <summary>
    /// True when <paramref name="target"/> is on the run's side: <paramref name="fighter"/> itself, a participant, or a
    /// participant's pet. Another fighter, any other player or pet, and anything else are not.
    /// </summary>
    internal static bool IsOnRunSide(WorldObject target, GauntletAvatarFighter fighter, ISet<uint> participants)
    {
        switch (target)
        {
            case GauntletAvatarFighter other:
                return fighter != null && ReferenceEquals(other, fighter);
            case Player player:
                return participants != null && participants.Contains(player.Guid.Full);
            case Pet pet:
                var owner = pet.P_PetOwner;
                return owner != null && participants != null && participants.Contains(owner.Guid.Full);
            default:
                return false;
        }
    }

    /// <summary>The participants' guids, from one snapshot read. A read that throws is logged and gives none (the fighter's own engagement still counts).</summary>
    private HashSet<uint> ParticipantGuids()
    {
        var guids = new HashSet<uint>();

        try
        {
            var snapshot = Participants?.Invoke();

            if (snapshot != null)
            {
                foreach (var p in snapshot)
                {
                    if (p != null)
                        guids.Add(p.Guid.Full);
                }
            }
        }
        catch (Exception ex)
        {
            log.Error($"[AVATAR] fighter 0x{Guid}: the participant read threw; this taunt pulse counts the fighter only", ex);
        }

        return guids;
    }

    // ---- the aura (owner direction 2026-11-25: a boon to the team while it stands) -------------------------------------------

    /// <summary>The run whose members this fighter's aura covers (0: no aura). Set by <see cref="ArmAura"/> at each Gauntlet placement.</summary>
    public uint AuraRunKey { get; private set; }

    /// <summary>Metres from the fighter inside which a member is covered (allegiance_gauntlet_fighter_aura_radius).</summary>
    public double AuraRadius { get; private set; }

    public int AuraDamageRating { get; private set; }
    public int AuraResistRating { get; private set; }

    /// <summary>True when an aura is armed with something to give.</summary>
    public bool AuraArmed => AuraRunKey != 0 && AuraRadius > 0 && (AuraDamageRating > 0 || AuraResistRating > 0);

    private double nextAuraPublishAt;

    /// <summary>
    /// Gives the fighter its run's aura (GauntletAura), from the run's tuning snapshot, each time the Gauntlet places it (a
    /// respawn included). A private event's fighter is never armed. A radius that is not a positive number, or both ratings
    /// 0, leaves it off.
    /// </summary>
    internal void ArmAura(uint runKey, double radius, long damageRating, long resistRating)
    {
        AuraRunKey = runKey;
        AuraRadius = double.IsFinite(radius) && radius > 0 ? radius : 0.0;
        AuraDamageRating = (int)Math.Clamp(damageRating, 0L, GauntletTuning.AuraRatingCeiling);
        AuraResistRating = (int)Math.Clamp(resistRating, 0L, GauntletTuning.AuraRatingCeiling);
        nextAuraPublishAt = 0;
    }

    /// <summary>
    /// Test seam: the members as the aura sees them. Null: the live read over <see cref="Participants"/> (down through
    /// <see cref="IsDown"/>, where they stand from their Location, skipping one mid-teleport or not in the world).
    /// </summary>
    internal Func<IEnumerable<GauntletAura.AuraCandidate>> AuraCandidatesSeam { get; set; }

    /// <summary>
    /// Every <see cref="GauntletAura.PublishSeconds"/> (beside the leader refresh): decides who stands in the aura and
    /// publishes it. A dead fighter, one whose run's copy is no longer live, or one with no position clears its aura instead.
    /// Returns true when it published.
    /// </summary>
    internal bool TickAura(double now)
    {
        if (!AuraArmed)
            return false;

        if (nextAuraPublishAt > 0 && now < nextAuraPublishAt)
            return false;

        nextAuraPublishAt = now + GauntletAura.PublishSeconds;

        // a reported death counts at once, even before the health write lands
        if (IsDead || System.Threading.Volatile.Read(ref deathReported) != 0 || Owner?.IsLiveCopy != true || Location == null || Location.Instance == 0)
        {
            GauntletAura.ClearFrom(this);
            return false;
        }

        HashSet<uint> members;

        try
        {
            members = GauntletAura.Members((AuraCandidatesSeam ?? LiveAuraCandidates)(), Location, !IsDead, AuraRadius);
        }
        catch (Exception ex)
        {
            log.Error($"[GAUNTLET] fighter 0x{Guid}: the aura member read threw; no aura this second", ex);
            GauntletAura.ClearFrom(this);
            return false;
        }

        GauntletAura.Publish(new GauntletAura.Snapshot(AuraRunKey, Location.Instance, this, GauntletAura.Now(), AuraDamageRating, AuraResistRating, members));

        // a death that landed while the set was being built (its clear ran before this publish) must not leave the set up
        if (IsDead || System.Threading.Volatile.Read(ref deathReported) != 0)
        {
            GauntletAura.ClearFrom(this);
            return false;
        }

        return true;
    }

    private IEnumerable<GauntletAura.AuraCandidate> LiveAuraCandidates()
    {
        var list = new List<GauntletAura.AuraCandidate>();
        var snapshot = Participants?.Invoke();

        if (snapshot == null)
            return list;

        foreach (var p in snapshot)
        {
            if (p == null || p.PhysicsObj == null || p.Teleporting || p.Location == null)
                continue;

            list.Add(new GauntletAura.AuraCandidate(p.Guid.Full, (IsDown ?? DefaultIsDown)(p), p.Location));
        }

        return list;
    }

    // ---- the periodic voice -----------------------------------------------------------------------------------------------

    private double nextVoiceAt;

    /// <summary>Re-reads the period after this many seconds while the periodic line is off, so turning it on takes effect.</summary>
    public const double VoiceOffRecheckSeconds = 30.0;

    /// <summary>The periodic line, every allegiance_avatar_fighter_voice_seconds from placement. Returns true when it spoke.</summary>
    internal bool TickVoice(double now)
    {
        if (IsDead)
            return false;

        if (nextVoiceAt > 0 && now < nextVoiceAt)
            return false;

        long period;

        try
        {
            period = AvatarFighterVoice.PeriodSeconds();
        }
        catch (Exception ex)
        {
            log.Debug($"[AVATAR] fighter 0x{Guid}: the voice period read threw", ex);
            period = 0;
        }

        var due = AvatarFighterVoice.PeriodicDue(now, nextVoiceAt, period);

        nextVoiceAt = now + (period > 0 ? period : VoiceOffRecheckSeconds);

        if (due)
            AvatarFighterVoice.Say(this, FighterVoiceTrigger.Periodic);

        return due;
    }

    /// <summary>Reports the death to the run once (the run counts it and schedules the respawn), then dies as any combat pet.</summary>
    public override DeathMessage OnDeath(DamageHistoryInfo lastDamager, DamageType damageType, bool criticalHit = false)
    {
        if (deathReported == 0)
            AvatarFighterVoice.Say(this, FighterVoiceTrigger.Death);

        ReportDeathOnce();

        return base.OnDeath(lastDamager, damageType, criticalHit);
    }

    /// <summary>The once-only half of <see cref="OnDeath"/>. True when this call reported.</summary>
    internal bool ReportDeathOnce()
    {
        // the aura goes the moment the fighter falls, not three seconds later
        GauntletAura.ClearFrom(this);

        if (System.Threading.Interlocked.Exchange(ref deathReported, 1) != 0)
            return false;

        // a dead fighter is no Transfusion recipient; Owner itself stays (other paths read it)
        ReleaseOwnedCount();

        var owner = Owner;

        if (owner == null)
            return false;

        try
        {
            owner.OnFighterDied(this);
        }
        catch (Exception ex)
        {
            log.Error($"[GAUNTLET] fighter 0x{Guid}: the death report threw", ex);
        }

        return true;
    }

    // ---- damage intake cap ----------------------------------------------------------------------------------------------

    private readonly object capLock = new object();
    private double capTokens;
    private double capLastAt;

    /// <summary>
    /// The three damage paths' hook (Creature.TakeDamage, SpellProjectile.DamageTarget, the life-magic Harm in
    /// WorldObject_Magic): a hit on the fighter comes back capped, any other target unchanged after one type test.
    /// A hit whose <paramref name="source"/> is a player or a player's pet comes back 0: the backstop behind
    /// Player.CanDamage and <see cref="RefusesPlayerHarm"/>, for any path that reaches the write without asking them
    /// (owner ruling 2026-12-03: players cannot attack the fighter).
    /// </summary>
    public static float CapGauntletFighterHit(Creature target, WorldObject source, float amount)
    {
        if (target is not GauntletAvatarFighter fighter)
            return amount;

        if (amount > 0 && IsPlayerSource(source))
            return 0;

        return fighter.CapIncomingHit(amount, ACE.Common.Time.GetUnixTime());
    }

    /// <summary>
    /// True for a hit's source that is a player or belongs to one: a Player, a combat pet with a player owner
    /// (WorldEventHooks.ResolveAttackingPlayer, the combat credit's resolution), or any other pet with a player owner. The
    /// fighter itself (no owner) and every monster are false.
    /// </summary>
    public static bool IsPlayerSource(WorldObject source) =>
        source is Player || WorldEventHooks.ResolveAttackingPlayer(source) != null || (source is Pet pet && pet.P_PetOwner != null);

    /// <summary>
    /// A hit re-sized by WorldEventHoldRules.CapProtectedHit: at most max health over the stamp's min_death_seconds, with
    /// burst_seconds of that held as burst. A heal (0 or less) and a fighter with no stamp pass through.
    /// </summary>
    internal float CapIncomingHit(float amount, double now)
    {
        var stamp = Stamp;

        if (!(amount > 0) || stamp == null)
            return amount;

        var max = Health.MaxValue;
        float capped;

        lock (capLock)
            capped = WorldEventHooks.CapProtectedHit(amount, max, stamp.MinDeathSeconds, stamp.BurstSeconds, ref capTokens, ref capLastAt, now);

        Ledger?.AddHit(amount, capped);
        return capped;
    }

    /// <summary>The run's telemetry tallies (intake before and after the cap, heals), or null outside a Gauntlet run.</summary>
    internal GauntletFighterLedger Ledger { get; set; }

    /// <summary>A full bucket: the next hit gets the whole burst (a restamp or a respawn).</summary>
    private void ResetCap()
    {
        lock (capLock)
        {
            capTokens = 0;
            capLastAt = 0;
        }
    }

    // ---- members' heals and buffs ----------------------------------------------------------------------------------------

    /// <summary>
    /// Player.IsInvalidTarget, beside the Hold knight's IsInvalidHoldSpellTarget and ahead of the beneficial-on-creature
    /// refusal: true when <paramref name="target"/> is a fighter, with <paramref name="invalid"/> the decision (only a
    /// beneficial spell, and only while its run's copy is live). False - decide as before - for every other target, after
    /// one type test.
    /// </summary>
    public static bool IsInvalidFighterSpellTarget(Creature target, ACE.Server.Entity.Spell spell, out bool invalid)
    {
        if (target is not GauntletAvatarFighter fighter)
        {
            invalid = false;
            return false;
        }

        invalid = IsInvalidFighterSpell(fighter.AcceptsBeneficialSpells, IsSupportSpell(spell));
        return true;
    }

    /// <summary>Pure core of <see cref="IsInvalidFighterSpellTarget"/>: valid only when a support spell and the copy is live.</summary>
    public static bool IsInvalidFighterSpell(bool acceptsBeneficial, bool isSupport) => !(acceptsBeneficial && isSupport);

    /// <summary>
    /// Pure: a Transfer that only ever ADDS health to its target and takes nothing from the target's health, the "X to Health
    /// Other" family on the fighter (owner ruling 2026-12-03). The target is the destination (TargetDestination, never
    /// CasterDestination), the destination vital is Health, and the source is either the caster (Infuse Health Other:
    /// CasterSource) or a target vital other than Health (Stamina to Health Other, Mana to Health Other: TargetSource on
    /// Stamina or Mana, which the dat flags harmful because they spend the target's own stamina or mana). A Drain
    /// (TargetSource, CasterDestination) and every Boost, Enchantment or Projectile is false.
    /// </summary>
    public static bool IsHealTransfer(SpellType type, TransferFlags flags, PropertyAttribute2nd source, PropertyAttribute2nd destination)
    {
        if (type != SpellType.Transfer || destination != PropertyAttribute2nd.Health)
            return false;

        if (!flags.HasFlag(TransferFlags.TargetDestination) || flags.HasFlag(TransferFlags.CasterDestination))
            return false;

        if (flags.HasFlag(TransferFlags.CasterSource))
            return !flags.HasFlag(TransferFlags.TargetSource);

        return flags.HasFlag(TransferFlags.TargetSource) && source != PropertyAttribute2nd.Health;
    }

    /// <summary><see cref="IsHealTransfer(SpellType, TransferFlags, PropertyAttribute2nd, PropertyAttribute2nd)"/> on a spell. False for null.</summary>
    public static bool IsHealTransfer(ACE.Server.Entity.Spell spell) =>
        spell != null && IsHealTransfer(spell.MetaSpellType, spell.TransferFlags, spell.Source, spell.Destination);

    /// <summary>
    /// A spell a member may cast ON THE FIGHTER: any beneficial spell, plus a heal transfer (<see cref="IsHealTransfer(ACE.Server.Entity.Spell)"/>,
    /// harmful in the dat but a heal here). Only ever asked about a fighter target; nowhere else does a heal transfer change rules.
    /// </summary>
    public static bool IsSupportSpell(ACE.Server.Entity.Spell spell) => spell != null && (spell.IsBeneficial || IsHealTransfer(spell));

    /// <summary>
    /// <see cref="IsSupportSpell"/> when <paramref name="target"/> is a fighter, otherwise the spell's own Beneficial flag
    /// (unchanged for every other target). Player.IsInvalidTarget's death-hold refusal reads it, so a held member cannot feed
    /// the fighter a heal transfer either.
    /// </summary>
    public static bool IsSupportSpellOn(WorldObject target, ACE.Server.Entity.Spell spell) =>
        target is GauntletAvatarFighter ? IsSupportSpell(spell) : spell != null && spell.IsBeneficial;

    /// <summary>True when <paramref name="target"/> is a fighter and <paramref name="spell"/> is a heal transfer. One type test otherwise.</summary>
    public static bool IsHealTransferOnFighter(WorldObject target, ACE.Server.Entity.Spell spell) =>
        target is GauntletAvatarFighter && IsHealTransfer(spell);

    /// <summary>
    /// Player.CheckPKStatusVsTarget, ahead of the creature PK-type rule: true when <paramref name="target"/> is a fighter and
    /// <paramref name="spell"/> is a non-harmful spell or a heal transfer. The fighter is RubberGlue (its NPC presentation), so
    /// without this a heal or buff from any caster of a different PK status was refused as NotSamePKType. Harmful spells and a
    /// null spell (the melee and missile probes) are refused earlier by <see cref="RefusesPlayerHarm"/>; every other target is
    /// decided as before, after one type test. Whether the fighter is a valid spell target at all (a live run's copy) is
    /// Player.IsInvalidTarget's call, not this one.
    /// </summary>
    public static bool SkipsPkTypeRule(WorldObject target, ACE.Server.Entity.Spell spell) =>
        target is GauntletAvatarFighter && spell != null && (!spell.IsHarmful || IsHealTransfer(spell));

    /// <summary>
    /// Player.CheckPKStatusVsTarget, beside the Hold knight's RefusesPlayerHarm: true when <paramref name="target"/> is a fighter
    /// and the action is harmful (a null spell, the melee and missile probe, or a harmful spell that is not a heal transfer).
    /// The fighter is shown to clients as attackable, so this is the gate every player harm path asks: Player.DamageTarget
    /// (melee, missile, multi-shot arrows, Riposte), the cleave and multi-shot candidate filters, SpellProjectile's collision,
    /// the AoE class abilities (with CanDamage) and the cast's own PK check. Independent of the caster's PK status, Free
    /// included. One type test for every other target.
    /// </summary>
    public static bool RefusesPlayerHarm(WorldObject target, ACE.Server.Entity.Spell spell) =>
        target is GauntletAvatarFighter && (spell == null || (spell.IsHarmful && !IsHealTransfer(spell)));

    /// <summary>True while this fighter belongs to a live run (Staging, Active or Intermission) and is alive.</summary>
    public bool AcceptsBeneficialSpells => !IsDead && Owner?.IsLiveCopy == true;

    // ---- members' healing kits -------------------------------------------------------------------------------------------

    /// <summary>
    /// The default most health, as a share of the fighter's maximum, that kits and heal spells may restore in any ten seconds
    /// (a token bucket, the Hold knight's player-heal shape): a private event's fighter keeps it. A Gauntlet fighter is given
    /// its run's allegiance_gauntlet_fighter_heal_share_per_ten_seconds at placement (<see cref="KitHealSharePerTenSeconds"/>).
    /// </summary>
    public const double KitHealMaxSharePerTenSeconds = 0.25;

    /// <summary>This fighter's heal bucket size per ten seconds, as a share of its maximum health (set at placement).</summary>
    public double KitHealSharePerTenSeconds { get; internal set; } = KitHealMaxSharePerTenSeconds;

    private double kitTokens;
    private double kitLastAt;

    /// <summary>Healer.HandleActionUseOnTarget: true for a fighter (the kit path is the fighter's, accepted or refused). One type test.</summary>
    public static bool IsFighterHealTarget(WorldObject target) => target is GauntletAvatarFighter;

    /// <summary>Pure core of the kit decision: a health kit only, only while the run's copy is live and the fighter alive.</summary>
    public static bool AcceptsKit(PropertyAttribute2nd kitVital, bool acceptsBeneficial) => kitVital == PropertyAttribute2nd.Health && acceptsBeneficial;

    /// <summary>True when a health kit may be used on this fighter now (a live copy, alive).</summary>
    public bool AcceptsHealthKit(PropertyAttribute2nd kitVital) => AcceptsKit(kitVital, AcceptsBeneficialSpells);

    /// <summary>
    /// Applies a kit's raw heal (healing skill x kit bonus, rolled by Healer): converted to a share of the fighter's max
    /// health the way the Hold knight converts a player heal (WorldEventHoldRules.ConvertPlayerHeal, so a typical kit restores
    /// a few percent however large the scaled health), through a ten-second bucket so a crowd of kits cannot make it
    /// unkillable, and never above its missing health. Its landblock thread. Returns the health restored, with
    /// <paramref name="outcome"/> Healed, Full (already full) or Refused (not a live copy, dead, or the bucket is dry).
    /// </summary>
    internal int ApplyKitHeal(double raw, double now, out ACE.Server.WorldEvents.Hold.HoldHealOutcome outcome)
    {
        if (!AcceptsBeneficialSpells)
        {
            outcome = ACE.Server.WorldEvents.Hold.HoldHealOutcome.Refused;
            return 0;
        }

        var max = Health.MaxValue;
        var missing = (int)(max - Math.Min(max, Health.Current));

        if (missing <= 0)
        {
            outcome = ACE.Server.WorldEvents.Hold.HoldHealOutcome.Full;
            return 0;
        }

        int converted;

        lock (capLock)
            converted = WorldEventHooks.ConvertPlayerHeal(raw, max, KitHealSharePerTenSeconds, ref kitTokens, ref kitLastAt, now);

        var healed = Math.Min(converted, missing);

        if (healed <= 0)
        {
            outcome = ACE.Server.WorldEvents.Hold.HoldHealOutcome.BudgetSpent;
            return 0;
        }

        UpdateVitalDelta(Health, healed);
        Ledger?.AddHeal(healed);
        outcome = ACE.Server.WorldEvents.Hold.HoldHealOutcome.Healed;
        return healed;
    }

    /// <summary>
    /// Queues <see cref="ApplyKitHeal"/> on the fighter's own landblock (the healer may stand on another thread) and calls
    /// <paramref name="reply"/> there with the result. False when the fighter has no landblock (nothing queued).
    /// </summary>
    public bool QueueKitHeal(double raw, Action<int, ACE.Server.WorldEvents.Hold.HoldHealOutcome> reply)
    {
        var landblock = CurrentLandblock;

        if (landblock == null)
            return false;

        landblock.EnqueueAction(new ACE.Server.Entity.Actions.ActionEventDelegate(() =>
        {
            var healed = ApplyKitHeal(raw, ACE.Common.Time.GetUnixTime(), out var outcome);
            reply?.Invoke(healed, outcome);
        }));

        return true;
    }

    /// <summary>Test seam: queues a heal on the fighter's landblock (<see cref="QueueKitHeal"/> by default).</summary>
    internal static Func<GauntletAvatarFighter, double, Action<int, ACE.Server.WorldEvents.Hold.HoldHealOutcome>, bool> QueueHeal = (f, raw, reply) => f.QueueKitHeal(raw, reply);

    /// <summary>
    /// The Health branch of a beneficial spell (WorldObject_Magic, the Boost write): a player's heal spell on the fighter goes
    /// through the kit heal (the same conversion and the same ten-second bucket), queued on the fighter's landblock, which
    /// sends the caster the result line. True when <paramref name="target"/> is a fighter: the caller then does not write
    /// the heal itself. False after one type test for every other target.
    /// </summary>
    public static bool TryQueueSpellHeal(Player caster, Creature target, double raw)
    {
        if (target is not GauntletAvatarFighter fighter)
            return false;

        var name = fighter.Name;

        void Reply(int healed, ACE.Server.WorldEvents.Hold.HoldHealOutcome outcome)
        {
            var text = WorldEventHooks.PlayerHealLine(name, healed, outcome, false, null);

            if (!string.IsNullOrEmpty(text))
                caster?.Session?.Network.EnqueueSend(new ACE.Server.Network.GameMessages.Messages.GameMessageSystemChat(text, ChatMessageType.Magic));
        }

        if (!QueueHeal(fighter, raw, Reply))
            Reply(0, ACE.Server.WorldEvents.Hold.HoldHealOutcome.Refused);

        return true;
    }

    // ---- Blood Mage Transfusion ----------------------------------------------------------------------------------------------

    /// <summary>
    /// READ-ONLY and pure: how much health the kit bucket would accept right now (the smaller of the fighter's missing health
    /// and the bucket's tokens after the refill since <paramref name="lastAt"/>). Mirrors WorldEventHoldRules.TakeFromBucket
    /// without changing anything. 0 for anything unusable.
    /// </summary>
    internal static int KitRoom(uint max, uint current, double share, double tokens, double lastAt, double now)
    {
        if (max == 0 || !(share > 0) || !double.IsFinite(share) || !double.IsFinite(now))
            return 0;

        var missing = (int)(max - Math.Min(max, current));

        if (missing <= 0)
            return 0;

        var capacity = max * share;
        var held = !(lastAt > 0) || !double.IsFinite(lastAt) || !double.IsFinite(tokens)
            ? capacity
            : Math.Min(capacity, tokens + capacity / 10.0 * Math.Max(0, now - lastAt));

        return Math.Min(missing, (int)Math.Floor(held));
    }

    /// <summary>
    /// What this fighter asks of a Transfusion surplus, in raw heal points: the points whose conversion fits the room the kit
    /// bucket has now (so the surplus is not spent on a heal the bucket then refuses). 0 when it cannot take a heal. Runs on the
    /// caster's thread, which is safe because the caster and the fighter share a landblock (the scan checked that first).
    /// The 250-raw-point ceiling is the Hold knights' (WorldEventHoldRules.RawPointsForHealth), shared on purpose.
    /// </summary>
    internal uint TransfusionDemand(double now)
    {
        if (!AcceptsBeneficialSpells)
            return 0;

        int room;

        lock (capLock)
            room = KitRoom(Health.MaxValue, Health.Current, KitHealSharePerTenSeconds, kitTokens, kitLastAt, now);

        return WorldEventHooks.RawPointsForHealth(room, Health.MaxValue);
    }

    /// <summary>
    /// Pure: a Transfusion surplus skips a fighter BECAUSE ITS BUDGET IS DRY (owner ruling 2026-12-03: say so, instead of a
    /// silent skip): it accepts heals and is hurt, but the kit bucket has no room. False when it is full, refuses heals, or
    /// would take a share.
    /// </summary>
    internal static bool TransfusionBudgetDry(bool acceptsBeneficial, uint max, uint current, uint demand)
        => acceptsBeneficial && demand == 0 && current < max;

    /// <summary>
    /// <see cref="TransfusionBudgetDry(bool, uint, uint, uint)"/> on this fighter, for a <paramref name="demand"/> just read
    /// from <see cref="TransfusionDemand"/>. The caster's thread (same landblock, as TransfusionDemand).
    /// </summary>
    internal bool TransfusionBudgetDry(uint demand) => TransfusionBudgetDry(AcceptsBeneficialSpells, Health.MaxValue, Health.Current, demand);

    /// <summary>
    /// The line a Blood Mage gets when a Drain's surplus could not reach a hurt fighter because its heal budget is dry: the
    /// kit and heal-spell refusal verbatim (WorldEventHoldRules.PlayerHealLine, BudgetSpent), so the three heal paths read alike.
    /// </summary>
    internal static string TransfusionBudgetDryLine(string name) =>
        WorldEventHooks.PlayerHealLine(name, 0, ACE.Server.WorldEvents.Hold.HoldHealOutcome.BudgetSpent, false, null);

    /// <summary>WorldObject_Magic's Transfusion recipient scan: true for a fighter that bid nothing because its budget is dry (collect it).</summary>
    public static bool IsTransfusionBudgetDry(Creature recipient, uint demand) =>
        recipient is GauntletAvatarFighter fighter && fighter.TransfusionBudgetDry(demand);

    /// <summary>Seconds a caster waits between two budget-dry lines (owner review 2026-12-03: one per 10 s).</summary>
    public const double TransfusionDryLineSeconds = 10.0;

    /// <summary>Pure: a dry line may be sent at <paramref name="now"/> after one sent at <paramref name="lastAt"/> (0 = never).</summary>
    internal static bool DryLineDue(double lastAt, double now, double seconds) => !(lastAt > 0) || now - lastAt >= seconds;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Player, System.Runtime.CompilerServices.StrongBox<double>> dryLineAt = new();

    /// <summary>Test seam: where the line goes (the caster's session by default).</summary>
    internal static Action<Player, string> SendDryLine = (caster, text) =>
        caster?.Session?.Network.EnqueueSend(new ACE.Server.Network.GameMessages.Messages.GameMessageSystemChat(text, ChatMessageType.Magic));

    /// <summary>
    /// The Drain payout, once per cast: tells <paramref name="caster"/> that a hurt fighter's heal budget is dry, with the kit
    /// line verbatim, when the cast really offered a surplus (<paramref name="offeredSurplus"/> above 0) and the caster has not
    /// been told in the last <see cref="TransfusionDryLineSeconds"/>. One line per cast (the first dry fighter). The scan that
    /// fills <paramref name="dryFighters"/> runs on the primary strike only, so a Crimson Harvest secondary sends nothing.
    /// True when the line was sent. The caster's thread.
    /// </summary>
    public static bool TryTellTransfusionBudgetDry(Player caster, List<Creature> dryFighters, uint offeredSurplus, double now)
    {
        if (caster == null || offeredSurplus == 0 || dryFighters == null || dryFighters.Count == 0)
            return false;

        var last = dryLineAt.GetValue(caster, _ => new System.Runtime.CompilerServices.StrongBox<double>(0));

        if (!DryLineDue(last.Value, now, TransfusionDryLineSeconds))
            return false;

        last.Value = now;
        SendDryLine(caster, TransfusionBudgetDryLine(dryFighters[0].Name));
        return true;
    }

    /// <summary>
    /// What a heal transfer (Infuse / Stamina / Mana to Health Other) on this fighter may heal right now, in raw heal points:
    /// the points whose conversion fits the kit bucket's room. Unlike <see cref="TransfusionDemand"/> there is no 250-point
    /// ceiling (code review 2026-12-03): kits and heal spells have none, so the 25% per ten seconds bucket is the only limit.
    /// 0 when it cannot take a heal. Reads only Health and, under the cap lock, the bucket.
    /// </summary>
    internal uint HealTransferDemand(double now)
    {
        if (!AcceptsBeneficialSpells)
            return 0;

        int room;

        lock (capLock)
            room = KitRoom(Health.MaxValue, Health.Current, KitHealSharePerTenSeconds, kitTokens, kitLastAt, now);

        return WorldEventHooks.RawPointsForHealthUncapped(room, Health.MaxValue);
    }

    /// <summary>Pure: a fighter is a Transfusion recipient when it accepts beneficial spells (live copy, alive) and is on the caster's landblock within reach.</summary>
    internal static bool TransfusionFighterQualifies(bool acceptsBeneficial, double? distanceOnSameLandblock, double reach)
        => acceptsBeneficial && distanceOnSameLandblock.HasValue && distanceOnSameLandblock.Value <= reach;

    /// <summary>
    /// Blood Mage Transfusion: the Avatar fighters a Drain Health surplus may feed, within the Transfusion reach of the caster, on
    /// the caster's own landblock. Null (no allocation) when none, and without a scan when no fighter belongs to a run or event.
    /// Caster's thread.
    /// </summary>
    public static List<Creature> TransfusionFighters(Creature caster)
    {
        if (!AnyOwned)
            return null;

        var landblock = caster?.CurrentLandblock;
        var location = caster?.Location;
        var objMaint = caster?.PhysicsObj?.ObjMaint;

        if (landblock == null || location == null || objMaint == null)
            return null;

        return SelectTransfusionFighters(objMaint.GetVisibleObjectsValuesOfTypeNonPlayerCreature(), c =>
        {
            // landblock first, so no other landblock's Location is ever read on this thread
            if (c.CurrentLandblock != landblock || c.Location == null)
                return null;

            return location.DistanceTo(c.Location);
        });
    }

    /// <summary>Core of <see cref="TransfusionFighters"/>: the candidates that are fighters and qualify. Null when none.</summary>
    internal static List<Creature> SelectTransfusionFighters(IEnumerable<Creature> candidates, Func<Creature, double?> distanceOnSameLandblock)
    {
        List<Creature> found = null;

        foreach (var c in candidates)
        {
            if (c is not GauntletAvatarFighter fighter)
                continue;

            // landblock and reach FIRST: a fighter elsewhere is never asked about its state, which belongs to its own thread
            var distance = distanceOnSameLandblock(c);

            // null = another landblock: no state read. The reach check lives in the pure rule (its argument is read only after this).
            if (!distance.HasValue)
                continue;

            if (!TransfusionFighterQualifies(fighter.AcceptsBeneficialSpells, distance, WorldObject.DrainSurplusRange))
                continue;

            if (found == null || !found.Contains(c))
                (found ??= new List<Creature>()).Add(c);
        }

        return found;
    }

    /// <summary>
    /// Blood Mage Transfusion payout: a fighter's share (raw heal points) goes through the kit heal, so it shares the kit and
    /// heal-spell bucket, lands on the fighter's landblock, credits the run ledger and sends the caster the result line.
    /// </summary>
    public static bool TryQueueTransfusionShare(Player caster, Creature fighter, double raw) => TryQueueSpellHeal(caster, fighter, raw);

    // ---- restamp ------------------------------------------------------------------------------------------------------------

    private IDictionary<CombatBodyPart, PropertiesBodyPart> authoredBodyParts;
    private readonly Dictionary<uint, int> authoredWeaponDamage = new Dictionary<uint, int>();

    /// <summary>
    /// Applies a wave's stamp: sets the shown level, skills, attributes, body-part and weapon damage, then the new maximum
    /// health at the old health fraction, and refills the damage cap. A null stamp (a refused wave) only refills the cap.
    /// The members' buffs and heals over time are never touched: they carry from one wave to the next (owner ruling
    /// 2026-12-16, Discord 1582034006466367578; they used to be wiped here), and the new maximum health is set against the
    /// maximum without enchantments (<see cref="EnchantmentHealthBonus"/>), so a max-health buff still adds its points on top
    /// of the stamp instead of being absorbed into the base health by the restamp.
    /// Its landblock thread.
    /// </summary>
    public void ApplyStamp(GauntletFighterStamp stamp, bool fullHealth = false)
    {
        var oldMax = Health.MaxValue;
        var oldCurrent = Health.Current;

        if (stamp != null)
        {
            SetProperty(PropertyInt.Level, stamp.Level);

            foreach (var kv in stamp.Skills)
            {
                // add: false - never hand the fighter a skill its weenie does not author
                var skill = GetCreatureSkill(kv.Key, false);

                if (skill != null && kv.Value > 0)
                    skill.InitLevel = kv.Value;
            }

            foreach (var kv in stamp.Attributes)
            {
                if (kv.Value > 0 && Attributes.TryGetValue(kv.Key, out var attribute) && attribute != null)
                {
                    attribute.StartingValue = kv.Value;
                    attribute.Ranks = 0;
                }
            }

            ApplyBodyAndWeapons(stamp.DamageTarget, stamp.ArmorTarget);

            Stamp = stamp;
        }

        var newMax = stamp?.MaxHealth ?? 0;

        if (newMax > 0)
            ACE.Server.WorldEvents.WorldEventSpawner.ApplyHealth(this, (int)Math.Min((long)newMax + EnchantmentHealthBonus(), int.MaxValue));

        var max = Health.MaxValue;
        Health.Current = fullHealth ? max : Math.Min(max, GauntletFighterStats.KeptHealth(oldCurrent, oldMax, max));

        if (Health.Current == 0 && !IsDead)
            Health.Current = 1;

        Stamina.Current = Stamina.MaxValue;
        Mana.Current = Mana.MaxValue;

        ResetCap();
    }

    /// <summary>
    /// The max health the fighter's enchantments add (negative for a debuff) at this moment: its enchanted maximum less its
    /// unenchanted one. ApplyStamp adds it to the stamp's maximum, so a members' max-health or Endurance buff is not absorbed
    /// into the base health by each restamp (and then lost when it expires).
    /// </summary>
    private int EnchantmentHealthBonus() => (int)Health.MaxValue - (int)Health.GetMaxValue(false);

    /// <summary>
    /// Body parts from the AUTHORED set each time (no drift over many restamps): the hit onto <paramref name="target"/> and
    /// the base armor onto <paramref name="armor"/> (the band armor, owner ruling 2026-11-25), either left authored when 0;
    /// then weapons from their authored damage. Both targets arrive final (their ratios already applied), so the normalizer
    /// is called at ratio 1.0 on each axis.
    /// </summary>
    private void ApplyBodyAndWeapons(uint target, uint armor)
    {
        if (target == 0 && armor == 0)
            return;

        Biota.PropertiesBodyPart = authoredBodyParts;
        DungeonCombatNormalizer.SetBossBodyParts(Biota, target, armor, 1.0, 1.0);

        if (target == 0)
            return;

        var items = EquippedObjects.Values.Concat(Inventory.Values).Where(i => i != null).Distinct().ToList();
        var launcher = items.FirstOrDefault(i => i is MissileLauncher);

        foreach (var item in items)
        {
            if (item is MissileLauncher)
                continue;

            if (!authoredWeaponDamage.TryGetValue(item.Guid.Full, out var authored))
            {
                authored = item.GetProperty(PropertyInt.Damage) ?? 0;
                authoredWeaponDamage[item.Guid.Full] = authored;
            }

            if (authored <= 0)
                continue;

            var modSource = item.WeenieType == WeenieType.Ammunition ? launcher : item;
            var damageMod = modSource?.GetProperty(PropertyFloat.DamageMod) ?? 1.0;

            item.SetProperty(PropertyInt.Damage, DungeonCombatNormalizer.WeaponDamageTarget(authored, damageMod, target, 1.0));
        }
    }

    // ---- weenie shaping (pure) ----------------------------------------------------------------------------------------

    /// <summary>
    /// A copy of <paramref name="donor"/> shaped as the fighter. The scalar dictionaries and the create list are copied (they
    /// are written); the rest is shared by reference, as MuleFormBody.CloneWithDonorBody does, and never written. Idempotent:
    /// the fighter weenie (wcid 1008504) is already shaped, and running it through again changes nothing.
    /// </summary>
    public static Weenie BuildFighterWeenie(Weenie donor, string name)
    {
        if (donor == null)
            throw new ArgumentNullException(nameof(donor));

        var clone = new Weenie
        {
            WeenieClassId = donor.WeenieClassId,
            ClassName = donor.ClassName,
            WeenieType = WeenieType.CombatPet,

            PropertiesBool = Copy(donor.PropertiesBool),
            PropertiesDID = Copy(donor.PropertiesDID),
            PropertiesFloat = Copy(donor.PropertiesFloat),
            PropertiesIID = Copy(donor.PropertiesIID),
            PropertiesInt = Copy(donor.PropertiesInt),
            PropertiesInt64 = Copy(donor.PropertiesInt64),
            PropertiesString = Copy(donor.PropertiesString),

            PropertiesPosition = donor.PropertiesPosition,
            PropertiesSpellBook = donor.PropertiesSpellBook,
            PropertiesAnimPart = donor.PropertiesAnimPart,
            PropertiesPalette = donor.PropertiesPalette,
            PropertiesTextureMap = donor.PropertiesTextureMap,
            PropertiesAttribute = donor.PropertiesAttribute,
            PropertiesAttribute2nd = donor.PropertiesAttribute2nd,
            PropertiesBodyPart = donor.PropertiesBodyPart,
            PropertiesSkill = donor.PropertiesSkill,

            // a death emote can hand items or XP to the last damager, and generators have no place on a fighter
            PropertiesEmote = null,
            PropertiesGenerator = null,
            PropertiesEventFilter = donor.PropertiesEventFilter,
            PropertiesBook = null,
            PropertiesBookPageData = null,

            // wield-only rows stay (the fighter's weapon); anything that would drop on a NoCorpse death goes
            PropertiesCreateList = donor.PropertiesCreateList?
                .Where(i => (i.DestinationType & (DestinationType.Contain | DestinationType.Treasure)) == 0)
                .Select(i => i.Clone())
                .ToList(),
        };

        clone.PropertiesBool[PropertyBool.AllegianceGauntletFighter] = true;
        clone.PropertiesBool[PropertyBool.Attackable] = true;
        clone.PropertiesBool[PropertyBool.NoCorpse] = true;
        clone.PropertiesBool.Remove(PropertyBool.SummonNeverInitiates);
        clone.PropertiesBool.Remove(PropertyBool.SummonCasterBrain);

        // the first Lifespan strip (the second is the constructor)
        clone.PropertiesInt.Remove(PropertyInt.Lifespan);

        clone.PropertiesDID.Remove(PropertyDataId.DeathTreasureType);

        // SummonTauntInterval is weenie data a Tank pet reads at construction. The fighter's pulse is armed from its run's
        // tuning at placement instead (ArmTauntPulse, allegiance_gauntlet_fighter_taunt_seconds), so a content value never
        // reaches it, and a fighter that is never armed (a private event's) never pulses.
        clone.PropertiesFloat.Remove(PropertyFloat.SummonTauntInterval);

        // NPC presentation (owner ruling 2026-11-23): a yellow NPC blip and the shopkeepers' PK status, as the Hold knights
        // wear. Neither is read by monster targeting (ObjectMaint excludes only PK-only creatures), so monsters still take it
        // as a target. The client is told it is attackable (ClientAttackable), so heal spells can be cast on it; the server
        // refuses every player attack (Player.CanDamage, RefusesPlayerHarm).
        clone.PropertiesInt[PropertyInt.RadarBlipColor] = (int)ACE.Entity.Enum.RadarColor.Yellow;
        clone.PropertiesInt[PropertyInt.PlayerKillerStatus] = (int)PlayerKillerStatus.RubberGlue;

        if (!string.IsNullOrEmpty(name))
            clone.PropertiesString[PropertyString.Name] = name;

        return clone;
    }

    private static Dictionary<TKey, TValue> Copy<TKey, TValue>(IDictionary<TKey, TValue> source) =>
        source == null ? new Dictionary<TKey, TValue>() : new Dictionary<TKey, TValue>(source);
}
