using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// The quest log (the reply to a Request op 4): one page of the catalog, ordered by title. Pure over the facts.
    /// Eligibility here is "could the random picker offer it" minus the picker's own session state (current primary, skip list).
    /// </summary>
    public static class QuestTrackerLog
    {
        /// <summary>Entries per page; the same page size the /quest log chat list uses.</summary>
        public const int PageSize = 10;

        /// <summary>One page of the ordered catalog: the clamped page index, the page count and the guides on the page.</summary>
        public readonly record struct Selection(int Index, int Pages, IReadOnlyList<QuestGuide> Guides);

        /// <summary>Which guides a page holds (title order, never more than the wire carries). Cheap: it reads no facts.</summary>
        public static Selection Select(IReadOnlyList<QuestGuide> guides, int page, int pageSize = PageSize)
        {
            if (guides == null || guides.Count == 0)
                return new Selection(0, 0, Array.Empty<QuestGuide>());

            pageSize = Math.Max(1, pageSize);

            var ordered = guides
                .OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var pages = (ordered.Count + pageSize - 1) / pageSize;
            var index = Math.Min(Math.Max(page, 0), pages - 1);

            // Never more than the wire carries, however large the page size a caller asks for.
            return new Selection(index, pages, ordered.Skip(index * pageSize).Take(Math.Min(pageSize, QuestTrackerWire.MaxLogEntries)).ToList());
        }

        /// <summary>
        /// The whole catalog as one page (the reply to op List): page 0 of 1, title order, at most <see cref="QuestTrackerWire.MaxLogEntries"/>
        /// entries. An empty catalog is the empty log.
        /// </summary>
        public static QuestLogPageView BuildAll(IReadOnlyList<QuestGuide> guides, IQuestTrackerFacts facts, string primaryId, bool primaryDone = false)
        {
            var selected = Select(guides, 0, QuestTrackerWire.MaxLogEntries);

            if (selected.Pages == 0)
                return QuestLogPageView.Empty;

            return new QuestLogPageView(0, 1, selected.Guides.Select(g => Entry(g, facts, primaryId, primaryDone)).ToList());
        }

        public static QuestLogPageView BuildPage(IReadOnlyList<QuestGuide> guides, IQuestTrackerFacts facts, string primaryId, int page, int pageSize = PageSize, bool primaryDone = false)
        {
            var selected = Select(guides, page, pageSize);

            if (selected.Pages == 0)
                return QuestLogPageView.Empty;

            var entries = new List<QuestLogEntryView>();

            foreach (var g in selected.Guides)
                entries.Add(Entry(g, facts, primaryId, primaryDone));

            return new QuestLogPageView((ushort)selected.Index, (ushort)Math.Min(selected.Pages, ushort.MaxValue), entries);
        }

        public static QuestLogEntryView Entry(QuestGuide g, IQuestTrackerFacts facts, string primaryId, bool primaryDone = false)
        {
            var isPrimary = primaryId != null && string.Equals(primaryId, g.Id, StringComparison.OrdinalIgnoreCase);
            var ev = QuestTrackerEvaluator.Evaluate(g, facts, isPrimary && primaryDone, includeEarnsStamp: false);
            var flags = (QuestLogFlags)0;

            if (primaryId != null && string.Equals(primaryId, g.Id, StringComparison.OrdinalIgnoreCase))
                flags |= QuestLogFlags.Primary;
            if (ev.Started)
                flags |= QuestLogFlags.Started;
            if (ev.Complete)
                flags |= QuestLogFlags.Complete;
            if (ev.Cooldown)
                flags |= QuestLogFlags.Cooldown;
            if (g.Exclusive)
                flags |= QuestLogFlags.Exclusive;
            if (IsEligible(g, facts))
                flags |= QuestLogFlags.Eligible;

            return new QuestLogEntryView(flags, QuestEvaluation.TierOf(g.Tier),
                (ushort)Math.Clamp(g.Level?.Min ?? 0, 0, ushort.MaxValue), (ushort)Math.Clamp(g.Level?.Max ?? 0, 0, ushort.MaxValue),
                ev.AvailableAtUnix, g.Id, g.Title,
                QuestKindResolver.Resolve(g, facts),
                QuestKindResolver.MaxSolvesReached(g, facts) ? QuestLogFlags2.MaxSolvesReached : 0);
        }

        /// <summary>
        /// Design 2.5, owner decision "min gate + recommended weight": tier A or B with a level.min, level at or above the min (there is no
        /// level.max gate: a quest stays offered above its max), the complete stamp can be solved and is not at its
        /// solve limit, the guide is not out of season (<see cref="QuestSeason"/>), and every requires condition holds.
        /// </summary>
        public static bool IsEligible(QuestGuide g, IQuestTrackerFacts facts)
        {
            if (g.Tier == QuestGuideTier.C || g.Level?.Min is not int min)
                return false;

            if (facts.Level < min)
                return false;

            var stamp = QuestTrackerEvaluator.CooldownStamp(g);

            if (stamp != null)
            {
                var next = facts.GetNextSolveUnix(stamp);

                if (next == null || next.Value > facts.NowUnix || facts.IsMaxSolves(stamp))
                    return false;
            }

            // Out of season (the event is not On and the run is not in progress) is not eligible: the one rule is QuestSeason.OutOfSeason. This also clears the
            // Eligible bit the log and the status carry. An in-progress run is never gated.
            if (QuestSeason.OutOfSeason(g, facts))
                return false;

            // Prerequisites are about the past: run start 0, never the target's own repeat.resetOn (design 4.1).
            return QuestPrerequisites.Holds(g, facts);
        }
    }
}
