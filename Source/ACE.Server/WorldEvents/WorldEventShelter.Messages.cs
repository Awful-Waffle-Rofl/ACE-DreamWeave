using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Pinnacles;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.WorldEvents
{
    /// <summary>
    /// The shelter's state-change listener and the player-facing lines it sends. Only a player who has a sheltered Thread run or a
    /// sheltered Pinnacle fight is told anything.
    /// </summary>
    public static partial class WorldEventShelter
    {
        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(typeof(WorldEventShelter));

        /// <summary>The listener Program registers at startup (<see cref="WorldEventHooks.Initialize"/>).</summary>
        public static readonly IWorldEventStateListener Listener = new ShelterListener();

        private sealed class ShelterListener : IWorldEventStateListener
        {
            public void OnStateChanged(WorldEvent evt, WorldEventState from, WorldEventState to) => HandleStateChange(evt, to);
        }

        /// <summary>
        /// Announced opens the shelter (when the setting is on); Done records that the event is over and starts the return window. Any
        /// other state is none of the shelter's business. An event that never opened the shelter (disabled, or it never reached
        /// Announced) is ignored at Done: the shelter has to belong to that very run.
        /// </summary>
        internal static void HandleStateChange(WorldEvent evt, WorldEventState to)
        {
            if (evt == null)
                return;

            if (to == WorldEventState.Announced)
            {
                if (!Enabled)
                    return;

                var now = UtcNow();

                // a closed shelter is about to be replaced by this one, and Current is the only history: settle the live runs' credit
                // for it first, or a run whose tick has not yet seen that close would lose it
                var previous = Current;
                if (previous != null && now >= previous.CloseUtc)
                    ApplyPendingCredits(previous, now);

                var window = Open(now, evt.ShelterAudience(), evt.RunId, evt.AnchorName);
                log.Info($"[WORLDEVENT] run={evt.RunId} shelter open audience={(window.Audience == null ? "everyone" : window.Audience.Count.ToString())} close<={window.CloseUtc:HH:mm:ss}Z");
                SendOpenNotices(window);
            }
            else if (to == WorldEventState.Done)
            {
                // false for a shelter that already closed at the max cap: no return window exists, so no "held for N more minutes" line
                if (!MarkOver(UtcNow(), evt.RunId, out var window))
                    return;

                log.Info($"[WORLDEVENT] run={evt.RunId} shelter: event over, closes {window.CloseUtc:HH:mm:ss}Z");
                SendOverNotices(window);
            }
        }

        // ---- the lines (exact texts) ---------------------------------------------------------------------------

        private static string At(string anchor) => string.IsNullOrWhiteSpace(anchor) ? "" : $" at {anchor}";

        private static int Minutes(TimeSpan returnWindow) => (int)Math.Round(returnWindow.TotalMinutes);

        internal static string OpenThreadLine(string anchor, TimeSpan returnWindow)
            => WorldEventAnnouncer.AnnouncePrefix + $"A World Event is starting{At(anchor)}. Your Thread is safe: go and join in. It will not expire while the event runs, and you will have {Minutes(returnWindow)} minutes after it ends to return.";

        internal static string OpenPinnacleLine(string anchor)
            => WorldEventAnnouncer.AnnouncePrefix + $"A World Event is starting{At(anchor)}. Your Pinnacle trial is held until the event ends, and returning to it will not cost a Knot entry.";

        /// <summary>The opening Pinnacle line for an owner whose hold is NOT eligible for the free return (a death hold, or a won fight): it promises nothing about Knot entries.</summary>
        internal static string OpenPinnacleHeldLine(string anchor)
            => WorldEventAnnouncer.AnnouncePrefix + $"A World Event is starting{At(anchor)}. Your Pinnacle trial is held until the event ends.";

        internal static string OverThreadLine(TimeSpan returnWindow)
            => WorldEventAnnouncer.AnnouncePrefix + $"The World Event is over. Your Thread is held for {Minutes(returnWindow)} more minutes: return before then to keep your progress.";

        internal static string OverPinnacleLine(TimeSpan returnWindow)
            => WorldEventAnnouncer.AnnouncePrefix + $"The World Event is over. Your Pinnacle trial is held for {Minutes(returnWindow)} more minutes: return before then to keep your progress.";

        internal static string LoginThreadLine(TimeSpan returnWindow)
            => $"Your Thread is being held during the World Event. Return within {Minutes(returnWindow)} minutes of the event ending.";

        internal static string LoginPinnacleLine(TimeSpan returnWindow)
            => $"Your Pinnacle trial is being held during the World Event. Return within {Minutes(returnWindow)} minutes of the event ending.";

        /// <summary>
        /// The login line for the owner of a live Thread run a shelter covers (open or returning at <paramref name="now"/>), in place of
        /// the still-open line, or null.
        /// </summary>
        internal static string ThreadLoginLine(ThreadDungeonRun run, DateTime now)
        {
            var w = Current;
            return w != null && w.IsOpenAt(now) && CoversRun(w, run) ? LoginThreadLine(w.ReturnWindow) : null;
        }

        /// <summary>The login line for the owner of a Pinnacle fight a shelter covers (open or returning at <paramref name="now"/>), or null.</summary>
        internal static string PinnacleLoginLine(uint ownerGuid, DateTime now)
        {
            var w = Current;
            return w != null && w.IsOpenAt(now) && w.Covers(ownerGuid) ? LoginPinnacleLine(w.ReturnWindow) : null;
        }

        // ---- recipients and delivery (seams) -------------------------------------------------------------------

        /// <summary>Test seam: the live Thread runs. Default: every run that has not ended.</summary>
        internal static Func<IEnumerable<ThreadDungeonRun>> ThreadRunSource = () => ThreadDungeonManager.LiveRuns;

        /// <summary>Test seam: the owners of the live Pinnacle fights the shelter could hold. Default: PinnacleFightManager.LiveFightOwners.</summary>
        internal static Func<IEnumerable<uint>> PinnacleOwnerSource = PinnacleFightManager.LiveFightOwners;

        /// <summary>Test seam: the Pinnacle owners whose hold can still get the free return (the opening line's cost clause goes only to these).</summary>
        internal static Func<IEnumerable<uint>> PinnacleSparedSource = PinnacleFightManager.LiveSparedOwners;

        /// <summary>Test seam: who hears a sheltered Thread run's lines. Default: <see cref="ThreadRecipientGuids"/> over the live players.</summary>
        internal static Func<ThreadDungeonRun, IReadOnlyList<uint>> ThreadRecipientSource = run => ThreadRecipientGuids(run, PlayerManager.GetOnlinePlayer, LiveOutsideReachable(run));

        /// <summary>Test seam: sends one chat line to a character if they are online. Default: the World Event chat type, through their session.</summary>
        internal static Action<uint, string> Send = SendChat;

        private static void SendChat(uint guid, string text)
        {
            var session = PlayerManager.GetOnlinePlayer(guid)?.Session;

            if (session == null)
                return;

            var type = WorldEventAnnouncer.ResolveAnnounceChatType(PropertyManager.GetLong("world_events_announce_chat_type").Item, out _);
            session.Network.EnqueueSend(new GameMessageSystemChat(text, type));
        }

        /// <summary>The "reachable outside" test of <see cref="ThreadDungeonRun.GraceWarningRecipients"/>: online, with a session, and not inside the copy.</summary>
        private static Func<uint, bool> LiveOutsideReachable(ThreadDungeonRun run) => guid =>
        {
            var player = PlayerManager.GetOnlinePlayer(guid);
            return player?.Session != null && !ThreadCachePlacer.IsOwnerInside(run, player);
        };

        /// <summary>
        /// Everyone who should hear a Thread run's shelter lines, once each, owner first: the online members inside the copy
        /// (<see cref="ThreadRunPresence.MessageRecipients"/>) and the online members outside it who could step back in
        /// (<see cref="ThreadDungeonRun.GraceWarningRecipients"/>).
        /// </summary>
        internal static IReadOnlyList<uint> ThreadRecipientGuids(ThreadDungeonRun run, Func<uint, Player> onlinePlayer, Func<uint, bool> reachableOutside)
        {
            var guids = new List<uint>();

            foreach (var player in ThreadRunPresence.MessageRecipients(run, onlinePlayer))
                guids.Add(player.Guid.Full);

            foreach (var (guid, _) in ThreadDungeonRun.GraceWarningRecipients(run.IsGroup, run.OwnerGuid, run.GemGuid, run.Roster, run.MemberKeyGem, reachableOutside))
            {
                if (!guids.Contains(guid))
                    guids.Add(guid);
            }

            return guids;
        }

        /// <summary>True when <paramref name="run"/> is live and the shelter window <paramref name="w"/> covers its owner or any roster member.</summary>
        internal static bool CoversRun(Window w, ThreadDungeonRun run)
            => w != null && run != null && run.State != ThreadDungeonRunState.Ended
               && CoversAny(w, run.OwnerGuid, run.Roster?.Select(m => m.Guid));

        /// <summary>
        /// Applies the credit window <paramref name="w"/> owes each live Thread run it covered (idempotent per run and shelter, see
        /// ThreadDungeonRun.TryApplyShelterCredit). Never throws.
        /// </summary>
        internal static void ApplyPendingCredits(Window w, DateTime now)
        {
            try
            {
                foreach (var run in ThreadRunSource() ?? Enumerable.Empty<ThreadDungeonRun>())
                {
                    try
                    {
                        if (run == null || run.State == ThreadDungeonRunState.Ended)
                            continue;

                        var credit = ThreadCreditFor(w, run.OwnerGuid, run.Roster?.Select(m => m.Guid), run.StartedUtc, now, out var shelterId);

                        if (shelterId != 0 && run.TryApplyShelterCredit(shelterId, credit))
                            log.Info($"[DYNDUNGEON] {run} credited {credit.TotalMinutes:0.#} min for the World Event shelter (settled before the next shelter)");
                    }
                    catch (Exception ex)
                    {
                        log.Error($"[WORLDEVENT] shelter credit settle for Thread run 0x{run?.RunId:X8} threw", ex);
                    }
                }
            }
            catch (Exception ex)
            {
                log.Error("[WORLDEVENT] shelter credit settle threw", ex);
            }
        }

        /// <summary>
        /// The credit a shelter that is open or returning at <paramref name="now"/> has earned <paramref name="run"/> so far (not yet
        /// taken), for display only. Zero when none covers the run.
        /// </summary>
        internal static TimeSpan PendingCredit(ThreadDungeonRun run, DateTime now)
        {
            var w = Current;
            return w != null && w.IsOpenAt(now) && CoversRun(w, run) ? CreditFor(run.StartedUtc, w.OpenUtc, w.CloseUtc, now) : TimeSpan.Zero;
        }

        private static void SendOpenNotices(Window w)
        {
            var thread = OpenThreadLine(w.Anchor, w.ReturnWindow);
            var pinnacle = OpenPinnacleHeldLine(w.Anchor);
            var spared = OpenPinnacleLine(w.Anchor);
            Notify(w, thread, pinnacle, spared);
        }

        private static void SendOverNotices(Window w)
        {
            var thread = OverThreadLine(w.ReturnWindow);
            var pinnacle = OverPinnacleLine(w.ReturnWindow);
            Notify(w, thread, pinnacle);
        }

        /// <summary>
        /// Sends <paramref name="threadLine"/> to each sheltered live Thread run's recipients and <paramref name="pinnacleLine"/> to each
        /// sheltered Pinnacle owner. A player with both gets both. Never throws: a failure for one run or owner is logged and skipped.
        /// </summary>
        private static void Notify(Window w, string threadLine, string pinnacleLine, string sparedPinnacleLine = null)
        {
            try
            {
                // owners whose pass is eligible get the cost clause; read once, and only when there is a line that differs
                HashSet<uint> spared = null;

                if (sparedPinnacleLine != null)
                {
                    try
                    {
                        spared = new HashSet<uint>(PinnacleSparedSource() ?? Enumerable.Empty<uint>());
                    }
                    catch (Exception ex)
                    {
                        log.Error("[WORLDEVENT] shelter spared-owner read threw", ex);
                    }
                }

                foreach (var run in ThreadRunSource() ?? Enumerable.Empty<ThreadDungeonRun>())
                {
                    try
                    {
                        if (!CoversRun(w, run))
                            continue;

                        foreach (var guid in ThreadRecipientSource(run).Where(w.NoticeCovers))
                            Send(guid, threadLine);
                    }
                    catch (Exception ex)
                    {
                        log.Error($"[WORLDEVENT] shelter notice for Thread run 0x{run?.RunId:X8} threw", ex);
                    }
                }

                foreach (var owner in PinnacleOwnerSource() ?? Enumerable.Empty<uint>())
                {
                    try
                    {
                        if (w.Covers(owner) && w.NoticeCovers(owner))
                            Send(owner, spared != null && spared.Contains(owner) ? sparedPinnacleLine : pinnacleLine);
                    }
                    catch (Exception ex)
                    {
                        log.Error($"[WORLDEVENT] shelter notice for Pinnacle owner 0x{owner:X8} threw", ex);
                    }
                }
            }
            catch (Exception ex)
            {
                log.Error("[WORLDEVENT] shelter notices threw", ex);
            }
        }
    }
}
