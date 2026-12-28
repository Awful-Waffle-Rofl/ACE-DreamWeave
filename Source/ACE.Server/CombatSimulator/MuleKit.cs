using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Database;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.WorldObjects;

namespace ACE.Server.CombatSimulator
{
    /// <summary>The ways a mule attacks. An archetype is read as the set of these its name carries, so a hybrid needs no code here.</summary>
    internal enum MuleModeKind
    {
        Melee,
        Missile,
        Caster,
    }

    /// <summary>
    /// One attack mode of a mule, independent of who it attacks: the analytic spec (built with no defender, which for a mule is exact,
    /// because a mule's weapon carries no slayer and no crit-resist rating) and the cadence the dats give it. Realized against a
    /// defender's profile it becomes a <see cref="DuelAttackMode"/>.
    /// </summary>
    internal sealed class MuleModeTemplate
    {
        public MuleModeKind Kind;
        public string Name = "";
        public double Mix = 1.0;
        public AttackerSpec Spec;
        public DuelAttackCycle[] Cycles = Array.Empty<DuelAttackCycle>();
        public double RecoveryMax;
        public double FixedDelay;
        public bool IsMissile;
        public double CastPostSeconds;
        public double CastMagicDelay;

        /// <summary>An ordinary monster cast's magic gate (see <see cref="DuelAttackMode.MagicGateSeconds"/>); 0 for every other mode.</summary>
        public double MagicGateSeconds;

        /// <summary>
        /// What a landed spell of this mode is multiplied by on top of the analytic spec: the Focus spell damage mod and the level multiplier the
        /// LIVE hit applies (MuleKitBuilder.SpellDamageScale reads both off the stamped mule). 1 for a physical or no-damage mode.
        /// </summary>
        public double DamageScale = 1.0;

        /// <summary>A cast that spends a full cast cycle and deals no damage (a debuff, a life spell the model cannot price): the spec only supplies the shape.</summary>
        public bool NoDamage;

        /// <summary>When above 1 and <see cref="VulnerabilityElement"/> is set, this mode is a Vulnerability cast: it deals no damage, its hit roll is the spell's resist roll (the spec supplies the magic skill) and a landed cast multiplies the foe's damage of that element.</summary>
        public DamageType VulnerabilityElement;
        public double VulnerabilityMultiplier;
        public double VulnerabilitySeconds;

        /// <summary>When below 0 (and <see cref="NoDamage"/>), this mode is an Imperil cast: a landed one lowers the foe's armor level by this much (the spell's additive body armor stat value) for <see cref="ImperilSeconds"/>.</summary>
        public double ImperilArmorDelta;
        public double ImperilSeconds;

        /// <summary>The element a landed strike of damage type <paramref name="type"/> is multiplied by a Vulnerability of: the type itself when it is one of the seven (a single flag), else Undef.</summary>
        internal static DamageType SymmetricDuelElement(DamageType type) => SymmetricDuel.ElementIndex(type) >= 0 ? type : DamageType.Undef;

        /// <summary>
        /// This mode against <paramref name="defender"/>. <paramref name="imperiled"/> is the same defender with this mule's Imperil standing on it
        /// (MonsterDefenderProfile.WithBodyArmorShift), or null when the mule casts none: a physical mode then also carries the damage it deals
        /// through the lowered armor. A spell reads no armor, so a magic mode never does.
        /// </summary>
        public DuelAttackMode Realize(MonsterDefenderProfile defender, MonsterDefenderProfile imperiled = null)
        {
            var mode = SummonDuelBuilder.AnalyticMode(Name, Mix, Spec, defender);

            if (imperiled != null && !NoDamage && Spec.CombatType != CombatType.Magic)
            {
                var through = SummonDuelBuilder.AnalyticMode(Name, Mix, Spec, imperiled);

                mode.ImperiledNormalDamage = through.NormalDamage;
                mode.ImperiledCritDamage = through.CritDamage;
            }

            mode.Cycles = Cycles;
            mode.RecoveryMax = RecoveryMax;
            mode.FixedDelay = FixedDelay;
            mode.IsMissile = IsMissile;
            mode.CastPostSeconds = CastPostSeconds;
            mode.CastMagicDelay = CastMagicDelay;
            mode.MagicGateSeconds = MagicGateSeconds;
            mode.DamageElement = SymmetricDuelElement(Spec.DamageType);

            if (DamageScale != 1.0)
            {
                mode.NormalDamage *= DamageScale;
                mode.CritDamage *= DamageScale;
            }

            if (NoDamage)
            {
                // a Vulnerability keeps the resist roll its spell makes (the same magic skill against the same magic defense as a bolt)
                if (VulnerabilityMultiplier > 1.0 && VulnerabilityElement != DamageType.Undef)
                {
                    mode.VulnerabilityElement = VulnerabilityElement;
                    mode.VulnerabilityMultiplier = VulnerabilityMultiplier;
                    mode.VulnerabilitySeconds = VulnerabilitySeconds;
                    mode.DamageElement = DamageType.Undef;
                }
                else if (ImperilArmorDelta < 0.0)
                {
                    // an Imperil keeps its resist roll the same way
                    mode.ImperilArmorDelta = ImperilArmorDelta;
                    mode.ImperilSeconds = ImperilSeconds;
                    mode.DamageElement = DamageType.Undef;
                }
                else
                {
                    mode.HitChance = 0.0;
                }

                mode.CritChance = 0.0;
                mode.NormalDamage = 0.0;
                mode.CritDamage = 0.0;
            }

            return mode;
        }
    }

