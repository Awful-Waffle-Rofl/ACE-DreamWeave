using System;
using System.Collections.Generic;
using System.Reflection;

using ACE.Server.Realms;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.Avatars.Gauntlet;

/// <summary>
/// The combat hooks the Allegiance Gauntlet hangs on the existing World Event entry points (plan Task 11), plus the
/// "is this player standing in a Gauntlet copy" test the Avatar feed uses.
///
/// Contact follows the World Event rule (WorldEventCombatCreditHook): any landed hit by a player (or a CombatPet's owner)
/// on a Gauntlet creature, or by a Gauntlet creature on a player, including a fully absorbed hit and a stamina or mana
/// attack. Every call site is harmful by construction (DamageHistory.Add, the stamina/mana-lowering bolts, harmful Boost and
/// Transfer), so a beneficial cast on the Avatar fighter or on a member never reaches here. The same victim-state refusal
/// applies (Invincible, lifestone protection). The Avatar fighter is a CombatPet with no player owner, so its own hits never
/// resolve to a member.
///
/// The same hit also carries the damage figure for the run's end-of-run totals: the amount DamageHistory recorded when a
/// member (or their pet) hurt a Gauntlet creature, and 0 for a hit on a member or a hit that applied nothing.
///
/// A DoT tick is the one exception: DamageHistory records it before the creature's ward and mana barrier run, so the tick is
/// staged (<see cref="BeginDotTick"/>), its records count as contact with no damage, and each damager's share is reported from
/// the vital write (<see cref="OnDotTickApplied"/>).
///
/// HOT PATH. WorldEventHooks.OnDamageRecorded and OnCombatContact call <see cref="OnContact"/> first for every damaging hit
/// in the server. A hit with no Gauntlet creature on either side returns after one field read on the victim and, for a
/// player victim, a type test and one field read on a Creature attacker.
/// </summary>
public static class GauntletHooks
{
    private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

    /// <summary>
    /// A landed hit between <paramref name="victim"/> and <paramref name="attacker"/>. When one side is a Gauntlet creature
    /// (Creature.P_Gauntlet) and the other resolves to a Player, and that creature's owner is an
    /// <see cref="IGauntletContactSink"/>, reports <see cref="IGauntletContactSink.OnMemberContact"/> with the creature's
    /// wave. Whether the player is actually a member is the sink's decision. Never throws: a damage hook must not abort the
    /// damage that triggered it. <paramref name="amount"/> is the health damage recorded for this hit, passed on only when the
    /// member's side dealt it.
    /// </summary>
    public static void OnContact(Creature victim, WorldObject attacker, uint amount = 0)
    {
        if (victim == null || attacker == null)
            return;

        // Each back-reference is read ONCE into a local: GauntletSpawner nulls it when the run goes inert.
        var owner = victim.P_Gauntlet;
        Player player;
        int wave;
        bool active;
        var dealt = 0u;

        if (owner != null)
        {
            // A member (or their pet) hurt a Gauntlet creature.
            player = WorldEventHooks.ResolveAttackingPlayer(attacker);
            wave = victim.P_GauntletWave;
            active = true;

            // A staged DoT tick's records are pre-ward: contact only, the damage follows from the write (OnDotTickApplied).
            dealt = victim.P_PendingGauntletDotTick is { IsCurrentThread: true } ? 0u : amount;
        }
        else if (victim is Player hurt && attacker is Creature source && (owner = source.P_Gauntlet) != null)
        {
            // A Gauntlet creature hurt a member, if the hit could land (see VictimStateRefusesCredit).
            if (WorldEventHooks.VictimStateRefusesCredit(hurt.Invincible, hurt.UnderLifestoneProtection))
                return;

            player = hurt;
            wave = source.P_GauntletWave;
            active = false;   // being hit counts as having fought, never toward a crate
        }
        else
            return;

        if (player == null || !(owner is IGauntletContactSink sink))
            return;

        try
        {
            sink.OnMemberContact(player, wave, active, dealt);
        }
        catch (Exception ex)
        {
            log.Error($"[GAUNTLET] contact hook threw for 0x{player.Guid.Full:X8} wave {wave}", ex);
        }
    }

    /// <summary>
    /// Stages a DoT tick on a Gauntlet creature, before EnchantmentManager.ApplyDamageTick records its credits. A no-op for
    /// every other creature. Always pair with <see cref="EndDotTick"/> in a finally.
    /// </summary>
    /// <param name="damagers">Each damager, in the same order as <paramref name="rawAmounts"/>.</param>
    internal static void BeginDotTick(Creature victim, IReadOnlyList<WorldObject> damagers, IReadOnlyList<float> rawAmounts)
    {
        if (victim == null || victim is Player || victim.P_Gauntlet is not IGauntletContactSink
            || damagers == null || rawAmounts == null || damagers.Count != rawAmounts.Count)
            return;

        victim.P_PendingGauntletDotTick = new ThreadDotTick(damagers, rawAmounts, Environment.CurrentManagedThreadId);
    }

