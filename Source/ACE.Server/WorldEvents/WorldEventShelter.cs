using System;
using System.Collections.Generic;
using System.Threading;

using ACE.Server.Managers;

namespace ACE.Server.WorldEvents
{
    /// <summary>
    /// Told about every World Event state change (<see cref="WorldEventHooks.RegisterStateListener"/>), after the state has been
    /// written. World thread. A listener that throws is logged and skipped; it can never stop a transition or the next listener.
    /// </summary>
    public interface IWorldEventStateListener
    {
        void OnStateChanged(WorldEvent evt, WorldEventState from, WorldEventState to);
    }

    /// <summary>
    /// The World Event shelter: a player partway through a Thread run or a Knot (Pinnacle) fight must not lose it by leaving to join
    /// a World Event. ONE shelter exists server-wide.
    ///
    /// It OPENS on the transition into Announced, records "event over" on the transition into Done, and CLOSES at Done plus
    /// <c>world_events_shelter_return_minutes</c>. It is never open longer than <c>world_events_shelter_max_minutes</c> after it
    /// opened, even if Done never arrives. An event aborted before Active still reaches Done, so it closes the same way. With
    /// <c>world_events_shelter_enabled</c> false it never opens.
    ///
    /// Who it covers: a PUBLIC event covers every run and fight; a private Avatar event (AvatarId set) covers only the characters
    /// of its allegiance, snapshotted when the shelter opens. A Thread run is covered when its owner or any roster member is in
    /// that set; a Pinnacle fight when its owner is.
    ///
    /// Threading: the whole state is one immutable <see cref="Window"/> published with Volatile.Write, its times kept as long UTC
    /// ticks. Landblock heartbeats, the Thread tick and the Pinnacle tick read it without taking any lock; nothing here waits on
    /// anything a landblock tick holds. Every decision is a pure helper over an injected <c>now</c>.
    /// </summary>
    public static partial class WorldEventShelter
    {
        public const bool DefaultEnabled = true;

        public const long DefaultReturnMinutes = 15;
        public const long ReturnMinutesMin = 5;
        public const long ReturnMinutesMax = 60;

        public const long DefaultMaxMinutes = 120;
        public const long MaxMinutesMin = 30;
        public const long MaxMinutesMax = 240;

        // ---- settings ---------------------------------------------------------------------------------------

        public static bool Enabled => PropertyManager.GetBool("world_events_shelter_enabled").Item;

        /// <summary>The return window as set, clamped to 5-60 minutes.</summary>
        public static TimeSpan ReturnWindow => ClampReturn(PropertyManager.GetLong("world_events_shelter_return_minutes").Item);

        /// <summary>The longest a shelter stays open, clamped to 30-240 minutes.</summary>
        public static TimeSpan MaxOpen => ClampMax(PropertyManager.GetLong("world_events_shelter_max_minutes").Item);

        internal static TimeSpan ClampReturn(long minutes) => TimeSpan.FromMinutes(Math.Clamp(minutes, ReturnMinutesMin, ReturnMinutesMax));

        internal static TimeSpan ClampMax(long minutes) => TimeSpan.FromMinutes(Math.Clamp(minutes, MaxMinutesMin, MaxMinutesMax));

        // ---- pure helpers -----------------------------------------------------------------------------------

        /// <summary>
        /// When a shelter that opened at <paramref name="openUtc"/> closes: <paramref name="doneUtc"/> plus <paramref name="returnWindow"/>
        /// once the event is over, but never later than <paramref name="openUtc"/> plus <paramref name="maxOpen"/>. Pure.
        /// </summary>
        internal static DateTime CloseUtc(DateTime openUtc, DateTime? doneUtc, TimeSpan returnWindow, TimeSpan maxOpen)
        {
            var cap = openUtc + maxOpen;

            if (doneUtc == null)
                return cap;

            var close = doneUtc.Value + returnWindow;
            return close < cap ? close : cap;
        }

        /// <summary>True from the open instant until (not including) the close instant. Pure.</summary>
        internal static bool IsOpen(DateTime openUtc, DateTime? doneUtc, TimeSpan returnWindow, TimeSpan maxOpen, DateTime now)
            => now >= openUtc && now < CloseUtc(openUtc, doneUtc, returnWindow, maxOpen);

        /// <summary>
        /// The time a run earns back when the shelter closes: the overlap of [<paramref name="openUtc"/>, <paramref name="closeUtc"/>] with
        /// [<paramref name="runStartUtc"/>, <paramref name="now"/>]. Never negative. Pure.
        /// </summary>
        internal static TimeSpan CreditFor(DateTime runStartUtc, DateTime openUtc, DateTime closeUtc, DateTime now)
        {
            var from = runStartUtc > openUtc ? runStartUtc : openUtc;
            var to = now < closeUtc ? now : closeUtc;
            return to > from ? to - from : TimeSpan.Zero;
        }

