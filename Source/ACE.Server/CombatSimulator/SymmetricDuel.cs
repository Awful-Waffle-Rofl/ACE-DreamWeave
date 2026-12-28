using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;

namespace ACE.Server.CombatSimulator
{
    /// <summary>The totals of one set of symmetric 1v1 duels (side A against side B).</summary>
    public sealed class SymmetricDuelSummary
    {
        public int Trials;
        public int WinsA;
        public int WinsB;

        /// <summary>Trials neither side finished inside <see cref="SymmetricDuel.HardTimeLimit"/>.</summary>
        public int Draws;

        /// <summary>A's score: a win is 1, a draw 0.5. The number a round robin ranks by.</summary>
        public double ScoreA => Trials > 0 ? (WinsA + 0.5 * Draws) / Trials : 0.0;

        /// <summary>Mean seconds until A killed B, over the trials A won (NaN when it never did).</summary>
        public double MeanTimeToKillA = double.NaN;

        /// <summary>Mean seconds until B killed A, over the trials B won (NaN when it never did).</summary>
        public double MeanTimeToKillB = double.NaN;

        /// <summary>Damage A dealt over the seconds fought, all trials (a hit is capped at what the target had left).</summary>
        public double DpsA;

        /// <summary>Damage B dealt over the seconds fought, all trials.</summary>
        public double DpsB;

        /// <summary>Swings each side started with each of its modes, in mode order, over all trials (a swing is a mode drawn by Mix, or in turn).</summary>
        public long[] SwingsA = Array.Empty<long>();
        public long[] SwingsB = Array.Empty<long>();

        /// <summary>Strikes that landed (a hit roll passed) with each mode, in mode order, over all trials.</summary>
        public long[] LandedA = Array.Empty<long>();
        public long[] LandedB = Array.Empty<long>();

        /// <summary>Total random doubles drawn.</summary>
        public long RandomDraws;
    }

    /// <summary>
    /// A symmetric 1v1 duel: two <see cref="DuelCombatant"/>s that both attack and both take damage, the first to 0 health
    /// loses, and a trial neither finishes inside <see cref="HardTimeLimit"/> is a draw. It is the engine behind mule-tourney;
    /// <see cref="SummonDuel"/> stays pet-centric (one pet against monsters that only ever strike the pet), because bending it
    /// would have cost it its Multishot / ramp / lifespan model and its draw order, which the summon-duel tests pin.
    ///
    /// SAME CADENCE AS SummonDuel, side by side: a swing draws a mode (by Mix, or in turn for Alternate), draws one of the
    /// mode's cycles by weight, lands each strike at its attack frame, and the next swing opens after the animation plus the
    /// Uniform(0, RecoveryMax) recovery (a missile adds its fixed delay); a GATED cast (CastMagicDelay above 0, the caster
    /// pet's cadence) lands after the pre-cast and opens the next one at max(post-cast + recovery, magic delay) after the
    /// landing. Every strike rolls a hit and then a crit from the mode's numbers.
    ///
    /// SYMMETRIC: no side owns the first event. Two events at the same instant (every duel opens with two swings at t = 0)
    /// are ordered by trial parity: A first in even trials, B first in odd ones, so a mirrored pair scores 50 percent by
    /// construction and not by luck.
    ///
    /// MODELLED: the incoming multiplier, the leech fraction, any number of attack modes per side with their mixes, the
    /// gated cast. REFUSED rather than silently ignored (an ArgumentException): a ramp, Multishot, or a finite lifespan, which
    /// only the pet duel models. NOT MODELLED: walking into range or turning, projectile and spell flight, line of sight, mana,
    /// the within-hit damage spread (a hit deals the analytic mean, crit or not), monster combat effects, healing and buffs
    /// cast mid-fight, and any debuff but an elemental Vulnerability and an Imperil.
    ///
    /// VULNERABILITY (a caster or hybrid mule's first spell): a <see cref="DuelAttackMode.IsVulnerabilityCast"/> mode that lands makes
    /// the foe take its multiplier times the damage of that element until the spell's duration ends; the cast is a full cast cycle with no
    /// damage and its hit roll is the spell's resist roll. WHICH mode a side draws follows the live code: a pure caster
    /// (<see cref="DuelCombatant.CasterBrain"/>) takes its Vulnerability while the foe lacks it, else its damage spell (the brain's Preferred
    /// pick); any other side draws by Mix, and while the foe carries the Vulnerability the monster selector skips that entry as Redundant and
    /// hands its share to the side's other casts (the whole-book cast chance is conserved, MonsterSpellSelector), so the physical
    /// share does not move. It is Redundant exactly while it is up and wanted again the moment it expires.
    ///
    /// IMPERIL (a debuff-only hybrid mule's armor debuff): a <see cref="DuelAttackMode.IsImperilCast"/> mode that lands (the same resist roll, a
    /// full cast cycle, no damage) lowers the foe's armor level by its stat value until its duration ends; every physical strike the foe
    /// lands on this side's behalf in that window uses the mode's <see cref="DuelAttackMode.ImperiledNormalDamage"/> numbers (the damage
    /// computed against the shifted armor, MonsterDefenderProfile.WithBodyArmorShift), and a spell is unchanged (a spell reads no armor).
    /// Like the Vulnerability it is Redundant while it stands; when every cast of a side is Redundant a fighting mule casts nothing (the
    /// selector's flat pass is switched off for it, MonsterSpellSelector.TrySelect flatFallback), so the whole roll is its physical modes.
    ///
    /// DETERMINISTIC for a given (seed, inputs): one <see cref="DuelRandom"/> stream is consumed in a fixed order, so a pair run
    /// on any thread gives the same result.
    /// </summary>
    public static class SymmetricDuel
    {
        /// <summary>The longest a duel runs, in seconds.</summary>
        public const double HardTimeLimit = 600.0;