    /// <summary>Clears this thread's staged tick, whether or not the write consumed it. Another thread's is left alone.</summary>
    internal static void EndDotTick(Creature victim)
    {
        if (victim?.P_PendingGauntletDotTick is { IsCurrentThread: true })
            victim.P_PendingGauntletDotTick = null;
    }

    /// <summary>
    /// The staged tick's vital write removed <paramref name="applied"/> health: split it over the damagers by their raw
    /// contributions (DotTickCredits.Split, as ApplyDamageTick does) and report each member's share. Consumes the staged tick.
    /// Never throws.
    /// </summary>
    internal static void OnDotTickApplied(Creature victim, int applied)
    {
        try
        {
            var tick = victim?.P_PendingGauntletDotTick;

            if (tick == null || !tick.IsCurrentThread)
                return;

            victim.P_PendingGauntletDotTick = null;

            if (applied <= 0 || victim.P_Gauntlet is not IGauntletContactSink sink)
                return;

            var shares = ACE.Server.Entity.DotTickCredits.Split(tick.RawAmounts, (uint)applied);

            for (var i = 0; i < shares.Length; i++)
            {
                var player = WorldEventHooks.ResolveAttackingPlayer(tick.Damagers[i]);

                if (player != null && shares[i] > 0)
                    sink.OnMemberContact(player, victim.P_GauntletWave, true, shares[i]);
            }
        }
        catch (Exception ex)
        {
            log.Error("[GAUNTLET] DoT tick damage threw", ex);
        }
    }

    /// <summary>Test seam: the live run whose copy is an instance (GauntletManager.ForInstance).</summary>
    internal static Func<uint, GauntletRun> RunForInstance = instance => GauntletManager.ForInstance(instance);

    /// <summary>
    /// A member's beneficial act on another member or on the Avatar fighter: a beneficial spell that was not resisted
    /// (WorldObject.TryCastSpell_Inner) or a healing kit (Healer.DoHealing, DoHealingGauntletFighter). It counts toward the
    /// caster's crate in the current wave while the caster stands inside the arena circle. HOT PATH for every spell: a
    /// harmful spell, a non-player caster, a self-cast or a target that is neither a player nor the fighter returns after a
    /// type test or two. Never throws.
    /// </summary>
    public static void OnBeneficialAct(WorldObject caster, WorldObject target, bool beneficial)
    {
        if (!beneficial || caster is not Player player || target == null || ReferenceEquals(caster, target))
            return;

        if (target is not Player && target is not GauntletAvatarFighter)
            return;

        try
        {
            var at = player.Location;

            if (at == null || at.Instance == 0 || target.Location?.Instance != at.Instance)
                return;

            var run = RunForInstance(at.Instance);

            if (run == null || !run.IsLive || !run.InsideCircle(at))
                return;

            run.OnMemberSupport(player, run.CurrentWave);
        }
        catch (Exception ex)
        {
            log.Error($"[GAUNTLET] support hook threw for 0x{player.Guid.Full:X8}", ex);
        }
    }

    /// <summary>
    /// Player_Magic's spell target check: true when <paramref name="caster"/> is held by their run's death hold and the
    /// beneficial spell's target stands inside the fight circle. A held member may not heal or buff the fight from the edge.
    /// One bool test for every harmful spell; an instance-0 caster returns after a field read. Never throws (false on a fault).
    /// </summary>
    public static bool RefusesHeldSupport(Player caster, WorldObject target, bool beneficial)
    {
        if (!beneficial || caster == null || target == null)
            return false;

        try
        {
            var at = caster.Location;

            if (at == null || at.Instance == 0)
                return false;

            var run = RunForInstance(at.Instance);

            if (run == null || run.IsTerminal || run.DeathHoldSecondsLeft(caster) <= 0)
                return false;

            var to = target.Location;
            return to != null && to.Instance == at.Instance && run.InsideCircle(to);
        }
        catch (Exception ex)
        {
            log.Error($"[GAUNTLET] held-support check threw for 0x{caster.Guid.Full:X8}", ex);
            return false;
        }
    }

    /// <summary>
    /// The Boost Health branch's forwarder to <see cref="GauntletAvatarFighter.TryQueueSpellHeal"/> (kept here so the Boost
    /// method names the fighter type once, at its damage cap). True when the target is the fighter and the heal was queued.
    /// </summary>
    public static bool TryQueueFighterSpellHeal(Player caster, Creature target, double raw) => GauntletAvatarFighter.TryQueueSpellHeal(caster, target, raw);

