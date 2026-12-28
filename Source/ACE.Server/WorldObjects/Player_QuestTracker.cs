using System;
using System.Collections.Generic;
using System.Threading;

using ACE.Entity.Enum.Properties;
using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.QuestStatus;
using ACE.Server.QuestTracker;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// DreamWeave quest tracker feed (Docs/WebClient/quest-tracker-v1.md), session side. <see cref="QuestTracker"/> is null unless this
    /// session sent QuestTrackerSubscribe (0x4457000C), which the retail client never does, so a desktop player pays one null check at
    /// each hook site and is sent nothing. The primary quest is persisted in PropertyString QuestTrackerPrimary (9044) as v1|questId.
    /// </summary>
    partial class Player
    {
        private QuestTrackerFeed questTracker;
        private readonly QuestRerollHistory questRerolls = new();
        private QuestTrackerLeave questLeave;
        private int questLeaveLandblock = -1;
        private QuestTrackerLeave.Environment questLeaveEnv;
        private int questLatchPending;

        // A guide tracked while its world quest rows were still loading: the repeat-run marker could not be judged yet. Asked again on the tick.
        private string questRunMarkerPending;

        // Sign stamps written since the last tick (any thread queues, the player's tick judges): see RunQuestSignMarkers.
        // Made on the first one, so a player no sign stamp ever reaches carries nothing.
        private System.Collections.Concurrent.ConcurrentQueue<string> questSignPending;

        // This player's facts for the latch test on the hook paths, made once. Stateless: every read goes to the live character.
        private PlayerQuestStatusFacts questLatchFacts;

        private PlayerQuestStatusFacts QuestLatchFacts => questLatchFacts ??= new PlayerQuestStatusFacts(this, WorldQuestStatusQuestCache.Instance);

        /// <summary>
        /// The done latch still stands (QuestTrackerEvaluator.LatchStands): false once a new run of a repeatable guide has begun. Reads the
        /// character only for a latched guide the repeat-run rule covers. Player's own thread.
        /// </summary>
        private bool QuestLatchStands(QuestGuide guide, bool latched)
            => latched && (guide.RepeatFinishStamp == null || QuestTrackerEvaluator.LatchStands(guide, latched, QuestLatchFacts));

        /// <summary>Writes a latched primary back to not-done, once, when a new run of its guide has begun. True when it wrote.</summary>
        private bool ReleaseStaleQuestLatch()
        {
            var released = QuestTrackerDesktopLatch.Released(GetProperty(PropertyString.QuestTrackerPrimary), QuestGuideCatalog.Current, QuestLatchFacts);

            if (released == null)
                return false;

            // Through the one writer: it keeps the new run's derived rows.
            WriteQuestTrackerPrimary(released);
            return true;
        }

        // Set (any thread) when the primary was latched complete for a guide whose next field chains on completion: holds that guide's id.
        // Consumed on the player's tick (RunQuestTrackerChain), so the chain runs once per latch and on the player's own thread.
        private string questChainPendingGuide;

        // Re-arm of the chain (RearmQuestTrackerChain): the last chain-enabled state seen (0 unknown, 1 on, 2 off) and when to look again.
        private int questChainSetting;
        private long questChainPollAtMs;
        private const long QuestChainPollMs = 5000;

        /// <summary>Test seam: sees every tracker chat line the tick says (the chain and the leave check). Null in production.</summary>
        internal Action<string> QuestTrackerSayHook;

        /// <summary>Test seam: runs each time the tick asks the web feed to resend (the chain and the leave check). Null in production.</summary>
        internal Action QuestTrackerResyncHook;

        // Step latches (QuestTrackerDetectors.PlanLatches): set by the item and stamp hooks (any thread), consumed on the player's tick.
        private int questObservePending;

        // Server-side step detection (QuestTrackerDetectors). questEnterWatchUntil: Environment.TickCount64 of the next backstop place
        // check, 0 while the primary guide has no enter step (so an ordinary player pays one long compare per tick).
        private long questEnterBackstopAtMs;
        private const long QuestEnterBackstopMs = 5000;

        // The part chosen on the tracked guide's current step (request op ChoosePart). In memory only, never written to the shard: a logout forgets it, and
        // so does every rewrite of the primary quest to another value (WriteQuestTrackerPrimary).
        private QuestPartChoice questPartChoice;

        internal QuestPartChoice QuestPartChoice => Volatile.Read(ref questPartChoice);

        public QuestTrackerFeed QuestTracker
        {
            get => Volatile.Read(ref questTracker);
            internal set => Volatile.Write(ref questTracker, value);
        }

        public bool QuestTrackerSubscribed => QuestTracker != null;

        /// <summary>
        /// Handles an accepted QuestTrackerSubscribe, on the player's action queue. The first one creates the feed; every one forces
        /// a resync, which the next tick answers with the tracker (or Disabled when the kill switch is off).
        /// </summary>
        public void OnQuestTrackerSubscribe(uint clientVersion = QuestTrackerWire.Version)
        {
            var existing = QuestTracker;

            if (existing != null)
            {
                // The feed answers in min(clientVersion, QuestTrackerWire.MaxVersion) from now on, and resyncs.
                existing.SetClientVersion(clientVersion);
                return;
            }

            var session = Session;
            var cache = WorldQuestStatusQuestCache.Instance;

            var created = new QuestTrackerFeed(new QuestTrackerFeedEnvironment
            {
                Facts = new PlayerQuestStatusFacts(this, cache),
                ReadPrimary = () => GetProperty(PropertyString.QuestTrackerPrimary),
                WritePrimary = WriteQuestTrackerPrimary,
                ApplyWrites = ApplyQuestTrackerDetectorWrites,
                ChoosePart = choice => Volatile.Write(ref questPartChoice, choice),
                Location = () => Location,
                Send = body => session?.Network.EnqueueSend(new GameMessageQuestTrackerUpdate(body)),
                Pins = QuestPinPlanner.Shared,
                Placements = WorldWcidPlacements.Instance,
                EnsureWorldQuests = cache.EnsureCached,
                Rerolls = questRerolls,
                Rewards = QuestRewardService.Shared,
                Say = line => SendMessage(line, ACE.Entity.Enum.ChatMessageType.Broadcast),
                WireVersion = QuestTrackerWire.Negotiate(clientVersion),
                KillTaskNameSource = KillTaskNames.For,
                ChainEnabled = QuestTrackerChainEnabled,
                Stamps = BuildQuestStampsView,
                StampsSignature = QuestStampsSignature,
            });

            if (Interlocked.CompareExchange(ref questTracker, created, null) != null)
                QuestTracker.SetClientVersion(clientVersion);
        }

        /// <summary>Handles an accepted QuestTrackerRequest, on the player's action queue. Ignored for a session that never subscribed.</summary>
        public void OnQuestTrackerRequest(QuestTrackerRequest req) => QuestTracker?.HandleRequest(req);

        /// <summary>
        /// Runs one /quest subcommand, on the player's action queue. A desktop player (no tracker) is evaluated on demand and gets chat only;
        /// a web player's feed is asked to resend as well.
        /// </summary>
        public void RunQuestCommand(string sub, string arg)
        {
            var cache = WorldQuestStatusQuestCache.Instance;

            QuestTrackerCommandService.Run(new QuestTrackerCommandEnvironment
            {
                Facts = new PlayerQuestStatusFacts(this, cache),
                ReadPrimary = () => GetProperty(PropertyString.QuestTrackerPrimary),
                WritePrimary = WriteQuestTrackerPrimary,
                ApplyWrites = ApplyQuestTrackerDetectorWrites,
                Say = line => SendMessage(line, ACE.Entity.Enum.ChatMessageType.Broadcast),
                ResyncFeed = () => QuestTracker?.Resync(),
                Web = QuestTracker,
                EnsureWorldQuests = cache.EnsureCached,
                NowUnix = () => (uint)ACE.Common.Time.GetUnixTime(),
                Rerolls = questRerolls,
            }, sub, arg);
        }

        /// <summary>Writes (or, for null, removes) PropertyString QuestTrackerPrimary and re-arms the leave check, so the new value is judged at once.</summary>
        private void WriteQuestTrackerPrimary(string value)
        {
            var old = GetProperty(PropertyString.QuestTrackerPrimary);

            if (QuestTrackerReplies.IsEnabled())
            {
                var catalog = QuestGuideCatalog.Current;
                var facts = new PlayerQuestStatusFacts(this, WorldQuestStatusQuestCache.Instance);

                // A guide the player has finished starts a clean run when tracked again: erase its detector rows (QuestTrackerDetectors.RetrackErase).
                // Before the write, because the rule reads the old value.
                ApplyQuestTrackerDetectorWrites(QuestTrackerDetectors.RetrackErase(old, value, catalog, facts));

                // A guide that was latched complete and is being replaced or cleared keeps a completion row, so the Quest Log still reads it
                // Complete (it honours the latch for the primary only). The same choke point sees every latch write: the feed, /quest next,
                // /quest done and the desktop latch. Planned after RetrackErase's erases have landed; the two never name the same row (RetrackErase
                // erases the NEW guide's completion row, this writes the OLD guide's).
                ApplyQuestTrackerDetectorWrites(QuestTrackerDetectors.CompletionWrites(old, value, catalog, facts));

                // The latch transition of a guide that chains on completion: RunQuestTrackerChain starts the next guide on the next tick.
                if (QuestTrackerPrimary.Parse(old, out var oldId, out var oldDone) == PrimaryKind.Quest && !oldDone
                    && QuestTrackerPrimary.Parse(value, out var newId, out var newDone) == PrimaryKind.Quest && newDone
                    && string.Equals(oldId, newId, StringComparison.Ordinal)
                    && catalog.Get(newId)?.Next?.On == QuestGuideNextOn.Complete)
                    Volatile.Write(ref questChainPendingGuide, newId);
            }

            if (value == null)
                RemoveProperty(PropertyString.QuestTrackerPrimary);
            else
                SetProperty(PropertyString.QuestTrackerPrimary, value);

            // Another quest, or the same one latched or cleared: the chosen part is forgotten.
            if (!string.Equals(old, value, StringComparison.Ordinal))
                Volatile.Write(ref questPartChoice, null);

            questLeaveLandblock = -1;
            questLeave?.Invalidate();

            // A newly tracked guide: its steps may already be done, so look at them on the next tick.
            Volatile.Write(ref questObservePending, 1);

            NoteQuestRunMarkerPending(value);
        }

        /// <summary>
        /// The re-track rule judges the repeat-run marker from the world quest rows, which load in the background. When the newly tracked
        /// guide's finish stamp is held but its rows are not loaded, remember the guide and judge again on the tick.
        /// </summary>
        private void NoteQuestRunMarkerPending(string value)
        {
            questRunMarkerPending = null;

            if (!QuestTrackerReplies.IsEnabled() || QuestTrackerPrimary.Parse(value, out var id, out var done) != PrimaryKind.Quest || done)
                return;

            var guide = QuestGuideCatalog.Current.Get(id);

            if (guide?.RepeatFinishStamp != null && QuestManager.HasQuest(guide.RepeatFinishStamp)
                && !WorldQuestStatusQuestCache.Instance.EnsureCached(guide.WarmStamps))
                questRunMarkerPending = guide.Id;
        }

        /// <summary>
        /// Writes the run marker for each sign stamp written since the last tick (QuestTrackerDetectors.SignMarkerWrite), for web and
        /// retail players alike, so that the new run survives content erasing the stamp. A stamp whose guide's world rows are still
        /// loading is asked again on a later tick.
        /// </summary>
        private void RunQuestSignMarkers()
        {
            var catalog = QuestGuideCatalog.Current;

            // Only what was queued before this pass, so a stamp put back waits for the next tick.
            for (var n = questSignPending.Count; n > 0 && questSignPending.TryDequeue(out var stamp); n--)
            {
                var guide = catalog.SignGuide(stamp);

                // Never finished: no run to keep, and nothing to load.
                if (guide == null || !QuestTrackerReplies.IsEnabled() || !QuestManager.HasQuest(guide.RepeatFinishStamp))
                    continue;

                if (!WorldQuestStatusQuestCache.Instance.EnsureCached(guide.WarmStamps))
                {
                    questSignPending.Enqueue(stamp);
                    continue;
                }

                if (QuestTrackerDetectors.SignMarkerWrite(guide, QuestLatchFacts, stamp) is DetectorWrite marker)
                    ApplyQuestTrackerDetectorWrites(new[] { marker });
            }
        }

        private void RunQuestRunMarker()
        {
            var catalog = QuestGuideCatalog.Current;
            var guide = catalog.Get(questRunMarkerPending);

            if (guide != null && !WorldQuestStatusQuestCache.Instance.EnsureCached(guide.WarmStamps))
                return;

            questRunMarkerPending = null;

            if (guide == null || QuestTrackerPrimary.Parse(GetProperty(PropertyString.QuestTrackerPrimary), out var id, out _) != PrimaryKind.Quest
                || !string.Equals(id, guide.Id, StringComparison.Ordinal))
                return;

            if (QuestTrackerDetectors.RunMarkerWrite(guide, QuestLatchFacts) is DetectorWrite marker)
            {
                ApplyQuestTrackerDetectorWrites(new[] { marker });
                ResyncQuestTracker();
            }
        }

        /// <summary>
        /// QuestManager stamp hook (the existing hook sites). A subscribed session's feed takes it; a desktop player with a primary quest that
        /// reads this stamp is marked for one evaluation on the next tick, which latches the quest when it is complete. Everyone else pays
        /// the null check and, at most, one property read.
        /// </summary>
        public void OnQuestTrackerStamp(string questName)
        {
            // A stamp that can say a repeatable guide's new run has begun, tracked or not. One dictionary lookup for every other stamp.
            // The marker it may earn is no sign stamp (the QuestTracker prefix is refused in guides), so its own write does not come back.
            if (QuestGuideCatalog.Current.SignGuide(questName) != null)
                LazyInitializer.EnsureInitialized(ref questSignPending).Enqueue(questName);

            // The primary guide has an enter step (the last place check armed its backstop): a stamp change may have made that step
            // reachable while the player stands in its area, so look at the place again on the next tick. A plain write, any thread.
            if (Volatile.Read(ref questEnterBackstopAtMs) != 0)
                Volatile.Write(ref questLeaveLandblock, -1);

            var feed = QuestTracker;

            if (feed != null)
            {
                // The feed knows the guide it watches: a stamp that guide reads (or one of its own rows) also asks for a latch pass.
                if (feed.OnQuestChanged(questName))
                    Volatile.Write(ref questObservePending, 1);

                return;
            }

            if (QuestTrackerDesktopLatch.Watches(GetProperty(PropertyString.QuestTrackerPrimary), QuestGuideCatalog.Current, questName))
            {
                Volatile.Write(ref questLatchPending, 1);
                Volatile.Write(ref questObservePending, 1);
            }
        }

        /// <summary>
        /// Item hook (container add or remove, stack change), for the web feed and the step latches alike. A web player's feed takes it as before;
        /// an item some loaded guide reads (hasItem) also asks for a latch pass on the next tick. For everyone else it is one HashSet lookup.
        /// </summary>
        public void OnQuestTrackerItemChanged(WorldObject item)
        {
            QuestTracker?.OnItemChanged(item);

            if (item == null)
                return;

            var catalog = QuestGuideCatalog.Current;

            if (item is Container ? catalog.ReadsAnyItem : catalog.ReadsItem(item.WeenieClassId))
                Volatile.Write(ref questObservePending, 1);
        }

        /// <summary>
        /// Per-tick quest tracker upkeep. While nothing changed it is one int read and one int compare and allocates nothing: the desktop
        /// latch flag, then the landblock against the last one checked. Only a landblock change builds (once, then caches) the environment
        /// for untrack on leave (<see cref="QuestTrackerLeave"/>), for desktop and web players alike.
        /// </summary>
        public void CheckQuestTrackerLeave()
        {
            if (Volatile.Read(ref questSignPending) is { IsEmpty: false })
                RunQuestSignMarkers();

            if (questRunMarkerPending != null)
                RunQuestRunMarker();

            if (Volatile.Read(ref questLatchPending) != 0)
                RunDesktopQuestLatch();

            if (Volatile.Read(ref questObservePending) != 0)
                RunQuestTrackerObserve();

            if (System.Environment.TickCount64 >= questChainPollAtMs)
                RearmQuestTrackerChain();

            if (Volatile.Read(ref questChainPendingGuide) != null)
                RunQuestTrackerChain();

            var loc = Location;

            if (loc == null)
                return;

            var landblock = (ushort)(loc.Cell >> 16);

            if (landblock == questLeaveLandblock)
            {
                // Backstop for the place detector: only while the primary guide has an enter step (see RunQuestTrackerEnterCheck).
                var backstopAt = Volatile.Read(ref questEnterBackstopAtMs);

                if (backstopAt != 0 && System.Environment.TickCount64 >= backstopAt)
                    RunQuestTrackerEnterCheck(loc);

                return;
            }

            questLeaveLandblock = landblock;
            questLeave ??= new QuestTrackerLeave();
            questLeaveEnv ??= new QuestTrackerLeave.Environment
            {
                ReadPrimary = () => GetProperty(PropertyString.QuestTrackerPrimary),
                // Through the one writer, so a latched guide keeps its completion row and the re-track rule applies.
                ClearPrimary = () => WriteQuestTrackerPrimary(null),
                Next = (guide, lb) => QuestTrackerChainEnabled()
                    ? QuestTrackerChain.NextPrimary(guide, QuestGuideNextOn.Leave, lb, QuestGuideCatalog.Current,
                        new PlayerQuestStatusFacts(this, WorldQuestStatusQuestCache.Instance))
                    : null,
                TrackNext = WriteQuestTrackerPrimary,
                Level = () => Level ?? 1,
                Say = SayQuestTracker,
                Resync = ResyncQuestTracker,
            };

            questLeave.Tick(landblock, questLeaveEnv);

            RunQuestTrackerEnterCheck(loc);

            // The place tick: a landblock change is a moment the character's state is looked at again.
            Volatile.Write(ref questObservePending, 1);
        }

        /// <summary>A tracker chat line from the tick. Skipped without a session (a player mid-disconnect, and the bare Player the tests use).</summary>
        private void SayQuestTracker(string line)
        {
            QuestTrackerSayHook?.Invoke(line);

            if (Session != null)
                SendMessage(line, ACE.Entity.Enum.ChatMessageType.Broadcast);
        }

        private static bool QuestTrackerChainEnabled() => PropertyManager.GetBool("quest_tracker_chain_enabled").Item;

        /// <summary>
        /// The completion chain (guide field <c>next</c> with <c>on: complete</c>): the primary was just latched complete, so start the guide
        /// the chain names for where the player stands. Runs once per latch, on the player's tick. It re-reads the primary and does nothing
        /// unless it is still that same latched guide (the player may have switched since), and it leaves the latch alone when no candidate
        /// qualifies, so a finished last guide stays finished.
        /// </summary>
        private void RunQuestTrackerChain()
        {
            var loc = Location;

            // Without a position the arm is kept for the next tick (a login tick can run before the character is placed).
            if (loc == null)
                return;

            var pending = Interlocked.Exchange(ref questChainPendingGuide, null);

            if (pending == null || !QuestTrackerReplies.IsEnabled() || !QuestTrackerChainEnabled())
                return;

            if (QuestTrackerPrimary.Parse(GetProperty(PropertyString.QuestTrackerPrimary), out var id, out var latched) != PrimaryKind.Quest
                || !latched || !string.Equals(id, pending, StringComparison.Ordinal))
                return;

            var catalog = QuestGuideCatalog.Current;
            var guide = catalog.Get(id);

            // A latch a new run has overtaken no longer says the guide is finished: nothing to chain from.
            if (guide == null || !QuestLatchStands(guide, latched))
                return;

            var facts = new PlayerQuestStatusFacts(this, WorldQuestStatusQuestCache.Instance);
            var target = QuestTrackerChain.NextGuide(guide, QuestGuideNextOn.Complete, (ushort)(loc.Cell >> 16), catalog, facts);

            if (target == null)
                return;

            WriteQuestTrackerPrimary(QuestTrackerPrimary.Format(target.Id));

            foreach (var line in QuestTrackerChain.Lines(guide, target, Level ?? 1, fromComplete: true))
                SayQuestTracker(line);

            ResyncQuestTracker();
        }

        private void ResyncQuestTracker()
        {
            QuestTrackerResyncHook?.Invoke();
            QuestTracker?.Resync();
        }

        /// <summary>
        /// The chain is armed in memory by the latch transition (WriteQuestTrackerPrimary), which a logout, a restart, a switched-off
        /// setting or a tick with no qualifying target would lose, leaving the guide latched for good. So the tick also looks, every 5 s, at the
        /// chain's enabled state (the setting AND the tracker): the first look after login, and every off-to-on change, arms the chain when the
        /// primary is a latched guide whose <c>next</c> fires on completion. <see cref="RunQuestTrackerChain"/> re-validates everything and does
        /// nothing, and says nothing, when no candidate qualifies; the arm is not repeated while the state stays on, so a latched last guide is
        /// looked at once, not every tick. A player with no such primary pays one long compare per tick and a property read per 5 s.
        /// </summary>
        private void RearmQuestTrackerChain()
        {
            questChainPollAtMs = System.Environment.TickCount64 + QuestChainPollMs;

            var on = QuestTrackerReplies.IsEnabled() && QuestTrackerChainEnabled();
            var before = questChainSetting;
            questChainSetting = on ? 1 : 2;

            if (!on || before == 1)
                return;

            var guide = QuestTrackerPrimaryGuide(out var latched);

            if (guide != null && latched && guide.Next?.On == QuestGuideNextOn.Complete)
                Volatile.Write(ref questChainPendingGuide, guide.Id);
        }

        // ---- server-side step detection (QuestTrackerDetectors is the pure half) ----------------------------------------------
        // Every entry point runs on this player's own thread: the place check from the tick, kills and hand-ins through EnqueueAction.
        // The stamp names come only from QuestGuide.DetectorStamp (via the planner), and the only writer is ApplyQuestTrackerDetectorWrites.

        /// <summary>The primary guide, or null (none, unknown, or not in the catalog). <paramref name="latched"/> is the done latch.</summary>
        private QuestGuide QuestTrackerPrimaryGuide(out bool latched) => QuestTrackerPrimaryGuide(out latched, out _);

        /// <summary>
        /// The primary guide and the catalog it came from, read once: the wrapped-step filters and the planner look up the guide's bound
        /// guides in that same catalog, so a catalog swap between the two reads cannot split them.
        /// </summary>
        private QuestGuide QuestTrackerPrimaryGuide(out bool latched, out QuestGuideCatalog catalog)
        {
            latched = false;
            catalog = QuestGuideCatalog.Current;

            if (QuestTrackerPrimary.Parse(GetProperty(PropertyString.QuestTrackerPrimary), out var id, out latched) != PrimaryKind.Quest)
                return null;

            return catalog.Get(id);
        }

        /// <summary>
        /// Place detection: the primary guide's enter steps against where the player stands. Runs when the landblock changes, when the
        /// primary is written, when a stamp changes while the guide has enter steps, and as a 5 s backstop (items and the like can make a
        /// step reachable without either). The backstop is armed only while the primary guide has an enter step, so everyone else pays
        /// the one compare in <see cref="CheckQuestTrackerLeave"/>.
        /// </summary>
        private void RunQuestTrackerEnterCheck(ACE.Entity.Position loc)
        {
            Volatile.Write(ref questEnterBackstopAtMs, 0);

            if (!QuestTrackerReplies.IsEnabled())
                return;

            var guide = QuestTrackerPrimaryGuide(out var latched, out var catalog);

            if (guide == null || !catalog.TrackedHasEnterSteps(guide) || QuestLatchStands(guide, latched))
                return;

            Volatile.Write(ref questEnterBackstopAtMs, System.Environment.TickCount64 + QuestEnterBackstopMs);

            ApplyQuestTrackerDetectorWrites(QuestTrackerDetectors.PlanTracked(guide, catalog, new PlayerQuestStatusFacts(this, WorldQuestStatusQuestCache.Instance), latched,
                new DetectorTrigger.Enter((ushort)(loc.Cell >> 16), loc.RealmID)));
        }

        /// <summary>
        /// Step latches: asks the planner to write the row of every step whose own condition holds (QuestTrackerDetectors.PlanLatches; reachability gates optional steps only).
        /// Runs on the player's tick after an item or stamp hook, a new primary, or a place check, so it is at most one evaluation per tick that
        /// asked. Writing a row fires the stamp hook again, which asks once more and finds nothing to write.
        /// </summary>
        private void RunQuestTrackerObserve()
        {
            Interlocked.Exchange(ref questObservePending, 0);

            if (!QuestTrackerReplies.IsEnabled())
                return;

            var guide = QuestTrackerPrimaryGuide(out var latched, out var catalog);

            // A new run beats the latch (a login or a place change finds one whose stamp hook was missed).
            if (latched && ReleaseStaleQuestLatch())
                latched = false;

            if (guide == null || latched || !catalog.TrackedHasLatches(guide))
                return;

            ApplyQuestTrackerDetectorWrites(QuestTrackerDetectors.PlanTracked(guide, catalog, new PlayerQuestStatusFacts(this, WorldQuestStatusQuestCache.Instance), latched,
                new DetectorTrigger.Observe()));
        }

        /// <summary>
        /// True when the primary guide has a kill step for this wcid: the death hook's cheap filter, read from the victim's thread (a
        /// property read and a dictionary lookup, nothing written). The action re-checks on this player's own thread.
        /// </summary>
        public bool QuestTrackerWatchesKill(int wcid)
        {
            var guide = QuestTrackerPrimaryGuide(out var latched, out var catalog);
            // The victim's thread. The latch test reads the registry (under the character's database lock) only for a latched guide the
            // repeat-run rule covers, after the cheap wcid filter.
            return guide != null && catalog.TrackedWatchesKill(guide, wcid) && !QuestLatchStands(guide, latched);
        }

        /// <summary>This player earned kill credit for a creature of this wcid. Player's own thread (the death hook queues it).</summary>
        public void OnQuestTrackerKill(int wcid)
        {
            if (!QuestTrackerReplies.IsEnabled())
                return;

            var guide = QuestTrackerPrimaryGuide(out var latched, out var catalog);

            if (guide == null || QuestLatchStands(guide, latched))
                return;

            ApplyQuestTrackerDetectorWrites(QuestTrackerDetectors.PlanTracked(guide, catalog, new PlayerQuestStatusFacts(this, WorldQuestStatusQuestCache.Instance), latched,
                new DetectorTrigger.Kill(wcid)));
        }

        /// <summary>
        /// This player handed an item to an NPC (the Give path after the item is consumed, or an emote's TakeItems). Queues the work onto
        /// this player's action queue with the two wcids captured, from whichever thread the hand-in ran on. One HashSet lookup for every
        /// item no guide names.
        /// </summary>
        public void QueueQuestTrackerHandIn(uint itemWcid, uint npcWcid)
        {
            if (!QuestGuideCatalog.Current.HasHandInDetector(itemWcid))
                return;

            var item = (int)itemWcid;
            var npc = (int)npcWcid;

            EnqueueAction(new ActionEventDelegate(() => OnQuestTrackerHandIn(item, npc)));
        }

        private void OnQuestTrackerHandIn(int itemWcid, int npcWcid)
        {
            if (!QuestTrackerReplies.IsEnabled())
                return;

            var guide = QuestTrackerPrimaryGuide(out var latched, out var catalog);

            if (guide == null || QuestLatchStands(guide, latched))
                return;

            ApplyQuestTrackerDetectorWrites(QuestTrackerDetectors.PlanTracked(guide, catalog, new PlayerQuestStatusFacts(this, WorldQuestStatusQuestCache.Instance), latched,
                new DetectorTrigger.HandIn(itemWcid, npcWcid)));
        }

        /// <summary>
        /// This player used (talked to) a creature: the one hook for a talk step, called from WorldObject.OnActivate once per
        /// successful use (after CheckUseRequirements), before the emote and ActOnUse dispatch, so an emote NPC, a vendor and a station NPC
        /// all count. Queues the work onto this player's action queue with the wcid and the player's realm captured, and only when the
        /// player's own tracked guide has a talk step for this npc: one HashSet lookup for every creature no guide names, then a property
        /// read and a dictionary lookup for an npc some guide names (nothing is allocated for a player who is not tracking such a guide).
        /// </summary>
        public void QueueQuestTrackerTalk(uint npcWcid)
        {
            if (!QuestGuideCatalog.Current.HasTalkDetector(npcWcid))
                return;

            var npc = (int)npcWcid;
            var tracked = QuestTrackerPrimaryGuide(out var latched, out var catalog);

            if (tracked == null || !catalog.TrackedWatchesTalk(tracked, npc) || QuestLatchStands(tracked, latched))
                return;

            var realm = Location?.RealmID ?? 0;

            EnqueueAction(new ActionEventDelegate(() => OnQuestTrackerTalk(npc, realm)));
        }

        private void OnQuestTrackerTalk(int npcWcid, int realm)
        {
            if (!QuestTrackerReplies.IsEnabled())
                return;

            var guide = QuestTrackerPrimaryGuide(out var latched, out var catalog);

            if (guide == null || QuestLatchStands(guide, latched))
                return;

            ApplyQuestTrackerDetectorWrites(QuestTrackerDetectors.PlanTracked(guide, catalog, new PlayerQuestStatusFacts(this, WorldQuestStatusQuestCache.Instance), latched,
                new DetectorTrigger.Talk(npcWcid, realm)));
        }

        /// <summary>
        /// The one writer of detector rows: QuestManager Erase then Update, never SetQuestCompletions (which stores 0 for a name with no
        /// world row). Gated on the tracker's kill switch. Must run on this player's own thread.
        /// </summary>
        internal void ApplyQuestTrackerDetectorWrites(IReadOnlyList<DetectorWrite> writes)
        {
            if (writes == null || writes.Count == 0 || !QuestTrackerReplies.IsEnabled())
                return;

            foreach (var write in writes)
            {
                if (write.EraseFirst)
                    QuestManager.Erase(write.Stamp);

                if (write.Update)
                    QuestManager.Update(write.Stamp);
            }
        }

        private void RunDesktopQuestLatch()
        {
            Interlocked.Exchange(ref questLatchPending, 0);

            if (QuestTracker != null || !QuestTrackerReplies.IsEnabled())
                return;

            // While the world quest rows load and a new run may have begun, a latch written now could record the last run for this one.
            var tracked = QuestTrackerPrimaryGuide(out _);

            if (tracked?.RepeatFinishStamp != null && QuestTrackerEvaluator.MayBeANewRun(tracked, QuestLatchFacts)
                && !WorldQuestStatusQuestCache.Instance.EnsureCached(tracked.WarmStamps))
            {
                Volatile.Write(ref questLatchPending, 1);
                return;
            }

            if (ReleaseStaleQuestLatch())
                return;

            var latched = QuestTrackerDesktopLatch.Latched(GetProperty(PropertyString.QuestTrackerPrimary), QuestGuideCatalog.Current,
                new PlayerQuestStatusFacts(this, WorldQuestStatusQuestCache.Instance));

            // Through the one writer, so the completion row is written and a chain-on-complete guide is noticed.
            if (latched != null)
                WriteQuestTrackerPrimary(latched);
        }
    }
}
