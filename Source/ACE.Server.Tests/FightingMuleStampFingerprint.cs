using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

using ACE.Entity.Enum.Properties;
using ACE.Server.Entity.AccountVault;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Every number a level stamp (FightingMule.ApplyLevel) writes, as one sorted list of "name=value" lines: the mule's own biota
    /// (ints, floats, bools, data ids, attributes, vitals, skills, spell book, every field of every body part) plus the
    /// non-biota state the stamp writes (the XP override, the skill ceilings) and the damage of the weapon and ammunition it lands.
    /// Two mules with equal fingerprints carry the same stamp. Instance ids, object references and the creation timestamp are left out: they differ by design.
    /// </summary>
    internal static class FightingMuleStampFingerprint
    {
        internal static List<string> Of(FightingMule mule)
        {
            var lines = new List<string> { $"MuleLevel={mule.MuleLevel}", $"XpOverride={mule.XpOverride}" };
            var biota = mule.Biota;

            // the wall-clock stamp of when the mule was built is the one number that differs between two mules by design
            Dump(lines, "Int", biota.PropertiesInt?.Where(kvp => kvp.Key != PropertyInt.CreationTimestamp).ToDictionary(kvp => kvp.Key, kvp => kvp.Value));
            // DefaultScale is decided at SUMMON by FightingMule.Plan (mastery builds the body 25% larger at level 300, MuleMastery), never by the
            // restamp: a mule leveled past 299 mid-fight keeps its size by owner ruling. So it is compared at every level below 300, where a
            // restamp that rewrote scale would still differ, and left out only from 300 up, where a fresh mule is scaled by design.
            Dump(lines, "Float", biota.PropertiesFloat?.Where(kvp => kvp.Key != PropertyFloat.DefaultScale || mule.MuleLevel < MuleMastery.Level).ToDictionary(kvp => kvp.Key, kvp => kvp.Value));
            Dump(lines, "Bool", biota.PropertiesBool);
            Dump(lines, "DID", biota.PropertiesDID);
            Dump(lines, "Spell", biota.PropertiesSpellBook);
            DumpObjects(lines, "Attribute", biota.PropertiesAttribute);
            DumpObjects(lines, "Vital", biota.PropertiesAttribute2nd);
            DumpObjects(lines, "Skill", biota.PropertiesSkill);
            DumpObjects(lines, "BodyPart", biota.PropertiesBodyPart);

            if (mule.DefenseSkillCeilings != null)
                lines.AddRange(mule.DefenseSkillCeilings.Select(kvp => $"Ceiling.{kvp.Key}={kvp.Value}"));

            foreach (var (name, item) in new[] { ("MeleeWeapon", mule.GetEquippedMeleeWeapon(true)), ("MissileAmmo", mule.GetMissileAmmo()) })
            {
                if (item == null)
                    continue;

                lines.Add($"{name}.Damage={item.GetProperty(PropertyInt.Damage)}");
                lines.Add($"{name}.DamageVariance={item.GetProperty(PropertyFloat.DamageVariance)?.ToString("R", CultureInfo.InvariantCulture)}");
                lines.Add($"{name}.DamageMod={item.GetProperty(PropertyFloat.DamageMod)?.ToString("R", CultureInfo.InvariantCulture)}");
            }

            foreach (var piece in mule.WornPieces)
                lines.Add($"Piece.{piece.WeenieClassId}.ArmorLevel={piece.GetProperty(PropertyInt.ArmorLevel)}");

            lines.Sort(StringComparer.Ordinal);
            return lines;
        }

        /// <summary>The lines that differ, as "expected | actual", up to <paramref name="limit"/> of them (empty when the mules carry the same stamp).</summary>
        internal static List<string> Differences(IReadOnlyCollection<string> expected, IReadOnlyCollection<string> actual, int limit = 12)
        {
            var result = new List<string>();

            foreach (var line in expected.Except(actual).Concat(actual.Except(expected)).OrderBy(l => l, StringComparer.Ordinal).Take(limit))
                result.Add(expected.Contains(line) ? $"only in fresh: {line}" : $"only in re-leveled: {line}");

            return result;
        }

        /// <summary>
        /// The largest numeric gap between two fingerprints for lines of one key, with the key and both values ("none" when every shared number
        /// is equal). The size of a drift, where <see cref="Differences"/> says only that there is one.
        /// </summary>
        internal static (double Gap, string Description) WorstGap(IEnumerable<string> expected, IEnumerable<string> actual)
        {
            var fresh = expected.Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
            var worst = (Gap: 0.0, Description: "none");

            foreach (var parts in actual.Select(l => l.Split('=', 2)).Where(p => p.Length == 2))
            {
                if (fresh.TryGetValue(parts[0], out var other)
                    && double.TryParse(other, NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
                    && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var b)
                    && Math.Abs(a - b) > worst.Gap)
                    worst = (Math.Abs(a - b), $"{parts[0]}: fresh {other}, re-leveled {parts[1]}");
            }

            return worst;
        }

        /// <summary>The KINDS of line that differ, with the part, skill or attribute name folded out ("BodyPart.*.DVal"), so a restamp that compounds a value shows up by name.</summary>
        internal static IEnumerable<string> DifferingKinds(IReadOnlyCollection<string> expected, IReadOnlyCollection<string> actual) =>
            expected.Except(actual).Concat(actual.Except(expected))
                .Select(line => System.Text.RegularExpressions.Regex.Replace(line.Split('=')[0], @"^(BodyPart|Skill|Attribute|Vital)\.\w+\.", "$1.*."))
                .Distinct();

        private static string Format(object value) => value switch
        {
            float f => f.ToString("R", CultureInfo.InvariantCulture),
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        };

        private static void Dump<K, V>(List<string> lines, string kind, IDictionary<K, V> dictionary)
        {
            if (dictionary == null)
                return;

            foreach (var kvp in dictionary)
                lines.Add($"{kind}.{kvp.Key}={Format(kvp.Value)}");
        }

        private static void DumpObjects<K, V>(List<string> lines, string kind, IDictionary<K, V> dictionary)
        {
            if (dictionary == null)
                return;

            foreach (var kvp in dictionary)
            {
                if (kvp.Value == null)
                {
                    lines.Add($"{kind}.{kvp.Key}=null");
                    continue;
                }

                // every public scalar of the entity, so a field added to PropertiesBodyPart later is compared without a test edit
                foreach (var property in kvp.Value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => p.GetIndexParameters().Length == 0 && (p.PropertyType.IsPrimitive || p.PropertyType.IsEnum || p.PropertyType == typeof(string))))
                    lines.Add($"{kind}.{kvp.Key}.{property.Name}={Format(property.GetValue(kvp.Value))}");
            }
        }
    }
}