    // ---- Blood Mage Transfusion (forwarders, so WorldObject_Magic names the fighter type only at its damage cap) ----------------

    /// <summary>The Avatar fighters a Transfusion surplus may feed (<see cref="GauntletAvatarFighter.TransfusionFighters"/>). Null when none.</summary>
    public static List<Creature> TransfusionFighters(Creature caster) => GauntletAvatarFighter.TransfusionFighters(caster);

    /// <summary>What a fighter asks of a Transfusion surplus, in raw heal points, bounded by its kit bucket (0 for any other creature).</summary>
    public static uint TransfusionDemand(Creature recipient, double now) => recipient is GauntletAvatarFighter f ? f.TransfusionDemand(now) : 0;

    /// <summary>True for an Avatar fighter (one type test): the payout routes its share through the kit heal.</summary>
    public static bool IsAvatarFighter(Creature recipient) => recipient is GauntletAvatarFighter;

    /// <summary>
    /// A heal transfer (Infuse / Stamina / Mana to Health Other) aimed at the fighter (<see cref="GauntletAvatarFighter.IsHealTransferOnFighter"/>):
    /// the forwarder Player_Magic and WorldObject_Magic call, so each names the fighter type once (the hook-site pins).
    /// </summary>
    public static bool IsHealTransferOnFighter(WorldObject target, ACE.Server.Entity.Spell spell) => GauntletAvatarFighter.IsHealTransferOnFighter(target, spell);

    /// <summary>A support spell on <paramref name="target"/> (<see cref="GauntletAvatarFighter.IsSupportSpellOn"/>), for Player_Magic's death-hold refusal.</summary>
    public static bool IsSupportSpellOn(WorldObject target, ACE.Server.Entity.Spell spell) => GauntletAvatarFighter.IsSupportSpellOn(target, spell);

    /// <summary>A fighter's heal-transfer room in raw points (<see cref="GauntletAvatarFighter.HealTransferDemand"/>), 0 for anything else.</summary>
    public static uint HealTransferDemand(Creature recipient, double now) => recipient is GauntletAvatarFighter f ? f.HealTransferDemand(now) : 0;

    /// <summary>A Transfusion recipient that is a fighter whose heal budget is dry (<see cref="GauntletAvatarFighter.IsTransfusionBudgetDry"/>).</summary>
    public static bool IsTransfusionBudgetDry(Creature recipient, uint demand) => GauntletAvatarFighter.IsTransfusionBudgetDry(recipient, demand);

    /// <summary>
    /// Pure: the Drain surplus a cast offers past the caster's own missing health, before the recipient cap: the gain bounded by
    /// the transfer cap (0 = none), less the caster's missing health, with the Transfusion share applied as the payout applies it.
    /// </summary>
    public static uint OfferedDrainSurplus(uint destVitalChange, int effectiveTransferCap, uint missingDest, double shareFraction)
    {
        var offered = effectiveTransferCap > 0 ? Math.Min(destVitalChange, (uint)effectiveTransferCap) : destVitalChange;

        return offered > missingDest ? ACE.Server.ClassAbilities.DrainSurplusDistribution.ApplyShare(offered - missingDest, shareFraction) : 0u;
    }

    /// <summary>Tells the caster a dry fighter passed a surplus over (<see cref="GauntletAvatarFighter.TryTellTransfusionBudgetDry"/>), once per cast, throttled.</summary>
    public static bool TryTellTransfusionBudgetDry(Player caster, List<Creature> dryFighters, uint offeredSurplus, double now) =>
        GauntletAvatarFighter.TryTellTransfusionBudgetDry(caster, dryFighters, offeredSurplus, now);

    /// <summary>Queues a fighter's Transfusion share through the kit heal (<see cref="GauntletAvatarFighter.TryQueueTransfusionShare"/>).</summary>
    public static bool TryQueueTransfusionShare(Player caster, Creature fighter, double raw) => GauntletAvatarFighter.TryQueueTransfusionShare(caster, fighter, raw);

    /// <summary>Pure: true when <paramref name="hold"/> is a Gauntlet arena's realm hold.</summary>
    public static bool IsGauntletHold(IEphemeralHold hold) => hold is GauntletArenaHold;

    /// <summary>
    /// True when <paramref name="player"/> is standing in a Gauntlet arena copy: its current landblock's realm hold is a
    /// <see cref="GauntletArenaHold"/>. Memory only; used by the Avatar feed, which must not credit Favor for anything earned
    /// inside a copy.
    /// </summary>
    public static bool InGauntletCopy(Player player) => player != null && IsGauntletHold(player.CurrentLandblock?.InnerRealmInfo?.Hold);
}
