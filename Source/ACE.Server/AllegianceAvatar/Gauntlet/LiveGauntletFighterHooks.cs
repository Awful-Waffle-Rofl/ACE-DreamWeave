using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using log4net;

using ACE.Database;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

using Position = ACE.Entity.Position;

namespace ACE.Server.Avatars.Gauntlet;

/// <summary>
/// The production <see cref="IGauntletFighterHooks"/> (plan Task 8), installed on GauntletRunHooks.Live by
/// LiveGauntletEnvironment.Build. One slot per run holds its fighter and the last stamp:
/// <list type="bullet">
/// <item>Spawn (Staging): build the fighter from wcid 1008504, dress it, and place it at the centre, which it holds (owner ruling 2026-12-03): it fights monsters within GauntletAvatarFighter.EngageRadius of the centre and walks back when none is left.</item>
/// <item>Restamp: the fighter's power is fixed ONCE, at the run's start (owner ruling 2026-11-25): the first restamp that
/// carries a plan (wave 1, at the end of Staging) reads the Avatar's live level A (AvatarState.Level), computes the stamp
/// from that plan (GauntletFighterStats) and keeps it as the slot's start stamp. Later restamps never recompute health,
/// skills, attributes, damage or the intake cap; they never touch the members' buffs, and the level SHOWN is the
/// Avatar's own level A as read then (never the wave level), so it follows A while the stats stay put.</item>
/// <item>Respawn (after the respawn timer): a fresh fighter at the centre at full health with the start stamp, carrying the members' buffs the fallen one held (<see cref="GauntletFighterBuffs"/>).</item>
/// <item>Remove (Ending or close): take it out of the world, unbound first so the removal is never read as a death.</item>
/// </list>
/// A fighter's death reaches GauntletRun.OnFighterDied through its slot. Every hook is called on the world thread and does
/// its world work through <see cref="Enqueue"/>; a hook never throws into the run.
/// </summary>
internal sealed class LiveGauntletFighterHooks : IGauntletFighterHooks
{
    private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

    // ---- seams (tests replace them; the defaults are the live world) ------------------------------------------------------

    /// <summary>Builds an unplaced fighter, or null when the weenie is missing.</summary>
    internal Func<GauntletAvatarFighter> Create { get; init; } = AvatarFighterFactory.CreateFromWeenie;

    /// <summary>Dresses an unplaced fighter in its Avatar's look and scale (AvatarFighterFactory.Dress), before it is placed.</summary>
    internal Action<GauntletAvatarFighter, uint> Dress { get; init; } = (f, avatarId) => AvatarFighterFactory.Dress(f, avatarId);

    /// <summary>Runs an action on the landblock holding the run's centre. False when that landblock is gone.</summary>
    internal Func<GauntletRun, Action, bool> Enqueue { get; init; } = EnqueueOnCentre;

    /// <summary>Puts a shaped fighter into the world at its Location (EnterWorld plus Init's world half). False when refused.</summary>
    internal Func<GauntletAvatarFighter, bool> Place { get; init; } = AvatarFighterFactory.PlaceAtLocation;

    /// <summary>The Avatar's current level A (0 when the Avatar is gone).</summary>
    internal Func<uint, int> AvatarLevel { get; init; } = LiveAvatarLevel;

    /// <summary>
    /// The members the fighter fights beside (its voice's leader, its taunt's side and its audience): the run's members inside
    /// (its published snapshot), the ones held in the death pen included. A held member is a candidate who is DOWN (<see cref="IsHeld"/>, through the fighter's IsDown), so
    /// everyone dead or held is the all-down line, not an empty field. Read on the arena landblock's thread.
    /// </summary>
    internal Func<GauntletRun, IEnumerable<Player>> Participants { get; init; } = LiveParticipants;

    /// <summary>True while the character is held in a Gauntlet death pen.</summary>
    internal Func<uint, bool> IsHeld { get; init; } = guid => LiveGauntletDeathHooks.Instance.Holds.RunOf(guid) != null;

    /// <summary>Test seam: whether a member is dead.</summary>
    internal Func<Player, bool> IsDead { get; init; } = p => p.IsDead;

    /// <summary>Who hears the fighter: the run's members inside, the held ones included (they are still in the fight).</summary>
    internal Func<GauntletRun, IEnumerable<Player>> Audience { get; init; } = run => run.OnlineMembersInside();

    /// <summary>Takes a fighter out of the world.</summary>
    internal Action<GauntletAvatarFighter> Destroy { get; init; } = f => f.Destroy();