        private const int QueueCapacity = 32;

        private static readonly int[] OrderAFirst = { 0, 1 };
        private static readonly int[] OrderBFirst = { 1, 0 };

        private enum Kind : byte { Cycle, Strike }

        private const int ElementSlots = 7;

        /// <summary>The slot of an element a Vulnerability can multiply (Slash, Pierce, Bludgeon, Cold, Fire, Acid, Electric), or -1 for anything else (Nether, Health, a composite, Undef).</summary>
        internal static int ElementIndex(DamageType element)
        {
            switch (element)
            {
                case DamageType.Slash: return 0;
                case DamageType.Pierce: return 1;
                case DamageType.Bludgeon: return 2;
                case DamageType.Cold: return 3;
                case DamageType.Fire: return 4;
                case DamageType.Acid: return 5;
                case DamageType.Electric: return 6;
                default: return -1;
            }
        }

        /// <summary>One side's pending events, kept sorted by time. A swing pushes at most its strikes and one cycle, so it stays small.</summary>
        private sealed class Side
        {
            public DuelCombatant Combatant;
            public DuelAttackMode[] Modes;
            public double MixTotal;
            public double[] CycleWeightTotals;

            public double Hp;
            public int Swings;
            public double Dealt;

            /// <summary>Index of this side's Vulnerability cast mode, -1 when it has none.</summary>
            public int VulnMode = -1;

            /// <summary>The summed mix of this side's ordinary-monster casts (the magic-gated modes): what a skipped debuff hands back to the casts that remain.</summary>
            public double CastMix;

            /// <summary>The Vulnerabilities standing ON this side (taken from the foe's casts), per element index: the time each lapses and its multiplier.</summary>
            public readonly double[] VulnUntil = new double[ElementSlots];
            public readonly double[] VulnValue = new double[ElementSlots];

            /// <summary>Index of this side's Imperil cast mode, -1 when it has none.</summary>
            public int ImperilMode = -1;

            /// <summary>The Imperil standing ON this side (taken from the foe's cast): the time it lapses. The armor shift it carries is read from the foe's Imperil mode.</summary>
            public double ImperilUntil = double.NegativeInfinity;

            /// <summary>When this side's last attack began (a cast: when it landed), for the ordinary monster magic gate.</summary>
            public double PrevAttack = double.NegativeInfinity;

            public long[] SwingCounts;
            public long[] LandedCounts;

