using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using ACE.Common;
using ACE.Database;
using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.ClassAbilities.Abilities;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.MonsterEffects;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.Network.GameMessages.Messages;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// Monster combat general functions
    /// </summary>
    partial class Creature
    {
        // AttackTarget is a property in Creature_TargetLevelGate.cs (the Drift Tier level gate's chokepoint A).

        /// <summary>
        /// A monster chooses 1 attack height
        /// </summary>
        public AttackHeight? AttackHeight;

        /// <summary>
        /// The next type of attack (melee/range/magic)
        /// </summary>
        public CombatType? CurrentAttack;

        /// <summary>
        /// The maximum distance for the next attack
        /// </summary>
        public float MaxRange;

        /// <summary>
        ///  The time when monster started its last attack
        /// </summary>
        public double PrevAttackTime { get; set; }

        /// <summary>
        /// The time when monster can perform its next attack
        /// </summary>
        public double NextAttackTime { get; set; }

        /// <summary>
        /// The time when monster can perform its next magic attack
        /// </summary>
        public double NextMagicAttackTime
        {
            get
            {
                // AiUseMagicDelay (3.0 when unset - the most common value found in py16 db), stretched by
                // the Weakened Blood slow. Every site that aligns PrevAttackTime against this gate reads the
                // same helper, so the two sides of that arithmetic cannot disagree.
                var magicDelay = GetWeakenedBloodScaledMagicDelay();

                return PrevAttackTime + magicDelay;
            }
        }

        /// <summary>
        /// Returns true if monster is dead
        /// </summary>
        public bool IsDead => Health.Current <= 0;

        /// <summary>
        /// A list of possible attack heights for this monster,
        /// as determined by the combat maneuvers table
        /// </summary>
        private List<AttackHeight> _attackHeights;

        public List<AttackHeight> AttackHeights
        {
            get
            {
                if (CombatTable == null) return null;

                if (_attackHeights == null)
                    _attackHeights = CombatTable.CMT.Select(m => m.AttackHeight).Distinct().ToList();

                return _attackHeights;
            }
        }

        /// <summary>
        /// Selects a random attack height for the next attack. Medium when there is nothing to choose from: a creature
        /// whose combat table was never loaded (AttackHeights is null until GetCombatTable runs, which only
        /// GetNextAttackType and GamePiece do) or that lists no maneuvers. The Hunter's Echo is one - its tick sets
        /// CurrentAttack itself and never calls GetNextAttackType, so every LaunchMissile used to throw here
        /// (2026-11-10, stage). Unchanged for every creature with a loaded, non-empty table.
        /// </summary>
        public AttackHeight ChooseAttackHeight() => ChooseAttackHeight(AttackHeights);

        /// <summary>The pick behind <see cref="ChooseAttackHeight()"/>, pure over its list: Medium for a null or empty one.</summary>
        internal static AttackHeight ChooseAttackHeight(List<AttackHeight> attackHeights)
        {
            if (attackHeights == null || attackHeights.Count == 0)
                return ACE.Entity.Enum.AttackHeight.Medium;

            var rng = ThreadSafeRandom.Next(0, attackHeights.Count - 1);
            return attackHeights[rng];
        }

        /// <summary>
        /// Test seam for the class_ability_taunt_cast_chance_mult read. PropertyManager reads throw in the
        /// unit-test host on a cache miss, so the default reader falls back to 0.5.
        /// </summary>
        internal static Func<double> TauntCastChanceMultReader = () =>
        {
            try { return PropertyManager.GetDouble("class_ability_taunt_cast_chance_mult", 0.5, false).Item; }
            catch { return 0.5; }
        };

        /// <summary>
        /// Pure decision for the Taunt cast-chance gate. Not held: always passes and neither the multiplier
        /// reader nor the roll is invoked. Held: passes when roll (uniform [0,1)) is below the multiplier clamped to [0,1].
        /// </summary>
        internal static bool PassesTauntCastGate(bool held, Func<double> multReader, Func<double> roll)
        {
            if (!held)
                return true;

            var m = TauntAbility.CastChanceMultiplier(multReader());
            return roll() < m;
        }

        /// <summary>
        /// A taunted monster is class_ability_taunt_cast_chance_mult (default 0.5) as likely to cast. A coin flip
        /// ahead of the spell roll scales P(cast) exactly. Untaunted monsters draw no random number here.
        /// </summary>
        internal bool PassesTauntCastGate()
        {
            return PassesTauntCastGate(IsTauntHeld, TauntCastChanceMultReader, () => ThreadSafeRandom.Next(0.0f, 1.0f));
        }

        public CombatType GetNextAttackType()
        {
            if (CombatTable == null)
                GetCombatTable();

            // if caster, roll for spellcasting chance
            if (HasKnownSpells && PassesTauntCastGate() && TryRollSpell())
                return CombatType.Magic;

            if (IsRanged)
                return CombatType.Missile;
            else
                return CombatType.Melee;
        }

        /// <summary>
        /// The AiCastOnly filter, pure: a cast-only monster keeps Magic and turns every other pick into null, which
        /// means skip this attack. Every other monster gets its pick back unchanged.
        /// </summary>
        internal static CombatType? CastOnlyAttack(bool castOnly, CombatType chosen) => castOnly && chosen != CombatType.Magic ? null : chosen;

        /// <summary>
        /// GetNextAttackType through the AiCastOnly filter. Null only for a cast-only monster whose spell roll did not
        /// fire. With AiCastOnly unset this is GetNextAttackType exactly, with the same random draws in the same order.
        /// </summary>
        internal CombatType? SelectAttackType() => CastOnlyAttack(AiCastOnly, GetNextAttackType());

        /// <summary>
        /// The tick's attack selection (CurrentAttack is null). Returns false when there is no attack this tick, and the
        /// tick then returns without moving or attacking. Only a cast-only monster can get false: inside the magic
        /// interval it does not roll at all, and a roll that does not fire (here, or at GetMaxRange's line-of-sight
        /// reroll or fallback) starts a new interval at RunningTime, so a failed roll costs one magic interval rather
        /// than a reroll every tick. For every other monster this is the old inline selection, unchanged.
        /// </summary>
        internal bool TrySelectNextAttack()
        {
            if (AiCastOnly && Timers.RunningTime < NextMagicAttackTime)
                return false;

            CurrentAttack = SelectAttackType();

            if (CurrentAttack != null)
                MaxRange = GetMaxRange();

            if (CurrentAttack == null)
            {
                PrevAttackTime = Timers.RunningTime;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Reads the combat maneuvers table from the DAT file
        /// </summary>
        public void GetCombatTable()
        {
            if (CombatTableDID != null)
                CombatTable = DatManager.PortalDat.ReadFromDat<CombatManeuverTable>(CombatTableDID.Value);
        }

        /// <summary>
        /// Switch to attack stance
        /// </summary>
        public void DoAttackStance()
        {
            var combatMode = IsRanged ? CombatMode.Missile : CombatMode.Melee;

            // a caster pet (CombatPet.ApplySummonStats) is summoned into Magic and must stay there: with no
            // wand its motion stance never leaves NonCombat, so this runs on its first tick and would
            // otherwise drop it into Melee
            if (this is CombatPet && CombatMode == CombatMode.Magic)
                combatMode = CombatMode.Magic;

            var stanceTime = SetCombatMode(combatMode);

            var nextTime = Timers.RunningTime + stanceTime;

            if (NextMoveTime > Timers.RunningTime)
                NextMoveTime += stanceTime;
            else
                NextMoveTime = nextTime;

            if (NextAttackTime > Timers.RunningTime)
                NextAttackTime += stanceTime;
            else
                NextAttackTime = nextTime;

            // Weakened Blood slow: MissileDelay and the magic delay are both durations, so both stretch by
            // the slow's factor; read once so the alignment (magic gate opens with the first missile shot)
            // holds exactly as it did unslowed
            var missileDelay = ScaleWeakenedBloodSlowDuration(MissileDelay);
            var magicDelay = GetWeakenedBloodScaledMagicDelay();

            if (IsRanged)
            {
                PrevAttackTime = NextAttackTime + missileDelay - magicDelay;

                NextAttackTime += missileDelay;
            }

            if (NeverAttack)
            {
                PrevAttackTime = NextAttackTime = double.MaxValue - magicDelay;
            }

            if (DebugMove)
                Console.WriteLine($"[{Timers.RunningTime}] - {Name} ({Guid}) - DoAttackStance - stanceTime: {stanceTime}, isAnimating: {IsAnimating}");

            PhysicsObj.StartTimer();
        }

        /// <summary>
        /// The attack type a monster falls back to after 10 re-rolls all hit a projectile spell with no line of sight:
        /// Magic only for exactly <see cref="CombatStyle.StubbornMagic"/> (an equality gate, mirroring StubbornMissile
        /// in TrySwitchToMeleeAttack), Melee for every other style.
        /// </summary>
        internal static CombatType NoLineOfSightFallbackAttack(CombatStyle allowedStyle)
            => allowedStyle == CombatStyle.StubbornMagic ? CombatType.Magic : CombatType.Melee;

        public float GetMaxRange()
        {
            // FIXME
            var it = 0;
            bool? isVisible = null;

            while (CurrentAttack == CombatType.Magic)
            {
                // select a magic spell
                //CurrentSpell = GetRandomSpell();
                if (CurrentSpell.IsProjectile)
                {
                    if (isVisible == null)
                        isVisible = IsDirectVisible(AttackTarget);

                    // ensure direct los
                    if (!isVisible.Value)
                    {
                        // reroll attack type. Null only for an AiCastOnly monster whose roll did not fire: the
                        // caller (TrySelectNextAttack) skips the attack, so the range returned is never used
                        CurrentAttack = SelectAttackType();
                        if (CurrentAttack == null)
                            return 0.0f;
                        it++;

                        // max iterations to melee?
                        if (it >= 10)
                        {
                            //log.Warn($"{Name} ({Guid}) reached max iterations");
                            // AiCastOnly turns the Melee fallback into null: skip the attack (see the reroll above)
                            CurrentAttack = CastOnlyAttack(AiCastOnly, NoLineOfSightFallbackAttack(AiAllowedCombatStyle));
                            if (CurrentAttack == null)
                                return 0.0f;

                            // StubbornMagic casts anyway: it keeps the projectile spell it holds instead of falling to melee
                            if (CurrentAttack == CombatType.Magic)
                                return GetSpellMaxRange();

                            var powerupTime = (float)(PowerupTime ?? 1.0f);
                            var failDelay = ThreadSafeRandom.Next(0.0f, powerupTime);

                            NextMoveTime = Timers.RunningTime + failDelay;
                        }
                        continue;
                    }
                }
                return GetSpellMaxRange();
            }

            if (CurrentAttack == CombatType.Missile)
            {
                /*var weapon = GetEquippedWeapon();
                if (weapon == null) return MaxMissileRange;

                var maxRange = weapon.GetProperty(PropertyInt.WeaponRange) ?? MaxMissileRange;
                return Math.Min(maxRange, MaxMissileRange);     // in-game cap @ 80 yds.*/
                return GetMaxMissileRange();
            }
            else
                return MeleeRange;   // distance_to_target? (retail MaxMeleeRange unless a Pinnacle reach is set)
        }

        public bool MoveReady()
        {
            // Pinning Shot (Archer T2): a pinned creature cannot move. Checked HERE, and not left to the
            // NextMoveTime hold alone, because every completed attack rewrites NextMoveTime from its own
            // animation timing (Monster_Melee's swing, Monster_Missile's launch and stance change, and
            // Monster_Magic's post-cast all assign it) - and a pinned creature deliberately keeps attacking,
            // so it would otherwise clear its own pin on the first swing, typically within a fraction of the
            // intended duration. Attacks gate on AttackReady(), which reads NextAttackTime /
            // NextMagicAttackTime and never consults this, which is exactly why "a pinned creature still
            // attacks and casts" needs no code of its own.
            if (Timers.RunningTime < ClassAbilityPinnedUntil)
                return false;

            // Elemental Proficiency Bludgeon stun: same reasoning as the pin above - checked directly rather
            // than trusted to the NextMoveTime hold, which other paths rewrite
            if (Timers.RunningTime < ClassAbilityStunnedUntil)
                return false;

            if (Timers.RunningTime < NextMoveTime)
                return false;

            PhysicsObj.update_object(Location.Instance);
            UpdatePosition_SyncLocation();

            return !PhysicsObj.IsAnimating;
        }

        /// <summary>
        /// Returns TRUE if creature can perform its next attack
        /// </summary>
        /// <returns></returns>
        public bool AttackReady()
        {
            var nextAttackTime = CurrentAttack == CombatType.Magic ? NextMagicAttackTime : NextAttackTime;

            if (Timers.RunningTime < nextAttackTime || !IsAttackRange())
                return false;

            PhysicsObj.update_object(Location.Instance);
            UpdatePosition_SyncLocation();

            return !PhysicsObj.IsAnimating;
        }

        /// <summary>
        /// Performs the current attack on the target
        /// </summary>
        public void Attack()
        {
            if (DebugMove)
                Console.WriteLine($"[{Timers.RunningTime}] - {Name} ({Guid}) - Attack");

            switch (CurrentAttack)
            {
                case CombatType.Melee:
                    MeleeAttack();
                    break;
                case CombatType.Missile:
                    RangeAttack();
                    break;
                case CombatType.Magic:
                    MagicAttack();
                    break;
            }

            EmoteManager.OnAttack(AttackTarget);

            ResetAttack();
        }

        /// <summary>
        /// Called after attack has completed
        /// </summary>
        public void ResetAttack()
        {
            // wait for missile to strike
            //if (CurrentAttack == CombatType.Missile)
                //return;

            IsTurning = false;
            IsMoving = false;

            CurrentAttack = null;
            MaxRange = 0.0f;
        }

        public DamageType GetDamageType(PropertiesBodyPart attackPart, CombatType? combatType = null)
        {
            var weapon = GetEquippedWeapon();

            // a melee hit with no melee weapon (bare-handed, or wielding only an ammo launcher) uses the body part
            var isMelee = (combatType ?? GetCombatType()) == CombatType.Melee;

            if (weapon != null && !(isMelee && GetEquippedMeleeWeapon() == null))
                return GetDamageType(false, combatType);
            else
            {
                var damageType = attackPart.DType;

                if (damageType.IsMultiDamage())
                    damageType = damageType.SelectDamageType();

                // an Undef body part would bypass all armor and protection
                if (damageType == DamageType.Undef)
                    return DamageType.Bludgeon;

                return damageType;
            }
        }

        /// <summary>
        /// Simplified monster take damage over time function, only called for DoTs currently
        /// </summary>
        public virtual void TakeDamageOverTime(float amount, DamageType damageType)
        {
            if (IsDead) return;

            TakeDamage(null, damageType, amount, false, IncomingDamageOrigin.Secondary);

            // splatter effects
            var hitSound = new GameMessageSound(Guid, Sound.HitFlesh1, 0.5f);
            //var splatter = (PlayScript)Enum.Parse(typeof(PlayScript), "Splatter" + playerSource.GetSplatterHeight() + playerSource.GetSplatterDir(this));
            var splatter = new GameMessageScript(Guid, damageType == DamageType.Nether ? PlayScript.HealthDownVoid : PlayScript.DirtyFightingDamageOverTime);
            EnqueueBroadcast(hitSound, splatter);

            if (Health.Current <= 0) return;

            if (amount >= Health.MaxValue * 0.25f)
            {
                var painSound = (Sound)Enum.Parse(typeof(Sound), "Wound" + ThreadSafeRandom.Next(1, 3), true);
                EnqueueBroadcast(new GameMessageSound(Guid, painSound, 1.0f));
            }
        }

        /// <summary>
        /// Notifies the damage over time (DoT) source player of the tick damage amount
        /// </summary>
        public void TakeDamageOverTime_NotifySource(Player source, DamageType damageType, float amount, bool aetheria = false)
        {
            if (!source.ShowDotDamage)
                return;

            var iAmount = (uint)Math.Round(amount);

            var notifyType = damageType == DamageType.Undef ? DamageType.Health : damageType;

            string verb = null, plural = null;
            var percent = amount / Health.MaxValue;
            Strings.GetAttackVerb(notifyType, percent, ref verb, ref plural);

            string msg = null;

            var type = ChatMessageType.CombatSelf;

            if (damageType == DamageType.Nether)
            {
                msg = $"You {verb} {Name} for {iAmount} points of periodic nether damage!";
                type = ChatMessageType.Magic;
            }
            else if (aetheria)
            {
                msg = $"With Surge of Affliction you {verb} {iAmount} points of health from {Name}!";
                type = ChatMessageType.Magic;
            }
            else
            {
                /*var skill = source.GetCreatureSkill(Skill.DirtyFighting);
                var attack = skill.AdvancementClass == SkillAdvancementClass.Specialized ? "Bleeding Assault" : "Bleeding Blow";
                msg = $"With {attack} you {verb} {iAmount} points of health from {Name}!";*/

                msg = $"You bleed {Name} for {iAmount} points of periodic health damage!";
                type = ChatMessageType.CombatSelf;
            }
            source.SendMessage(msg, type);
        }

        /// <summary>
        /// Applies some amount of damage to this monster from source
        /// </summary>
        /// <param name="source">The attacker / source of damage</param>
        /// <param name="amount">The amount of damage rounded</param>
        /// <param name="origin">Whether this is the initial direct hit of an attack (melee strike, missile
        /// impact) or anything secondary. Defaults to Secondary so every DoT tick, proc, thorns/reflect and
        /// scripted caller that does not name it is treated as not-a-direct-hit; only the landed-strike call
        /// sites pass DirectHit. See IncomingDamageOrigin.</param>
        public virtual uint TakeDamage(WorldObject source, DamageType damageType, float amount, bool crit = false, IncomingDamageOrigin origin = IncomingDamageOrigin.Secondary)
        {
            // Drift Tier level gate, the mule side (Fighting Mules I2): a gated creature takes nothing from a mule whose owner is below its
            // level. Melee, missiles and every other damage source arrive here. Two field reads for every creature that is not gated.
            if (minPlayerTargetLevel > 0 && TargetLevelGate.RefusesMuleHit(source, this))
                return 0;

            // Open World Threads R12, the damage-intake choke point: melee, missile, cleave, class-ability procs (acid and
            // poison ticks included), thorns and reflect, and pet melee and missile all land here. A player, or a player's
            // pet, standing past an outdoor run's circle deals nothing. One null check for every other creature.
            if (P_OutdoorPerimeter != null && amount > 0 && RefusesOutdoorPerimeterDamage(source))
                return 0;

            // Attack/Defend engaged defenders (Docs/Pvp/ATTACK-DEFEND.md "Engaged defenders"): an attacker's hit on a match crystal shrinks
            // by the engaged-defender reduction BEFORE it is rounded and written. Melee, missile, cleave, class-ability procs and DoT ticks
            // all land on a crystal here; spell projectiles land in SpellProjectile.DamageTarget, which calls the same method. The kill chip
            // also comes through here and is exempted inside. A no-op (one field read) for every creature that is not a crystal.
            amount = ApplyBattlegroundDefenderReduction(source, amount);

            // World Events Hold: a run monster's hit on a knight is re-sized to the run's pacing (undefended_seconds,
            // min_death_seconds, the corrupted and role multipliers). Melee and monster missile land here. Unchanged after one
            // field read for every creature that is not a knight.
            amount = ACE.Server.WorldEvents.WorldEventHooks.ScaleHoldKnightHit(this, source, amount);

            // Summoner casters (Docs/SummonerCasters/DESIGN.md): the live focus multiplier, read at the hit
            if (amount > 0.0f)
                amount *= SummonerFocus.HitMod(source, this);

            // Allegiance Gauntlet: the Avatar fighter's damage intake cap (max health over fighter_min_death_seconds), the
            // first of its three damage paths. Unchanged after one type test for every other creature.
            amount = ACE.Server.Avatars.Gauntlet.GauntletAvatarFighter.CapGauntletFighterHit(this, source, amount);

            var tryDamage = (int)Math.Round(amount);

            // monster combat effects: incoming-damage filters (a ward subtracting, a reflect answering) get
            // the hit BEFORE it reaches the vital, so the vital write, DamageHistory, the returned amount
            // and the death check below all see the filtered number. Harmful direction only - a negative
            // amount here is a heal, and a filter must never eat one. No-op for a Player and for any
            // monster that authored nothing; the reflect latch is held inside, see Creature_MonsterEffects.
            tryDamage = tryDamage > 0 ? (int)AbsorbMonsterEffectDamage(source, damageType, (uint)tryDamage, origin) : tryDamage;

            var damage = -UpdateVitalDelta(Health, -tryDamage);

            // TODO: update monster stamina?

            // source should only be null for combined DoT ticks from multiple sources
            if (source != null)
            {
                if (damage >= 0)
                    DamageHistory.Add(source, damageType, (uint)damage);
                else
                    DamageHistory.OnHeal((uint)-damage);

                // summon damage feed ("/summondamage"): hooked at this shared sink rather than at each attack
                // site, so pet melee (Monster_Melee) and pet missile (ProjectileCollisionHelper) are both
                // covered. Pet SPELL damage never reaches here - SpellProjectile.DamageTarget writes the
                // vital directly - and is reported from that method instead.
                //
                // Umbral Siphon / Empowered Summons leech ride the same sink. `this` is a monster (Player has
                // its own TakeDamage overload with a different signature - see Player_Combat.cs - so this
                // method never runs with a Player as the target), which is what makes this site inherently
                // PvE with no extra gate needed.
                if (source is Pet damagingPet)
                {
                    damagingPet.NotifyOwnerOfDamage(this, damage, crit);
                    damagingPet.ApplyUmbralSiphonLeech(damage);
                    damagingPet.ApplyEmpoweredSummonsLeech(damage);

                    // Summoner casters: a pet's landed melee or missile strike (DirectHit, never a tick or a proc) rolls its
                    // owner's focus Siphon once; the pet's spell half is in SpellProjectile
                    if (origin == IncomingDamageOrigin.DirectHit && damage > 0 && damagingPet is CombatPet siphonPet)
                        SummonerFocus.TryPetSiphon(siphonPet, this);
                }
            }
            else if (P_PendingThreadDotTick != null)
            {
                // Group Thread contribution summary: a staged DoT tick on a run creature (EnchantmentManager.ApplyDamageTick)
                // is credited here, with the health this write actually removed - after the ward above, BEFORE the death
                // check below, so the clearing tick still counts. One field read for every other source-less write.
                ACE.Server.ThreadDungeons.ThreadContributionHook.OnDotTickApplied(this, damage);
            }

            // Allegiance Gauntlet damage totals: a staged DoT tick is counted here, from the health this write removed (after the
            // ward, clamped to what was left) and BEFORE the death check below. One field read for every other source-less write.
            if (source == null && P_PendingGauntletDotTick != null)
                ACE.Server.Avatars.Gauntlet.GauntletHooks.OnDotTickApplied(this, damage);

            if (Health.Current <= 0)
            {
                OnDeath(DamageHistory.LastDamager, damageType, crit);

                Die();
            }
            return (uint)Math.Max(0, damage);
        }

        public void EmitSplatter(Creature target, float damage)
        {
            if (target.IsDead) return;

            target.EnqueueBroadcast(new GameMessageSound(target.Guid, Sound.HitFlesh1, 0.5f));
            if (damage >= target.Health.MaxValue * 0.25f)
            {
                var painSound = (Sound)Enum.Parse(typeof(Sound), "Wound" + ThreadSafeRandom.Next(1, 3), true);
                target.EnqueueBroadcast(new GameMessageSound(target.Guid, painSound, 1.0f));
            }
            var splatter = (PlayScript)Enum.Parse(typeof(PlayScript), "Splatter" + GetSplatterHeight() + GetSplatterDir(target));
            target.EnqueueBroadcast(new GameMessageScript(target.Guid, splatter));
        }

        public CombatStyle AiAllowedCombatStyle
        {
            get => (CombatStyle)(GetProperty(PropertyInt.AiAllowedCombatStyle) ?? 0);
            set { if (value == 0) RemoveProperty(PropertyInt.AiAllowedCombatStyle); else SetProperty(PropertyInt.AiAllowedCombatStyle, (int)value); }
        }

        private static readonly ConcurrentDictionary<uint, BodyPartTable> BPTableCache = new ConcurrentDictionary<uint, BodyPartTable>();

        /// <summary>
        /// Pre-seeds the body part table for a wcid, bypassing the world database lookup in
        /// GetBodyParts. Exposed to the test assembly via InternalsVisibleTo.
        /// </summary>
        internal static void SetBodyPartTable(uint wcid, BodyPartTable bpTable)
        {
            BPTableCache[wcid] = bpTable;
        }

        public static BodyPartTable GetBodyParts(uint wcid)
        {
            if (!BPTableCache.TryGetValue(wcid, out var bpTable))
            {
                var weenie = DatabaseManager.World.GetCachedWeenie(wcid);

                /* bpTable = new BodyPartTable(weenie);
                BPTableCache[wcid] = bpTable; */

                if (weenie == null)
                {
                    // should never happen?
                    log.Error($"Monster_Combat.GetBodyParts({wcid}) - unknown wcid");
                    return null;
                }

                try
                {
                    bpTable = new BodyPartTable(weenie);
                }
                catch (Exception e)
                {
                    log.Error(e);
                    log.Error($"Monster_Combat.GetBodyParts({wcid}) - bad data for wcid {wcid}");
                    return null;
                }
		        BPTableCache[wcid] = bpTable;
            }
            return bpTable;
        }

        /// <summary>
        /// Flag indicates if a monster will aggro, but not attack
        /// </summary>
        public bool NeverAttack
        {
            get => GetProperty(PropertyBool.NeverAttack) ?? false;
            set { if (!value) RemoveProperty(PropertyBool.NeverAttack); else SetProperty(PropertyBool.NeverAttack, value); }
        }
    }
}
