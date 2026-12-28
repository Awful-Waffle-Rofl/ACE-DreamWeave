using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using ACE.Common;
using ACE.Entity.Models;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Fighting Mules (owner ruling 2026-12-17): the buffs a combat mule carried when it despawned, kept so the SAME account's next
    /// summon of the SAME form wears them again for what is left of their duration. IN MEMORY ONLY: a server restart clears the lot
    /// (owner ruling), and nothing here is written to a database.
    ///
    /// KEY: (account id, look wcid), not <see cref="MuleLevelStore"/>'s shared progress key, so a Drudge form's buffs never reach the account's
    /// Lugian and another account never gets them.
    ///
    /// WHAT IS KEPT (<see cref="Select"/>): a spell enchantment that is beneficial, timed and still running. NOT kept: an entry the mule
    /// cast on ITSELF (its own book re-casts those on spawn anyway), a permanent entry (Duration below 0: an equip effect, re-created
    /// by the wielded item), an item or cooldown entry (spell id above short.MaxValue, the same cut Creature.RemoveAllEnchantments
    /// makes), and a harmful one (a debuff or DoT is not a buff; a fresh mule starts clean of them). Class-ability pet buffs never
    /// reach a mule in the first place (design rule 12).
    ///
    /// TIME: a saved buff keeps an ABSOLUTE expiry (wall clock, <see cref="Now"/>), so time runs while the mule is dismissed. On a
    /// resummon the buff comes back with duration = expiry - now; one already expired is dropped. DEATH: ACE does not clear a
    /// creature's enchantments when it dies, so a dead mule's buffs are snapshotted like any other end and come back on the resummon.
    /// Vitals are NOT kept: a resummoned mule spawns at full health as before.
    ///
    /// THREADING: summons run on the owner's landblock thread and despawns on the mule's, so the table is a ConcurrentDictionary and
    /// every value is an immutable array replaced whole.
    /// </summary>
    public static class MuleBuffStore
    {
        /// <summary>One saved buff: the registry row as it was (cloned) and the wall-clock second it runs out.</summary>
        internal sealed class SavedBuff
        {
            public PropertiesEnchantmentRegistry Row;
            public double ExpiresAt;

            /// <summary>True for a buff that landed on the mule's wielded melee weapon (the Blood Drinker / Heart Seeker / Defender weapon redirect), not on the mule.</summary>
            public bool OnWeapon;
        }

        private static readonly ConcurrentDictionary<(uint Account, uint Form), SavedBuff[]> saved = new();

        /// <summary>Test seam: the wall clock, unix seconds. Production is <see cref="Time.GetUnixTime"/>.</summary>
        internal static Func<double> Now = Time.GetUnixTime;

        /// <summary>
        /// The rows of <paramref name="live"/> that are worth keeping across a despawn (see the class comment). <paramref name="muleGuid"/> is
        /// the dying mule's own guid: an entry it cast on itself carries it as the caster.
        /// </summary>
        internal static List<PropertiesEnchantmentRegistry> Select(IEnumerable<PropertiesEnchantmentRegistry> live, uint muleGuid)
        {
            var kept = new List<PropertiesEnchantmentRegistry>();

            if (live == null)
                return kept;

            foreach (var row in live)
            {
                if (row == null || row.CasterObjectId == muleGuid)
                    continue;

                if (row.Duration <= 0 || row.SpellId <= 0 || row.SpellId > short.MaxValue)
                    continue;

                if ((row.StatModType & ACE.Entity.Enum.EnchantmentTypeFlags.Beneficial) == 0)
                    continue;

                if (row.Duration + row.StartTime <= 0)
                    continue;

                kept.Add(row);
            }

            return kept;
        }

        /// <summary>
        /// Replaces the account's saved buffs for <paramref name="form"/> with <paramref name="live"/>'s kept rows (an empty selection
        /// clears the entry) and sweeps every expired key out of the table (<see cref="Sweep"/>). Rows are cloned; the expiry is <c>now + Duration + StartTime</c> (StartTime counts back from 0).
        /// </summary>
        internal static void Save(uint account, uint form, IEnumerable<PropertiesEnchantmentRegistry> live, uint muleGuid,
            IEnumerable<PropertiesEnchantmentRegistry> liveOnWeapon = null)
        {
            if (account == 0)
                return;

            var now = Now();

            // a weapon-landed buff follows the same rules as the mule's own (beneficial, timed, running, not self-cast); it is kept apart
            // so the resummon puts it back on the new weapon
            var buffs = Select(live, muleGuid)
                .Select(row => new SavedBuff { Row = Clone(row), ExpiresAt = now + row.Duration + row.StartTime })
                .Concat(Select(liveOnWeapon, muleGuid)
                    .Select(row => new SavedBuff { Row = Clone(row), ExpiresAt = now + row.Duration + row.StartTime, OnWeapon = true }))
                .ToArray();

            // a key with nothing left to keep is dropped, never stored as an empty list
            if (buffs.Length == 0)
                saved.TryRemove((account, form), out _);
            else
                saved[(account, form)] = buffs;

            Sweep(now);
        }

        /// <summary>
        /// Drops every key whose buffs have ALL expired by <paramref name="now"/>. Run on each save (a despawn: rare, and the table holds only
        /// accounts that have a mule's buffs waiting), so an account that never summons that form again does not keep its dead rows until
        /// the next restart. The compare-remove only drops the exact list it inspected, so a save that raced in with a fresh list survives.
        /// </summary>
        private static void Sweep(double now)
        {
            foreach (var entry in saved)
            {
                if (entry.Value.All(b => b.ExpiresAt <= now))
                    ((ICollection<KeyValuePair<(uint Account, uint Form), SavedBuff[]>>)saved).Remove(entry);
            }
        }

        /// <summary>
        /// The account's saved, still-unexpired buffs for <paramref name="form"/>, as registry rows ready to add to a fresh mule: the
        /// original duration, with StartTime set so exactly <c>expiry - now</c> seconds remain. Removes the entry (the new mule holds them
        /// now, and saves them again when it ends). Rows in ascending layer order. Empty when there is nothing.
        /// </summary>
        internal static List<PropertiesEnchantmentRegistry> Take(uint account, uint form) => Take(account, form, out _);

        /// <summary>As <see cref="Take(uint, uint)"/>, with the buffs that were on the mule's weapon returned apart in <paramref name="onWeapon"/>.</summary>
        internal static List<PropertiesEnchantmentRegistry> Take(uint account, uint form, out List<PropertiesEnchantmentRegistry> onWeapon)
        {
            var result = new List<PropertiesEnchantmentRegistry>();
            onWeapon = new List<PropertiesEnchantmentRegistry>();

            if (account == 0 || !saved.TryRemove((account, form), out var buffs))
                return result;

            var weaponRows = onWeapon;

            var now = Now();

            foreach (var buff in buffs.OrderBy(b => b.Row.LayerId))
            {
                var remaining = buff.ExpiresAt - now;

                if (remaining <= 0)
                    continue;

                var row = Clone(buff.Row);
                row.StartTime = Math.Min(0.0, remaining - row.Duration);
                (buff.OnWeapon ? weaponRows : result).Add(row);
            }

            return result;
        }

        /// <summary>How many buffs are saved for the key (any state). Test and diagnostics only.</summary>
        internal static int SavedCount(uint account, uint form) => saved.TryGetValue((account, form), out var buffs) ? buffs.Length : 0;

        internal static void ResetForTests()
        {
            saved.Clear();
            Now = Time.GetUnixTime;
        }

        private static PropertiesEnchantmentRegistry Clone(PropertiesEnchantmentRegistry row) => new PropertiesEnchantmentRegistry
        {
            EnchantmentCategory = row.EnchantmentCategory,
            SpellId = row.SpellId,
            LayerId = row.LayerId,
            HasSpellSetId = row.HasSpellSetId,
            SpellCategory = row.SpellCategory,
            PowerLevel = row.PowerLevel,
            StartTime = row.StartTime,
            Duration = row.Duration,
            CasterObjectId = row.CasterObjectId,
            DegradeModifier = row.DegradeModifier,
            DegradeLimit = row.DegradeLimit,
            LastTimeDegraded = row.LastTimeDegraded,
            StatModType = row.StatModType,
            StatModKey = row.StatModKey,
            StatModValue = row.StatModValue,
            SpellSetId = row.SpellSetId,
        };
    }
}