            public int Count;
            public readonly double[] Time = new double[QueueCapacity];
            public readonly Kind[] Kinds = new Kind[QueueCapacity];
            public readonly int[] ModeIndex = new int[QueueCapacity];
            public readonly double[] Recovery = new double[QueueCapacity];

            public Side(DuelCombatant c)
            {
                if (c == null)
                    throw new ArgumentNullException(nameof(c));

                if (c.Ramp != null || c.Multishot != null || !double.IsPositiveInfinity(c.LifespanSeconds))
                    throw new ArgumentException($"SymmetricDuel does not model a ramp, Multishot or a lifespan ({c.Name}); use SummonDuel for a pet.");

                if (c.Modes.Any(m => m.Cycles == null || m.Cycles.Length == 0))
                    throw new ArgumentException($"SymmetricDuel: a mode of {c.Name} has no attack cycle.");

                Combatant = c;
                Modes = c.Modes;
                MixTotal = c.Modes.Sum(m => m.Mix);

                for (var i = 0; i < c.Modes.Length; i++)
                {
                    if (!c.Modes[i].IsVulnerabilityCast)
                        continue;

                    if (ElementIndex(c.Modes[i].VulnerabilityElement) < 0)
                        throw new ArgumentException($"SymmetricDuel: the Vulnerability mode of {c.Name} names an element a Vulnerability cannot multiply ({c.Modes[i].VulnerabilityElement}).");

                    VulnMode = i;
                    break;
                }

                for (var i = 0; i < c.Modes.Length; i++)
                {
                    if (c.Modes[i].IsImperilCast)
                    {
                        ImperilMode = i;
                        break;
                    }
                }

                CastMix = c.Modes.Where(m => m.MagicGateSeconds > 0.0).Sum(m => m.Mix);

                CycleWeightTotals = c.Modes.Select(m => m.Cycles.Sum(cy => cy.Weight)).ToArray();
                SwingCounts = new long[c.Modes.Length];
                LandedCounts = new long[c.Modes.Length];
            }

            public void Push(double time, Kind kind, int mode, double recovery)
            {
                if (Count >= QueueCapacity)
                    throw new InvalidOperationException("SymmetricDuel: a swing queued more than " + QueueCapacity + " events.");

                // insertion by time, after any equal time (stable)
                var i = Count++;

                while (i > 0 && Time[i - 1] > time)
                {
                    Time[i] = Time[i - 1];
                    Kinds[i] = Kinds[i - 1];
                    ModeIndex[i] = ModeIndex[i - 1];
                    Recovery[i] = Recovery[i - 1];
                    i--;
                }

                Time[i] = time;
                Kinds[i] = kind;
                ModeIndex[i] = mode;
                Recovery[i] = recovery;
            }

            public void PopFront()
            {
                Count--;

                for (var i = 0; i < Count; i++)
                {
                    Time[i] = Time[i + 1];
                    Kinds[i] = Kinds[i + 1];
                    ModeIndex[i] = ModeIndex[i + 1];
                    Recovery[i] = Recovery[i + 1];
                }
            }
        }

        /// <summary>Runs <paramref name="trials"/> duels of <paramref name="a"/> against <paramref name="b"/> and totals them.</summary>
        public static SymmetricDuelSummary Run(DuelCombatant a, DuelCombatant b, int trials, int seed) => Run(a, b, trials, seed, 0, 0.0, 0);