    /// <summary>A form that cannot be entered into the tourney, and why. Never aborts a run: the report lists it.</summary>
    internal sealed class MuleSkipException : Exception
    {
        public MuleSkipException(string reason) : base(reason)
        {
        }
    }

    /// <summary>
    /// One mule at one level, as a duel side: its health, its defender profile and its attack modes. Built by
    /// <see cref="MuleKitBuilder"/> from a mule that went through the LIVE build (FightingMule.Plan, then
    /// FightingMule.BuildOffline, which is the stamp the summon runs), so every number is the one a summoned mule carries.
    /// </summary>
    internal sealed class MuleKit
    {
        public uint Wcid;
        public string Name = "";
        public string Archetype = "";
        public int Level;
        public double MaxHealth;
        public MonsterDefenderProfile Profile;
        public List<MuleModeTemplate> Modes = new List<MuleModeTemplate>();
        public List<string> Notes = new List<string>();

        /// <summary>A hybrid's chance of casting at all on an attack (its stamped book's chance); 0 for every other archetype.</summary>
        public double CastShare;

        /// <summary>The part of a hybrid's ATTACKS that are casts of spells the model cannot price (they cost a cast cycle and deal no damage); 0 when none.</summary>
        public double UnpricedShare;

        /// <summary>Seconds into the fight before a missile hybrid's magic gate first opens (live it opens with the first shot); 0 for everyone else.</summary>
        public double MagicGateOpensAt;

        /// <summary>A pure caster picks by the caster brain (its Vulnerability while the foe lacks it, then its damage spell) instead of drawing a mode by Mix.</summary>
        public bool CasterBrain;

        /// <summary>Every damage type the mule deals, in mode order, joined with "|" (a multi-type weapon joined with "+").</summary>
        public string Elements => string.Join("|", Modes.Where(m => !m.NoDamage).Select(m => DamageTypeText(m.Spec.DamageType)).Distinct());

        /// <summary>The damage type of the mode the mule uses most (the first on a tie).</summary>
        public string PrimaryElement => Modes.All(m => m.NoDamage) ? "" : DamageTypeText(Modes.Where(m => !m.NoDamage).OrderByDescending(m => m.Mix).First().Spec.DamageType);

        internal static string DamageTypeText(DamageType t) => t.ToString().Replace(", ", "+");

        /// <summary>This mule as an attacker of a mule wearing <paramref name="defender"/>.</summary>
        public DuelCombatant Realize(MonsterDefenderProfile defender)
        {
            // a mule that casts Imperil: its physical modes also carry what they deal while the foe's armor is lowered by it
            var imperil = Modes.FirstOrDefault(m => m.ImperilArmorDelta < 0.0);
            var imperiled = imperil == null ? null : defender.WithBodyArmorShift((float)imperil.ImperilArmorDelta);

            return new DuelCombatant
            {
                Name = Name,
                MaxHealth = MaxHealth,
                Modes = Modes.Select(m => m.Realize(defender, imperiled)).ToArray(),
                MagicGateOpensAt = MagicGateOpensAt,
                CasterBrain = CasterBrain,
            };
        }
    }

    /// <summary>Builds a <see cref="MuleKit"/> from a form wcid and a level through the production summon functions.</summary>
    internal static class MuleKitBuilder
    {
        /// <summary>
        /// The chance, 0 to 1, that a HYBRID mule's attack decision is a spell: what its stamped (level-tiered, merged) spellbook rolls. The live
        /// monster roll walks the book in order and the first success wins (Creature.TryRollSpell_Unconditional), so the chance of any spell is
        /// 1 - the product of (1 - each entry's chance), the same total MuleFormCombat.CastChance takes over the donor's book (the merge keeps it).
        /// </summary>
        internal static double CastChanceOf(FightingMule mule)
        {
            var book = mule.Biota.PropertiesSpellBook;
            var miss = 1.0;

            if (book != null)
            {
                foreach (var value in book.Values)
                    miss *= 1.0 - MuleSpellBook.ChanceOf(value);
            }

            return 1.0 - miss;
        }

        /// <summary>The kinds an archetype attacks with, read from the NAMES in its enum member (Melee, Missile, Caster), so a MeleeCaster is Melee and Caster and a new member needs no change here.</summary>
        internal static IReadOnlyList<MuleModeKind> KindsFor(MuleArchetype? archetype) => archetype.HasValue ? KindsForName(archetype.Value.ToString()) : new List<MuleModeKind>();

