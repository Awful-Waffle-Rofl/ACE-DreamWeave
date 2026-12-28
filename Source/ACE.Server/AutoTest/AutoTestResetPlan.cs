using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.QuestTracker;

namespace ACE.Server.AutoTest
{
    /// <summary>
    /// The registry rows <c>/test reset quests</c> erases. Only rows a guide owns or reads: its ReferencedStamps, DetectorStamps,
    /// MarkStamps, LatchStamps and CompletionStamp (plus the same derived rows of its bound wrapped steps, which is what the
    /// tracker's own clean re-run erases). Never a whole-table wipe: system rows such as ClassAbility_* are not named by any guide
    /// and so can never be in the set. Pure over <see cref="QuestGuide"/>.
    /// </summary>
    internal static class AutoTestResetPlan
    {
        /// <summary>One guide's rows, distinct (ordinal ignore case), in a stable order: referenced, detector, mark, latch, completion, then bound guides'.</summary>
        public static IReadOnlyList<string> RowsFor(QuestGuide guide, IEnumerable<QuestGuide> boundGuides = null)
        {
            if (guide == null)
                throw new ArgumentNullException(nameof(guide));

            var rows = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void add(IEnumerable<string> names)
            {
                foreach (var name in names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                    if (seen.Add(name))
                        rows.Add(name);
            }

            add(guide.ReferencedStamps);
            add(guide.DetectorStamps);
            add(guide.MarkStamps);
            add(guide.LatchStamps);
            add(new[] { guide.CompletionStamp });

            // The bound guides' completion rows are never written, so only their step rows are listed.
            if (boundGuides != null)
                foreach (var b in boundGuides)
                {
                    add(b.DetectorStamps);
                    add(b.MarkStamps);
                    add(b.LatchStamps);
                }

            return rows;
        }

        /// <summary>The union over several guides, each guide's bound guides supplied by <paramref name="boundOf"/> (null: none).</summary>
        public static IReadOnlyList<string> RowsFor(IEnumerable<QuestGuide> guides, Func<QuestGuide, IEnumerable<QuestGuide>> boundOf = null)
        {
            var rows = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var g in guides)
                foreach (var name in RowsFor(g, boundOf?.Invoke(g)))
                    if (seen.Add(name))
                        rows.Add(name);

            return rows;
        }

        /// <summary>
        /// Resolves the guides a command names: every catalog guide for <paramref name="all"/>, else each id through <paramref name="find"/>.
        /// An id nothing matches is returned in <paramref name="unknown"/> and the plan is then not to be run.
        /// </summary>
        public static List<QuestGuide> Resolve(bool all, IReadOnlyList<string> ids, IEnumerable<QuestGuide> catalog, Func<string, QuestGuide> find, out List<string> unknown)
        {
            unknown = new List<string>();

            if (all)
                return catalog.ToList();

            var guides = new List<QuestGuide>();

            foreach (var id in ids)
            {
                var g = find(id);

                if (g == null)
                    unknown.Add(id);
                else if (!guides.Contains(g))
                    guides.Add(g);
            }

            return guides;
        }

        /// <summary>
        /// The teardown sequence over delegates, so its ORDER is testable without a Player: clear the tracked guide first (clearing a
        /// latched guide writes its completion row, which the erase must then see), erase each row the character holds, then resync the
        /// feed. Returns how many rows were held and erased. Never a whole-registry wipe: only the named rows are touched.
        /// </summary>
        public static int Run(IEnumerable<string> rows, Func<bool> hasPrimary, Action untrack, Func<string, bool> has, Action<string> erase, Action resync)
        {
            if (hasPrimary())
                untrack();

            var erased = 0;

            foreach (var row in rows)
            {
                if (!has(row))
                    continue;

                erase(row);
                erased++;
            }

            resync();
            return erased;
        }
    }
}