        /// <summary>
        /// <see cref="Run(DuelCombatant, DuelCombatant, int, int)"/> that may stop early. The first <paramref name="probeTrials"/> trials
        /// (0 = never probe, the plain run) are PLAYED but NOT COUNTED: they only decide whether the pair is lopsided (a score within
        /// <paramref name="lopsidedBand"/> of 0 or of 1), and a pair whose estimate included the trials that picked its stopping point would lean
        /// away from 0.5 (+0.012 at a true 0.8, 40 trials, stop at 20). A lopsided pair ends at <paramref name="lopsidedTrials"/> trials in all
        /// (when that is more than the probe and fewer than <paramref name="trials"/>); any other pair plays all <paramref name="trials"/>.
        /// The counted trials are the independent ones after the probe, so the score is unbiased; <see cref="SymmetricDuelSummary.Trials"/> is the
        /// number counted (total played minus the probe). The streams are the plain run's, trial for trial.
        /// </summary>
        public static SymmetricDuelSummary Run(DuelCombatant a, DuelCombatant b, int trials, int seed, int probeTrials, double lopsidedBand, int lopsidedTrials)
        {
            var sides = new[] { new Side(a), new Side(b) };
            var rng = new DuelRandom(seed);

            // a probe that is the whole run, or longer, is no probe
            var probe = probeTrials > 0 && probeTrials < trials ? probeTrials : 0;
            var limit = trials;
            var summary = new SymmetricDuelSummary { Trials = trials };

            double killA = 0.0, killB = 0.0, fought = 0.0;

            for (var t = 0; t < limit; t++)
            {
                if (probe > 0 && t == probe)
                {
                    var probeScore = (summary.WinsA + 0.5 * summary.Draws) / probe;

                    if (lopsidedTrials > probe && lopsidedTrials < limit && (probeScore <= lopsidedBand || probeScore >= 1.0 - lopsidedBand))
                        limit = lopsidedTrials;

                    // the probe's own results leave the totals; only the trials after it are counted
                    summary.WinsA = 0;
                    summary.WinsB = 0;
                    summary.Draws = 0;
                    killA = killB = fought = 0.0;

                    foreach (var side in sides)
                    {
                        side.Dealt = 0.0;
                        Array.Clear(side.SwingCounts, 0, side.SwingCounts.Length);
                        Array.Clear(side.LandedCounts, 0, side.LandedCounts.Length);
                    }

                    if (t >= limit)
                        break;
                }

                var (winner, duration) = RunOne(sides, rng, t & 1);

                fought += duration;

                if (winner == 0)
                {
                    summary.WinsA++;
                    killA += duration;
                }
                else if (winner == 1)
                {
                    summary.WinsB++;
                    killB += duration;
                }
                else
                {
                    summary.Draws++;
                }
            }

            summary.Trials = probe > 0 ? limit - probe : limit;

            if (summary.WinsA > 0)
                summary.MeanTimeToKillA = killA / summary.WinsA;

            if (summary.WinsB > 0)
                summary.MeanTimeToKillB = killB / summary.WinsB;

            summary.DpsA = fought > 0.0 ? sides[0].Dealt / fought : 0.0;
            summary.DpsB = fought > 0.0 ? sides[1].Dealt / fought : 0.0;
            summary.SwingsA = sides[0].SwingCounts;
            summary.SwingsB = sides[1].SwingCounts;
            summary.LandedA = sides[0].LandedCounts;
            summary.LandedB = sides[1].LandedCounts;
            summary.RandomDraws = rng.Draws;

            return summary;
        }

