using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace ACE.Server.QuestStatus
{
    /// <summary>
    /// The outcome of one <see cref="QuestStatusEvaluator.Evaluate"/> call. Immutable; the dependency sets are the
    /// index's immutable sets, shared safely between callers.
    /// </summary>
    public sealed class QuestStatusResult
    {
        internal static readonly IReadOnlySet<string> NoQuests = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);
        internal static readonly IReadOnlySet<uint> NoWcids = ImmutableSortedSet<uint>.Empty;

        public QuestMarker Status { get; }

        /// <summary>
        /// When set, the unix time at which a quest cooldown expires and the status becomes <see cref="FlipStatus"/>
        /// with no other change. Only the earliest such flip is reported.
        /// </summary>
        public long? FlipAtUnix { get; }

        public QuestMarker? FlipStatus { get; }

        /// <summary>
        /// Every player quest name (comment-stripped, case-insensitive set) the NPC's reachable Use / Give / Refuse
        /// tree reads or writes. A change to any of them can change the status.
        /// </summary>
        public IReadOnlySet<string> QuestDependencies { get; }

        /// <summary>
        /// Every wcid the reachable tree depends on: the Give and Refuse set wcids plus the InqOwnsItems and
        /// TakeItems wcids. A change in the character's count of any of them can change the status.
        /// </summary>
        public IReadOnlySet<uint> WcidDependencies { get; }

        public QuestStatusResult(QuestMarker status, long? flipAtUnix, QuestMarker? flipStatus, IReadOnlySet<string> questDependencies, IReadOnlySet<uint> wcidDependencies)
        {
            Status = status;
            FlipAtUnix = flipAtUnix;
            FlipStatus = flipStatus;
            QuestDependencies = questDependencies ?? NoQuests;
            WcidDependencies = wcidDependencies ?? NoWcids;
        }
    }
}
