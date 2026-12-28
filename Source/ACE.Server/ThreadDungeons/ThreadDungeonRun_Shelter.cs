using System;

using ACE.Server.WorldEvents;

namespace ACE.Server.ThreadDungeons
{
    /// <summary>
    /// The World Event shelter's half of a run (WorldEvents/WorldEventShelter.cs): the time the run earned back while sheltered, and what
    /// the landblock heartbeat and the warning ladder read from the last tick. <see cref="ExpiresUtc"/> itself stays write-once; the
    /// run's real expiry is <see cref="EffectiveExpiresUtc"/>.
    /// </summary>
    public sealed partial class ThreadDungeonRun
    {
        /// <summary>The identity of the last shelter whose credit was taken (0 = none). Guarded by stateLock.</summary>
        private long shelterCreditedId;

        private TimeSpan shelterCredit;

        /// <summary>Guarded by stateLock. Stored by ThreadDungeonManager.Tick on the world thread, read by the landblock heartbeat.</summary>
        private TimeSpan? shelterHeldWindow;

        private DateTime? shelterCloseUtc;

        /// <summary>
        /// The time this run has been given back for the shelters that covered it, added once per shelter when the shelter closes
        /// (<see cref="TryApplyShelterCredit"/>). Zero for a run no shelter ever covered.
        /// </summary>
        public TimeSpan ShelterCredit { get { lock (stateLock) return shelterCredit; } }

        /// <summary>The run's real expiry: <see cref="ExpiresUtc"/> plus <see cref="ShelterCredit"/>. Every expiry decision reads this.</summary>
        public DateTime EffectiveExpiresUtc => ExpiresUtc + ShelterCredit;

        /// <summary>
        /// The expiry to SHOW a player or an admin at <paramref name="now"/>: <see cref="EffectiveExpiresUtc"/> plus the credit a shelter
        /// that is open right now has earned so far, so a countdown does not tick down on a run that cannot expire. Display only: every
        /// expiry decision reads <see cref="EffectiveExpiresUtc"/>.
        /// </summary>
        public DateTime DisplayExpiresUtc(DateTime now) => EffectiveExpiresUtc + WorldEventShelter.PendingCredit(this, now);

        /// <summary>
        /// Adds <paramref name="credit"/> to this run for the shelter <paramref name="shelterId"/>, once. A second call for the same (or
        /// an older) shelter changes nothing and returns false, so a tick that sees the closed shelter every second credits it once.
        /// </summary>
        public bool TryApplyShelterCredit(long shelterId, TimeSpan credit)
        {
            if (shelterId == 0)
                return false;

            lock (stateLock)
            {
                if (shelterId <= shelterCreditedId)
                    return false;

                shelterCreditedId = shelterId;
                shelterCredit += credit > TimeSpan.Zero ? credit : TimeSpan.Zero;
                return true;
            }
        }

        /// <summary>The window the copy is held for while a shelter covers the run (see <see cref="ResolveUnloadInterval(ThreadDungeonRunState, TimeSpan, bool, TimeSpan, bool, TimeSpan, bool, TimeSpan)"/>), or null.</summary>
        public TimeSpan? ShelterHeldWindow { get { lock (stateLock) return shelterHeldWindow; } }

        /// <summary>True while a shelter covers this run as of the last tick.</summary>
        public bool IsShelterHeld => ShelterHeldWindow.HasValue;

        /// <summary>When the covering shelter closes (the warning ladder counts down to it), or null.</summary>
        public DateTime? ShelterCloseUtc { get { lock (stateLock) return shelterCloseUtc; } }

        /// <summary>
        /// Members owed one free re-entry because they WALKED OUT of this run while a shelter covered it (ThreadWillingExit.OnTeleport), the
        /// Thread's version of the Knot's SparedHold. Guarded by stateLock. In memory on purpose: it lives exactly as long as the run, which
        /// is also how long the run's gems can be used, and it is deliberately not tied to the shelter closing, so a member who comes back
        /// after the event still gets it.
        /// </summary>
        private readonly System.Collections.Generic.HashSet<uint> shelterReentryCredits = new System.Collections.Generic.HashSet<uint>();

        /// <summary>The latest shelter id each member was granted a credit for. Guarded by stateLock.</summary>
        private readonly System.Collections.Generic.Dictionary<uint, long> shelterReentryGrantedFor = new System.Collections.Generic.Dictionary<uint, long>();

        /// <summary>
        /// Credits a roster member of a live run with one free re-entry for the shelter <paramref name="shelterId"/>. False (and nothing
        /// granted) for a non-member, an ended run, no shelter (id 0), or a member already granted for this (or a later) shelter.
        /// </summary>
        public bool GrantShelterReentry(uint memberGuid, long shelterId)
        {
            if (shelterId == 0 || !IsRosterMember(memberGuid))
                return false;

            lock (stateLock)
            {
                if (State == ThreadDungeonRunState.Ended)
                    return false;

                // At most once per member per shelter (ids are open instants, so a later shelter is larger): a member who walks out, comes
                // back free and walks out again in the same shelter earns nothing more, or re-entry would be free for the whole event.
                if (shelterReentryGrantedFor.TryGetValue(memberGuid, out var last) && shelterId <= last)
                    return false;

                shelterReentryGrantedFor[memberGuid] = shelterId;
                shelterReentryCredits.Add(memberGuid);
                return true;
            }
        }

        /// <summary>Spends the credit if there is one. True exactly once per grant.</summary>
        public bool TryConsumeShelterReentry(uint memberGuid)
        {
            lock (stateLock)
                return shelterReentryCredits.Remove(memberGuid);
        }

        /// <summary>True while an unspent credit exists. Read by the gem use's Decide; consumed only after admission.</summary>
        public bool HasShelterReentry(uint memberGuid)
        {
            lock (stateLock)
                return shelterReentryCredits.Contains(memberGuid);
        }

        /// <summary>
        /// True while <paramref name="memberGuid"/> holds an unspent free re-entry credit of either kind: a walk-out during a shelter
        /// (<see cref="HasShelterReentry"/>) or a lethal-Unraveling death (<see cref="HasUnravelReentry"/>). The gem-sentence rule reads it.
        /// </summary>
        public bool HasFreeReentryCredit(uint memberGuid) => HasShelterReentry(memberGuid) || HasUnravelReentry(memberGuid);

        /// <summary>Stores the tick's shelter answer. Only ThreadDungeonManager.Tick calls it.</summary>
        public void SetShelterHeld(TimeSpan? window, DateTime? closeUtc)
        {
            lock (stateLock)
            {
                shelterHeldWindow = window;
                shelterCloseUtc = window.HasValue ? closeUtc : null;
            }
        }
    }
}
