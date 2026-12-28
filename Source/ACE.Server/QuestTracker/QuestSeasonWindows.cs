using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;

using log4net;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// The display windows of the seasonal guides of one catalog: guide id to <see cref="SeasonWindow"/>, read from each guide's <c>season.windowGenerator</c>
    /// weenie (a RealTime stopgap generator: PropertyInt 142 = 1, 143 start, 144 end, unix seconds). Resolved once per catalog instance, when the catalog
    /// snapshot is first built (boot, and again after <c>@questguides reload</c>, which swaps the instance), so a changed window is followed on the next
    /// reload or restart. What is kept is the STORED window; a reader that shows dates asks <see cref="InForce"/>, which applies the yearly repeat
    /// (<see cref="YearlyWindow"/>) to its own now. Stored here, beside the snapshot, never on the immutable <see cref="QuestGuide"/>. The window only labels
    /// the guide: the gate is the live event (<see cref="QuestSeason"/>).
    /// </summary>
    public sealed class QuestSeasonWindows
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>No windows (an all-year catalog).</summary>
        public static QuestSeasonWindows None { get; } = new QuestSeasonWindows(new Dictionary<string, SeasonWindow>(StringComparer.OrdinalIgnoreCase));

        private readonly IReadOnlyDictionary<string, SeasonWindow> byGuide;

        private QuestSeasonWindows(IReadOnlyDictionary<string, SeasonWindow> byGuide) => this.byGuide = byGuide;

        /// <summary>The stored window of the guide with this id, or null (not seasonal, no <c>windowGenerator</c>, or its values were refused).</summary>
        public SeasonWindow? Get(string guideId) => guideId != null && byGuide.TryGetValue(guideId, out var w) ? w : null;

        /// <summary>The guide's window in force at <paramref name="nowUnix"/> (<see cref="YearlyWindow.InForce"/>), or null as <see cref="Get"/>.</summary>
        public SeasonWindow? InForce(string guideId, long nowUnix)
        {
            if (Get(guideId) is not SeasonWindow w)
                return null;

            var (start, end) = YearlyWindow.InForce(w.StartUnix, w.EndUnix, nowUnix);
            return new SeasonWindow((uint)start, (uint)end);
        }

        /// <summary>The first moment after <paramref name="nowUnix"/> past which some window in force changes: the earliest end not yet passed, or <see cref="long.MaxValue"/>.</summary>
        public long ValidUntil(long nowUnix)
        {
            var until = long.MaxValue;

            foreach (var id in byGuide.Keys)
            {
                if (InForce(id, nowUnix) is SeasonWindow w && w.EndUnix >= nowUnix)
                    until = Math.Min(until, w.EndUnix);
            }

            return until;
        }

        public int Count => byGuide.Count;

        // ---- Resolve -----------------------------------------------------------------------------------------------------

        /// <summary>
        /// The pure resolution. A weenie is accepted only when PropertyInt 142 (GeneratorTimeType) is 1 (RealTime) and 0 &lt; 143 &lt; 144; anything else (no
        /// such weenie, the wrong time type, a window that is empty or reversed) calls <paramref name="warn"/> once for that guide and gives it no window.
        /// A guide with no <c>windowGenerator</c> is skipped silently: it shows no dates by design.
        /// </summary>
        public static QuestSeasonWindows Resolve(IEnumerable<QuestGuide> guides, Func<uint, Weenie> lookup, Action<string> warn = null)
        {
            var found = new Dictionary<string, SeasonWindow>(StringComparer.OrdinalIgnoreCase);

            foreach (var g in guides ?? Enumerable.Empty<QuestGuide>())
            {
                if (g.Season?.WindowGenerator is not int wcid || wcid <= 0)
                    continue;

                Weenie weenie;

                try
                {
                    weenie = lookup(unchecked((uint)wcid));
                }
                catch (Exception ex)
                {
                    warn?.Invoke($"{g.Id}: season.windowGenerator {wcid} could not be read ({ex.GetType().Name}); the guide shows no dates");
                    continue;
                }

                if (weenie == null)
                {
                    warn?.Invoke($"{g.Id}: season.windowGenerator {wcid} is not a weenie in the world database; the guide shows no dates");
                    continue;
                }

                var ints = weenie.PropertiesInt;
                var type = ints != null && ints.TryGetValue(PropertyInt.GeneratorTimeType, out var t) ? t : 0;
                var start = ints != null && ints.TryGetValue(PropertyInt.GeneratorStartTime, out var s) ? s : 0;
                var end = ints != null && ints.TryGetValue(PropertyInt.GeneratorEndTime, out var e) ? e : 0;

                if (type != (int)ACE.Entity.Enum.GeneratorTimeType.RealTime)
                {
                    warn?.Invoke($"{g.Id}: season.windowGenerator {wcid} has GeneratorTimeType {type}, not RealTime (1); the guide shows no dates");
                    continue;
                }

                if (start <= 0 || start >= end)
                {
                    warn?.Invoke($"{g.Id}: season.windowGenerator {wcid} has window {start}..{end}, which is not 0 < start < end; the guide shows no dates");
                    continue;
                }

                found[g.Id] = new SeasonWindow((uint)start, (uint)end);
            }

            return found.Count == 0 ? None : new QuestSeasonWindows(found);
        }

        // ---- per catalog instance ----------------------------------------------------------------------------------------

        private static readonly ConditionalWeakTable<QuestGuideCatalog, QuestSeasonWindows> cache = new();

        /// <summary>The production lookup: the world database's weenie cache. A cache miss reads the row once on the calling thread; null when the database is not up.</summary>
        private static Weenie ProductionLookup(uint wcid) => ACE.Database.DatabaseManager.World?.GetCachedWeenie(wcid);

        /// <summary>
        /// The windows of this catalog instance, resolved on the first ask and then kept for the life of the instance (the snapshot build asks first, so the
        /// snapshot and every chat line read the same values). <paramref name="lookup"/> is a test seam, honoured only by the call that resolves; the
        /// default is the world database. Warnings go to the server log. Never throws.
        /// </summary>
        public static QuestSeasonWindows For(QuestGuideCatalog catalog, Func<uint, Weenie> lookup = null)
        {
            if (catalog == null)
                return None;

            return cache.GetValue(catalog, c =>
            {
                try
                {
                    return Resolve(c.Guides, lookup ?? ProductionLookup, w => log.Warn($"[QUESTGUIDE] {w}"));
                }
                catch (Exception ex)
                {
                    log.Warn("[QUESTGUIDE] season windows could not be resolved; seasonal guides show no dates", ex);
                    return None;
                }
            });
        }
    }
}
