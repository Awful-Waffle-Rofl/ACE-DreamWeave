using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// Quest prerequisites (design 4.1): the one server-side notion of "locked" and the walk that names the quest to do first.
    /// <c>requires</c> is the single gate and is evaluated here at run start 0 (a prerequisite is about the past, never the target's own
    /// repeat.resetOn run); <c>requiresGuides</c> only feeds <see cref="Direct"/> and <see cref="FirstOpen"/>, which are display. Pure.
    /// </summary>
    public static class QuestPrerequisites
    {
        /// <summary>Depth cap of <see cref="FirstOpen"/> (design 4.1 and 4.7 edge 4).</summary>
        public const int MaxDepth = 8;

        /// <summary>How a linked guide reads to the walk: the player can do it now, has finished it, or is blocked by its own prerequisites.</summary>
        public enum LinkState
        {
            Open,
            Complete,
            Locked,
        }

        /// <summary>reqHold: every <c>requires</c> condition holds, evaluated with run start 0. True when the guide has none.</summary>
        public static bool Holds(QuestGuide g, IQuestTrackerFacts facts)
        {
            foreach (var r in g.Requires)
                if (!QuestTrackerEvaluator.Holds(r, facts, 0))
                    return false;

            return true;
        }

        /// <summary>Locked = !reqHold &amp;&amp; (!Started || Complete). An in-progress run is never locked; a complete repeatable guide can be.</summary>
        public static bool IsLocked(bool holds, bool started, bool complete) => !holds && (!started || complete);

        /// <summary>The same rule over the facts: evaluates the guide only when the gate fails.</summary>
        public static bool IsLocked(QuestGuide g, IQuestTrackerFacts facts)
        {
            if (Holds(g, facts))
                return false;

            var ev = QuestTrackerEvaluator.Evaluate(g, facts, false, includeEarnsStamp: false);
            return IsLocked(false, ev.Started, ev.Complete);
        }

        /// <summary>
        /// The guide the character's primary-quest value holds as latched done (<c>v1|id|done</c>), or null. The walk treats that guide as Complete, as the
        /// status record the client walks over does, so the refusal text and the client name the same guide.
        /// </summary>
        public static string LatchedDoneId(string primaryValue)
            => QuestTrackerPrimary.Parse(primaryValue, out var id, out var done) == PrimaryKind.Quest && done ? id : null;

        private static bool IsLatched(QuestGuide g, string latchedDoneId)
            => latchedDoneId != null && string.Equals(g.Id, latchedDoneId, StringComparison.OrdinalIgnoreCase);

        /// <summary>The state of a linked guide for the walk, over the facts. <paramref name="latchedDoneId"/> is a guide whose completion is latched (counts as Complete).</summary>
        public static LinkState StateOf(QuestGuide g, IQuestTrackerFacts facts, string latchedDoneId = null)
        {
            var ev = QuestTrackerEvaluator.Evaluate(g, facts, IsLatched(g, latchedDoneId), includeEarnsStamp: false);

            // The walk tests Complete before Locked (a complete repeatable guide that re-locked still reads Complete here).
            if (ev.Complete)
                return LinkState.Complete;

            return IsLocked(Holds(g, facts), ev.Started, false) ? LinkState.Locked : LinkState.Open;
        }

        /// <summary>
        /// direct(X) = the first requiresGuides entry that is in the catalog and not Complete, else the first one in the catalog, else null.
        /// <paramref name="find"/> returns the loaded guide for an id, or null; <paramref name="isComplete"/> is the linked guide's Complete flag.
        /// </summary>
        public static QuestGuide Direct(QuestGuide x, Func<string, QuestGuide> find, Func<QuestGuide, bool> isComplete)
        {
            QuestGuide firstInCatalog = null;

            foreach (var id in x.RequiresGuides)
            {
                var p = find(id);

                if (p == null)
                    continue;

                firstInCatalog ??= p;

                if (!isComplete(p))
                    return p;
            }

            return firstInCatalog;
        }

        /// <summary>
        /// firstOpen(X): the first guide the player can do now on the way to X, or null.
        /// <code>
        /// firstOpen(X, visited):
        ///   for id in X.requiresGuides (file order):
        ///     P = catalog[id]; skip if missing, in visited, or P is Complete
        ///     if P is Locked: r = firstOpen(P, visited + P); if r: return r; continue
        ///     return P
        ///   return null
        /// </code>
        /// Depth cap <see cref="MaxDepth"/>; X itself starts in the visited set.
        /// </summary>
        public static QuestGuide FirstOpen(QuestGuide x, Func<string, QuestGuide> find, Func<QuestGuide, LinkState> stateOf)
            => FirstOpen(x, find, stateOf, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { x.Id }, 0);

        private static QuestGuide FirstOpen(QuestGuide x, Func<string, QuestGuide> find, Func<QuestGuide, LinkState> stateOf, HashSet<string> visited, int depth)
        {
            if (depth >= MaxDepth)
                return null;

            foreach (var id in x.RequiresGuides)
            {
                var p = find(id);

                if (p == null || visited.Contains(p.Id))
                    continue;

                var state = stateOf(p);

                if (state == LinkState.Complete)
                    continue;

                if (state == LinkState.Locked)
                {
                    var r = FirstOpen(p, find, stateOf, new HashSet<string>(visited, StringComparer.OrdinalIgnoreCase) { p.Id }, depth + 1);

                    if (r != null)
                        return r;

                    continue;
                }

                return p;
            }

            return null;
        }

        /// <summary>The longest chat line the tracker sends (the same clip as <see cref="QuestTrackerCommandService.Clip"/>).</summary>
        private static string ClipLine(string s) => QuestTrackerCommandService.Clip(s);

        /// <summary>
        /// The refusal line for tracking a Locked guide (design 4.5), or null when the guide is not Locked (an in-progress guide never is).
        /// <list type="bullet">
        /// <item>first open link differs from the direct one: "X needs D first. Start with F: /quest track F-id."</item>
        /// <item>the direct link is itself open: "X needs D first: /quest track D-id."</item>
        /// <item>no link in the catalog: "X needs an earlier quest first."</item>
        /// <item>a direct link with nothing open behind it (all complete, or a locked chain with no open link): "X needs D first."</item>
        /// </list>
        /// The last form is not in the design's three lines; it is the same sentence without a command that would not work.
        /// </summary>
        public static string RefusalLine(QuestGuide g, QuestGuideCatalog catalog, IQuestTrackerFacts facts, string latchedDoneId = null)
        {
            if (g == null || !IsLocked(g, facts))
                return null;

            var direct = Direct(g, catalog, facts, latchedDoneId);

            if (direct == null)
                return ClipLine($"{g.Title} needs an earlier quest first.");

            var first = FirstOpen(g, catalog, facts, latchedDoneId);

            if (first != null && !string.Equals(first.Id, direct.Id, StringComparison.Ordinal))
                return ClipLine($"{g.Title} needs {direct.Title} first. Start with {first.Title}: /quest track {first.Id}.");

            if (StateOf(direct, facts, latchedDoneId) == LinkState.Open)
                return ClipLine($"{g.Title} needs {direct.Title} first: /quest track {direct.Id}.");

            return ClipLine($"{g.Title} needs {direct.Title} first.");
        }

        /// <summary>The "Not open yet" note /quest next adds for a tracked guide that is Locked, or null.</summary>
        public static string NotOpenYetLine(QuestGuide g, QuestGuideCatalog catalog, IQuestTrackerFacts facts, string latchedDoneId = null)
        {
            if (g == null || !IsLocked(g, facts))
                return null;

            var direct = Direct(g, catalog, facts, latchedDoneId);
            return ClipLine(direct == null ? "Not open yet: needs an earlier quest first." : $"Not open yet: needs {direct.Title} first.");
        }

        /// <summary>What /quest log puts after "locked": the direct prerequisite's title, or "an earlier quest". Null when the guide is not Locked.</summary>
        public static string LogNeeds(QuestGuide g, QuestGuideCatalog catalog, IQuestTrackerFacts facts, string latchedDoneId = null)
        {
            if (g == null || !IsLocked(g, facts))
                return null;

            return Direct(g, catalog, facts, latchedDoneId)?.Title ?? "an earlier quest";
        }

        /// <summary>Direct over a live catalog and a character.</summary>
        public static QuestGuide Direct(QuestGuide x, QuestGuideCatalog catalog, IQuestTrackerFacts facts, string latchedDoneId = null)
            => Direct(x, id => catalog.Get(id), p => StateOf(p, facts, latchedDoneId) == LinkState.Complete);

        /// <summary>FirstOpen over a live catalog and a character.</summary>
        public static QuestGuide FirstOpen(QuestGuide x, QuestGuideCatalog catalog, IQuestTrackerFacts facts, string latchedDoneId = null)
            => FirstOpen(x, id => catalog.Get(id), p => StateOf(p, facts, latchedDoneId));
    }
}