        /// <summary>
        /// Seconds since the shelter closed, or null while it has not closed yet. The Pinnacle side converts this once per tick to
        /// its own monotonic clock (now minus these seconds), so the UTC and monotonic clocks are never compared directly. Pure.
        /// </summary>
        internal static double? SecondsSinceClose(DateTime closeUtc, DateTime now)
            => now >= closeUtc ? (now - closeUtc).TotalSeconds : (double?)null;

        // ---- the published window ---------------------------------------------------------------------------

        /// <summary>
        /// One shelter, immutable. <see cref="DoneTicks"/> is 0 until the event is over. <see cref="Audience"/> null means everyone
        /// (a public event). Its <see cref="Id"/> is the open instant, which is also what makes a Thread run's credit idempotent.
        /// </summary>
        internal sealed class Window
        {
            public Window(long openTicks, long doneTicks, long returnTicks, long maxTicks, HashSet<uint> audience, uint runId, string anchor, HashSet<uint> noticeAudience)
            {
                NoticeAudience = noticeAudience;
                OpenTicks = openTicks;
                DoneTicks = doneTicks;
                ReturnTicks = returnTicks;
                MaxTicks = maxTicks;
                Audience = audience;
                RunId = runId;
                Anchor = anchor;
            }

            /// <summary>
            /// Who the OPEN and OVER lines go to: the audience of the run that triggered them, never the merged <see cref="Audience"/>
            /// (a quiet private run that carries over a public shelter must not announce itself to everyone). Null means everyone.
            /// </summary>
            public HashSet<uint> NoticeAudience { get; }
            public long OpenTicks { get; }
            public long DoneTicks { get; }
            public long ReturnTicks { get; }
            public long MaxTicks { get; }
            public HashSet<uint> Audience { get; }
            public uint RunId { get; }
            public string Anchor { get; }

            public long Id => OpenTicks;
            public bool IsOver => DoneTicks != 0;
            public DateTime OpenUtc => new DateTime(OpenTicks, DateTimeKind.Utc);
            public DateTime? DoneUtc => DoneTicks == 0 ? (DateTime?)null : new DateTime(DoneTicks, DateTimeKind.Utc);
            public TimeSpan ReturnWindow => new TimeSpan(ReturnTicks);
            public TimeSpan MaxOpen => new TimeSpan(MaxTicks);
            public DateTime CloseUtc => WorldEventShelter.CloseUtc(OpenUtc, DoneUtc, ReturnWindow, MaxOpen);

            public bool IsOpenAt(DateTime now) => WorldEventShelter.IsOpen(OpenUtc, DoneUtc, ReturnWindow, MaxOpen, now);

            public bool Covers(uint characterGuid) => Audience == null || Audience.Contains(characterGuid);

            /// <summary>True when a notice about this window's run is meant for <paramref name="characterGuid"/>.</summary>
            public bool NoticeCovers(uint characterGuid) => NoticeAudience == null || NoticeAudience.Contains(characterGuid);

            public Window WithDone(long doneTicks, long returnTicks) => new Window(OpenTicks, doneTicks, returnTicks, MaxTicks, Audience, RunId, Anchor, NoticeAudience);
        }

        private static Window current;

        /// <summary>The latest shelter, open or closed, or null if none has opened since the process started. Lock-free read.</summary>
        internal static Window Current => Volatile.Read(ref current);

        /// <summary>Test seam: the clock the listener stamps open and done with. A test must restore this in a finally block.</summary>
        internal static Func<DateTime> UtcNow = () => DateTime.UtcNow;

        /// <summary>Test seam: forgets the shelter.</summary>
        internal static void ResetForTests() => Volatile.Write(ref current, null);

        /// <summary>
        /// Opens a shelter at <paramref name="now"/>. A shelter still open (or returning) when a new event is announced carries on
        /// from its own open instant, with the new event's anchor, run and audience (the union of the two, everyone when either is
        /// public; coverage only - the notices go to the new run's own audience, see <see cref="Window.NoticeAudience"/>): it is one shelter, so the max cap still counts from the first open. Returns the published window.
        /// </summary>
        internal static Window Open(DateTime now, HashSet<uint> audience, uint runId, string anchor)
        {
            var maxTicks = MaxOpen.Ticks;
            var returnTicks = ReturnWindow.Ticks;

            var previous = Current;

            if (previous != null && previous.IsOpenAt(now))
            {
                HashSet<uint> merged = null;

                if (previous.Audience != null && audience != null)
                {
                    merged = new HashSet<uint>(previous.Audience);
                    merged.UnionWith(audience);
                }

                var carried = new Window(previous.OpenTicks, 0, returnTicks, previous.MaxTicks, merged, runId, anchor, audience);
                Volatile.Write(ref current, carried);
                return carried;
            }

            var window = new Window(now.Ticks, 0, returnTicks, maxTicks, audience, runId, anchor, audience);
            Volatile.Write(ref current, window);
            return window;
        }