        /// <summary>The kinds an archetype NAME carries, in the order Melee, Missile, Caster. An unknown name carries none.</summary>
        internal static IReadOnlyList<MuleModeKind> KindsForName(string name)
        {
            var kinds = new List<MuleModeKind>();

            foreach (var kind in new[] { MuleModeKind.Melee, MuleModeKind.Missile, MuleModeKind.Caster })
            {
                if ((name ?? "").IndexOf(kind.ToString(), StringComparison.OrdinalIgnoreCase) >= 0)
                    kinds.Add(kind);
            }

            return kinds;
        }

        /// <summary>
        /// The summon plan the live summon would make for an account whose look is <paramref name="formWcid"/>: the same
        /// FightingMule.Plan call, with the world database's weenies (and the base weenie from <paramref name="baseWeenie"/> when the
        /// database lacks it), the live classifier and the live loadout. Null form (or the default look wcid) builds the default look.
        /// </summary>
        internal static FightingMule.SummonPlan PlanFor(uint formWcid, Func<uint, ACE.Entity.Models.Weenie> getWeenie)
        {
            MuleFormLook? look = null;

            if (formWcid != FightingMule.DefaultFormWcid)
            {
                var donor = getWeenie(formWcid) ?? throw new MuleSkipException($"no weenie {formWcid} in the world database");
                look = new MuleFormLook(formWcid, donor.GetProperty(PropertyString.Name) ?? "");
            }

            return FightingMule.Plan(0, look, true, getWeenie, MuleFormToken.DatSetupHeight, MuleFormCombat.ClassifyLive, (account, form) => 1)
                ?? throw new MuleSkipException($"no summon plan (the combat mule base weenie {FightingMule.CombatMuleWcid} is missing)");
        }

        /// <summary>
        /// Builds the kit of <paramref name="plan"/> at <paramref name="level"/>. Throws <see cref="MuleSkipException"/> for a form that
        /// cannot fight, and lets any other build failure through for the caller to list.
        /// </summary>
        internal static MuleKit Build(FightingMule.SummonPlan plan, string name, int level, ObjectGuid guid)
        {
            if (!plan.Archetype.HasValue)
                throw new MuleSkipException("cannot fight: the form has no attack archetype (no offensive spell, launcher or combat stance)");

            var mule = FightingMule.BuildOffline(plan, guid, level)
                ?? throw new MuleSkipException("the shaped weenie did not build a FightingMule");

            var kinds = KindsFor(plan.Archetype);

            if (kinds.Count == 0)
                throw new MuleSkipException($"archetype {plan.Archetype} names no attack kind (Melee, Missile or Caster)");

            var kit = new MuleKit
            {
                Wcid = plan.LookWcid,
                Name = name,
                Archetype = plan.Archetype.Value.ToString(),
                Level = level,
                MaxHealth = mule.Health.MaxValue,
            };

            // a hybrid decides each attack like its wild donor: a spell with the chance its stamped book rolls, otherwise the physical attack
            // (Creature.GetNextAttackType). Every other archetype has one kind, so its share is the whole.
            var hybrid = plan.Archetype.Value.IsHybrid();
            var castChance = hybrid ? CastChanceOf(mule) : 1.0;
            var shares = kinds.Select(k => hybrid ? (k == MuleModeKind.Caster ? castChance : 1.0 - castChance) : 1.0).ToList();
            var shareTotal = shares.Sum();

            if (shareTotal <= 0.0)
                throw new MuleSkipException("every attack kind of the archetype has a zero share");

            for (var i = 0; i < kinds.Count; i++)
            {
                try
                {
                    AddMode(kit, mule, kinds[i], shares[i] / shareTotal, hybrid ? plan.Archetype : null);
                }
                catch (MuleSkipException ex)
                {
                    kit.Notes.Add($"{kinds[i]} mode dropped: {ex.Message}");
                }
            }

            if (kit.Modes.Count == 0)
                throw new MuleSkipException("no attack mode could be built: " + string.Join("; ", kit.Notes));

            // a missile hybrid's magic gate opens with its first shot (Monster_Combat.DoAttackStance: PrevAttackTime = NextAttackTime + MissileDelay
            // - the magic delay), so it cannot cast at once; a melee hybrid's gate is open from the start
            if (hybrid && plan.Archetype.Value.FightsMissile())
                kit.MagicGateOpensAt = SummonDuelBuilder.MissileFixedDelay;

            // the profile last: it puts the creature into its melee (or missile) stance and leaves it there
            kit.Profile = MonsterDefenderProfile.Build(mule);

            return kit;
        }

        /// <summary>
        /// The cycles whose length is a real number of seconds. A motion with no end (a non-finite animation length: a looping or broken
        /// clip) would hold a mule in one swing for the rest of the duel and poison every mean built from it, so it is left out and the
        /// form says so in its notes; a mode with none left is not built.
        /// </summary>
        internal static List<DuelAttackCycle> UsableCycles(MuleKit kit, string what, List<DuelAttackCycle> cycles)
        {
            var usable = cycles.Where(c => double.IsFinite(c.AnimSeconds) && double.IsFinite(c.LeadSeconds) && double.IsFinite(c.FixedSeconds) && c.AnimSeconds >= 0.0 && c.Weight > 0.0
                && c.StrikeFractions.All(f => double.IsFinite(f))).ToList();

            if (usable.Count == 0)
                throw new MuleSkipException($"no usable {what} cycle (every animation length is non-finite)");

            if (usable.Count < cycles.Count)
                kit.Notes.Add($"{cycles.Count - usable.Count} of {cycles.Count} {what} cycles dropped (non-finite animation length)");

            return usable;
        }