        /// <summary>One trial. Returns the winning side (0 or 1, -1 for a draw) and the seconds it lasted. Damage dealt accumulates on the sides across trials.</summary>
        private static (int Winner, double Duration) RunOne(Side[] sides, DuelRandom rng, int firstOnTie)
        {
            foreach (var s in sides)
            {
                s.Hp = s.Combatant.MaxHealth;
                s.Swings = 0;
                s.PrevAttack = s.Combatant.MagicGateOpensAt > 0.0 && s.Modes.Length > 0 ? s.Combatant.MagicGateOpensAt - s.Modes.Max(m => m.MagicGateSeconds) : double.NegativeInfinity;
                s.Count = 0;
                Array.Clear(s.VulnUntil, 0, s.VulnUntil.Length);
                Array.Clear(s.VulnValue, 0, s.VulnValue.Length);
                s.ImperilUntil = double.NegativeInfinity;
                s.Push(0.0, Kind.Cycle, -1, 0.0);
            }

            var order = firstOnTie == 0 ? OrderAFirst : OrderBFirst;
            var now = 0.0;

            while (true)
            {
                // the side whose next event is earliest; the trial's tie order breaks an equal time
                var pick = -1;

                foreach (var i in order)
                {
                    if (sides[i].Count == 0)
                        continue;

                    if (pick < 0 || sides[i].Time[0] < sides[pick].Time[0])
                        pick = i;
                }

                if (pick < 0)
                    return (-1, now);

                var me = sides[pick];
                var foe = sides[1 - pick];

                var at = me.Time[0];

                if (at > HardTimeLimit)
                    return (-1, HardTimeLimit);

                now = at;

                var kind = me.Kinds[0];
                var modeIndex = me.ModeIndex[0];
                var recovery = me.Recovery[0];

                me.PopFront();

                if (kind == Kind.Cycle)
                {
                    var index = PickMode(me, foe, now, rng);

                    // a side with no attack mode simply never swings
                    if (index < 0)
                        continue;

                    me.SwingCounts[index]++;

                    var mode = me.Modes[index];
                    var cycle = PickCycle(mode, me.CycleWeightTotals[index], rng);

                    if (mode.IsGatedCast)
                    {
                        // the spell lands when the pre-cast ends; the next cast is scheduled at the landing, from the drawn recovery
                        var land = cycle.LeadSeconds + SummonDuel.CastPreSeconds(cycle);
                        var castRecovery = mode.RecoveryMax > 0.0 ? rng.NextDouble() * mode.RecoveryMax : 0.0;

                        me.Push(now + land, Kind.Strike, index, castRecovery);
                        continue;
                    }

                    // an ordinary monster's drawn cast waits for the magic gate (AttackReady: NextMagicAttackTime = PrevAttackTime + delay); the
                    // cast then counts as an attack from its landing, every other attack from its start (PrevAttackTime)
                    var start = now;

                    if (mode.MagicGateSeconds > 0.0)
                        start = Math.Max(now, me.PrevAttack + mode.MagicGateSeconds);

                    me.PrevAttack = mode.MagicGateSeconds > 0.0 ? start + cycle.LeadSeconds + cycle.StrikeFractions[0] * cycle.AnimSeconds : start;

                    foreach (var f in cycle.StrikeFractions)
                        me.Push(start + cycle.LeadSeconds + f * cycle.AnimSeconds, Kind.Strike, index, 0.0);

                    var rest = mode.RecoveryMax > 0.0 ? rng.NextDouble() * mode.RecoveryMax : 0.0;
                    var next = Math.Max(cycle.LeadSeconds + cycle.AnimSeconds + cycle.FixedSeconds + rest + mode.FixedDelay, 0.05);

                    me.Push(start + next, Kind.Cycle, -1, 0.0);
                    continue;
                }

                // a strike
                var strikeMode = me.Modes[modeIndex];

                if (strikeMode.IsGatedCast)
                    me.Push(now + Math.Max(strikeMode.GatedGap(1.0, 1.0, recovery), 0.05), Kind.Cycle, -1, 0.0);

                if (!rng.Chance(strikeMode.HitChance))
                    continue;

                me.LandedCounts[modeIndex]++;

                // a Vulnerability that lands deals nothing and puts the foe's resistance up for its duration
                if (strikeMode.IsVulnerabilityCast)
                {
                    var slot = ElementIndex(strikeMode.VulnerabilityElement);

                    foe.VulnUntil[slot] = now + strikeMode.VulnerabilitySeconds;
                    foe.VulnValue[slot] = strikeMode.VulnerabilityMultiplier;

                    continue;
                }

                // an Imperil that lands deals nothing and takes armor off the foe for its duration (read by this side's physical strikes)
                if (strikeMode.IsImperilCast)
                {
                    foe.ImperilUntil = now + strikeMode.ImperilSeconds;

                    continue;
                }

                var imperiled = me.ImperilMode >= 0 && now < foe.ImperilUntil && strikeMode.HasImperiledDamage;
                var crit = rng.Chance(strikeMode.CritChance);
                var strikeDamage = imperiled
                    ? (crit ? strikeMode.ImperiledCritDamage : strikeMode.ImperiledNormalDamage)
                    : (crit ? strikeMode.CritDamage : strikeMode.NormalDamage);

                var raw = strikeDamage * foe.Combatant.IncomingMultiplier * VulnerabilityOn(foe, strikeMode.DamageElement, now);
                var applied = Math.Min(raw, Math.Max(0.0, foe.Hp));

                foe.Hp -= raw;
                me.Dealt += applied;

                if (me.Combatant.LeechFraction > 0.0 && me.Hp > 0.0)
                    me.Hp = Math.Min(me.Combatant.MaxHealth, me.Hp + applied * me.Combatant.LeechFraction);

                if (foe.Hp <= 0.0)
                    return (pick, now);
            }
        }