    /// <summary>The clock (unix seconds) the carried member buffs run against (tests replace it).</summary>
    internal Func<double> Clock { get; init; } = ACE.Common.Time.GetUnixTime;

    private readonly ConcurrentDictionary<uint, Slot> slots = new ConcurrentDictionary<uint, Slot>();

    /// <summary>One run's fighter. The fighter field is written only on the arena landblock's thread.</summary>
    internal sealed class Slot : IGauntletFighterOwner
    {
        public readonly GauntletRun Run;
        public readonly LiveGauntletFighterHooks Hooks;
        public volatile GauntletAvatarFighter Fighter;

        /// <summary>
        /// The members' buffs read off a fighter that fell (or was lost) and not yet written onto its replacement
        /// (<see cref="GauntletFighterBuffs"/>). Taken once per body, consumed by the placement that succeeds. Its landblock thread.
        /// </summary>
        public volatile List<FighterBuff> CarriedBuffs;

        /// <summary>The stamp placements and restamps apply: the start snapshot once <see cref="StatsFrozen"/>, with only its shown level following A.</summary>
        public volatile GauntletFighterStamp LastStamp;

        /// <summary>True once the start snapshot is taken (the first restamp that carried a plan). Never cleared.</summary>
        public volatile bool StatsFrozen;
        public volatile bool Removed;

        /// <summary>A Spawn or Respawn placement that has not yet succeeded: <see cref="Ensure"/> retries it.</summary>
        public volatile bool PlacePending;

        /// <summary>True once any fighter of this run has been placed: a later placement is a return, not the first spawn.</summary>
        public volatile bool EverPlaced;

        /// <summary>Placements failed in a row since the last success. Its landblock thread.</summary>
        public int PlaceFailures;

        public Slot(GauntletRun run, LiveGauntletFighterHooks hooks = null) { Run = run; Hooks = hooks; }

        public bool IsLiveCopy
        {
            get
            {
                if (Removed)
                    return false;

                var s = Run.State;
                return s == GauntletState.Staging || s == GauntletState.Active || s == GauntletState.Intermission;
            }
        }

        /// <summary>Reads the members' buffs off a body that is about to be replaced; once, so a retry never re-reads against a later clock.</summary>
        public void CarryBuffsFrom(GauntletAvatarFighter fighter)
        {
            try
            {
                CarriedBuffs ??= GauntletFighterBuffs.Capture(fighter, Hooks?.Clock() ?? ACE.Common.Time.GetUnixTime());
            }
            catch (Exception ex)
            {
                log.Error($"[GAUNTLET] {Run} fighter 0x{fighter?.Guid}: reading its buffs threw; the replacement starts unbuffed", ex);
            }
        }

        public void OnFighterDied(GauntletAvatarFighter fighter)
        {
            if (Removed || !ReferenceEquals(Fighter, fighter))
                return;

            CarryBuffsFrom(fighter);
            Fighter = null;
            Run.OnFighterDied();
        }
    }

    internal Slot SlotFor(GauntletRun run) => run == null ? null : slots.TryGetValue(run.RunKey, out var s) ? s : null;

    // ---- the hooks ------------------------------------------------------------------------------------------------------------

    public void Spawn(GauntletRun run)
    {
        if (run == null)
            return;

        var slot = slots.GetOrAdd(run.RunKey, _ => new Slot(run, this));

        // Before the first wave the fighter shows the Avatar's level A and keeps its weenie's health, with the cap on from the start.
        var t = run.Tuning ?? GauntletTuning.Defaults;
        var avatarLevel = SafeAvatarLevel(run.AvatarId);
        slot.LastStamp ??= new GauntletFighterStamp
        {
            Level = Math.Max(1, avatarLevel),
            AvatarLevel = avatarLevel,
            MinDeathSeconds = t.FighterMinDeathSeconds,
            BurstSeconds = t.FighterBurstSeconds,
        };

        slot.PlacePending = true;

        // The landblock thread re-checks, as Ensure's placement does: a spawn that finds the slot already holding a fighter in
        // the world (an earlier spawn or a retry placed it first) places nothing, so a repeated Spawn never adds a second one.
        // It also settles the pending flag, as Respawn does, so a later death waits for the respawn timer instead of being
        // read by Ensure as a pending placement.
        SafeEnqueue(run, "spawn", () =>
        {
            var now = slot.Fighter;

            if (now != null && !now.IsDead && !now.IsDestroyed)
            {
                slot.PlacePending = false;
                return;
            }

            if (!slot.PlacePending)
                return;

            PlaceNew(slot);
        });
    }

