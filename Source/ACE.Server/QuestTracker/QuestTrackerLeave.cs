using System;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// Untrack on leave (guide field <c>untrackOnLeave</c>, a landblockSets key). A quest tied to an area, such as the Training Academy,
    /// stops being the primary quest once the player is outside it. Checked only when the player's landblock changes, and once at the
    /// first look after login, so a character who left before this shipped is cleared too. It never fires inside the set.
    ///
    /// A guide with this field cannot be tracked from outside its set: Random skips it and Track refuses it ("can only be tracked inside
    /// its area"). Writing the primary re-arms the check (<see cref="Invalidate"/>) as a backstop for any other path.
    ///
    /// CHAINING. When the guide has <c>next: {on: leave}</c> and the chain resolver names a guide for this landblock
    /// (<see cref="QuestTrackerChain"/>), the check starts that guide instead of clearing the primary. Without a chain it clears as before.
    ///
    /// A check that finds the tracker disabled, no primary, or no such guide (an unloaded catalog) is spent: it is not retried until the
    /// next landblock change or <see cref="Invalidate"/>. That is deliberate, so a disabled tracker costs no per-tick lookup.
    /// </summary>
    public sealed class QuestTrackerLeave
    {
        private int landblock = -1;

        /// <summary>Everything a check reads or does, so it runs without a Player in tests.</summary>
        public sealed class Environment
        {
            public Func<string> ReadPrimary { get; init; }
            public Action ClearPrimary { get; init; }

            /// <summary>
            /// The primary value of the guide to start in place of clearing, for (the guide left, the landblock now stood in); null for none.
            /// Null delegate = no chaining (the setting off, or a caller that never chains).
            /// </summary>
            public Func<QuestGuide, ushort, string> Next { get; init; }

            /// <summary>Writes the chained primary (the same writer as any other primary change, so the completion row and the re-track rule apply).</summary>
            public Action<string> TrackNext { get; init; }

            /// <summary>The character's level, for the under-level chat line. Null = the line is never said.</summary>
            public Func<int> Level { get; init; }
            public Action<string> Say { get; init; }

            /// <summary>Asks the web feed (when there is one) to resend. Null for a desktop player.</summary>
            public Action Resync { get; init; }

            public Func<QuestGuideCatalog> Catalog { get; init; } = () => QuestGuideCatalog.Current;
            public Func<bool> Enabled { get; init; } = QuestTrackerReplies.IsEnabled;
        }

        /// <summary>Forgets the last landblock, so the next <see cref="Tick"/> checks again (the primary was just written).</summary>
        public void Invalidate() => landblock = -1;

        /// <summary>True when this guide is tied to an area and <paramref name="landblockId"/> is outside it.</summary>
        public static bool HasLeft(QuestGuide guide, ushort landblockId)
        {
            if (guide?.UntrackOnLeave == null || !guide.LandblockSets.TryGetValue(guide.UntrackOnLeave, out var set) || set.Count == 0)
                return false;

            foreach (var lb in set)
                if (lb == landblockId)
                    return false;

            return true;
        }

        /// <summary>Called every tick with the player's landblock; does work only on the first call and when the landblock changes. True when it cleared the primary or chained to another guide.</summary>
        public bool Tick(ushort landblockId, Environment env)
        {
            if (landblock == landblockId)
                return false;

            landblock = landblockId;

            if (!env.Enabled())
                return false;

            if (QuestTrackerPrimary.Parse(env.ReadPrimary(), out var id, out var latched) != PrimaryKind.Quest)
                return false;

            var guide = env.Catalog().Get(id);

            if (!HasLeft(guide, landblockId))
                return false;

            var next = guide.Next?.On == QuestGuideNextOn.Leave && env.Next != null && env.TrackNext != null ? env.Next(guide, landblockId) : null;

            if (next != null && QuestTrackerPrimary.Parse(next, out var nextId) == PrimaryKind.Quest && env.Catalog().Get(nextId) is { } target)
            {
                env.TrackNext(next);
                env.Resync?.Invoke();

                foreach (var line in QuestTrackerChain.Lines(guide, target, env.Level?.Invoke() ?? int.MaxValue, fromComplete: latched))
                    env.Say(line);

                return true;
            }

            env.ClearPrimary();
            env.Resync?.Invoke();
            env.Say($"{guide.Title}: no longer tracked (left the area).");
            return true;
        }
    }
}
