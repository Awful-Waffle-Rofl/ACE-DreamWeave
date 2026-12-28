using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum.Properties;
using ACE.Server.EquipmentMods;
using ACE.Server.Managers;
using ACE.Server.WeaponMods;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity
{
    /// <summary>The family of mod a Drift Lock seals. The numeric values are stored in PropertyInt.DriftLockFamily.</summary>
    public enum DriftLockFamily
    {
        None = 0,
        WeaponSpecial = 1,
        ArmorMod = 2,
        JewelryAspect = 3,
    }

    /// <summary>One mod a Drift Lock could seal: its family, id within the family, its normalised strength and its name.</summary>
    public readonly struct DriftLockCandidate
    {
        public DriftLockCandidate(DriftLockFamily family, int id, double score, string displayName)
        {
            Family = family;
            Id = id;
            Score = score;
            DisplayName = displayName;
        }

        public DriftLockFamily Family { get; }
        public int Id { get; }
        public double Score { get; }
        public string DisplayName { get; }
    }

    /// <summary>
    /// Drift Lock core: the stored lock (two ints, written once and never removed), the candidate list for an item, and the
    /// tie-split pick. Design: docs/superpowers/specs/2026-12-06-skeleton-vault-drift-lock-design.md.
    /// </summary>
    public static class DriftLock
    {
        public const string LockedSuffix = " (Locked)";

        /// <summary>Scores within this of the maximum count as tied.</summary>
        public const double TieEpsilon = 1e-9;

        /// <summary>Seams for the seal checks, so tests need no tinker log. Production reads the real refusals.</summary>
        internal static Func<WorldObject, bool> WeaponSealed = t => WeaponModManager.ResolveDriftStoneRefusal(t) != WeaponModManager.WeaponModRefusal.None;
        internal static Func<WorldObject, bool> ArmorSealed = t => EquipmentModManager.ResolveTigerEyeRefusal(t) != EquipmentModManager.ModActionRefusal.None;

        public static bool IsDriftLockItem(WorldObject wo) => wo is Gem && wo.GetProperty(PropertyBool.DriftLockItem) == true;

        public static DriftLockFamily ReadFamily(WorldObject item)
        {
            var raw = item?.GetProperty(PropertyInt.DriftLockFamily);

            if (raw == null || raw.Value < (int)DriftLockFamily.WeaponSpecial || raw.Value > (int)DriftLockFamily.JewelryAspect)
                return DriftLockFamily.None;

            return (DriftLockFamily)raw.Value;
        }

        public static bool HasLock(WorldObject item) => ReadFamily(item) != DriftLockFamily.None;

        public static WeaponModDefinition LockedWeaponSpecial(WorldObject item)
        {
            if (ReadFamily(item) != DriftLockFamily.WeaponSpecial)
                return null;

            var id = item.GetProperty(PropertyInt.DriftLockModId);

            if (id == null || !WeaponModRegistry.TryGet((WeaponModId)id.Value, out var def))
                return null;

            return item.GetProperty(def.Record) != null ? def : null;
        }

        public static EquipmentModDefinition LockedArmorMod(WorldObject item)
        {
            if (ReadFamily(item) != DriftLockFamily.ArmorMod)
                return null;

            var id = item.GetProperty(PropertyInt.DriftLockModId);

            if (id == null || !EquipmentModRegistry.TryGet((EquipmentModId)id.Value, out var def))
                return null;

            return item.GetProperty(def.Property) != null ? def : null;
        }

        public static AspectType? LockedAspect(WorldObject item)
        {
            if (ReadFamily(item) != DriftLockFamily.JewelryAspect)
                return null;

            var id = item.GetProperty(PropertyInt.DriftLockModId);

            if (id == null || id.Value < 0 || id.Value > 2)
                return null;

            return (AspectType)id.Value;
        }

        public static void Write(WorldObject item, DriftLockCandidate c)
        {
            item.SetProperty(PropertyInt.DriftLockFamily, (int)c.Family);
            item.SetProperty(PropertyInt.DriftLockModId, c.Id);
        }

        /// <summary>A weapon special's roll fraction in 0..1. Tier B stores the fraction itself; Tier A stores a magnitude.</summary>
        public static double WeaponFraction(WorldObject item, WeaponModDefinition d, double scale)
        {
            var record = item.GetProperty(d.Record) ?? 0.0;

            return d.Tier == WeaponModTier.B
                ? WeaponModValue.Clamp01(record)
                : WeaponModValue.FractionFor(d, record, scale, item);
        }

        public static List<DriftLockCandidate> Candidates(WorldObject item) =>
            Candidates(item, WeaponModValue.MagnitudeScale(), key => PropertyManager.GetBool(key).Item);

        internal static List<DriftLockCandidate> Candidates(WorldObject item, double weaponScale, Func<string, bool> isEnabled)
        {
            var list = new List<DriftLockCandidate>();

            if (item == null)
                return list;

            // Jewelry counts (1..10) and weapon/armor fractions (0..1) are on different scales and never share a list.
            if (JewelryAspectMath.IsAspectablePiece(item))
            {
                if (JewelryAspectMath.IsAspected(item) && isEnabled("jewelry_aspects_enabled"))
                {
                    var counts = JewelryAspectMath.ReadCounts(item);
                    var names = new[] { "Attack", "Defense", "Utility" };

                    foreach (var type in new[] { AspectType.Attack, AspectType.Defense, AspectType.Utility })
                    {
                        if (counts[type] >= 1)
                            list.Add(new DriftLockCandidate(DriftLockFamily.JewelryAspect, (int)type, counts[type], names[(int)type]));
                    }
                }

                return list;
            }

            // A weapon with no workmanship is refused by the Tourmaline/Amethyst use checks, so a lock there could never be reworked.
            if (WeaponClassifier.Classify(item) != WeaponClass.None && item.Workmanship != null && isEnabled("weapon_mods_enabled") && !WeaponSealed(item))
            {
                foreach (var def in WeaponModRegistry.AllMods)
                {
                    if (item.GetProperty(def.Record) == null)
                        continue;

                    list.Add(new DriftLockCandidate(DriftLockFamily.WeaponSpecial, (int)def.Id, WeaponFraction(item, def, weaponScale), def.DisplayName));
                }
            }

            // Obsidian refuses an armor piece with no workmanship (EquipmentModManager), so a lock there could never be reworked.
            if (EquipmentModManager.IsEligibleTarget(item) && item.Workmanship != null && !ArmorSealed(item) && isEnabled("equipment_mods_enabled"))
            {
                foreach (var (def, potency) in EquipmentModDisplay.GetMods(item))
                    list.Add(new DriftLockCandidate(DriftLockFamily.ArmorMod, (int)def.Id, potency, def.DisplayName));
            }

            return list;
        }

        public static List<DriftLockCandidate> TopTied(IReadOnlyList<DriftLockCandidate> candidates)
        {
            if (candidates == null || candidates.Count == 0)
                return new List<DriftLockCandidate>();

            var max = candidates.Max(c => c.Score);

            return candidates.Where(c => max - c.Score <= TieEpsilon).ToList();
        }

        public static DriftLockCandidate? Pick(IReadOnlyList<DriftLockCandidate> candidates, Func<int, int> nextExclusive)
        {
            var top = TopTied(candidates);

            if (top.Count == 0)
                return null;

            return top[nextExclusive(top.Count)];
        }
    }
}