    public void Restamp(GauntletRun run, GauntletWavePlan wave)
    {
        var slot = SlotFor(run);

        if (slot == null || slot.Removed)
            return;

        var avatarLevel = SafeAvatarLevel(run.AvatarId);
        GauntletFighterStamp stamp = null;

        try
        {
            if (!slot.StatsFrozen)
            {
                // The start snapshot: the first plan we are given (wave 1), with A as read now. A null plan (refused) leaves it
                // untaken, so the next wave that arrives with a plan takes it.
                stamp = GauntletFighterStats.Compute(wave, avatarLevel, run.Tuning ?? GauntletTuning.Defaults);

                if (stamp != null)
                    slot.StatsFrozen = true;
            }
            else
            {
                stamp = slot.LastStamp;
            }
        }
        catch (Exception ex)
        {
            log.Error($"[GAUNTLET] {run} fighter stamp threw for wave {wave?.Wave}", ex);
        }

        // The level shown is A, never the wave's level; the rest of the stamp is the start snapshot, unchanged. When A could not
        // be read (the read threw, or the Avatar is gone: 0) the previous shown level stays rather than dropping to 1.
        if (stamp != null)
        {
            var shown = avatarLevel > 0 ? avatarLevel : Math.Max(1, slot.LastStamp?.Level ?? 1);
            stamp = stamp with { Level = Math.Max(1, shown) };
            slot.LastStamp = stamp;
        }

        SafeEnqueue(run, "restamp", () =>
        {
            if (ReplaceIfLost(slot))
                return;   // the replacement was placed with the new stamp

            var f = slot.Fighter;

            if (f == null || f.IsDead || f.IsDestroyed || slot.Removed)
                return;

            f.ApplyStamp(stamp);

            if (stamp != null)
                log.Info($"[GAUNTLET] {run} fighter restamp at wave {wave?.Wave} (stats frozen: {slot.StatsFrozen}): L{stamp.Level} A{stamp.AvatarLevel} health {f.Health.Current}/{f.Health.MaxValue}, hit {stamp.DamageTarget}, {stamp.Skills.Count} skill(s)");
        });
    }

    public void Respawn(GauntletRun run)
    {
        var slot = SlotFor(run);

        if (slot == null || slot.Removed)
            return;

        slot.PlacePending = true;

        SafeEnqueue(run, "respawn", () =>
        {
            var old = slot.Fighter;

            if (old != null && !old.IsDead && !old.IsDestroyed)
            {
                slot.PlacePending = false;
                return;
            }

            PlaceNew(slot);
        });
    }

    public void Ensure(GauntletRun run)
    {
        var slot = SlotFor(run);

        if (slot == null || slot.Removed)
            return;

        var f = slot.Fighter;

        // A spawn or respawn whose placement failed: try again (the landblock thread re-checks).
        if (slot.PlacePending && (f == null || f.IsDestroyed))
        {
            SafeEnqueue(run, "ensure placement", () =>
            {
                var now = slot.Fighter;

                if (!slot.PlacePending || (now != null && !now.IsDestroyed))
                    return;

                if (now != null)
                    now.Owner = null;

                PlaceNew(slot);
            });
            return;
        }

        // Read on the world thread only to skip the queue in the common case; the landblock thread decides.
        if (f == null || !f.IsDestroyed || f.IsDead)
            return;

        SafeEnqueue(run, "ensure", () => ReplaceIfLost(slot));
    }

    /// <summary>
    /// Landblock thread: when the slot's fighter is destroyed but did not die (it rotted or its landblock dropped it), places a
    /// fresh one with the last stamp. True when it did. A dead fighter is the respawn timer's business.
    /// </summary>
    internal bool ReplaceIfLost(Slot slot)
    {
        var f = slot.Fighter;

        if (slot.Removed || f == null || !f.IsDestroyed || f.IsDead)
            return false;

        log.Warn($"[GAUNTLET] {slot.Run} fighter 0x{f.Guid} left the world without dying; placing a new one");
        f.Owner = null;
        GauntletAura.ClearFrom(f);
        slot.CarryBuffsFrom(f);

        // The lost fighter stays in the slot until a new one is placed, so a failed placement is tried again at the next Ensure.
        return PlaceNew(slot) != null;
    }

    public void WaveCleared(GauntletRun run, int wave)
    {
        var f = SlotFor(run)?.Fighter;

        if (f != null && !f.IsDead && !f.IsDestroyed)
            AvatarFighterVoice.Say(f, FighterVoiceTrigger.WaveClear);
    }