        /// <summary>
        /// One mode per damage type the swings of a melee weapon can deal. A weapon of several types deals one per swing, chosen by the
        /// motion that swing plays (Creature.GetDamageType), so the cycles are grouped by the damage type of the spec each one gets from
        /// <paramref name="specOf"/>, and each group's share of the mode is its share of the cycles' weight (the engine rolls the maneuver,
        /// so a cycle's weight is its chance). A single-type weapon gives one mode, unchanged.
        /// </summary>
        internal static List<MuleModeTemplate> SplitByDamageType(MuleModeKind kind, string name, double mix, IReadOnlyList<DuelAttackCycle> cycles,
            Func<DuelAttackCycle, AttackerSpec> specOf, double recovery)
        {
            var groups = cycles.Select(c => (Cycle: c, Spec: specOf(c))).GroupBy(x => x.Spec.DamageType).OrderBy(g => (int)g.Key).ToList();
            var total = cycles.Sum(c => c.Weight);

            return groups.Select(g => new MuleModeTemplate
            {
                Kind = kind,
                Name = groups.Count > 1 ? $"{name} {MuleKit.DamageTypeText(g.Key)}" : name,
                Mix = groups.Count > 1 && total > 0.0 ? mix * g.Sum(x => x.Cycle.Weight) / total : mix,
                Spec = g.First().Spec,
                Cycles = g.Select(x => x.Cycle).ToArray(),
                RecoveryMax = recovery,
            }).ToList();
        }

        /// <summary>The body part index the first attack hook of a swing names (Monster_Melee resolves every strike of a swing from it); null for no hook or an improvised swing. A seam for tests.</summary>
        internal static Func<FightingMule, MotionCommand, uint?> HookPartOf = (mule, command) =>
        {
            if (mule.HasImprovisedAttack || mule.MotionTableId == 0)
                return null;

            var frames = ACE.Server.Physics.Animation.MotionTable.GetAttackFrames(mule.MotionTableId, mule.CurrentMotionState.Stance, command);

            return frames.Count == 0 || frames[0].attackHook?.AttackCone == null ? (uint?)null : frames[0].attackHook.AttackCone.PartIndex;
        };

        /// <summary>
        /// The melee modes of a WEAPONLESS mule whose body parts deal more than one damage type: one mode per type, its share of the mode the share of the
        /// swings that deal it (MuleFormCombat.BodyTypeShares, the same draw the book's element uses: the part the swing's first attack hook names, else a uniform draw),
        /// priced from the parts that deal it. Null for a body of one type (the single spec is exact). Without the split the sim prices every hit as the
        /// first flag of the union, and a Vulnerability of the type the mule really strikes with multiplies none of them.
        /// </summary>
        internal static List<MuleModeTemplate> WeaponlessModes(FightingMule mule, MuleModeKind kind, double share, IReadOnlyList<DuelAttackCycle> cycles, double recovery)
        {
            var parts = mule.Biota.PropertiesBodyPart;

            if (parts == null || cycles.Count == 0)
                return null;

            var perCycle = cycles.Select(c => (Cycle: c, Shares: MuleFormCombat.BodyTypeShares(new[] { (1.0, c.Command.HasValue ? HookPartOf(mule, c.Command.Value) : null) }, parts))).ToList();
            var types = perCycle.SelectMany(x => x.Shares.Keys).Distinct().OrderBy(t => (int)t).ToList();

            if (types.Count < 2)
                return null;

            var total = cycles.Sum(c => c.Weight);
            var modes = new List<MuleModeTemplate>();

            foreach (var type in types)
            {
                var virtualCycles = new List<DuelAttackCycle>();
                var typeParts = new List<(PropertiesBodyPart Part, double Weight)>();

                foreach (var (cycle, shares) in perCycle)
                {
                    if (!shares.TryGetValue(type, out var typeShare) || typeShare.Weight <= 0.0)
                        continue;

                    virtualCycles.Add(new DuelAttackCycle
                    {
                        Weight = cycle.Weight * typeShare.Weight,
                        AnimSeconds = cycle.AnimSeconds,
                        StrikeFractions = cycle.StrikeFractions,
                        FixedSeconds = cycle.FixedSeconds,
                        LeadSeconds = cycle.LeadSeconds,
                        Command = cycle.Command,
                    });

                    typeParts.AddRange(typeShare.Parts.Select(p => (p.Part, p.Weight * cycle.Weight)));
                }

                modes.Add(new MuleModeTemplate
                {
                    Kind = kind,
                    Name = $"melee {MuleKit.DamageTypeText(type)}",
                    Mix = total > 0.0 ? share * virtualCycles.Sum(c => c.Weight) / total : share,
                    Spec = CreatureAttackerSpecs.Melee(mule, null, (typeParts, type)),
                    Cycles = virtualCycles.ToArray(),
                    RecoveryMax = recovery,
                });
            }

            return modes;
        }

