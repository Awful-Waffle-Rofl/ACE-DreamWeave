using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Database;
using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Which archetype a mule form fights as, and what it brings to the fight (Fighting Mules,
    /// Docs/MuleVendor/2026-12-17-fighting-mules-design.md rules 14 to 17). The DONOR creature decides: the look, the archetype and the
    /// spell list. Every number comes from the level curve (MuleLevelCurve), never from the donor.
    ///
    /// PRECEDENCE when a donor qualifies for more than one (owner ruling): MissileCaster (offensive spells it casts at least
    /// <see cref="MinimumCastChance"/> of the time AND a launcher) over MeleeCaster (the same spells AND a physical melee attack) over
    /// Caster (it has offensive spells) over Missile (it wields
    /// a launcher) over Melee (its motion table can play a combat stance). The two hybrids keep a donor that both casts and attacks
    /// physically the way it does in the wild, instead of reducing it to a pure caster; a donor flagged AiCastOnly never attacks
    /// physically in the wild, so it stays a pure Caster. A donor with none of those is still a Melee fighter (rule 14): its body cannot
    /// swing from a combat stance, so it strikes with a motion picked from its own motion table (<see cref="MuleImprovisedAttack"/>).
    /// Classify never answers null now; the null "cannot fight" plumbing (FightingMule.CanFight and its callers) is kept, unreachable
    /// from here. Its body is never swapped.
    ///
    /// Pure over its inputs apart from three seams (<see cref="WeenieOf"/>, <see cref="IsOffensiveSpell"/> and the live wrappers), so
    /// every outcome is testable with fake tables and no dat files.
    /// </summary>
    internal static class MuleFormCombat
    {
        /// <summary>What a form carries into the fight beyond its archetype: the launcher and ammo rows (Missile), the spells (Caster) and the donor's weapon (Melee).</summary>
        internal sealed class Loadout
        {
            public static readonly Loadout None = new Loadout(null, null, Array.Empty<int>());

            public Loadout(uint? launcher, uint? ammo, IReadOnlyCollection<int> spells, uint? meleeWeapon = null)
            {
                Launcher = launcher;
                Ammo = ammo;
                Spells = spells ?? Array.Empty<int>();
                MeleeWeapon = meleeWeapon;
            }

            /// <summary>The wcid of the donor's melee weapon a Melee form wields (look and damage type only, never its power), or null.</summary>
            public uint? MeleeWeapon { get; }

            /// <summary>The wcid of the launcher (or, for a thrown weapon, of the thrown weapon itself), or null.</summary>
            public uint? Launcher { get; }

            /// <summary>The wcid of the ammunition, or null (a thrown weapon has none: it is its own ammunition).</summary>
            public uint? Ammo { get; }

            /// <summary>The offensive spells a Caster casts, as the donor authors them (the level band re-tiers them at spawn).</summary>
            public IReadOnlyCollection<int> Spells { get; }
        }

        // ---- the launcher table ---------------------------------------------------------------------------------------------

        // One fixed launcher and ammo per launcher type. The mule's damage comes from the curve (FightingMule.ApplyLevel rescales the
        // ammo), so the choice is about the model and the animation only. Retail wcids, verified against ace_world:
        //   306 Longbow (DefaultCombatStyle Bow 0x10)      + 300 Arrow
        //   312 Light Crossbow (Crossbow 0x20)             + 305 Quarrel (class bolt)
        //   12463 Atlatl (Atlatl 0x400)                    + 12464 Atlatl Dart
        //   316 Throwing Dart (WeenieType Missile, ThrownWeapon 0x80), which is its own ammunition
        internal const uint BowWcid = 306;
        internal const uint ArrowWcid = 300;
        internal const uint CrossbowWcid = 312;
        internal const uint QuarrelWcid = 305;
        internal const uint AtlatlWcid = 12463;
        internal const uint AtlatlDartWcid = 12464;
        internal const uint ThrownWcid = 316;

        // ---- seams ------------------------------------------------------------------------------------------------------------

        /// <summary>A weenie by wcid: the world database's cached weenie. Tests replace it.</summary>
        internal static Func<uint, Weenie> WeenieOf = wcid => DatabaseManager.World.GetCachedWeenie(wcid);

        /// <summary>True when a spell id is an offensive (damaging) spell. Live: the portal dat's spell table. Tests replace it.</summary>
        internal static Func<int, bool> IsOffensiveSpell = LiveIsOffensive;

        /// <summary>
        /// The tier of a spell on its family ladder (1 to 8), or 0 when it has no ladder (DungeonSpellTier.TierOf). A caster mule keeps only
        /// spells that have one, because the level curve can only scale a laddered spell. Tests replace it.
        /// </summary>
        internal static Func<int, int> TierOfSpell = DungeonSpellTier.TierOf;

        /// <summary>
        /// The <see cref="MonsterSpellShape"/> of a spell id when it is a harmful spell, or null when it is beneficial or cannot be read. A
        /// debuff-only hybrid is found by it (an elemental Vulnerability, or an Imperil-class body-armor debuff: the same predicates the
        /// monster spell selector classifies by). Live: the portal dat and the world database's spell row, through MonsterSpellShapeCache.
        /// Tests replace it.
        /// </summary>
        internal static Func<int, MonsterSpellShape?> DebuffShapeOf = LiveDebuffShape;

        internal static void ResetSeams()
        {
            WeenieOf = wcid => DatabaseManager.World.GetCachedWeenie(wcid);
            IsOffensiveSpell = LiveIsOffensive;
            WorldSpellOf = LiveWorldSpell;
            TierOfSpell = DungeonSpellTier.TierOf;
            DebuffShapeOf = LiveDebuffShape;
            AttackHookPartsOf = LiveAttackHookParts;
            BodySwingsOf = BodySwingsLive;
        }

        // ---- classification ---------------------------------------------------------------------------------------------------

        /// <summary>
        /// The archetype of the form <paramref name="donor"/> (never null now: a form with no attack of its own is a Melee fighter).
        ///   Caster: offensive spells in the spellbook (a spell-based ranged attack is a caster).
        ///   Missile: a launcher in a Wield create-list row or in the WieldedTreasureType rows.
        ///   Melee: every other form. One with a CombatTable stance whose Ready link the motion table has (the test
        ///   Monster_Melee.GetCombatManeuver makes) swings the stock way; any other strikes with an improvised motion.
        /// A donor with a <see cref="MuleFormStandIn"/> is read through the STAND-IN's motion table, because that is the table the
        /// mule will wear.
        /// </summary>
        internal static MuleArchetype? Classify(Weenie donor, Func<uint, MotionTable> motion, Func<uint, CombatManeuverTable> cmt, Func<uint, IEnumerable<uint>> wieldedTreasureWcids)
        {
            if (donor == null)
                throw new ArgumentNullException(nameof(donor));

            // a launcher the world cannot supply (its fixed launcher or ammo weenie is missing) is no launcher: the form falls through
            // to Melee (a stock swing when it can melee, else an improvised one), and is never a mule holding nothing
            var launcher = FindLauncher(donor, wieldedTreasureWcids);
            var hasLauncher = launcher.HasValue && FixedLoadoutExists(launcher.Value);

            if (OffensiveSpells(donor).Count > 0)
            {
                if (IsCastOnly(donor))
                    return MuleArchetype.Caster;

                // a spell it almost never casts is no hybrid half: below MinimumCastChance the donor is the fighter it is the rest of the time,
                // and the spell is dropped. With nothing physical to fall back on it stays a pure Caster (it can do nothing else).
                var casts = CastChance(donor) + CastChanceTolerance >= MinimumCastChance;

                if (hasLauncher)
                    return casts ? MuleArchetype.MissileCaster : MuleArchetype.Missile;

                if (HasPhysicalMelee(donor, motion, cmt, wieldedTreasureWcids))
                    return casts ? MuleArchetype.MeleeCaster : MuleArchetype.Melee;

                return MuleArchetype.Caster;
            }

            // a donor that swings (or shoots) and casts only debuffs, an elemental Vulnerability or an Imperil-class spell, is a hybrid too
            // (owner ruling 2026-12-20): its book is the Vulnerability of its PHYSICAL element and the Imperil (MuleCasterBook.BuildDebuffBook)
            if (!IsCastOnly(donor) && DebuffHybrid(donor, hasLauncher ? launcher : null, motion, cmt, wieldedTreasureWcids) is MuleArchetype debuffHybrid)
                return debuffHybrid;

            if (hasLauncher)
                return MuleArchetype.Missile;

            // the final fallback (rule 14): a form with no spell, no launcher and no combat stance its body can swing from still fights, as
            // Melee, with a strike taken from its own motion table (MuleImprovisedAttack)
            return MuleArchetype.Melee;
        }

        /// <summary>
        /// The least chance, per attack, that a donor's offensive spells fire for it to count as a CASTER half of a hybrid: one attack in
        /// twenty. Below it the spell is incidental (a donor that casts once in a hundred swings is a melee fighter with a trinket, not a
        /// caster), so it is classified by its physical attack alone. Chosen by hand against the prod population (the probe,
        /// MuleHybridPopulationProbe): 306 of 2146 spawned hybrid-by-ability donors fall below it, with no natural gap in the distribution,
        /// so 5 percent is a judgment, not a measured cut.
        /// </summary>
        internal const double MinimumCastChance = 0.05;

        /// <summary>
        /// Float slack for the cut: a book value of 2.05f reads back as 0.0499999 (the 2.0 base is subtracted in single precision), so a donor
        /// authored at exactly 5 percent would fall just under the cut without it.
        /// </summary>
        internal const double CastChanceTolerance = 1e-6;

        /// <summary>
        /// The chance one attack decision of the donor is a spell: the monster spell roll is one flat pass over the book with each spell's own
        /// probability (above 2.0 is the percentage over 2.0, otherwise a percentage; Creature.TryRollSpell_Unconditional), so P(any) = 1 minus
        /// the product of (1 - p) over the donor's OFFENSIVE spells, the ones a mule would carry. The conditional spell selection reorders the
        /// pass but leaves this total unchanged. It is also what the mule will roll: two tiers of one spell family collapse to one id when the
        /// mule is stamped to a level's tier, and the hybrid merge (MuleSpellBook.Union) gives that one id the union of their chances, so the
        /// product over the merged book equals the product over the donor's. (A pure Caster ignores book numbers: its brain picks.)
        /// </summary>
        internal static double CastChance(Weenie donor)
        {
            var book = donor?.PropertiesSpellBook;
            var miss = 1.0;

            if (book != null)
            {
                foreach (var id in OffensiveSpells(donor))
                {
                    miss *= 1.0 - MuleSpellBook.ChanceOf(book[id]);
                }
            }

            return 1.0 - miss;
        }

        /// <summary>True when the donor is flagged AiCastOnly: in the wild it never attacks physically, whatever it carries.</summary>
        internal static bool IsCastOnly(Weenie donor) => donor.GetProperty(PropertyBool.AiCastOnly) ?? false;

        /// <summary>
        /// A caster's physical melee half: it can play a combat stance (<see cref="CanMelee"/>) AND something in it deals damage, either a
        /// body part with a damage value (<see cref="HasDamagingBodyPart"/>) or a usable melee weapon (<see cref="FindMeleeWeapon"/> with
        /// the same stance-fit test the Melee loadout uses). A motion table with no damaging part and no weapon is a caster that merely
        /// stands in a stance, not one that hits.
        /// </summary>
        internal static bool HasPhysicalMelee(Weenie donor, Func<uint, MotionTable> motion, Func<uint, CombatManeuverTable> cmt, Func<uint, IEnumerable<uint>> wieldedTreasureWcids)
        {
            if (!CanMelee(donor, motion, cmt))
                return false;

            if (HasDamagingBodyPart(donor))
                return true;

            Func<uint, IEnumerable<(uint Wcid, double Probability)>> rows = treasureType =>
                (wieldedTreasureWcids?.Invoke(treasureType) ?? Enumerable.Empty<uint>()).Select(w => (w, 1.0));

            return FindMeleeWeapon(donor, rows, (d, w) => StanceFits(d, w, motion, cmt)).HasValue;
        }

        /// <summary>
        /// The smallest damage value a body part needs to count as an attack: the lowest per-hit damage the level curve ever asks of a mule
        /// (the Caster table's level 1 DamageVal, 5). A part that hits for less than that is a touch, not a way to fight.
        /// </summary>
        internal static int MinimumBodyPartDamage => MuleLevelCurve.Row(MuleArchetype.Caster, 1).DamageVal;

        /// <summary>True when any body part of the donor has a damage value of at least <see cref="MinimumBodyPartDamage"/> (the part a form swings or bites with).</summary>
        internal static bool HasDamagingBodyPart(Weenie donor)
        {
            var parts = donor?.PropertiesBodyPart;

            if (parts == null)
                return false;

            foreach (var part in parts.Values)
            {
                if (part != null && part.DVal >= MinimumBodyPartDamage)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The Melee test: the donor's CombatTable has a stance the motion table links a Ready cycle for. The key is the one
        /// Monster_Melee.GetCombatManeuver builds, <c>stance &lt;&lt; 16 | Ready</c>. A stand-in donor reads the stand-in's motion table
        /// and still the donor's CombatTable ids, so a coffin's table with no combat links answers false.
        /// </summary>
        private static bool CanMelee(Weenie donor, Func<uint, MotionTable> motion, Func<uint, CombatManeuverTable> cmt)
        {
            if (!TryTables(donor, motion, cmt, out var table, out var maneuvers))
                return false;

            foreach (var stance in maneuvers.Stances.Keys)
            {
                var key = (uint)stance << 16 | ((uint)MotionCommand.Ready & 0xFFFFFF);

                if (table.Links.ContainsKey(key))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The motion table the mule will wear for this donor (the stand-in's when it has one) and the donor's combat maneuver table, or
        /// false when either id is missing or does not read.
        /// </summary>
        private static bool TryTables(Weenie donor, Func<uint, MotionTable> motion, Func<uint, CombatManeuverTable> cmt, out MotionTable table, out CombatManeuverTable maneuvers)
        {
            table = null;
            maneuvers = null;

            uint motionId;

            if (MuleFormStandIn.TryGet(donor.WeenieClassId, out var standIn))
                motionId = standIn.MotionTable;
            else
                motionId = donor.GetProperty(PropertyDataId.MotionTable) ?? 0;

            var combatId = donor.GetProperty(PropertyDataId.CombatTable) ?? 0;

            if (motionId == 0 || combatId == 0)
                return false;

            table = motion?.Invoke(motionId);
            maneuvers = cmt?.Invoke(combatId);

            return table?.Links != null && maneuvers?.Stances != null;
        }

        // ---- debuff-only hybrids -----------------------------------------------------------------------------------------------

        /// <summary>
        /// MissileCaster or MeleeCaster when a donor with no offensive spell carries debuffs it would cast (an elemental Vulnerability that
        /// has a ladder for the element it hits with, or an Imperil-class spell) at a total chance of at least <see cref="MinimumCastChance"/>
        /// per attack (the same cut a damage hybrid meets, over the debuff entries the mule will cast), AND has a physical attack (a usable
        /// launcher, else the melee test the damage hybrids use). Null otherwise: the donor is then the plain fighter it is today.
        /// </summary>
        internal static MuleArchetype? DebuffHybrid(Weenie donor, uint? launcher, Func<uint, MotionTable> motion, Func<uint, CombatManeuverTable> cmt, Func<uint, IEnumerable<uint>> wieldedTreasureWcids)
        {
            var book = donor?.PropertiesSpellBook;

            if (book == null || book.Count == 0)
                return null;

            // cheapest test first: a book with no debuff at all (most donors) never reaches the physical tests
            var (vulnerabilities, imperils) = MuleCasterBook.DonorDebuffs(book);

            if (vulnerabilities.Count == 0 && imperils.Count == 0)
                return null;

            DamageType element;
            MuleArchetype archetype;

            if (launcher.HasValue)
            {
                archetype = MuleArchetype.MissileCaster;
                element = MissileElement(launcher.Value);
            }
            else if (HasPhysicalMelee(donor, motion, cmt, wieldedTreasureWcids))
            {
                archetype = MuleArchetype.MeleeCaster;

                Func<uint, IEnumerable<(uint Wcid, double Probability)>> rows = treasureType =>
                    (wieldedTreasureWcids?.Invoke(treasureType) ?? Enumerable.Empty<uint>()).Select(w => (w, 1.0));

                var weapon = FindMeleeWeapon(donor, rows, (d, w) => StanceFits(d, w, motion, cmt));

                element = MeleeElement(weapon, donor.PropertiesBodyPart, weapon.HasValue ? null : BodySwings(donor, motion, cmt));
            }
            else
            {
                return null;
            }

            var plan = MuleCasterBook.PlanDebuffs(book, element);

            return plan.Any && plan.Total + CastChanceTolerance >= MinimumCastChance ? archetype : (MuleArchetype?)null;
        }

        /// <summary>The single damage types of a (possibly composite) type, in the enum's order.</summary>
        private static IEnumerable<DamageType> SingleFlags(DamageType type)
        {
            foreach (DamageType flag in Enum.GetValues(typeof(DamageType)))
            {
                if (flag != DamageType.Undef && (type & flag) == flag && !flag.IsMultiDamage())
                    yield return flag;
            }
        }

        /// <summary>
        /// The element a missile mule shoots: the damage type of its fixed ammunition (every retail arrow, bolt, dart and thrown weapon the
        /// launcher table hands out is Pierce), or of the thrown weapon itself. Pierce when the weenie cannot be read.
        /// </summary>
        internal static DamageType MissileElement(uint donorLauncherWcid)
        {
            var (launcher, ammo) = LauncherFor(donorLauncherWcid);

            return MissileElementOf(launcher, ammo == 0 ? (uint?)null : ammo);
        }

        /// <summary>
        /// <see cref="MissileElement"/> for a loadout already mapped to its FIXED launcher and ammo (what FightingMuleWeenie.Shape receives):
        /// the ammo's damage type, or the thrown launcher's own when there is no ammo. Not mapped a second time.
        /// </summary>
        internal static DamageType MissileElementOf(uint fixedLauncherWcid, uint? fixedAmmoWcid)
        {
            var type = (DamageType)(WeenieOf(fixedAmmoWcid ?? fixedLauncherWcid)?.GetProperty(PropertyInt.DamageType) ?? 0);

            return SingleFlags(type).Cast<DamageType?>().FirstOrDefault() ?? DamageType.Pierce;
        }

        /// <summary>
        /// How a weaponless melee mule's hits split by damage type: for each hit (<paramref name="swings"/>, null or empty meaning one uniform draw) the
        /// part Monster_Melee.GetAttackPart picks, that is the part its attack hook names (used first, whatever its damage value) or, with no hook or no such part,
        /// a uniform draw among the parts with a damage value but Breath. A part of several types counts an equal share of each (an Undef part is Bludgeon, as
        /// the engine never hands back Undef). Each type carries its total weight and the parts, with their weights, that deal it: the sim prices one mode per type
        /// from this, and <see cref="MeleeElement"/> names the heaviest.
        /// </summary>
        internal static Dictionary<DamageType, (double Weight, List<(PropertiesBodyPart Part, double Weight)> Parts)> BodyTypeShares(
            IReadOnlyList<(double Weight, uint? Part)> swings, IDictionary<CombatBodyPart, PropertiesBodyPart> bodyParts)
        {
            var shares = new Dictionary<DamageType, (double Weight, List<(PropertiesBodyPart Part, double Weight)> Parts)>();
            var uniform = bodyParts?.Where(p => p.Key != CombatBodyPart.Breath && p.Value != null && p.Value.DVal != 0).Select(p => p.Value).ToList() ?? new List<PropertiesBodyPart>();

            void Add(PropertiesBodyPart part, double weight)
            {
                var flags = SingleFlags(part.DType).ToList();

                if (flags.Count == 0)
                    flags.Add(DamageType.Bludgeon);

                foreach (var flag in flags)
                {
                    if (!shares.TryGetValue(flag, out var share))
                        shares[flag] = share = (0.0, new List<(PropertiesBodyPart, double)>());

                    share.Parts.Add((part, weight / flags.Count));
                    shares[flag] = (share.Weight + weight / flags.Count, share.Parts);
                }
            }

            foreach (var (weight, hooked) in swings != null && swings.Count > 0 ? swings : new[] { (1.0, (uint?)null) })
            {
                var drawn = hooked.HasValue && bodyParts != null
                    ? bodyParts.Where(p => (uint)p.Key == hooked.Value && p.Value != null).Select(p => p.Value).ToList()
                    : new List<PropertiesBodyPart>();

                if (drawn.Count == 0)
                    drawn = uniform;

                foreach (var part in drawn)
                    Add(part, weight / drawn.Count);
            }

            return shares;
        }

        /// <summary>
        /// The element a melee mule strikes with MOST OFTEN. With a weapon: its damage type; a weapon of several types is read as the engine
        /// reads it for a monster swing (Creature.GetDamageType: the first flag in the enum's order, and a weapon that only thrusts, with
        /// Pierce among its types, strikes Pierce). Without one: the damage type of the body part each HIT draws, weighted as
        /// Monster_Melee.GetAttackPart draws it. <paramref name="swings"/> is the donor's weaponless swings (<see cref="BodySwings"/>): each hit
        /// carries the part its attack hook names, and that part is used FIRST, whatever its damage value; a hit with no hook, or a hook naming a part
        /// the body lacks, draws uniformly among the parts with a damage value but Breath. A part of several types counts a share of each; a tie
        /// goes to the lower DamageType value; Bludgeon when nothing names one (the engine never hands back Undef). With no swings read, every
        /// hit is the uniform draw.
        /// </summary>
        internal static DamageType MeleeElement(uint? weaponWcid, IDictionary<CombatBodyPart, PropertiesBodyPart> bodyParts, IReadOnlyList<(double Weight, uint? Part)> swings = null)
        {
            var weapon = weaponWcid.HasValue ? WeenieOf(weaponWcid.Value) : null;

            if (weapon != null)
            {
                var types = (DamageType)(weapon.GetProperty(PropertyInt.DamageType) ?? 0);
                var singles = SingleFlags(types).ToList();

                if (singles.Count == 0)
                    return DamageType.Bludgeon;

                var attack = (AttackType)(weapon.GetProperty(PropertyInt.AttackType) ?? 0);
                var thrustOnly = attack != 0 && (attack & (AttackType.Slash | AttackType.DoubleSlash | AttackType.TripleSlash)) == 0;

                if (singles.Count > 1 && thrustOnly && singles.Contains(DamageType.Pierce))
                    return DamageType.Pierce;

                return singles[0];
            }

            var weights = BodyTypeShares(swings, bodyParts);

            if (weights.Count == 0)
                return DamageType.Bludgeon;

            return weights.OrderByDescending(w => w.Value.Weight).ThenBy(w => (int)w.Key).First().Key;
        }

        /// <summary>
        /// The body part index each attack hook of a swing names, one per hit, in frame order. Live: the motion table's attack frames
        /// (<see cref="LiveAttackHookParts"/>); empty when the swing has none. Tests replace it.
        /// </summary>
        internal static Func<MotionTable, MotionStance, MotionCommand, IReadOnlyList<uint>> AttackHookPartsOf = LiveAttackHookParts;

        private static IReadOnlyList<uint> LiveAttackHookParts(MotionTable table, MotionStance stance, MotionCommand command)
        {
            if (DatManager.PortalDat == null || table == null)
                return Array.Empty<uint>();

            return table.GetAttackFrames(table.Id, stance, command)
                .Where(f => f.attackHook?.AttackCone != null)
                .Select(f => f.attackHook.AttackCone.PartIndex)
                .ToList();
        }

        /// <summary>
        /// The weaponless swings of a donor, as Monster_Melee draws them (<see cref="MeleeElement"/> weights its parts by these): the combat stance the
        /// donor can swing from (the hand-combat one when it has it), every attack height the table lists equally likely (GetCombatManeuver:
        /// Next(startHeight, 3)), a bare-handed Punch for a high or medium swing and a Kick for a low one (the other when the table lacks it),
        /// every maneuver listed equally likely, and one entry per attack hook of the maneuver's motion (a hit each), every one naming the FIRST hook's part (Monster_Melee.MeleeAttack resolves each strike of a swing from attackFrames[0]). A maneuver with no
        /// hook is one hit with no part. Null when the tables cannot be read, which <see cref="MeleeElement"/> reads as the uniform draw.
        /// </summary>
        internal static IReadOnlyList<(double Weight, uint? Part)> BodySwings(Weenie donor, Func<uint, MotionTable> motion, Func<uint, CombatManeuverTable> cmt)
        {
            if (donor == null || !TryTables(donor, motion, cmt, out var table, out var maneuvers))
                return null;

            var stance = maneuvers.Stances.Keys
                .Where(k => table.Links.ContainsKey((uint)k << 16 | ((uint)MotionCommand.Ready & 0xFFFFFF)))
                .OrderBy(k => k == MotionStance.HandCombat ? 0 : 1)
                .Cast<MotionStance?>()
                .FirstOrDefault();

            if (!stance.HasValue)
                return null;

            var stanceManeuvers = maneuvers.Stances[stance.Value];
            var startHeight = stanceManeuvers.Table.Count == 3 ? 1 : 2;
            var heights = Enumerable.Range(startHeight, 3 - startHeight + 1).Select(i => (AttackHeight)i).Where(h => stanceManeuvers.Table.ContainsKey(h)).ToList();
            var swings = new List<(double Weight, uint? Part)>();

            foreach (var height in heights)
            {
                var attackType = height != AttackHeight.Low ? AttackType.Punch : AttackType.Kick;
                var types = stanceManeuvers.Table[height];

                if (!types.Table.TryGetValue(attackType, out var list) || list.Count == 0)
                {
                    attackType = attackType == AttackType.Punch ? AttackType.Kick : AttackType.Punch;

                    if (!types.Table.TryGetValue(attackType, out list) || list.Count == 0)
                        continue;
                }

                foreach (var command in list)
                {
                    var weight = 1.0 / heights.Count / list.Count;
                    var hooks = AttackHookPartsOf(table, stance.Value, command);

                    if (hooks == null || hooks.Count == 0)
                        swings.Add((weight, null));
                    else
                        swings.AddRange(hooks.Select(_ => (weight, (uint?)hooks[0])));
                }
            }

            return swings.Count == 0 ? null : swings;
        }

        /// <summary>
        /// The donor's weaponless swings for the book (<see cref="BodySwings"/> through the live dat readers; null with no portal dat).
        /// A seam, because a test has no dats.
        /// </summary>
        internal static Func<Weenie, IReadOnlyList<(double Weight, uint? Part)>> BodySwingsOf = BodySwingsLive;

        private static IReadOnlyList<(double Weight, uint? Part)> BodySwingsLive(Weenie donor) =>
            DatManager.PortalDat == null ? null : BodySwings(donor, LiveMotion, LiveCombat);

        private static MonsterSpellShape? LiveDebuffShape(int spellId)
        {
            var spells = DatManager.PortalDat?.SpellTable?.Spells;

            // a process with no live databases or portal dat (a unit test that never replaced the seam) cannot read a spell: counted, not silent.
            // DatabaseManager.Shard, as MuleCasterBook.LiveDamageFacts reads it: World can be non-null in a test process that never connected it
            if (DatabaseManager.Shard == null || spells == null)
            {
                MuleCasterBook.NoteFactsUnavailable();
                return null;
            }

            if (!spells.TryGetValue((uint)spellId, out var spell) || ((SpellFlags)spell.Bitfield).HasFlag(SpellFlags.Beneficial))
                return null;

            return MonsterSpellShapeCache.Get(spellId);
        }

        // ---- spells ------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// The donor's offensive spells, in the spellbook's own order and without repeats. OFFENSIVE means a harmful damaging spell: the
        /// projectile family (War bolts, arcs, streaks and blasts, Void nether, Life harm), the same test
        /// ArchetypeFacts.DamagingSpellSkill makes. A spellbook of buffs, heals or debuffs alone is NOT offensive, so a donor that only
        /// enchants fights as whatever else it is.
        ///
        /// A spell with NO tier ladder (<see cref="TierOfSpell"/> returns 0: a unique boss spell, a custom or fixed-level spell) is dropped,
        /// because the level curve (rules 16 to 18: every number comes from the curve, the spell tier steps with the level band) can only
        /// move a laddered spell. Left in, a level-1 mule would cast it at its authored strength. A donor whose only damaging spells are
        /// unladdered therefore has no offensive spells and falls through to Missile, Melee or null exactly as a donor with none.
        ///
        /// A spell whose damage is paid in the caster's mana (<see cref="SpendsCasterMana"/>) is dropped too: a mule never learns it. A donor
        /// whose only damaging spells are such ones falls through the same way.
        /// </summary>
        internal static IReadOnlyCollection<int> OffensiveSpells(Weenie donor)
        {
            var book = donor?.PropertiesSpellBook;

            if (book == null || book.Count == 0)
                return Array.Empty<int>();

            var result = new List<int>();
            var seen = new HashSet<int>();

            foreach (var id in book.Keys)
            {
                if (seen.Add(id) && IsOffensiveSpell(id) && TierOfSpell(id) >= 1 && !SpendsCasterMana(id))
                    result.Add(id);
            }

            return result;
        }

        /// <summary>
        /// True for a spell that takes a share of its caster's CURRENT mana on every cast, on top of its cost, and deals that much damage
        /// (the Martyr's Blight family): the world spell row's element is Mana, which is what WorldObject.HandleCastSpell_Projectile tests.
        /// A mule's pool is sized for a thousand casts, so one such cast would take a quarter of it and hand the target a huge mana loss.
        /// False when the spell has no row to read.
        /// </summary>
        internal static bool SpendsCasterMana(int spellId) => ((DamageType)(WorldSpellOf(spellId)?.EType ?? 0)).HasFlag(DamageType.Mana);

        /// <summary>The world database's row of a spell, or null. Tests replace it.</summary>
        internal static Func<int, ACE.Database.Models.World.Spell> WorldSpellOf = LiveWorldSpell;

        // a process with no live databases (a unit test that never replaced the seam) has no spell rows, and reading one would try to
        // connect: DatabaseManager.Shard is set only once DatabaseManager.Initialize ran (MuleCasterBook.LiveDamageFacts)
        private static ACE.Database.Models.World.Spell LiveWorldSpell(int spellId) =>
            DatabaseManager.Shard == null ? null : DatabaseManager.World.GetCachedSpell((uint)spellId);

        private static bool LiveIsOffensive(int spellId)
        {
            var spells = DatManager.PortalDat?.SpellTable?.Spells;

            if (spells == null || !spells.TryGetValue((uint)spellId, out var spell))
                return false;

            var beneficial = ((SpellFlags)spell.Bitfield).HasFlag(SpellFlags.Beneficial);

            return ArchetypeFacts.DamagingSpellSkill(spell.School, spell.MetaSpellType, beneficial).HasValue;
        }

        // ---- launchers ---------------------------------------------------------------------------------------------------------

        /// <summary>
        /// The wcid of the first launcher the donor carries: a Wield row of its create list, else a row of its WieldedTreasureType
        /// (which <paramref name="wieldedTreasureWcids"/> lists by treasure type). A launcher is a MissileLauncher or a thrown
        /// Missile weapon, the same test ArchetypeFacts makes. Null when it carries none.
        /// </summary>
        internal static uint? FindLauncher(Weenie donor, Func<uint, IEnumerable<uint>> wieldedTreasureWcids)
        {
            if (donor?.PropertiesCreateList != null)
            {
                foreach (var row in donor.PropertiesCreateList)
                {
                    if (row != null && row.DestinationType.HasFlag(DestinationType.Wield) && IsLauncher(row.WeenieClassId))
                        return row.WeenieClassId;
                }
            }

            var treasureType = donor?.GetProperty(PropertyDataId.WieldedTreasureType) ?? 0;

            if (treasureType != 0 && wieldedTreasureWcids != null)
            {
                foreach (var wcid in wieldedTreasureWcids(treasureType) ?? Enumerable.Empty<uint>())
                {
                    if (IsLauncher(wcid))
                        return wcid;
                }
            }

            return null;
        }

        private static bool IsLauncher(uint wcid)
        {
            var weenie = WeenieOf(wcid);

            return weenie != null && ArchetypeFacts.IsLauncherType(weenie.WeenieType);
        }

        /// <summary>True when the fixed launcher (and, unless it is a thrown weapon, the fixed ammo) for this donor launcher are in the world cache.</summary>
        internal static bool FixedLoadoutExists(uint donorLauncherWcid)
        {
            var (launcher, ammo) = LauncherFor(donorLauncherWcid);

            return WeenieOf(launcher) != null && (ammo == 0 || WeenieOf(ammo) != null);
        }

        /// <summary>
        /// The fixed launcher and ammo for the launcher type of <paramref name="donorLauncherWcid"/> (bow, crossbow, atlatl, thrown).
        /// A sling, or a launcher whose type cannot be read, gets the bow. Ammo is 0 for a thrown weapon, which is its own ammunition.
        /// </summary>
        internal static (uint Launcher, uint Ammo) LauncherFor(uint donorLauncherWcid)
        {
            var weenie = WeenieOf(donorLauncherWcid);
            var style = (CombatStyle)(weenie?.GetProperty(PropertyInt.DefaultCombatStyle) ?? 0);

            if ((weenie != null && weenie.WeenieType == WeenieType.Missile) || style.HasFlag(CombatStyle.ThrownWeapon))
                return (ThrownWcid, 0);

            if (style.HasFlag(CombatStyle.Crossbow))
                return (CrossbowWcid, QuarrelWcid);

            if (style.HasFlag(CombatStyle.Atlatl))
                return (AtlatlWcid, AtlatlDartWcid);

            return (BowWcid, ArrowWcid);
        }

        // ---- melee weapons -------------------------------------------------------------------------------------------------

        /// <summary>
        /// The wcid of the melee weapon a Melee form wields: the LOOK and DAMAGE TYPE of the donor's own weapon, never its power
        /// (FightingMule.NeutralizeDonorWeapon and StampMeleeWeapon). Chosen:
        ///   1. the first Wield row of the donor's create list that is a usable weapon, in the list's own order;
        ///   2. else the donor's WieldedTreasureType row that is a usable weapon with the HIGHEST probability (a table that rolls among
        ///      several weapons is read as its most likely one).
        /// TIES. Where the donor ROLLS between equally likely usable weapons (treasure-table rows of the same probability, or
        /// WieldTreasure create-list rows of the same Shade), the draw changes the ELEMENT and nothing else: the candidates are the
        /// tied weapons with the FIRST one's AttackType, WeaponSkill and combat stance, so a form never trades one kind of weapon for
        /// another. When those differ in damage type AND include an element, one is drawn from <paramref name="nextUnit"/>. Taking the
        /// first instead handed every such form the element its table happens to list first. With no <paramref name="nextUnit"/>
        /// (classification, which only asks whether there is a weapon), or when no element is at stake (one damage type, or only
        /// physical ones), the first in the list's own order is taken. A fixed (non-Treasure) create-list row, and a WieldTreasure row
        /// with Shade 0 (which the donor always carries), is never rolled.
        /// A weapon is USABLE when it is a MeleeWeapon weenie with a Damage, a melee or two-handed slot, and a combat stance the donor's
        /// combat table and motion table can actually swing (<paramref name="fits"/>): a weapon whose stance the form lacks would leave
        /// Monster_Melee.GetCombatManeuver with nothing to play, and a mule that cannot attack. Null when the donor carries none.
        /// </summary>
        internal static uint? FindMeleeWeapon(Weenie donor, Func<uint, IEnumerable<(uint Wcid, double Probability)>> wieldedTreasureRows, Func<Weenie, Weenie, bool> fits,
            Func<double> nextUnit = null)
        {
            if (donor?.PropertiesCreateList != null)
            {
                var wielded = donor.PropertiesCreateList
                    .Where(row => row != null && row.DestinationType.HasFlag(DestinationType.Wield) && IsUsableMelee(row.WeenieClassId, donor, fits))
                    .ToList();

                if (wielded.Count > 0)
                {
                    var first = wielded[0];

                    // Creature.CreateListSelect rolls a row only when it is Treasure AND its Shade is not 0
                    if (!first.DestinationType.HasFlag(DestinationType.Treasure) || first.Shade == 0)
                        return first.WeenieClassId;

                    return DrawTied(wielded.Where(r => r.DestinationType.HasFlag(DestinationType.Treasure) && r.Shade == first.Shade)
                        .Select(r => r.WeenieClassId).ToList(), nextUnit);
                }
            }

            var treasureType = donor?.GetProperty(PropertyDataId.WieldedTreasureType) ?? 0;

            if (treasureType == 0 || wieldedTreasureRows == null)
                return null;

            var best = new List<uint>();
            var bestProbability = double.MinValue;

            foreach (var (wcid, probability) in wieldedTreasureRows(treasureType) ?? Enumerable.Empty<(uint, double)>())
            {
                if (probability >= bestProbability && IsUsableMelee(wcid, donor, fits))
                {
                    if (probability > bestProbability)
                        best.Clear();

                    best.Add(wcid);
                    bestProbability = probability;
                }
            }

            return best.Count == 0 ? (uint?)null : DrawTied(best, nextUnit);
        }

        private const DamageType Elements = DamageType.Cold | DamageType.Fire | DamageType.Acid | DamageType.Electric;

        /// <summary>
        /// One of <paramref name="tied"/> (see <see cref="FindMeleeWeapon"/>): drawn among the first one's own kind of weapon, and only
        /// when an element is at stake.
        /// </summary>
        private static uint DrawTied(List<uint> tied, Func<double> nextUnit)
        {
            if (nextUnit == null)
                return tied[0];

            var kind = KindOf(WeenieOf(tied[0]));
            var alike = tied.Where(w => KindOf(WeenieOf(w)) == kind).ToList();

            var types = alike.Select(w => (DamageType)(WeenieOf(w).GetProperty(PropertyInt.DamageType) ?? 0)).Distinct().ToList();

            if (types.Count < 2 || !types.Any(t => (t & Elements) != 0))
                return tied[0];

            return alike[Math.Min(alike.Count - 1, (int)(nextUnit() * alike.Count))];
        }

        /// <summary>What a tie draw must not change: how the weapon strikes, the skill it uses and the stance it is swung in.</summary>
        private static (int AttackType, int Skill, MotionStance Stance) KindOf(Weenie weapon) =>
            (weapon.GetProperty(PropertyInt.AttackType) ?? 0, weapon.GetProperty(PropertyInt.WeaponSkill) ?? 0, StanceOf(weapon));

        private static MotionStance StanceOf(Weenie weapon) =>
            Creature.StanceOfStyle((CombatStyle?)weapon.GetProperty(PropertyInt.DefaultCombatStyle)) ?? MotionStance.HandCombat;

        private static bool IsUsableMelee(uint wcid, Weenie donor, Func<Weenie, Weenie, bool> fits)
        {
            var weapon = WeenieOf(wcid);

            if (weapon == null || weapon.WeenieType != WeenieType.MeleeWeapon)
                return false;

            if ((weapon.GetProperty(PropertyInt.Damage) ?? 0) <= 0)
                return false;

            var slots = (EquipMask)(weapon.GetProperty(PropertyInt.ValidLocations) ?? 0);

            if ((slots & (EquipMask.MeleeWeapon | EquipMask.TwoHanded)) == 0)
                return false;

            return fits == null || fits(donor, weapon);
        }

        /// <summary>
        /// True when the donor's combat table has the stance <paramref name="weapon"/> is swung in and the form's motion table links a
        /// Ready cycle for it (the two tests Monster_Melee.GetCombatManeuver makes before it can pick a maneuver).
        /// </summary>
        internal static bool StanceFits(Weenie donor, Weenie weapon, Func<uint, MotionTable> motion, Func<uint, CombatManeuverTable> cmt)
        {
            if (!TryTables(donor, motion, cmt, out var table, out var maneuvers))
                return false;

            var stance = StanceOf(weapon);

            return maneuvers.Stances.ContainsKey(stance) && table.Links.ContainsKey((uint)stance << 16 | ((uint)MotionCommand.Ready & 0xFFFFFF));
        }

        // ---- the live wiring ---------------------------------------------------------------------------------------------------

        /// <summary>
        /// The archetype of a form's donor, read from the dats and the world database. The default look (no donor) is the combat mule
        /// base weenie's own Lugian body, which melees.
        /// </summary>
        internal static MuleArchetype? ClassifyLive(Weenie donor)
        {
            if (donor == null)
                return MuleArchetype.Melee;

            return Classify(donor, LiveMotion, LiveCombat, LiveTreasure);
        }

        /// <summary>The outfit-seed attempt number the weapon draw uses: outside the outfit's own attempts, so the two rolls are independent.</summary>
        private const int WeaponSeedAttempt = -1;

        /// <summary>
        /// The draw <see cref="FindMeleeWeapon"/> breaks a tie with for one (account, look): the same weapon at every summon and after every
        /// restart, and different accounts draw differently. Same seeded stream as the worn outfit (<see cref="MuleCosmeticPieces.OutfitSeed"/>).
        /// </summary>
        internal static Func<double> WeaponDraw(uint accountId, uint lookWcid) =>
            MuleCosmeticPieces.UnitStream(MuleCosmeticPieces.OutfitSeed(accountId, lookWcid, WeaponSeedAttempt));

        /// <summary>
        /// What the archetype <paramref name="archetype"/> brings from <paramref name="donor"/>: its launcher and ammo, its spells and its weapon (a hybrid brings both halves).
        /// <paramref name="accountId"/> fixes which weapon a donor that rolls between several hands this account (<see cref="WeaponDraw"/>).
        /// </summary>
        internal static Loadout LoadoutFor(Weenie donor, MuleArchetype? archetype, uint accountId = 0)
        {
            if (donor == null)
                return Loadout.None;

            switch (archetype)
            {
                case MuleArchetype.Missile:
                case MuleArchetype.MissileCaster:
                    var launcher = FindLauncher(donor, LiveTreasure);

                    if (!launcher.HasValue || !FixedLoadoutExists(launcher.Value))
                        return Loadout.None;

                    var (wcid, ammo) = LauncherFor(launcher.Value);
                    return new Loadout(wcid, ammo == 0 ? (uint?)null : ammo, archetype == MuleArchetype.MissileCaster ? OffensiveSpells(donor) : Array.Empty<int>());

                case MuleArchetype.Caster:
                    return new Loadout(null, null, OffensiveSpells(donor));

                case MuleArchetype.Melee:
                case MuleArchetype.MeleeCaster:
                    var weapon = FindMeleeWeapon(donor, LiveTreasureRows, (d, w) => StanceFits(d, w, LiveMotion, LiveCombat),
                        WeaponDraw(accountId, donor.WeenieClassId));

                    if (archetype == MuleArchetype.MeleeCaster)
                        return new Loadout(null, null, OffensiveSpells(donor), weapon);

                    return weapon.HasValue ? new Loadout(null, null, Array.Empty<int>(), weapon) : Loadout.None;

                default:
                    return Loadout.None;
            }
        }

        private static MotionTable LiveMotion(uint id) => DatManager.PortalDat.ReadFromDat<MotionTable>(id);

        private static CombatManeuverTable LiveCombat(uint id) => DatManager.PortalDat.ReadFromDat<CombatManeuverTable>(id);

        private static IEnumerable<(uint Wcid, double Probability)> LiveTreasureRows(uint treasureType) =>
            DatabaseManager.World.GetCachedWieldedTreasure(treasureType)?.Select(r => (r.WeenieClassId, (double)r.Probability)) ?? Enumerable.Empty<(uint, double)>();

        private static IEnumerable<uint> LiveTreasure(uint treasureType) =>
            DatabaseManager.World.GetCachedWieldedTreasure(treasureType)?.Select(r => r.WeenieClassId) ?? Enumerable.Empty<uint>();
    }
}