    public void Remove(GauntletRun run)
    {
        if (run == null || !slots.TryRemove(run.RunKey, out var slot))
            return;

        slot.Removed = true;

        // the aura ends with the run, at once
        GauntletAura.ClearRun(run.RunKey);

        var f = slot.Fighter;

        if (f == null)
            return;

        // Unbound first: the destroy is never reported as a death, and the beneficial opt-in closes at once.
        f.Owner = null;

        // A copy that is already gone takes the fighter with it.
        if (!SafeEnqueue(run, "remove", () => SafeDestroy(f)))
            log.Info($"[GAUNTLET] {run} fighter 0x{f.Guid} left with its landblock");
    }

    // ---- placement -----------------------------------------------------------------------------------------------------------

    /// <summary>Writes the slot's carried member buffs onto a new body, with what is left of each. Never throws into the placement.</summary>
    private void RestoreBuffs(Slot slot, GauntletAvatarFighter fighter)
    {
        var carried = slot.CarriedBuffs;

        if (carried == null || carried.Count == 0)
            return;

        try
        {
            var n = GauntletFighterBuffs.Restore(fighter, carried, Clock());
            log.Info($"[GAUNTLET] {slot.Run} fighter returns with {n} of {carried.Count} carried member buff(s)");
        }
        catch (Exception ex)
        {
            log.Error($"[GAUNTLET] {slot.Run} restoring the fighter's carried buffs threw; it returns without them", ex);
        }
    }

    /// <summary>Builds, stamps and places a fighter for <paramref name="slot"/> (its landblock thread).</summary>
    internal GauntletAvatarFighter PlaceNew(Slot slot)
    {
        if (slot.Removed)
            return null;

        var run = slot.Run;
        var centre = run.CentrePosition;

        if (centre == null || run.Instance == 0)
            return null;

        GauntletAvatarFighter fighter;

        try
        {
            fighter = Create();
        }
        catch (Exception ex)
        {
            LogPlaceFailure(slot, $"[GAUNTLET] {run} could not build the fighter (wcid {GauntletAvatarFighter.FighterWcid})", ex);
            return null;
        }

        if (fighter == null)
        {
            LogPlaceFailure(slot, $"[GAUNTLET] {run} has no fighter: wcid {GauntletAvatarFighter.FighterWcid} is missing or is not the fighter weenie");
            return null;
        }

        DressSafely(fighter, run);

        fighter.Location = new Position(centre);

        // It holds the arena's centre (owner ruling 2026-12-03, replacing 2026-11-23's follow-the-highest-level-member): it
        // fights monsters within GauntletAvatarFighter.EngageRadius of the centre and walks back to it when none is left.
        fighter.Anchor = new Position(centre);
        fighter.LeashRadius = GauntletAvatarFighter.DefaultLeashRadius;
        fighter.Participants = () => Participants(run);
        fighter.IsDown = p => IsHeld(p.Guid.Full) || IsDead(p);
        fighter.Audience = () => Audience(run);
        fighter.Owner = slot;

        // The members' buffs from the body this one replaces, BEFORE the stamp: ApplyStamp sets the new maximum health on top of
        // the enchantments' bonus, so a health buff counts and the fighter returns at full (buffed) health.
        RestoreBuffs(slot, fighter);

        fighter.ApplyStamp(slot.LastStamp, fullHealth: true);

        var tuning = run.Tuning ?? GauntletTuning.Defaults;

        // The Warden's taunt pulse (owner ruling 2026-11-25), over this run's creatures only, at the run's tuned interval.
        fighter.ArmTauntPulse(run, tuning.FighterTauntSeconds);

        // The aura (members near the living fighter), the heal bucket and the telemetry tallies, all from this run.
        fighter.ArmAura(run.RunKey, tuning.FighterAuraRadius, tuning.FighterAuraDamageRating, tuning.FighterAuraResistRating);
        fighter.KitHealSharePerTenSeconds = tuning.FighterHealSharePerTenSeconds;
        fighter.Ledger = run.FighterLedger;

        // A hand-placed object with a dynamic guid and no generator rots on the landblock heartbeat (IsDecayable), and a rot
        // is a bare Destroy with no death and so no respawn: never rot, as ThreadDungeonSpawner and Pet do.
        fighter.TimeToRot = -1;

        bool placed;

        try
        {
            placed = Place(fighter);
        }
        catch (Exception ex)
        {
            LogPlaceFailure(slot, $"[GAUNTLET] {run} fighter placement threw", ex);
            placed = false;
        }

        if (!placed)
        {
            fighter.Owner = null;
            LogPlaceFailure(slot, $"[GAUNTLET] {run} fighter was refused at {centre.ToLOCString()}");
            SafeDestroy(fighter);
            return null;
        }

        if (slot.PlaceFailures > 0)
            log.Info($"[GAUNTLET] {run} fighter placed after {slot.PlaceFailures} failed attempt(s)");

        slot.Fighter = fighter;
        slot.CarriedBuffs = null;
        slot.PlacePending = false;
        slot.PlaceFailures = 0;

        AvatarFighterProbe.OnPlaced(fighter, run.ToString());

        AvatarFighterVoice.Say(fighter, slot.EverPlaced ? FighterVoiceTrigger.Return : FighterVoiceTrigger.Spawn);
        slot.EverPlaced = true;

        // the aura's line, to the same audience, at the first spawn and every return (only while the aura gives something)
        if (fighter.AuraArmed)
            SayAura(fighter, run);

        return fighter;
    }

