using System;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Fighting Mules: the pure level arithmetic behind <see cref="MuleLevelStore"/>. No I/O, no clock, no
    /// static state: the XP curve and the level ceiling are passed in, so every rule is unit-testable with a
    /// hand-checkable curve and the live callers pass
    /// <c>EnlightenmentXpCurve.GetTotalXPRequiredForLevel</c> and <c>EnlightenmentXpCurve.HardCeilingLevel</c>.
    /// </summary>
    internal static class MuleProgress
    {
        /// <summary>
        /// Adds <paramref name="award"/> XP to a mule at <paramref name="level"/> holding <paramref name="total"/>
        /// cumulative XP. A zero or negative award changes nothing. The total clamps to
        /// <c>totalFor(ceiling)</c> and the level never passes <paramref name="ceiling"/>.
        /// <c>Gained</c> is the number of levels crossed, which can be more than one for a large award.
        /// </summary>
        internal static (int Level, ulong Total, int Gained) Add(int level, ulong total, long award, Func<int, ulong> totalFor, int ceiling)
        {
            if (award <= 0)
                return (level, total, 0);

            var cap = totalFor(ceiling);

            // Both operands are non-negative here; the only overflow is a ulong sum, which clamps below.
            var next = unchecked(total + (ulong)award);

            if (next < total || next > cap)
                next = cap;

            var newLevel = level;

            while (newLevel < ceiling && next >= totalFor(newLevel + 1))
                newLevel++;

            return (newLevel, next, newLevel - level);
        }

        /// <summary>XP still needed for the next level; 0 at (or past) the ceiling.</summary>
        internal static ulong ToNext(int level, ulong total, Func<int, ulong> totalFor, int ceiling)
        {
            if (level >= ceiling)
                return 0;

            var need = totalFor(level + 1);

            return need > total ? need - total : 0;
        }
    }
}