        /// <summary>
        /// Records that the event <paramref name="runId"/> is over. False (and nothing changes) when no shelter is open, the shelter
        /// belongs to a different run, the event was already marked over, or the shelter has ALREADY CLOSED (the max cap was reached
        /// while the event was still running): it has nothing left to close, and nobody is told they have a return window. The return
        /// window is re-read now, so the live setting at the end of the event is what the players are given.
        /// </summary>
        internal static bool MarkOver(DateTime now, uint runId, out Window window)
        {
            window = null;
            var existing = Current;

            if (existing == null || existing.IsOver || existing.RunId != runId || !existing.IsOpenAt(now))
                return false;

            window = existing.WithDone(now.Ticks, ReturnWindow.Ticks);
            Volatile.Write(ref current, window);
            return true;
        }

        // ---- questions the Thread and Pinnacle sides ask ------------------------------------------------------

        /// <summary>True while a shelter is open or returning at <paramref name="now"/>.</summary>
        public static bool IsActive(DateTime now) => Current?.IsOpenAt(now) == true;

        /// <summary>True while a shelter is open or returning and it covers <paramref name="characterGuid"/>.</summary>
        public static bool IsCharacterSheltered(uint characterGuid, DateTime now)
        {
            var w = Current;
            return w != null && w.IsOpenAt(now) && w.Covers(characterGuid);
        }

        /// <summary>The Pinnacle fight view of the shelter for its owner at <paramref name="now"/> (see <see cref="Pinnacles.PinnacleShelterSample"/>).</summary>
        public static Pinnacles.PinnacleShelterSample SampleForOwner(uint ownerGuid, DateTime now)
        {
            var w = Current;

            if (w == null || !w.Covers(ownerGuid))
                return Pinnacles.PinnacleShelterSample.None;

            var close = w.CloseUtc;
            return new Pinnacles.PinnacleShelterSample(true, now >= w.OpenUtc && now < close, SecondsSinceClose(close, now));
        }

        /// <summary>
        /// The shelter that covers a Thread run at the moment, for the idle window and the warning ladder: the extra window the copy
        /// is held for and the shelter's close, or null when none is open or it does not cover the run. The window is the run's own
        /// empty grace plus the longest the shelter can still stand, so an idle clock that stopped when the player left never
        /// reaches it before the shelter closes.
        /// </summary>
        internal static (TimeSpan Hold, DateTime CloseUtc)? ThreadHold(uint ownerGuid, IEnumerable<uint> rosterGuids, TimeSpan grace, DateTime now)
        {
            var w = Current;

            if (w == null || !w.IsOpenAt(now) || !CoversAny(w, ownerGuid, rosterGuids))
                return null;

            return (grace + w.MaxOpen + w.ReturnWindow, w.CloseUtc);
        }

        /// <summary>
        /// The credit a Thread run is owed once the shelter has closed (zero while it is still open, or for a run it never covered):
        /// <see cref="CreditFor"/> over the closed window. <paramref name="shelterId"/> is the shelter's identity, which the run
        /// stores so it takes the credit once.
        /// </summary>
        internal static TimeSpan ThreadCredit(uint ownerGuid, IEnumerable<uint> rosterGuids, DateTime runStartUtc, DateTime now, out long shelterId)
            => ThreadCreditFor(Current, ownerGuid, rosterGuids, runStartUtc, now, out shelterId);

        /// <summary>
        /// <see cref="ThreadCredit"/> against a given window (the latest one, or an earlier one whose credit is being settled before a
        /// new shelter replaces it). <paramref name="shelterId"/> is 0, and the credit zero, when there is nothing to take: the window is
        /// still open, does not cover the run, or the run began after it closed (no overlap), so such a run is never marked as credited.
        /// </summary>
        internal static TimeSpan ThreadCreditFor(Window w, uint ownerGuid, IEnumerable<uint> rosterGuids, DateTime runStartUtc, DateTime now, out long shelterId)
        {
            shelterId = 0;

            if (w == null)
                return TimeSpan.Zero;

            var close = w.CloseUtc;

            if (now < close || !CoversAny(w, ownerGuid, rosterGuids))
                return TimeSpan.Zero;

            var credit = CreditFor(runStartUtc, w.OpenUtc, close, now);

            if (credit <= TimeSpan.Zero)
                return TimeSpan.Zero;

            shelterId = w.Id;
            return credit;
        }

        private static bool CoversAny(Window w, uint ownerGuid, IEnumerable<uint> rosterGuids)
        {
            if (w.Covers(ownerGuid))
                return true;

            if (rosterGuids != null)
            {
                foreach (var guid in rosterGuids)
                {
                    if (w.Covers(guid))
                        return true;
                }
            }

            return false;
        }
    }
}
