using System.Collections.Generic;

using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Pinnacles
{
    /// <summary>
    /// The runtime skill ceilings a Threads run gives its own creatures, as the Drift Tiers apply them
    /// (PinnacleScalingOptions.ApplyThreadsCeilings; owner ruling 2026-12-01). Every value comes from the Threads dials through the
    /// Threads sanitizers, the same calls ThreadBaselineCreature.FromStandard and the Threads spawner make, so the two cannot
    /// drift apart:
    ///   * magic attack ceiling (dynamic_dungeons_magic_attack_skill_cap, ThreadDungeonSpawner.ApplyMagicAttackCeiling), every tier;
    ///   * missile defense ceiling (dynamic_dungeons_missile_defense_skill_cap, ApplyMissileDefenseCeiling), every tier;
    ///   * the defense-skill ceilings (melee, missile, magic: the standard's effective median plus
    ///     dynamic_dungeons_defense_skill_cap_offset, only while dynamic_dungeons_strip_combat_traits is on), non-boss only, as
    ///     CombatTraitGuard applies them to a Threads creature.
    ///   * the melee defense band cap (ThreadDungeonSpawner.ApplyMeleeDefenseBandCap), non-boss only, bounding the weapon's lift.
    /// The ceilings are read-time clamps (CreatureSkill.Base/Current): nothing is rewritten, and a creature at or below a cap is untouched.
    /// </summary>
    public readonly struct ThreadsCeilings
    {
        public ThreadsCeilings(uint? magicAttack, uint? missileDefense, bool defenseCap, double defenseCapOffset)
        {
            MagicAttack = magicAttack;
            MissileDefense = missileDefense;
            DefenseCap = defenseCap;
            DefenseCapOffset = defenseCapOffset;
        }

        /// <summary>The magic attack ceiling, or null for none.</summary>
        public uint? MagicAttack { get; }

        /// <summary>The missile defense ceiling, or null for none.</summary>
        public uint? MissileDefense { get; }

        /// <summary>Whether the defense-skill ceilings apply (the Threads strip switch).</summary>
        public bool DefenseCap { get; }

        /// <summary>The defense-skill ceiling's offset above the standard's effective median (negative = off).</summary>
        public double DefenseCapOffset { get; }

        /// <summary>The ceilings a set of Threads limits configures, through the Threads sanitizers. Pure.</summary>
        public static ThreadsCeilings From(DungeonPopulationLimits limits)
            => new ThreadsCeilings(
                DungeonCombatNormalizer.MagicAttackCeilingFor(DungeonCombatNormalizer.SanitizeMagicAttackSkillCap(limits.MagicAttackSkillCap)),
                DungeonCombatNormalizer.MissileDefenseCeilingFor(DungeonCombatNormalizer.SanitizeMissileDefenseSkillCap(limits.MissileDefenseSkillCap)),
                limits.StripCombatTraits,
                double.IsNaN(limits.DefenseSkillCapOffset) || double.IsInfinity(limits.DefenseSkillCapOffset)
                    ? DungeonPopulationLimits.DefaultDefenseSkillCapOffset
                    : limits.DefenseSkillCapOffset);

        /// <summary>The ceilings at the Threads compiled defaults (the fallback when the live dials cannot be read).</summary>
        public static ThreadsCeilings Defaults
            => new ThreadsCeilings(
                DungeonCombatNormalizer.MagicAttackCeilingFor(DungeonCombatNormalizer.SanitizeMagicAttackSkillCap(DungeonPopulationLimits.DefaultMagicAttackSkillCap)),
                DungeonCombatNormalizer.MissileDefenseCeilingFor(DungeonCombatNormalizer.SanitizeMissileDefenseSkillCap(DungeonPopulationLimits.DefaultMissileDefenseSkillCap)),
                DungeonPopulationLimits.DefaultStripCombatTraits,
                DungeonPopulationLimits.DefaultDefenseSkillCapOffset);

        /// <summary>
        /// The Threads melee defense band cap over <paramref name="standard"/> (pure), or null for none: null when the strip switch
        /// is off, and when DungeonCombatNormalizer.DefenseSkillCap is 0 (empty standard, no median, or a negative offset). The
        /// non-archetype arm of ThreadDungeonSpawner.MeleeDefenseBandCapFor.
        /// </summary>
        internal uint? MeleeDefenseBandCapFor(DungeonBandStandard standard)
        {
            if (!DefenseCap)
                return null;

            var cap = DungeonCombatNormalizer.DefenseSkillCap(standard, Skill.MeleeDefense, DefenseCapOffset);

            return cap == 0 ? null : cap;
        }

        /// <summary>
        /// Writes the ceilings onto <paramref name="creature"/>: magic attack and missile defense for every tier, the defense-skill
        /// ceilings for an Elite only (BandUplift.CeilingsToSet over the creature's UNCLAMPED usable defense skills, the
        /// Threads decision). Returns a short note for the log line.
        /// </summary>
        internal string Apply(Creature creature, PinnacleTier tier, DungeonBandStandard standard)
        {
            if (creature == null || creature is Player)
                return "";

            creature.MagicAttackSkillCeiling = MagicAttack;
            creature.MissileDefenseSkillCeiling = MissileDefense;

            var defenseCeilings = 0;

            if (tier == PinnacleTier.Elite)
            {
                var toSet = BandUplift.CeilingsToSet(standard, DefenseCapOffset, DefenseCap,
                    skill =>
                    {
                        var s = creature.GetCreatureSkill(skill, false);

                        // UNCLAMPED base, exactly as BandUplift.TopUpEffectiveSkillsAndCeil reads it
                        return s != null && s.IsUsable ? AttributeFormula.GetFormula(creature, skill, false) + s.InitLevel + s.Ranks : (uint?)null;
                    },
                    creature.GetDefenseSkillCeiling);

                foreach (var (skill, cap) in toSet)
                    (creature.DefenseSkillCeilings ??= new Dictionary<Skill, uint>())[skill] = cap;

                defenseCeilings = toSet.Count;

                // The melee defense band cap (ThreadDungeonSpawner.MeleeDefenseBandCapFor / ApplyMeleeDefenseBandCap): recorded on
                // every non-boss whether or not its own skill exceeds the cap, so the wielded weapon's melee defense modifier cannot
                // lift it above (Creature.GetMeleeDefenseWeaponBound). Same gate and cap as the ceilings above. Bosses get none.
                creature.MeleeDefenseBandCap = MeleeDefenseBandCapFor(standard);
            }

            return $"; Threads ceilings: magic attack {MagicAttack?.ToString() ?? "off"}, missile defense {MissileDefense?.ToString() ?? "off"}, " +
                   $"{defenseCeilings} defense ceiling(s)";
        }
    }
}