        /// <summary>
        /// What the hybrid cast model needs to know of a spell id: its name and whether it is a war or void damage bolt (the only kind
        /// CreatureAttackerSpecs prices). Production reads the dats and the world database's spell row; a test replaces it, as the world
        /// database a spell object needs is not there in a unit test.
        /// </summary>
        internal static Func<int, (string Name, bool IsDamageBolt)> SpellFactsOf = id =>
        {
            var spell = new Spell((uint)id);

            return (spell.Name, !spell.NotFound && spell.IsHarmful && spell.IsProjectile && (spell.School == MagicSchool.WarMagic || spell.School == MagicSchool.VoidMagic) && spell.MetaSpellType != SpellType.LifeProjectile);
        };

        /// <summary>
        /// What the Vulnerability cast model needs of a spell id: the element it makes the foe vulnerable to, the resistance multiplier it applies
        /// (its stat value) and how long it lasts; null when the id is no elemental Vulnerability Other or cannot be read. Production reads the
        /// dats and the world database's spell row; a test replaces it.
        /// </summary>
        internal static Func<int, (DamageType Element, double Multiplier, double Seconds, string Name)?> VulnerabilityFactsOf = id =>
        {
            if (!MuleCasterBook.IsVulnerability(id, out var element))
                return null;

            var spell = new Spell((uint)id);

            if (spell.NotFound)
                return null;

            return (element, spell.StatModVal, spell.Duration, spell.Name);
        };

        /// <summary>
        /// The factor the sim puts on a damage spell's analytic damage beyond what the spec already carries: the level multiplier the live hit
        /// applies (FightingMule.SpellDamageMultiplier), read off the stamped mule. NOT the Focus spell damage: CreatureAttackerSpecs.SpellFromValues
        /// already folds CombatPet.FocusSpellDamageModFor into the spec's PreMitigationMod (one count, not two), so the product is bolt x Focus x multiplier,
        /// the live formula.
        /// </summary>
        internal static double SpellDamageScale(FightingMule mule, uint spellId) => mule.SpellDamageMultiplier((int)spellId);

        /// <summary>
        /// The spec a Vulnerability cast rolls its hit with: the Creature Enchantment school's skill against the target's magic defense, as the
        /// engine rolls a creature enchantment (the first bolt's War skill only equals it while a mule's schools are stamped alike).
        /// </summary>
        internal static AttackerSpec VulnerabilitySpec(FightingMule mule, string label, DamageType element, uint power)
            => CreatureAttackerSpecs.SpellFromValues(mule, label, MagicSchool.CreatureEnchantment, element, 0, 0, power, null);

        /// <summary>The spec of a Vulnerability cast by a mule; a seam like <see cref="SpellSpecOf"/> (the live one reads the spell's power).</summary>
        internal static Func<FightingMule, uint, DamageType, AttackerSpec> VulnerabilitySpecOf = (mule, id, element) =>
        {
            var spell = new Spell(id);

            return VulnerabilitySpec(mule, $"{mule.Name} (wcid {mule.WeenieClassId}) {spell.Name}", element, spell.Power);
        };

        /// <summary>
        /// What the Imperil cast model needs of a spell id: the additive armor level it applies (its stat value, negative), how long it lasts, its
        /// name, its school and its power; null when the id is no rung of the Imperil Other ladder or cannot be read. Production reads the dats and
        /// the world database's spell row; a test replaces it. Only a ladder rung is read at all, so a damage bolt never reaches a spell lookup.
        /// </summary>
        internal static Func<int, (double Delta, double Seconds, string Name)?> ImperilFactsOf = id =>
        {
            if (!MuleCasterBook.IsImperil(id))
                return null;

            var spell = new Spell((uint)id);

            if (spell.NotFound)
                return null;

            return (spell.StatModVal, spell.Duration, spell.Name);
        };

        /// <summary>The spec an Imperil cast rolls its hit with: its own school's skill (Imperil Other is Life Magic) against the target's magic defense, like any creature enchantment; a seam like <see cref="VulnerabilitySpecOf"/>.</summary>
        internal static Func<FightingMule, uint, AttackerSpec> ImperilSpecOf = (mule, id) =>
        {
            var spell = new Spell(id);

            return CreatureAttackerSpecs.SpellFromValues(mule, $"{mule.Name} (wcid {mule.WeenieClassId}) {spell.Name}", spell.School, DamageType.Undef, 0, 0, spell.Power, null);
        };

        /// <summary>The pet cast cycle of a pure Caster (SummonDuelBuilder.PetCastCycle); a seam, so the brain branch is testable without a motion table's cast animation.</summary>
        internal static Func<FightingMule, (DuelAttackCycle Cycle, double Post, double MagicDelay, double Recovery)?> PetCastCycleOf = mule => SummonDuelBuilder.PetCastCycle(mule);