    /// <summary>The aura's placement line (GauntletAura.PlacedLine) to the fighter's audience, from the tuning it was armed with. Never throws.</summary>
    private static void SayAura(GauntletAvatarFighter fighter, GauntletRun run)
    {
        try
        {
            var audience = fighter.Audience?.Invoke();

            if (audience != null)
                AvatarFighterVoice.Send(audience, GauntletAura.PlacedLine(fighter.AuraRadius, fighter.AuraDamageRating, fighter.AuraResistRating));
        }
        catch (Exception ex)
        {
            log.Error($"[GAUNTLET] {run} fighter aura line threw", ex);
        }
    }

    /// <summary>The look and scale, before placement. A throw is logged and the fighter is placed in its weenie outfit.</summary>
    private void DressSafely(GauntletAvatarFighter fighter, GauntletRun run)
    {
        try
        {
            Dress(fighter, run.AvatarId);
        }
        catch (Exception ex)
        {
            log.Error($"[GAUNTLET] {run} fighter dress threw; placing it in its weenie outfit", ex);
        }
    }

    /// <summary>
    /// A failed placement is retried every few seconds while it keeps failing: the first failure of a streak is a Warn, the
    /// rest Debug, so a fighter that cannot be placed does not fill the log. <paramref name="ex"/>, when given, is logged with
    /// its stack trace at either level. Returns true when it logged at Warn.
    /// </summary>
    internal static bool LogPlaceFailure(Slot slot, string message, Exception ex = null)
    {
        var first = slot.PlaceFailures++ == 0;

        if (first)
            log.Warn(message, ex);
        else
            log.Debug(message, ex);

        return first;
    }

    // ---- live defaults --------------------------------------------------------------------------------------------------------

    private static bool EnqueueOnCentre(GauntletRun run, Action action)
    {
        if (run.Instance == 0)
            return false;

        var lb = LandblockManager.GetLoadedLandblock(new LandblockId(run.Site.Centre.Cell & 0xFFFF0000u), run.Instance);

        if (lb == null)
            return false;

        lb.EnqueueAction(new ActionEventDelegate(action));
        return true;
    }

    private static IEnumerable<Player> LiveParticipants(GauntletRun run) => run.OnlineMembersInside();

    private static int LiveAvatarLevel(uint avatarId) =>
        AvatarManager.Get(avatarId)?.Level(AvatarManager.CurrentTuning()) ?? 0;

    // ---- guards -----------------------------------------------------------------------------------------------------------------

    private int SafeAvatarLevel(uint avatarId)
    {
        try
        {
            return Math.Max(0, AvatarLevel(avatarId));
        }
        catch (Exception ex)
        {
            log.Error($"[GAUNTLET] Avatar {avatarId} level read threw; the fighter uses A = 0", ex);
            return 0;
        }
    }

    private bool SafeEnqueue(GauntletRun run, string what, Action action)
    {
        try
        {
            return Enqueue(run, () =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    log.Error($"[GAUNTLET] {run} fighter {what} threw", ex);
                }
            });
        }
        catch (Exception ex)
        {
            log.Error($"[GAUNTLET] {run} fighter {what} could not be queued", ex);
            return false;
        }
    }

    private void SafeDestroy(GauntletAvatarFighter f)
    {
        try
        {
            if (!f.IsDestroyed)
                Destroy(f);
        }
        catch (Exception ex)
        {
            log.Error($"[GAUNTLET] fighter 0x{f.Guid} destroy threw", ex);
        }
    }
}
