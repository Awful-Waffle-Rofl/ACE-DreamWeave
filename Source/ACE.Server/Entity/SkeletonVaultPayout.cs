using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;

namespace ACE.Server.Entity
{
    /// <summary>
    /// The Skeleton Vault hoard roll: pure arithmetic over an injected inclusive random draw, no live world. The vault is a
    /// fixed payout (counts below), one guaranteed random Perennial dye, plus a one-in-three chance of one reissued Tier 4 rare.
    /// </summary>
    public static class SkeletonVaultPayout
    {
        public const uint VaultWcid = 1008900, DriftLockWcid = 1008901, MmdWcid = 20630, PromissoryNoteWcid = 43901;
        public const uint FirstReissueRareWcid = 1008400, LastReissueRareWcid = 1008427;

        public const int HammersMin = 4, HammersMax = 8, FoolproofMin = 1, FoolproofMax = 3, FibersMin = 2, FibersMax = 5,
                         PatternsMin = 1, PatternsMax = 2, MmdMin = 10, MmdMax = 50, PromissoryMin = 10, PromissoryMax = 50, RarePercent = 33;

        /// <summary>The fork Perennial dyes (primary, full and Olthoi shell), Content/sql/weenies/1008650-1008665.</summary>
        public const uint FirstForkDyeWcid = 1008650, LastForkDyeWcid = 1008665;

        /// <summary>
        /// The guaranteed dye: one uniform pick of every Perennial dye, the nine working retail ones plus the sixteen fork ones
        /// (owner ruling 2026-12-06: all Perennials, retail + fork).
        /// </summary>
        public static readonly IReadOnlyList<uint> DyeWcids = PerennialDyes.RetailPerennialWcids
            .Concat(Enumerable.Range((int)FirstForkDyeWcid, (int)(LastForkDyeWcid - FirstForkDyeWcid + 1)).Select(w => (uint)w))
            .ToArray();

        /// <summary>Green Jade, Obsidian, Tourmaline and Amethyst Hammers, read from the forge's material table.</summary>
        public static readonly IReadOnlyList<uint> HammerWcids = new[]
        {
            SalvageForge.MaterialTable[MaterialType.GreenJade].HammerWcid,
            SalvageForge.MaterialTable[MaterialType.Obsidian].HammerWcid,
            SalvageForge.MaterialTable[MaterialType.Tourmaline].HammerWcid,
            SalvageForge.MaterialTable[MaterialType.Amethyst].HammerWcid,
        };

        public sealed class Roll
        {
            public List<uint> Hammers = new List<uint>();
            public List<uint> Foolproofs = new List<uint>();
            public int DriftLocks = 1;
            public int Fibers;
            public int Patterns;
            public int Mmd;
            public int PromissoryNotes;
            public uint? ReissueRare;
            /// <summary>Always set by RollPayout; null only on a hand-built roll.</summary>
            public uint? Dye;
        }

        public static Roll RollPayout(Func<int, int, int> nextInclusive)
        {
            var roll = new Roll();

            var hammers = nextInclusive(HammersMin, HammersMax);
            for (var i = 0; i < hammers; i++)
                roll.Hammers.Add(HammerWcids[nextInclusive(0, HammerWcids.Count - 1)]);

            var foolproofs = nextInclusive(FoolproofMin, FoolproofMax);
            for (var i = 0; i < foolproofs; i++)
                roll.Foolproofs.Add(ThreadDungeons.FoolproofSalvage.PickRandom(nextInclusive));

            roll.Fibers = nextInclusive(FibersMin, FibersMax);
            roll.Patterns = nextInclusive(PatternsMin, PatternsMax);
            roll.Mmd = nextInclusive(MmdMin, MmdMax);
            roll.PromissoryNotes = nextInclusive(PromissoryMin, PromissoryMax);

            if (nextInclusive(1, 100) <= RarePercent)
                roll.ReissueRare = (uint)nextInclusive((int)FirstReissueRareWcid, (int)LastReissueRareWcid);

            // Drawn last so every earlier draw keeps its place in the stream.
            roll.Dye = DyeWcids[nextInclusive(0, DyeWcids.Count - 1)];

            return roll;
        }
    }
}