        /// <summary>The analytic spec of one spell cast by a mule (CreatureAttackerSpecs.Spell); a seam for the same reason as <see cref="SpellFactsOf"/>.</summary>
        internal static Func<FightingMule, uint, AttackerSpec> SpellSpecOf = (mule, id) => CreatureAttackerSpecs.Spell(mule, id);

        /// <summary>
        /// The cast modes of a hybrid: one per spell its book can pick, weighted by the chance the live roll picks it (the first success in
        /// book order wins, so entry i is chosen with p_i times the product of (1 - p_j) over the entries before it), the whole set summing to
        /// <paramref name="share"/>, the chance of casting at all. A spell the model cannot price (anything but a war or void projectile that
        /// is not a life projectile: a debuff, a life spell) still spends a full cast cycle and deals nothing, so the weights of all of them are ONE
        /// zero-damage cast mode with the same cadence and gate; the kit records that share. The cadence is the ORDINARY monster cast
        /// (Monster_Magic.MagicAttack) from the physical stance the hybrid stands in, gated by the mule's own magic delay (AiUseMagicDelay,
        /// the donor's when it authored one, else 3 seconds) measured from its last attack's start, which is how Monster_Combat.AttackReady
        /// gates a cast (NextMagicAttackTime = PrevAttackTime + delay); a pure Caster keeps the caster brain's cadence instead.
        /// </summary>
        private static void AddHybridCastModes(MuleKit kit, FightingMule mule, double share, MuleArchetype archetype)
        {
            var book = mule.Biota.PropertiesSpellBook;

            if (book == null || book.Count == 0)
                throw new MuleSkipException("no spells in its book");

            // the spell terms read the magic stance; the cast animation is read from the stance the hybrid stands in
            AttackerTerms.EnterCreatureStance(mule, CombatMode.Magic);

            var priced = new List<(int Id, string Name, double Weight)>();
            var unpriced = 0;
            var unpricedWeight = 0.0;
            var survive = 1.0;
            (DamageType Element, double Multiplier, double Seconds, string Name, double Weight, int Id)? vulnerability = null;
            (double Delta, double Seconds, string Name, double Weight, int Id)? imperil = null;

            foreach (var entry in book)
            {
                var chance = MuleSpellBook.ChanceOf(entry.Value);
                var weight = chance * survive;
                survive *= 1.0 - chance;

                // the one Vulnerability Other of the primary element: a cast that spends a cast cycle and makes the foe take more of that element
                var vulnFacts = vulnerability.HasValue ? null : VulnerabilityFactsOf(entry.Key);

                if (vulnFacts.HasValue && vulnFacts.Value.Multiplier > 1.0)
                {
                    vulnerability = (vulnFacts.Value.Element, vulnFacts.Value.Multiplier, vulnFacts.Value.Seconds, vulnFacts.Value.Name, weight, entry.Key);
                    continue;
                }

                // the one Imperil Other: a cast that spends a cast cycle and takes armor off the foe, which this mule's physical hits then read
                var imperilFacts = imperil.HasValue ? null : ImperilFactsOf(entry.Key);

                if (imperilFacts.HasValue && imperilFacts.Value.Delta < 0.0)
                {
                    imperil = (imperilFacts.Value.Delta, imperilFacts.Value.Seconds, imperilFacts.Value.Name, weight, entry.Key);
                    continue;
                }

                var (name, isDamageBolt) = SpellFactsOf(entry.Key);

                if (!isDamageBolt)
                {
                    unpriced++;
                    unpricedWeight += weight;
                    continue;
                }

                priced.Add((entry.Key, name, weight));
            }

            var pricedTotal = priced.Sum(x => x.Weight);
            var total = pricedTotal + unpricedWeight + (vulnerability?.Weight ?? 0.0) + (imperil?.Weight ?? 0.0);

            // a hybrid of debuffs alone (an elemental Vulnerability, an Imperil) has no bolt to price: its casts are the debuffs
            var debuffsOnly = priced.Count == 0 && (vulnerability.HasValue || imperil.HasValue);

            if (!debuffsOnly && (priced.Count == 0 || pricedTotal <= 0.0))
                throw new MuleSkipException("no war or void projectile spell in its spellbook (only damage bolts are modelled)");

            if (debuffsOnly && total <= 0.0)
                throw new MuleSkipException("its debuffs never roll (a zero cast chance)");

            if (unpriced > 0)
            {
                kit.UnpricedShare = share * unpricedWeight / total;
                kit.Notes.Add($"{unpriced} spell(s) of its book are not damage bolts: modelled as casts that spend a cast cycle and deal no damage ({kit.UnpricedShare:P1} of its attacks)");
            }

            AttackerTerms.EnterCreatureStance(mule, StanceOf(archetype));

            var cycle = SummonDuelBuilder.MonsterCastCycle(mule) ?? throw new MuleSkipException("no motion table to cast from");

            UsableCycles(kit, "cast", new List<DuelAttackCycle> { cycle });

            var gate = mule.GetWeakenedBloodScaledMagicDelay();

            // the Vulnerability first, as the book lists it: no damage, the spec of the first bolt for its resist roll
            if (vulnerability.HasValue)
            {
                AttackerTerms.EnterCreatureStance(mule, CombatMode.Magic);

                kit.Modes.Add(new MuleModeTemplate
                {
                    Kind = MuleModeKind.Caster,
                    Name = "magic: " + vulnerability.Value.Name,
                    Mix = share * vulnerability.Value.Weight / total,
                    Spec = VulnerabilitySpecOf(mule, (uint)vulnerability.Value.Id, vulnerability.Value.Element),
                    Cycles = new[] { cycle },
                    RecoveryMax = SummonDuelBuilder.RecoveryMax(mule),
                    MagicGateSeconds = gate,
                    NoDamage = true,
                    VulnerabilityElement = vulnerability.Value.Element,
                    VulnerabilityMultiplier = vulnerability.Value.Multiplier,
                    VulnerabilitySeconds = vulnerability.Value.Seconds,
                });
            }

            // then the Imperil, as the book lists it
            if (imperil.HasValue)
            {
                AttackerTerms.EnterCreatureStance(mule, CombatMode.Magic);

                kit.Modes.Add(new MuleModeTemplate
                {
                    Kind = MuleModeKind.Caster,
                    Name = "magic: " + imperil.Value.Name,
                    Mix = share * imperil.Value.Weight / total,
                    Spec = ImperilSpecOf(mule, (uint)imperil.Value.Id),
                    Cycles = new[] { cycle },
                    RecoveryMax = SummonDuelBuilder.RecoveryMax(mule),
                    MagicGateSeconds = gate,
                    NoDamage = true,
                    ImperilArmorDelta = imperil.Value.Delta,
                    ImperilSeconds = imperil.Value.Seconds,
                });
            }

            // the spec reads the mule in the magic stance again
            foreach (var spell in priced)
            {
                AttackerTerms.EnterCreatureStance(mule, CombatMode.Magic);

                kit.Modes.Add(new MuleModeTemplate
                {
                    Kind = MuleModeKind.Caster,
                    Name = "magic: " + spell.Name,
                    Mix = share * spell.Weight / total,
                    Spec = SpellSpecOf(mule, (uint)spell.Id),
                    DamageScale = SpellDamageScale(mule, (uint)spell.Id),
                    Cycles = new[] { cycle },
                    RecoveryMax = SummonDuelBuilder.RecoveryMax(mule),
                    MagicGateSeconds = gate,
                });
            }

            kit.CastShare = share;

            if (unpriced > 0)
            {
                // the unpriced casts: the cadence and gate of a bolt, no damage
                var shape = kit.Modes.Last(m => m.Kind == MuleModeKind.Caster);

                kit.Modes.Add(new MuleModeTemplate
                {
                    Kind = MuleModeKind.Caster,
                    Name = $"magic: {unpriced} spell(s) with no damage modelled",
                    Mix = kit.UnpricedShare,
                    Spec = shape.Spec,
                    Cycles = shape.Cycles,
                    RecoveryMax = shape.RecoveryMax,
                    MagicGateSeconds = gate,
                    NoDamage = true,
                });
            }
        }

