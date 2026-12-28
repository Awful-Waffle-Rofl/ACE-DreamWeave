using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

using ACE.Entity;

using log4net;

namespace ACE.Server.TestYourMight
{
    /// <summary>
    /// One character the world event judged a reward qualifier. AccountId and Ip come from the run's participation
    /// record when the character has one, else 0 and null (a presence-only qualifier has no record; the contest roster
    /// reads the live session for those, as the Weave Cache claim does).
    /// </summary>
    public sealed record TymQualifier(uint Guid, uint AccountId, string Ip);

    /// <summary>
    /// The snapshot a finished world event hands the contest system: where it happened, how far the contest area reaches,
    /// and who qualified. <see cref="Anchor"/> is a private copy, so the event cannot move it afterwards. <see cref="Rewards"/>
    /// is true for an event hand-off (the contest pays crates) and is false for an admin-started contest.
    /// </summary>
    public sealed record TymHandoff(uint RunId, Position Anchor, float Radius, IReadOnlyList<TymQualifier> Qualifiers, bool Rewards);

    /// <summary>
    /// The one-slot mailbox between the world event and the contest manager. <see cref="Offer"/> never blocks and never
    /// touches a world object, so it is safe from <c>WorldEvent.Finish</c> on any thread, including a command thread
    /// running under <c>WorldEventManager.sync</c>. A newer offer replaces one nobody has taken yet.
    /// </summary>
    public static class TymInbox
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        private sealed class Slot
        {
            public TymHandoff Handoff;
            public DateTime OfferedUtc;
        }

        private static Slot slot;

        public static void Offer(TymHandoff h)
        {
            if (h == null)
                return;

            var replaced = Interlocked.Exchange(ref slot, new Slot { Handoff = h, OfferedUtc = DateTime.UtcNow });

            if (replaced != null)
                log.Warn($"[TYM] hand-off for run {h.RunId} replaced an untaken hand-off for run {replaced.Handoff.RunId}");
        }

        public static bool TryTake(out TymHandoff h) => TryTake(out h, out _);

        /// <summary>Takes the offer and says when it was made (UTC), so the manager can drop a stale anchor.</summary>
        public static bool TryTake(out TymHandoff h, out DateTime offeredUtc)
        {
            var taken = Interlocked.Exchange(ref slot, null);
            h = taken?.Handoff;
            offeredUtc = taken?.OfferedUtc ?? default;
            return h != null;
        }

        internal static void ClearForTest() => Interlocked.Exchange(ref slot, null);
    }
}
