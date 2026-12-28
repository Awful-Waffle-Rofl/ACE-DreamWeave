using System;
using System.Collections.Generic;
using System.Linq;

using TreasureWielded = ACE.Database.Models.World.TreasureWielded;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// The worn armor and clothing a fighting mule shows from its donor (owner ruling 2026-12-20: "keep worn armor as cosmetic; functionally 0 AL
    /// is fine as long as it retains the look"). Pure: which of a donor's create-list rows are worn pieces. What makes a carried piece inert
    /// is <c>FightingMule.NeutralizeCosmeticPiece</c>, run on each fresh piece before it is wielded.
    ///
    /// A row is a WORN PIECE when all of these hold:
    ///   - it is a Wield row of the create list (a Contain row is loot, not worn), or a row of the donor's WieldedTreasureType table;
    ///   - its weenie is a Clothing weenie (armor and clothing are both WeenieType.Clothing; a shield, a weapon and an ammunition are not);
    ///   - every slot it names is a body slot (the wear and armor slots HeadWear..LowerLegArmor): a cloak, a necklace, a ring, a bracelet and
    ///     anything held are left behind, so jewelry and cloak weaves never reach a mule;
    ///   - it has a ClothingBase, because a piece with none draws nothing;
    ///   - its ClothingPriority has an Underwear or Outerwear bit, the rule Monster_Inventory.SelectWieldedClothing / SelectWieldedArmor apply:
    ///     a piece the wild donor would leave in its pack is not worn by the mule either.
    /// SHIELDS ARE DELIBERATELY NOT CARRIED. A wielded shield is combat gear, not a look: Creature.GetEquippedShield reads it for block chance and
    /// the shield armor row, a creature holding one takes it into the stance it fights in, and the impenetrability and bane spells a player casts
    /// at a mule land on the first enchantable shield (WorldObject.ItemEnchantmentLandingItem) instead of on the mule, which would break the item
    /// auras the mule reads from itself. A donor's shield is therefore never selected here.
    ///
    /// ROLLED SOURCES (owner ruling 2026-12-21: a humanoid mule wears an outfit, not nothing). A WieldTreasure create-list row with a non-zero
    /// Shade (on a Treasure row Shade is a probability) and the WieldedTreasureType table are what a wild donor rolls. They are rolled here
    /// by the same two resolvers the wild donor uses (Creature.CreateListSelect and WorldObject.WalkWieldedTreasureSets), with a random source
    /// seeded from (account id, form wcid) only (<see cref="OutfitSeed"/>), so one account's mule of one form wears the same outfit at every
    /// summon, after every restart and on every server with the same content. Nothing is stored. The drop rate tunables are not read.
    /// The deterministic rows are carried exactly as before and first; a rolled piece whose coverage overlaps a piece already carried is left
    /// out. When an outfit covers no chest, abdomen or upper leg, the next derived seed is tried, up to <see cref="MaxOutfitRolls"/> in all.
    /// </summary>
    internal static class MuleCosmeticPieces
    {
        /// <summary>Every body slot a worn piece may name: HeadWear to LowerLegArmor (0x1 to 0x4000). NeckWear and above are jewelry, weapons and held items.</summary>
        internal const uint BodyMask = (uint)(EquipMask.HeadWear | EquipMask.ChestWear | EquipMask.AbdomenWear | EquipMask.UpperArmWear | EquipMask.LowerArmWear
            | EquipMask.HandWear | EquipMask.UpperLegWear | EquipMask.LowerLegWear | EquipMask.FootWear | EquipMask.ChestArmor | EquipMask.AbdomenArmor
            | EquipMask.UpperArmArmor | EquipMask.LowerArmArmor | EquipMask.UpperLegArmor | EquipMask.LowerLegArmor);

        /// <summary>How many seeds are tried, in all, for an outfit that covers the body before the donor is taken as having none.</summary>
        internal const int MaxOutfitRolls = 8;

        /// <summary>A piece on any of these slots is body armor for the retry rule: a hat, gauntlets or boots alone leave a humanoid naked.</summary>
        private const uint TorsoAndLegs = (uint)(EquipMask.ChestWear | EquipMask.ChestArmor | EquipMask.AbdomenWear | EquipMask.AbdomenArmor
            | EquipMask.UpperLegWear | EquipMask.UpperLegArmor);

        /// <summary>
        /// The Wield rows the mule is given for the donor's worn pieces: its deterministic create-list rows in the donor's own order, then the
        /// pieces rolled for this (account, form) from its rolled create-list rows and its wielded-treasure table. Fresh rows, never the donor's
        /// (the donor's create list is the cached weenie's own). A WieldTreasure row is turned into a plain Wield row. Empty for a null donor.
        /// <paramref name="treasureOf"/> answers a WieldedTreasureType's rows in table order; it is asked only when the donor has one.
        /// </summary>
        internal static List<PropertiesCreateList> WornRows(Weenie donor, Func<uint, Weenie> weenieOf, uint accountId, uint formWcid,
            Func<uint, List<TreasureWielded>> treasureOf)
        {
            var rows = new List<PropertiesCreateList>();

            if (donor == null || weenieOf == null)
                return rows;

            var wield = donor.PropertiesCreateList?.Where(r => r != null && r.DestinationType.HasFlag(DestinationType.Wield)).ToList()
                ?? new List<PropertiesCreateList>();

            // the coverage the mule will really be wearing: WearCosmeticPieces destroys a later piece that overlaps an earlier one
            uint covered = 0;

            foreach (var row in wield.Where(IsDeterministicWield))
            {
                var weenie = weenieOf(row.WeenieClassId);

                if (!IsWornPiece(weenie))
                    continue;

                var isTreasure = row.DestinationType.HasFlag(DestinationType.Treasure);

                // a WieldTreasure row's Shade is a probability (0 here, or the row would not be deterministic) and not a shade: the wild donor
                // builds such a row with the weenie's own authored Shade (WorldObjectFactory.CreateNewWorldObject leaves it alone on a
                // Treasure row), so the mule's Wield row carries that one
                rows.Add(WornRow(row.WeenieClassId, row.Palette, isTreasure ? AuthoredShade(weenie) : row.Shade));

                var priority = Coverage(weenie);

                if ((covered & priority) == 0)
                    covered |= priority;
            }

            var treasureType = donor.GetProperty(PropertyDataId.WieldedTreasureType) ?? 0;
            var table = treasureType != 0 ? treasureOf?.Invoke(treasureType) : null;

            List<PropertiesCreateList> fallback = null;

            for (var attempt = 0; attempt < MaxOutfitRolls; attempt++)
            {
                var rolled = RollPieces(wield, table, weenieOf, UnitStream(OutfitSeed(accountId, formWcid, attempt)), covered);
                var outfit = rows.Concat(rolled).ToList();

                if (outfit.Any(r => CoversBody(weenieOf(r.WeenieClassId))))
                    return outfit;

                // no body armor on this seed: keep the first roll that gave anything at all, for a donor whose tables hold only a hat or boots
                if (fallback == null && rolled.Count > 0)
                    fallback = outfit;
            }

            return fallback ?? rows;
        }

        /// <summary>
        /// One roll of the donor's rolled sources, in the order the wild donor generates them (create list, then table), keeping the worn
        /// pieces whose coverage is still free.
        /// </summary>
        private static List<PropertiesCreateList> RollPieces(List<PropertiesCreateList> wield, List<TreasureWielded> table, Func<uint, Weenie> weenieOf,
            Func<double> nextUnit, uint covered)
        {
            var rolled = new List<PropertiesCreateList>();

            void Take(uint wcid, sbyte palette, float? shade)
            {
                var weenie = weenieOf(wcid);

                if (!IsWornPiece(weenie) || (covered & Coverage(weenie)) != 0)
                    return;

                covered |= Coverage(weenie);
                rolled.Add(WornRow(wcid, palette, shade ?? AuthoredShade(weenie)));
            }

            // the whole Wield list goes to the resolver, as GenerateWieldList hands it over: its sets are read across all of it
            foreach (var row in Creature.CreateListSelect(wield, nextUnit))
            {
                if (!IsDeterministicWield(row))
                    Take(row.WeenieClassId, row.Palette, null);
            }

            if (table != null)
            {
                // palette and shade as WorldObject.CreateWieldedTreasure applies them: only when the row authors one
                WorldObject.WalkWieldedTreasureSets(table, nextUnit, item => Take(item.WeenieClassId,
                    item.PaletteId <= sbyte.MaxValue ? (sbyte)item.PaletteId : (sbyte)0,
                    item.Shade > 0 ? item.Shade : (float?)null));
            }

            return rolled;
        }

        private static PropertiesCreateList WornRow(uint wcid, sbyte palette, float shade) => new PropertiesCreateList
        {
            DestinationType = DestinationType.Wield,
            WeenieClassId = wcid,
            StackSize = -1,
            Palette = palette,
            Shade = shade,
            TryToBond = false,
        };

        private static float AuthoredShade(Weenie piece) => (float)(piece.GetProperty(PropertyFloat.Shade) ?? 0);

        private static uint Coverage(Weenie piece) => (uint)(piece.GetProperty(PropertyInt.ClothingPriority) ?? 0);

        private static bool CoversBody(Weenie piece) => ((uint)(piece?.GetProperty(PropertyInt.ValidLocations) ?? 0) & TorsoAndLegs) != 0;

        private const ulong SeedStep = 0x9E3779B97F4A7C15UL;

        /// <summary>
        /// The seed of one outfit roll. Our own mix (SplitMix64's finalizer), never HashCode.Combine or string.GetHashCode, which differ per
        /// process: changing this changes every player's mule outfit.
        /// </summary>
        internal static ulong OutfitSeed(uint accountId, uint formWcid, int attempt) =>
            unchecked(Mix((((ulong)accountId << 32) | formWcid) + (ulong)attempt * SeedStep));

        /// <summary>SplitMix64 from <paramref name="seed"/>, as numbers in [0, 1). Not System.Random, whose seeded stream the runtime does not promise.</summary>
        internal static Func<double> UnitStream(ulong seed)
        {
            var state = seed;

            return () =>
            {
                unchecked { state += SeedStep; }

                return (Mix(state) >> 11) * (1.0 / (1UL << 53));
            };
        }

        private static ulong Mix(ulong z)
        {
            unchecked
            {
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;

                return z ^ (z >> 31);
            }
        }

        private static bool IsDeterministicWield(PropertiesCreateList row) =>
            row.DestinationType.HasFlag(DestinationType.Wield) && (!row.DestinationType.HasFlag(DestinationType.Treasure) || row.Shade == 0);

        /// <summary>True when <paramref name="piece"/> is armor or clothing that covers the body and has a look (see the class comment).</summary>
        internal static bool IsWornPiece(Weenie piece)
        {
            if (piece == null || piece.WeenieType != WeenieType.Clothing)
                return false;

            var slots = (uint)(piece.GetProperty(PropertyInt.ValidLocations) ?? 0);

            if (slots == 0 || (slots & ~BodyMask) != 0)
                return false;

            // the wild donor wears only what Monster_Inventory selects: armor by an Outerwear bit of its ClothingPriority (SelectWieldedArmor),
            // clothing by an Underwear bit (SelectWieldedClothing). A piece with neither stays in the donor's pack, so it is not worn here either
            var priority = (uint)(piece.GetProperty(PropertyInt.ClothingPriority) ?? 0);

            if ((priority & (uint)(CoverageMaskHelper.Underwear | CoverageMaskHelper.Outerwear)) == 0)
                return false;

            return (piece.GetProperty(PropertyDataId.ClothingBase) ?? 0) != 0;
        }
    }
}