        /// <summary>The multiplier the Vulnerability standing on <paramref name="target"/> puts on damage of <paramref name="element"/> at <paramref name="now"/> (1.0 when none, or for an element no Vulnerability multiplies).</summary>
        private static double VulnerabilityOn(Side target, DamageType element, double now)
        {
            var slot = ElementIndex(element);

            return slot >= 0 && now < target.VulnUntil[slot] ? target.VulnValue[slot] : 1.0;
        }

        private static int PickMode(Side s, Side foe, double now, DuelRandom rng)
        {
            var modes = s.Modes;

            if (modes.Length == 0)
                return -1;

            if (s.Combatant.Alternate)
                return s.Swings++ % modes.Length;

            // the caster brain: its Vulnerability while the foe lacks it (Preferred), otherwise the first other mode (the damage spell the
            // book lists first). No random draw: the brain's pick is a decision, not a roll.
            if (s.Combatant.CasterBrain && s.VulnMode >= 0)
            {
                s.Swings++;

                if (VulnerabilityOn(foe, modes[s.VulnMode].VulnerabilityElement, now) <= 1.0)
                    return s.VulnMode;

                for (var i = 0; i < modes.Length; i++)
                {
                    if (i != s.VulnMode)
                        return i;
                }

                return s.VulnMode;
            }

            if (s.MixTotal <= 0.0)
                return -1;

            s.Swings++;

            if (modes.Length == 1)
                return 0;

            // the monster selector skips a debuff the foe already carries and hands its share to the other casts (MonsterSpellSelector.TrySelect);
            // when EVERY cast of the book is up it has no survivor, and for a mule that means no cast: the whole roll is the physical modes
            var vulnUp = s.VulnMode >= 0 && VulnerabilityOn(foe, modes[s.VulnMode].VulnerabilityElement, now) > 1.0;
            var imperilUp = s.ImperilMode >= 0 && now < foe.ImperilUntil;
            var skippedMix = (vulnUp ? modes[s.VulnMode].Mix : 0.0) + (imperilUp ? modes[s.ImperilMode].Mix : 0.0);
            var rescale = 1.0;
            var skip = vulnUp || imperilUp;
            var allUp = false;

            if (skip)
            {
                var survivors = s.CastMix - skippedMix;

                if (survivors > 1e-12 && s.CastMix > 0.0)
                    rescale = s.CastMix / survivors;
                else
                    allUp = true;
            }

            // every cast of the book is up: a fighting mule never takes the selector's flat pass (Monster_Magic.TryRollSpell passes
            // flatFallback false), so the roll casts nothing and the attack is physical; the debuffs' mix leaves the roll
            var roll = rng.NextDouble() * (allUp ? s.MixTotal - skippedMix : s.MixTotal);
            var last = modes.Length - 1;

            for (var i = 0; i < modes.Length; i++)
            {
                var mix = modes[i].Mix;

                if (skip)
                {
                    if ((i == s.VulnMode && vulnUp) || (i == s.ImperilMode && imperilUp))
                        mix = 0.0;
                    else if (modes[i].MagicGateSeconds > 0.0)
                        mix *= rescale;
                }

                if (mix > 0.0)
                    last = i;

                roll -= mix;

                if (roll < 0.0)
                    return i;
            }

            return skip ? last : modes.Length - 1;
        }

        private static DuelAttackCycle PickCycle(DuelAttackMode mode, double weightTotal, DuelRandom rng)
        {
            if (mode.Cycles.Length == 1)
                return mode.Cycles[0];

            var roll = rng.NextDouble() * weightTotal;

            foreach (var c in mode.Cycles)
            {
                roll -= c.Weight;

                if (roll < 0.0)
                    return c;
            }

            return mode.Cycles[mode.Cycles.Length - 1];
        }
    }
}
