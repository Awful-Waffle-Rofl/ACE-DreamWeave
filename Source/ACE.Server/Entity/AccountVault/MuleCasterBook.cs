using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Database;
using ACE.DatLoader;
using ACE.Entity.Enum;
using ACE.Server.Factories.Tables;
using ACE.Server.ThreadDungeons;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// How a caster or hybrid fighting mule orders its spellbook and which Vulnerability it carries (owner ruling 2026-12-19: "cast the
    /// Vulnerability for the element it will attack with, then chain damage spells of that element").
    ///
    /// THE PRIMARY ELEMENT is the element of the damage spell with the highest expected damage per second at the book's tier
    /// (<see cref="ExpectedDps"/>: the spell's mean damage times its projectile count, over the cast cycle); a tie goes to the element with
    /// the most damage spells, then to the lower DamageType value, so the choice is deterministic. THE VULNERABILITY is the "X Vulnerability
    /// Other" spell of that element at the book's tier (Fire, Acid, Cold, Lightning, Blade, Piercing and Bludgeon have a retail ladder; Nether
    /// and Health do not, so a Void or Harm primary mule carries none). THE ORDER is the Vulnerability first, then the primary element's
    /// damage spells by descending expected DPS, then every other damage spell the same way, then whatever else the book holds: dictionary
    /// insertion order is the order both the caster brain (ties go to book order) and the monster roll walk.
    ///
    /// A HYBRID's cast RATE does not change. The Vulnerability is one more entry in a book whose whole-book chance of casting anything is
    /// the donor's (MuleFormCombat.CastChance): the damage entries are scaled down together (a uniform hazard scale, the same kind the
    /// conditional selector uses) so that 1 - (1 - vulnerability)(1 - damage entries) stays what the donor's damage spells alone gave. The
    /// conditional selector keeps that total whichever entry is Redundant, so while the Vulnerability is up the damaging cast chance is the
    /// donor's exactly, and while it is wanted it takes at most half of the casts, never a physical attack.
    ///
    /// Pure over its seams (<see cref="DamageFactsOf"/>, <see cref="MuleFormCombat.TierOfSpell"/>): every outcome is testable with no dat.
    /// </summary>
    internal static class MuleCasterBook
    {
        /// <summary>What the ordering needs to know of a damage spell: its element, the mean damage of one projectile and how many it launches.</summary>
        internal readonly struct DamageFacts
        {
            public DamageFacts(DamageType element, double meanDamage, int projectiles)
            {
                Element = element;
                MeanDamage = meanDamage;
                Projectiles = Math.Max(1, projectiles);
            }

            public DamageType Element { get; }
            public double MeanDamage { get; }
            public int Projectiles { get; }
        }

        /// <summary>
        /// The facts of a spell id, or null when it is no damage spell this ordering can price (not found, not harmful, no projectile). Live: the
        /// portal dat and the world database's spell row. Tests replace it.
        /// </summary>
        internal static Func<int, DamageFacts?> DamageFactsOf = LiveDamageFacts;

        /// <summary>The seconds one cast takes, for the DPS divisor. The same for every spell one mule casts (the cast cycle reads its motion table, not the spell), so it never reorders a book.</summary>
        internal static double CastCycleSeconds = 1.0;

        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        private static long factsUnavailable;

        /// <summary>How many spell facts the live reader could not read for want of the world database or the portal dat (an offline tool that stamps mules).</summary>
        internal static long FactsUnavailable => System.Threading.Interlocked.Read(ref factsUnavailable);

        /// <summary>Counts one spell read that found no world database or portal dat, and warns once (see <see cref="FactsUnavailable"/>).</summary>
        internal static void NoteFactsUnavailable()
        {
            if (System.Threading.Interlocked.Increment(ref factsUnavailable) == 1)
                log.Warn("[MULE BOOK] spell facts are unavailable (no world database or no portal dat): caster and hybrid mule books keep their donor order with no Vulnerability until they are");
        }

        internal static void ResetFactsUnavailable() => System.Threading.Interlocked.Exchange(ref factsUnavailable, 0);

        internal static void ResetSeams()
        {
            DamageFactsOf = LiveDamageFacts;
            CastCycleSeconds = 1.0;
        }

        /// <summary>The most of a hybrid's casts the Vulnerability may take: half of the whole-book cast chance, so the damage spells keep the rest.</summary>
        internal const double MaxVulnerabilityShare = 0.5;

        private static DamageFacts? LiveDamageFacts(int spellId)
        {
            // a process with no live databases (a unit test that never replaced the seam) has no spell rows to read, and reading one would
            // try to connect: DatabaseManager.Shard is set only once DatabaseManager.Initialize ran, which is what a server and the tourney do
            if (DatabaseManager.Shard == null || DatManager.PortalDat?.SpellTable?.Spells == null)
            {
                // not "no damage spell": the facts could not be read at all, so a book arranged from this has no Vulnerability and no DPS order.
                // Never silent: counted (the tourney refuses to write a report over a nonzero count) and warned once
                NoteFactsUnavailable();

                return null;
            }

            var spell = new Spell((uint)spellId);

            if (spell.NotFound || !spell.IsHarmful || !spell.IsProjectile)
                return null;

            // Life included on purpose: the ORDER prices a life projectile (Drain, Harm) by its damage, while the tourney kit's SpellFactsOf prices only war and void
            // bolts (a life projectile takes a different damage formula in the sim); an order that is wider than the kit can price is harmless, the reverse is not
            if (spell.School != MagicSchool.WarMagic && spell.School != MagicSchool.VoidMagic && spell.School != MagicSchool.LifeMagic)
                return null;

            return new DamageFacts(SingleElement(spell.DamageType), (spell.MinDamage + spell.MaxDamage) / 2.0, spell.NumProjectiles);
        }

        /// <summary>The first single flag of a damage type, in the enum's order (a spell carries one; this keeps a composite from hiding in a lookup).</summary>
        internal static DamageType SingleElement(DamageType type)
        {
            foreach (DamageType flag in Enum.GetValues(typeof(DamageType)))
            {
                if (flag != DamageType.Undef && (type & flag) == flag && !flag.IsMultiDamage())
                    return flag;
            }

            return type;
        }

        // ---- the vulnerability ladders ---------------------------------------------------------------------------------------

        /// <summary>The "X Vulnerability Other" ladder of an element, tiers I to VIII, or null when the retail ladder has none (Nether, Health, Undef).</summary>
        internal static IReadOnlyList<SpellId> VulnerabilityLadder(DamageType element)
        {
            switch (element)
            {
                case DamageType.Fire: return SpellLevelProgression.FireVulnerabilityOther;
                case DamageType.Acid: return SpellLevelProgression.AcidVulnerabilityOther;
                case DamageType.Cold: return SpellLevelProgression.ColdVulnerabilityOther;
                case DamageType.Electric: return SpellLevelProgression.LightningVulnerabilityOther;
                case DamageType.Slash: return SpellLevelProgression.BladeVulnerabilityOther;
                case DamageType.Pierce: return SpellLevelProgression.PiercingVulnerabilityOther;
                case DamageType.Bludgeon: return SpellLevelProgression.BludgeonVulnerabilityOther;
                default: return null;
            }
        }

        /// <summary>The elements that have a Vulnerability ladder, in a fixed order.</summary>
        internal static readonly DamageType[] VulnerableElements =
        {
            DamageType.Slash, DamageType.Pierce, DamageType.Bludgeon, DamageType.Cold, DamageType.Fire, DamageType.Acid, DamageType.Electric,
        };

        /// <summary>The Vulnerability Other spell of <paramref name="element"/> at <paramref name="tier"/> (1 to 8, clamped), or null when the element has no ladder.</summary>
        internal static int? VulnerabilityAt(DamageType element, int tier)
        {
            var ladder = VulnerabilityLadder(element);

            if (ladder == null || ladder.Count == 0)
                return null;

            return (int)ladder[Math.Clamp(tier, 1, ladder.Count) - 1];
        }

        /// <summary>True when <paramref name="spellId"/> is one rung of an elemental Vulnerability Other ladder; <paramref name="element"/> is that ladder's element.</summary>
        internal static bool IsVulnerability(int spellId, out DamageType element)
        {
            foreach (var candidate in VulnerableElements)
            {
                if (VulnerabilityLadder(candidate).Contains((SpellId)spellId))
                {
                    element = candidate;
                    return true;
                }
            }

            element = DamageType.Undef;
            return false;
        }

        // ---- expected damage per second ----------------------------------------------------------------------------------------

        /// <summary>One cast's expected damage over the cast cycle: the mean damage of a projectile times the projectiles it launches, per second.</summary>
        internal static double ExpectedDps(DamageFacts facts, double cycleSeconds) => facts.MeanDamage * facts.Projectiles / Math.Max(cycleSeconds, 1e-6);

        /// <summary>
        /// The primary element of a set of priced damage spells: the element of the spell with the highest expected DPS; a tie (within one
        /// part in a billion) goes to the element with the most spells in the set, then to the lower DamageType value. Undef when the set is empty.
        /// </summary>
        internal static DamageType PrimaryElement(IReadOnlyList<(int Id, DamageFacts Facts)> spells, double cycleSeconds)
        {
            if (spells == null || spells.Count == 0)
                return DamageType.Undef;

            var best = spells.Max(s => ExpectedDps(s.Facts, cycleSeconds));
            var floor = best * (1.0 - 1e-9);

            return spells
                .Where(s => ExpectedDps(s.Facts, cycleSeconds) >= floor)
                .Select(s => s.Facts.Element)
                .Distinct()
                .OrderByDescending(e => spells.Count(s => s.Facts.Element == e))
                .ThenBy(e => (int)e)
                .First();
        }

        // ---- the book ------------------------------------------------------------------------------------------------------------

        /// <summary>The elemental Vulnerability Other entries of a donor's book, in the book's own order (a caster mule never copies them as damage; this is what the Vulnerability reuses).</summary>
        internal static List<KeyValuePair<int, float>> DonorVulnerabilities(IDictionary<int, float> donorBook)
        {
            var result = new List<KeyValuePair<int, float>>();

            if (donorBook == null)
                return result;

            foreach (var entry in donorBook)
            {
                if (IsVulnerability(entry.Key, out _))
                    result.Add(entry);
            }

            return result;
        }

        /// <summary>
        /// The element the one Vulnerability of a book is of (owner ruling 2026-12-20: a hybrid carries the Vulnerability of the element it
        /// STRIKES with, "match their physical element"; a pure Caster keeps the one of its primary spell element).
        /// A pure Caster: <paramref name="primary"/>. A hybrid given its <paramref name="physicalElement"/>: that element when it has a ladder
        /// (<see cref="VulnerabilityLadder"/>), else <paramref name="primary"/> (Nether, Health and a composite have none). A hybrid NOT given one
        /// (a restamp, which no longer knows the weapon): the element of the first Vulnerability the book already holds, which an earlier
        /// arrange chose, else <paramref name="primary"/>.
        /// </summary>
        internal static DamageType ChooseVulnerabilityElement(bool hybrid, DamageType primary, DamageType? physicalElement, IEnumerable<DamageType> standing)
        {
            if (!hybrid)
                return primary;

            if (physicalElement.HasValue)
                return VulnerabilityLadder(physicalElement.Value) != null ? physicalElement.Value : primary;

            foreach (var element in standing ?? Enumerable.Empty<DamageType>())
            {
                if (VulnerabilityLadder(element) != null)
                    return element;
            }

            return primary;
        }

        /// <summary>
        /// Rebuilds <paramref name="book"/> in place: exactly one Vulnerability (or none), then the damage spells in DPS order. See the class
        /// summary for the rules. <paramref name="tier"/> is the book's spell tier (1 to 8) the Vulnerability is stamped to; 0 leaves it to the
        /// tier of the primary element's own spells (a donor's authored book, before any level). <paramref name="hybrid"/> keeps the whole-book
        /// chance of casting anything fixed; a pure Caster's numbers are only weights, so its Vulnerability weighs 1.0 and nothing is scaled.
        /// <paramref name="physicalElement"/> is the element a hybrid strikes with, see <see cref="ChooseVulnerabilityElement"/> (null on a restamp).
        /// <paramref name="fixTotalToDamage"/> is for a book that still carries a donor's own Vulnerabilities next to its damage spells: the
        /// chance to hold is then the DAMAGE entries' alone (the donor's CastChance), not the whole book's. Idempotent: running it again on its
        /// own result changes nothing. Returns true when the book holds a Vulnerability afterwards.
        /// </summary>
        internal static bool Arrange(IDictionary<int, float> book, int tier, bool hybrid, bool fixTotalToDamage = false, DamageType? physicalElement = null)
        {
            if (book == null || book.Count == 0)
                return false;

            var vulns = new List<KeyValuePair<int, float>>();
            var damage = new List<(int Id, float Raw, DamageFacts Facts)>();
            var others = new List<KeyValuePair<int, float>>();

            foreach (var entry in book)
            {
                if (IsVulnerability(entry.Key, out _))
                {
                    vulns.Add(entry);
                    continue;
                }

                var facts = DamageFactsOf(entry.Key);

                if (facts.HasValue)
                    damage.Add((entry.Key, entry.Value, facts.Value));
                else
                    others.Add(entry);
            }

            // nothing to chain: leave the book exactly as it came (a book of unpriced spells keeps its own order)
            if (damage.Count == 0)
                return vulns.Count > 0;

            var priced = damage.Select(d => (d.Id, d.Facts)).ToList();
            var primary = PrimaryElement(priced, CastCycleSeconds);

            // the tier the Vulnerability is stamped to: the book's, else the highest tier among the primary element's own spells
            var vulnTier = tier;

            if (vulnTier <= 0)
                vulnTier = damage.Where(d => d.Facts.Element == primary).Select(d => MuleFormCombat.TierOfSpell(d.Id)).DefaultIfEmpty(0).Max();

            // the element the Vulnerability is of: a pure Caster's primary, a hybrid's PHYSICAL element (owner ruling 2026-12-20)
            var vulnElement = ChooseVulnerabilityElement(hybrid, primary, physicalElement, vulns.Select(v => IsVulnerability(v.Key, out var e) ? e : DamageType.Undef));

            var vulnId = VulnerabilityAt(vulnElement, vulnTier > 0 ? vulnTier : TierableTop);

            // the chance to hold: the whole book's, or the damage entries' alone (a donor's own Vulnerabilities do not count)
            var holdEntries = fixTotalToDamage
                ? damage.Select(d => d.Raw).Concat(others.Select(o => o.Value)).ToList()
                : book.Values.ToList();
            var total = Total(holdEntries);

            // a Vulnerability of the chosen element already in the book keeps its chance (the donor's own, or the one an earlier arrange gave it)
            var existing = vulnId.HasValue ? vulns.Where(v => IsVulnerability(v.Key, out var e) && e == vulnElement).Select(v => (float?)v.Value).FirstOrDefault() : null;

            var vulnRaw = 0.0f;

            if (vulnId.HasValue)
            {
                if (!hybrid)
                {
                    vulnRaw = 1.0f;
                }
                else
                {
                    var chance = existing.HasValue ? MuleSpellBook.ChanceOf(existing.Value) : damage.Max(d => MuleSpellBook.ChanceOf(d.Raw));

                    // never more than half of the whole-book chance: the damage spells keep the rest
                    var cap = total * MaxVulnerabilityShare;

                    if (existing.HasValue && chance <= cap)
                        vulnRaw = existing.Value;
                    else
                        vulnRaw = Math.Min(chance, cap) > 0.0 ? MuleSpellBook.RawOf(Math.Min(chance, cap)) : 0.0f;
                }
            }

            // a hybrid whose book has no chance to spare carries no Vulnerability: an entry that never rolls is only noise
            if (hybrid && vulnRaw <= 0.0f)
                vulnId = null;

            var damageRaw = damage.Select(d => d.Raw).ToList();
            var otherRaw = others.Select(o => o.Value).ToList();

            if (hybrid)
            {
                var scale = HazardScale(damageRaw.Concat(otherRaw).ToList(), MuleSpellBook.ChanceOf(vulnRaw), total);

                if (scale.HasValue)
                {
                    for (var i = 0; i < damageRaw.Count; i++)
                        damageRaw[i] = Scaled(damageRaw[i], scale.Value);

                    for (var i = 0; i < otherRaw.Count; i++)
                        otherRaw[i] = Scaled(otherRaw[i], scale.Value);
                }
            }

            // the order: the Vulnerability, the primary element by DPS, every other damage spell by DPS, then the rest
            var ranked = damage
                .Select((d, i) => (Entry: d, Raw: damageRaw[i], Index: i, Dps: ExpectedDps(d.Facts, CastCycleSeconds)))
                .OrderBy(x => x.Entry.Facts.Element == primary ? 0 : 1)
                .ThenByDescending(x => x.Dps)
                .ThenBy(x => x.Index)
                .ToList();

            book.Clear();

            if (vulnId.HasValue)
                book[vulnId.Value] = vulnRaw;

            foreach (var x in ranked)
                book[x.Entry.Id] = x.Raw;

            for (var i = 0; i < others.Count; i++)
                book[others[i].Key] = otherRaw[i];

            return vulnId.HasValue;
        }

        // ---- the debuff-only hybrid ---------------------------------------------------------------------------------------------

        /// <summary>The "Imperil Other" ladder, tiers I to VIII.</summary>
        internal static IReadOnlyList<SpellId> ImperilLadder => SpellLevelProgression.ImperilOther;

        /// <summary>The Imperil Other spell at <paramref name="tier"/> (1 to 8, clamped).</summary>
        internal static int ImperilAt(int tier) => (int)ImperilLadder[Math.Clamp(tier, 1, ImperilLadder.Count) - 1];

        /// <summary>True when <paramref name="spellId"/> is one rung of the Imperil Other ladder.</summary>
        internal static bool IsImperil(int spellId) => ImperilLadder.Contains((SpellId)spellId);

        /// <summary>
        /// What a donor that swings and casts only debuffs brings into the book of its hybrid mule (owner ruling 2026-12-20: "the hybrid casters
        /// ... cast imperil/vulnerability for their given attack element"). <see cref="VulnerabilityChance"/> is the cast chance of the one
        /// Vulnerability Other of the mule's PHYSICAL element (0 when none: the donor carried no Vulnerability, or the element has no ladder);
        /// <see cref="ImperilChance"/> that of the one Imperil Other (0 when the donor carried no Imperil-class spell). The two are the donor's own
        /// chances, each the union (1 - the product of the misses) over the donor's debuffs of that class, so the donor's Vulnerability of another
        /// element still gives the matching one its chance. When one entry is missing the other takes the donor's WHOLE debuff chance
        /// (<see cref="Total"/>), so the physical share of its attacks stays the wild creature's. Tiers are the highest the donor carried
        /// (the level stamp moves them to the curve's tier).
        /// </summary>
        internal readonly struct DebuffPlan
        {
            public DebuffPlan(double vulnerabilityChance, double imperilChance, int vulnerabilityTier, int imperilTier)
            {
                VulnerabilityChance = vulnerabilityChance;
                ImperilChance = imperilChance;
                VulnerabilityTier = vulnerabilityTier;
                ImperilTier = imperilTier;
            }

            public double VulnerabilityChance { get; }
            public double ImperilChance { get; }
            public int VulnerabilityTier { get; }
            public int ImperilTier { get; }

            public bool HasVulnerability => VulnerabilityChance > 0.0;
            public bool HasImperil => ImperilChance > 0.0;

            /// <summary>True when the mule would cast at least one debuff.</summary>
            public bool Any => HasVulnerability || HasImperil;

            /// <summary>The chance one attack decision of the mule is a debuff cast: 1 - (1 - vulnerability)(1 - imperil).</summary>
            public double Total => 1.0 - (1.0 - VulnerabilityChance) * (1.0 - ImperilChance);

            public static DebuffPlan None => new DebuffPlan(0.0, 0.0, 0, 0);
        }

        /// <summary>
        /// The debuffs of a donor's book by class: the elemental Vulnerabilities and the Imperil-class spells, by the MonsterSpellShape
        /// predicates (<see cref="MuleFormCombat.DebuffShapeOf"/>), with the donor's own chance of each, in book order.
        /// </summary>
        internal static (List<(int Id, double Chance)> Vulnerabilities, List<(int Id, double Chance)> Imperils) DonorDebuffs(IDictionary<int, float> donorBook)
        {
            var vulnerabilities = new List<(int, double)>();
            var imperils = new List<(int, double)>();

            if (donorBook == null)
                return (vulnerabilities, imperils);

            foreach (var entry in donorBook)
            {
                var shape = MuleFormCombat.DebuffShapeOf(entry.Key);

                if (!shape.HasValue)
                    continue;

                if (shape.Value.IsVulnerability)
                    vulnerabilities.Add((entry.Key, MuleSpellBook.ChanceOf(entry.Value)));
                else if (shape.Value.IsBodyArmorDebuff)
                    imperils.Add((entry.Key, MuleSpellBook.ChanceOf(entry.Value)));
            }

            return (vulnerabilities, imperils);
        }

        private static double Union(IEnumerable<(int Id, double Chance)> entries) => 1.0 - entries.Aggregate(1.0, (miss, e) => miss * (1.0 - e.Chance));

        private static int HighestTier(IEnumerable<(int Id, double Chance)> entries) => entries.Select(e => MuleFormCombat.TierOfSpell(e.Id)).DefaultIfEmpty(0).Max();

        /// <summary>The plan for a donor whose physical attack is of <paramref name="physicalElement"/> (see <see cref="DebuffPlan"/>).</summary>
        internal static DebuffPlan PlanDebuffs(IDictionary<int, float> donorBook, DamageType physicalElement)
        {
            var (vulnerabilities, imperils) = DonorDebuffs(donorBook);

            var hasLadder = VulnerabilityLadder(physicalElement) != null;
            var vulnerabilityEntry = vulnerabilities.Count > 0 && hasLadder;
            var imperilEntry = imperils.Count > 0;

            if (!vulnerabilityEntry && !imperilEntry)
                return DebuffPlan.None;

            var vulnerabilityChance = Union(vulnerabilities);
            var imperilChance = Union(imperils);
            var total = Union(vulnerabilities.Concat(imperils));

            // an entry the mule cannot cast (no ladder for its element) hands its chance to the one it can
            if (!vulnerabilityEntry)
                imperilChance = total;
            else if (!imperilEntry)
                vulnerabilityChance = total;

            return new DebuffPlan(vulnerabilityEntry ? vulnerabilityChance : 0.0, imperilEntry ? imperilChance : 0.0,
                vulnerabilityEntry ? HighestTier(vulnerabilities) : 0, imperilEntry ? HighestTier(imperils) : 0);
        }

        /// <summary>
        /// The spellbook of a debuff-only hybrid: the Vulnerability Other of its physical element first, then Imperil Other, each at the donor's
        /// own chance (<see cref="PlanDebuffs"/>). Empty when the plan casts nothing.
        /// </summary>
        internal static IDictionary<int, float> BuildDebuffBook(IDictionary<int, float> donorBook, DamageType physicalElement)
        {
            var book = new Dictionary<int, float>();
            var plan = PlanDebuffs(donorBook, physicalElement);

            if (plan.HasVulnerability)
            {
                var id = VulnerabilityAt(physicalElement, plan.VulnerabilityTier > 0 ? plan.VulnerabilityTier : TierableTop);

                if (id.HasValue)
                    book[id.Value] = MuleSpellBook.RawOf(plan.VulnerabilityChance);
            }

            if (plan.HasImperil)
                book[ImperilAt(plan.ImperilTier > 0 ? plan.ImperilTier : TierableTop)] = MuleSpellBook.RawOf(plan.ImperilChance);

            return book;
        }

        private const int TierableTop = DungeonSpellTier.TierableFamilyLength;

        /// <summary>The chance of at least one cast over entries rolled one after the other: 1 minus the product of (1 minus each chance).</summary>
        internal static double Total(IEnumerable<float> raws)
        {
            var miss = 1.0;

            foreach (var raw in raws)
                miss *= 1.0 - MuleSpellBook.ChanceOf(raw);

            return 1.0 - miss;
        }

        /// <summary>
        /// The exponent k that makes the book's whole chance equal <paramref name="total"/> once a Vulnerability of chance
        /// <paramref name="vulnChance"/> joins entries whose miss chances (1 - p) are each raised to k: (1 - vuln) * prod (1 - p)^k = 1 - total.
        /// Null when no scaling is needed (it already holds, to float precision) or none can carry the chance (no live entry, or a certain one).
        /// </summary>
        internal static double? HazardScale(IReadOnlyList<float> raws, double vulnChance, double total)
        {
            if (total <= 0.0 || total >= 1.0 || vulnChance >= 1.0)
                return null;

            var logMiss = 0.0;

            foreach (var raw in raws)
            {
                var p = MuleSpellBook.ChanceOf(raw);

                if (p >= 1.0)
                    return null;

                logMiss += Math.Log(1.0 - p);
            }

            if (logMiss >= 0.0)
                return null;

            var k = Math.Log((1.0 - total) / (1.0 - vulnChance)) / logMiss;

            // already there, to the float rounding the book stores
            return Math.Abs(k - 1.0) < 1e-4 ? (double?)null : k;
        }

        private static float Scaled(float raw, double k)
        {
            var p = MuleSpellBook.ChanceOf(raw);

            if (p <= 0.0 || p >= 1.0)
                return raw;

            return MuleSpellBook.RawOf(1.0 - Math.Pow(1.0 - p, k));
        }
    }
}