        private static CombatMode StanceOf(MuleArchetype archetype) => archetype.FightsMissile() ? CombatMode.Missile : CombatMode.Melee;

        private static void AddMode(MuleKit kit, FightingMule mule, MuleModeKind kind, double share, MuleArchetype? hybrid = null)
        {
            var recovery = SummonDuelBuilder.RecoveryMax(mule);

            switch (kind)
            {
                case MuleModeKind.Melee:
                {
                    AttackerTerms.EnterCreatureStance(mule, CombatMode.Melee);

                    var cycles = SummonDuelBuilder.MeleeCycles(mule);

                    if (cycles.Count == 0)
                        throw new MuleSkipException("no melee cycle (no combat table, motion table or maneuver)");

                    cycles = UsableCycles(kit, "melee", cycles);

                    // a weaponless body that mixes damage types splits into one mode per type, as the engine draws a part for each hit
                    if (!(mule.IsDualWieldAttack && mule.GetDualWieldWeapon() != null) && mule.GetEquippedMeleeWeapon() == null)
                    {
                        var byPart = WeaponlessModes(mule, kind, share, cycles, recovery);

                        if (byPart != null)
                        {
                            kit.Modes.AddRange(byPart);
                            break;
                        }
                    }

                    // a dual wielder reads each hand's weapon (the engine's DualWieldAlternate flag names the hand)
                    var dual = mule.IsDualWieldAttack && mule.GetDualWieldWeapon() != null;
                    var saved = mule.DualWieldAlternate;
                    var hands = dual ? 2 : 1;

                    for (var hand = 0; hand < hands; hand++)
                    {
                        if (dual)
                            mule.DualWieldAlternate = hand == 0;

                        var handName = !dual ? "melee" : (hand == 0 ? "melee main-hand" : "melee off-hand");
                        var multiType = mule.GetDamageType(true, CombatType.Melee).IsMultiDamage();

                        // the engine reads a multi-type weapon's damage type from the motion the swing is playing (GetDamageType), so each
                        // swing is built with its own motion; a single-type weapon is one spec for every swing
                        var bySwing = new Dictionary<long, AttackerSpec>();

                        AttackerSpec SpecOf(DuelAttackCycle cycle)
                        {
                            var command = multiType ? cycle.Command : null;
                            var key = command.HasValue ? (long)command.Value : -1L;

                            if (!bySwing.TryGetValue(key, out var spec))
                            {
                                if (command.HasValue)
                                    mule.CurrentMotionState = new Motion(mule.CurrentMotionState.Stance, command.Value);

                                bySwing[key] = spec = CreatureAttackerSpecs.Melee(mule);
                            }

                            return spec;
                        }

                        kit.Modes.AddRange(SplitByDamageType(kind, handName, share / hands, cycles, SpecOf, recovery));
                    }

                    mule.DualWieldAlternate = saved;

                    break;
                }

                case MuleModeKind.Missile:
                {
                    AttackerTerms.EnterCreatureStance(mule, CombatMode.Missile);

                    var cycle = SummonDuelBuilder.MissileCycle(mule) ?? throw new MuleSkipException("no missile cycle (no aim motion)");

                    cycle = UsableCycles(kit, "missile", new List<DuelAttackCycle> { cycle })[0];

                    AttackerSpec spec;

                    try
                    {
                        spec = CreatureAttackerSpecs.Missile(mule);
                    }
                    catch (InvalidOperationException ex)
                    {
                        throw new MuleSkipException(ex.Message);
                    }

                    kit.Modes.Add(new MuleModeTemplate
                    {
                        Kind = kind,
                        Name = "missile",
                        Mix = share,
                        Spec = spec,
                        Cycles = new[] { cycle },
                        FixedDelay = SummonDuelBuilder.MissileFixedDelay,
                        IsMissile = true,
                    });

                    break;
                }

                default:
                {
                    if (hybrid.HasValue)
                    {
                        AddHybridCastModes(kit, mule, share, hybrid.Value);
                        break;
                    }

                    // the cast cadence is read in the stance the mule casts from, before anything else moves it
                    AttackerTerms.EnterCreatureStance(mule, CombatMode.Magic);

                    var cast = PetCastCycleOf(mule) ?? throw new MuleSkipException("no cast animation in its motion table");

                    UsableCycles(kit, "cast", new List<DuelAttackCycle> { cast.Cycle });

                    // the brain (PetCasterBrain step 4) weighs its harmful spells against the target: the Vulnerability of its primary element
                    // while the target lacks it (Preferred), then the first harmful war or void projectile in spellbook order (the best DPS of that
                    // element, the book's order). Anything else it carries is not modelled.
                    uint spellId = 0;
                    var spellName = "";
                    (DamageType Element, double Multiplier, double Seconds, string Name)? vulnerability = null;
                    var vulnerabilityId = 0;

                    foreach (var id in mule.Biota.GetKnownSpellsIds(mule.BiotaDatabaseLock))
                    {
                        var vulnFacts = vulnerability.HasValue ? null : VulnerabilityFactsOf(id);

                        if (vulnFacts.HasValue && vulnFacts.Value.Multiplier > 1.0)
                        {
                            vulnerability = vulnFacts;
                            vulnerabilityId = id;
                            continue;
                        }

                        // the first damage bolt in book order (the same test the hybrid model prices a bolt by)
                        if (spellId != 0)
                            continue;

                        var (boltName, isDamageBolt) = SpellFactsOf(id);

                        if (!isDamageBolt)
                            continue;

                        spellId = (uint)id;
                        spellName = boltName;
                    }

                    if (spellId == 0)
                        throw new MuleSkipException("no war or void projectile spell in its spellbook (only damage bolts are modelled)");

                    if (vulnerability.HasValue)
                    {
                        // Mix 0: the brain picks it, it is never drawn (and it adds no share to a damage-per-second proxy)
                        kit.Modes.Add(new MuleModeTemplate
                        {
                            Kind = kind,
                            Name = "magic: " + vulnerability.Value.Name,
                            Mix = 0.0,
                            Spec = VulnerabilitySpecOf(mule, (uint)vulnerabilityId, vulnerability.Value.Element),
                            Cycles = new[] { cast.Cycle },
                            RecoveryMax = cast.Recovery,
                            CastPostSeconds = cast.Post,
                            CastMagicDelay = cast.MagicDelay,
                            NoDamage = true,
                            VulnerabilityElement = vulnerability.Value.Element,
                            VulnerabilityMultiplier = vulnerability.Value.Multiplier,
                            VulnerabilitySeconds = vulnerability.Value.Seconds,
                        });

                        kit.CasterBrain = true;
                    }

                    kit.Modes.Add(new MuleModeTemplate
                    {
                        Kind = kind,
                        Name = "magic: " + spellName,
                        Mix = share,
                        Spec = SpellSpecOf(mule, spellId),
                        DamageScale = SpellDamageScale(mule, spellId),
                        Cycles = new[] { cast.Cycle },
                        RecoveryMax = cast.Recovery,
                        CastPostSeconds = cast.Post,
                        CastMagicDelay = cast.MagicDelay,
                    });

                    break;
                }
            }
        }
    }
}
