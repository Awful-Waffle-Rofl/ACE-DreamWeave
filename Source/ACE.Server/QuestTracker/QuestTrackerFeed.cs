using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using ACE.Common;
using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.Pins;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// Everything a <see cref="QuestTrackerFeed"/> reads or does outside itself, so the feed runs without a Player in tests.
    /// Production wiring: Player_QuestTracker.cs.
    /// </summary>
    public sealed class QuestTrackerFeedEnvironment
    {
        public IQuestTrackerFacts Facts { get; init; }

        /// <summary>The raw PropertyString 9044 value, or null.</summary>
        public Func<string> ReadPrimary { get; init; }

        /// <summary>Writes PropertyString 9044; null removes it.</summary>
        public Action<string> WritePrimary { get; init; }

        /// <summary>Keeps the part the player chose (request op ChoosePart), on the player, in memory. Null: every choice is ignored.</summary>
        public Action<QuestPartChoice> ChoosePart { get; init; }

        /// <summary>Where the player stands now.</summary>
        public Func<Position> Location { get; init; }

        /// <summary>Receives each encoded QuestTrackerUpdate body (everything after the opcode).</summary>
        public Action<byte[]> Send { get; init; }

        public Func<bool> Enabled { get; init; } = QuestTrackerReplies.IsEnabled;

        public Func<QuestGuideCatalog> Catalog { get; init; } = () => QuestGuideCatalog.Current;

        public QuestPinPlanner Pins { get; init; }

        /// <summary>Monotonic milliseconds; drives the 250 ms coalescing and the retry timers.</summary>
        public Func<long> NowMs { get; init; } = () => Environment.TickCount64;

        public Func<uint> NowUnix { get; init; } = () => (uint)Time.GetUnixTime();

        /// <summary>
        /// Warms the world quest rows a cooldown reads (they come from a non-blocking cache). False while they load: the feed then
        /// looks again shortly, so a cooldown is not missed. Defaults to "always ready".
        /// </summary>
        public Func<IEnumerable<string>, bool> EnsureWorldQuests { get; init; } = _ => true;

        /// <summary>One system chat line to the player; null (tests, no session) drops it. The web Random op answers "nothing to pick" with it.</summary>
        public Action<string> Say { get; init; }

        /// <summary>v8: where the creature and NPC names of a kill task catalog come from. Default: none.</summary>
        public Func<KillTaskCatalog, IKillTaskNames> KillTaskNameSource { get; init; } = _ => KillTaskNames.None;

        /// <summary>Whether a finished guide's <c>next</c> is followed (quest_tracker_chain_enabled): v8 Untrack by id asks.</summary>
        public Func<bool> ChainEnabled { get; init; } = () => true;

        public Action<Action> RunBackground { get; init; } = work => System.Threading.Tasks.Task.Run(work);

        /// <summary>The one writer of derived registry rows (Player.ApplyQuestTrackerDetectorWrites); a step mark is written and removed through it. Null refuses every mark.</summary>
        public Action<IReadOnlyList<DetectorWrite>> ApplyWrites { get; init; }

        /// <summary>The session's recent Random picks, shared with the /quest command so both draw from one skip list.</summary>
        public QuestRerollHistory Rerolls { get; init; } = new QuestRerollHistory();

        /// <summary>A draw in [0, 1) for the random picker.</summary>
        public Func<double> Rng { get; init; } = () => ACE.Common.ThreadSafeRandom.Next(0.0f, 1.0f);

        /// <summary>Changes whenever the guide catalog was reloaded (see <see cref="QuestTrackerReload"/>).</summary>
        public Func<int> ReloadEpoch { get; init; } = () => QuestTrackerReload.Epoch;

        /// <summary>
        /// Changes whenever a world event started or stopped (<see cref="ACE.Server.Managers.EventManager.StateEpoch"/>): a seasonal guide opens or closes with its event,
        /// so the feed re-sends its tracker (the web client asks for a fresh status on every tracker message) and the Eligible and OutOfSeason bits follow.
        /// </summary>
        public Func<int> SeasonEpoch { get; init; } = () => ACE.Server.Managers.EventManager.StateEpoch;

        /// <summary>
        /// The wire version the session is answered in: <c>min(client Subscribe version, QuestTrackerWire.MaxVersion)</c> (Docs/WebClient/quest-tracker-v2.md to -v7.md). 1 until
        /// the Subscribe says otherwise; <see cref="QuestTrackerFeed.SetClientVersion"/> changes it on a later Subscribe.
        /// </summary>
        public uint WireVersion { get; init; } = QuestTrackerWire.Version;

        /// <summary>
        /// Tests only: replaces the v6 sub-steps view just before it is encoded, so a test can hand the encoder a block it refuses (the evaluator never produces one).
        /// Null (the default, and the production wiring) leaves the view as built.
        /// </summary>
        internal Func<QuestTrackerSubStepsView, QuestTrackerSubStepsView> SubStepsHook { get; init; }

        /// <summary>
        /// Builds the v2 kind 4 Stamps view (counts, switch, ladder rows) on the flushing thread. Null (the default) means this session gets no kind 4:
        /// production wiring is Player_QuestTracker.cs.
        /// </summary>
        public Func<QuestStampsView> Stamps { get; init; }

        /// <summary>
        /// Changes when the ladder was reloaded or the milestone switch flipped, so a kind 4 is re-sent; compared by value, checked at the
        /// coalescing cadence. Defaults to a constant.
        /// </summary>
        public Func<object> StampsSignature { get; init; } = () => null;

        /// <summary>
        /// Where a guide's giver is placed in the world, for the "newly started" offer: when one stamp starts several guides at once, only the
        /// ones whose giver stands on the player's landblock are announced. Production wiring: <see cref="WorldWcidPlacements.Instance"/>
        /// (Player_QuestTracker.cs). Null (the default) turns the location filter off.
        /// </summary>
        public IWcidPlacements Placements { get; init; }

        /// <summary>Where the v2 quest block's reward block comes from. The server sets <see cref="QuestRewardService.Shared"/>; the default answers every guide Unknown.</summary>
        public IQuestRewardSource Rewards { get; init; } = UnknownQuestRewardSource.Instance;
    }

    /// <summary>
    /// The quest tracker feed of ONE subscribed session (Docs/WebClient/quest-tracker-v1.md). It exists only after the session
    /// sent QuestTrackerSubscribe; <c>Player.QuestTracker</c> is null otherwise, so a desktop player pays one null check at each hook
    /// and is never sent a 0x4457 message. INVARIANT: no tracker object, nothing is sent, ever.
    ///
    /// Threading: the On* hooks may run on any thread (landblock threads, the network thread). They do no work beyond a filter
    /// and one flag write: the evaluation is always of the whole tracker, so a flag is the whole of the "queue". <see cref="Flush"/>
    /// runs on the player's own tick (Player_Tick), as do <see cref="HandleRequest"/> and <see cref="Resync"/> (the player's action
    /// queue); that thread alone evaluates, keeps state and sends.
    ///
    /// Cadence: a hook-driven evaluation runs at most once per <see cref="CoalesceMs"/>. A subscribe, a request and a kill-switch
    /// change are sent at once. The pin is re-resolved only on a space change, a step change, a guide reload, or while it is
    /// still pending (then at most once a second), never on every tick.
    ///
    /// Timers beyond the coalescing one (all on the flushing thread, all one-shot, none a per-tick cost):
    /// <list type="bullet">
    /// <item><see cref="PinPendingRetryMs"/> (1 s): a wcid placement was still loading, so the pin was left out; ask again.</item>
    /// <item><see cref="WorldQuestWarmRetryMs"/> (500 ms): a cooldown or a Quest Log page read a world quest row that was still loading.</item>
    /// <item>The cooldown's own end: an evaluation that shows Cooldown is scheduled again for <c>availableAtUnix</c>, so the flag clears on time.</item>
    /// <item><see cref="FailureRetryMs"/> (5 s): a flush threw (a failed send, say); the next evaluation is forced and always sends.</item>
    /// </list>
    /// A pin that depends on the player's landblock (a relative or by-wcid location) is also re-picked when the player crosses into
    /// another landblock of the same space.
    /// </summary>
    public sealed class QuestTrackerFeed
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const int CoalesceMs = 250;
        public const int PinPendingRetryMs = 1000;
        public const int WorldQuestWarmRetryMs = 500;
        public const int FailureRetryMs = 5000;

        /// <summary>How long a Quest Log reply waits for the world quest rows of its page before it is sent with what is known.</summary>
        public const int LogWarmGiveUpMs = 5000;

        private readonly QuestTrackerFeedEnvironment env;

        // ---- any thread ----
        // The guide the hooks watch together with the catalog it came from, as ONE reference so a hook never pairs a new guide with an old
        // catalog (the catalog holds the guide's bound guides: wrapped steps are watched through them).
        private volatile HookTarget hook;
        private int dirty;
        private int force;

        // ---- the flushing thread only ----
        private bool enabled = true;
        private bool disabledPending;
        private long nextEnabledCheckMs;
        private long nextEvalMs;
        private long pinRetryAtMs;
        private long warmRetryAtMs;
        private long cooldownEndsAtMs;
        private long failRetryAtMs;
        private int pendingLogPage;
        private long logRetryAtMs;
        private long logGiveUpAtMs;
        private long randomRetryAtMs;
        private long randomGiveUpAtMs;

        /// <summary>The filter of the latest Random pick asked for, kept for its retries; null for a plain Random.</summary>
        private RandomFilter randomFilter;

        /// <summary>v9: the id of the latest Random offer, when it went out with its reward Pending and is owed one Update; else null.</summary>
        private string pendingOfferId;
        private bool pinUsesLandblock;
        private int seenEpoch;
        private int seenSeasonEpoch;

        /// <summary>Set when a world event started or stopped: the next evaluation sends the tracker even if its bytes are unchanged, so the client asks for a fresh status.</summary>
        private int seasonResend;
        private int seenRewardEpoch;
        private bool pinDirty = true;
        private string pinKeyGuide;
        private int pinKeyStep = int.MinValue;
        private QuestTrackerPinView lastPin;
        private PortalEdge lastWaypoint;
        private bool haveSpace;
        private ushort lastLandblock;
        private uint lastInstance;
        private SpaceKey lastSpace;
        private byte[] lastBody;
        private string knownId;
        private string knownTitle;
        private string knownWiki;
        private readonly HashSet<string> logged = new();

        // The List reply has its own pending slot, so an op-4 page request cannot cancel it (or the reverse).
        private bool pendingList;
        private long listRetryAtMs;
        private long listGiveUpAtMs;

        // ---- v3 catalog and status ----
        // catalogStateForce: any thread (a Subscribe): send a CatalogState at the next flush whatever was sent before. The rest is the flushing thread's.
        private int catalogStateForce;
        private int seenCatalogReload;
        private int seenCatalogReward;
        private bool haveCatalogState;
        private ulong lastStateHash;
        private bool lastStatePending;
        private ulong lastFullHash;
        private long lastFullAtMs = long.MinValue;
        private bool pendingStatus;
        private ulong pendingStatusHash;
        private long statusRetryAtMs;
        private long statusGiveUpAtMs;

        /// <summary>A catalog is sent to one session at most once per this long for the same hash (a repeat request inside it is ignored).</summary>
        public const int CatalogResendMinMs = 5000;

        /// <summary>CatalogState updates sent so far. For tests.</summary>
        internal int CatalogStateSendCount;

        /// <summary>Full catalogs sent so far (one count per catalog, not per chunk). For tests.</summary>
        internal int CatalogSendCount;

        /// <summary>Status replies sent so far. For tests.</summary>
        internal int StatusSendCount;

        // ---- v2 Quest started ----
        // started: ids of the guides the character has begun, as of the last look (null until built, for v2 sessions only). The hook thread reads
        // startedIndex (stamp -> the guides that watch it) and queues the stamp; the flushing thread re-checks only those guides.
        private HashSet<string> started;
        // Guides already announced (or started at the baseline) this session. Additive: a guide that stops being started and starts again is
        // not announced twice, so a consumable item step does not toast on every regain. Rebuilt with the baseline.
        private HashSet<string> announced;
        private QuestGuideCatalog startedCatalog;
        private volatile Dictionary<string, QuestGuide[]> startedIndex;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> pendingStarted = new(StringComparer.OrdinalIgnoreCase);
        private int wireVersion;
        private int startedReset;
        private volatile Dictionary<int, QuestGuide[]> startedItemIndex;
        private volatile QuestGuide[] startedItemGuides;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> pendingStartedGuides = new(StringComparer.OrdinalIgnoreCase);

        // A newly started guide whose cooldown stamp row is still loading: id -> (guide, give-up time). Flushing thread only.
        private readonly Dictionary<string, (QuestGuide Guide, long GiveUpAtMs)> startedWarming = new(StringComparer.OrdinalIgnoreCase);
        private long startedWarmRetryAtMs;

        // The new-player series (see QuestTrackerSeries), derived once per catalog instance. Flushing thread only.
        private QuestGuideCatalog seriesCatalog;
        private HashSet<string> seriesIds;

        // A group of several newly started guides waiting for their givers' world placements to load, so the ones on the player's landblock
        // can be picked: guides, give-up time, next retry. Flushing thread only.
        private List<QuestGuide> locationPending;
        private long locationGiveUpAtMs;
        private long locationRetryAtMs;

        // ---- v2 Stamps (kind 4) ----
        // stampsDirty: any thread, set by the stamp count / milestone / gem-claim hooks. stampsForce: a Subscribe (or the first one): send at the next
        // flush whatever the last body was. The rest is the flushing thread's.
        private int stampsDirty;
        private int stampsForce;
        private long nextStampsMs;
        private long nextStampsSignatureMs;
        private byte[] lastStampsBody;
        private object stampsSignature;
        private bool haveStampsSignature;

        /// <summary>True when a hook asked for a kind 4 that has not been sent yet. For tests.</summary>
        internal bool IsStampsDirty => Volatile.Read(ref stampsDirty) != 0;

        /// <summary>Kind 4 updates sent so far. For tests.</summary>
        internal int StampsSendCount;

        private bool IsV2 => Volatile.Read(ref wireVersion) >= 2;

        private bool IsV3 => Volatile.Read(ref wireVersion) >= 3;
        private bool IsV7 => Volatile.Read(ref wireVersion) >= QuestTrackerWire.V7;

        /// <summary>v9: a Random pick is sent as an offer, and nothing is written or listed until the player accepts it.</summary>
        internal bool OffersRandom => Volatile.Read(ref wireVersion) >= QuestTrackerWire.V9;

        // ---- v8 kill tasks ----
        // Only a v8 session has one, so a v1-v7 session builds and evaluates nothing for kill tasks.
        private volatile KillTaskFeed killTasks;

        /// <summary>The kill task half of a v8 session, or null. For tests.</summary>
        internal KillTaskFeed KillTasks => killTasks;

        /// <summary>Whether this v8 session shows <paramref name="guideId"/> as a kill task row and never as its quest.</summary>
        private bool IsKillTask(QuestGuideCatalog catalog, string guideId)
            => killTasks != null && KillTaskCatalog.Of(catalog).Get(guideId) != null;

        /// <summary>
        /// A Track of a kill task: its row joins the list, unless this character has no kill tasks, when <paramref name="refusal"/> is the line
        /// to say. False when this session tracks the guide as a quest.
        /// </summary>
        internal bool ShowKillTask(QuestGuideCatalog catalog, string guideId, out string refusal)
        {
            var list = killTasks;
            refusal = null;

            if (list == null || KillTaskCatalog.Of(catalog).Get(guideId) is not KillTask task)
                return false;

            refusal = KillTaskFeed.NoProgressLine(env.Facts);

            if (refusal == null)
                list.ShowTracked(task);

            return true;
        }

        /// <summary>
        /// The extra condition of this session's Random: null, none. A v8 session of a character with no kill tasks (mule, PvP template) is offered
        /// none, as its list would stay empty.
        /// </summary>
        internal Func<QuestGuide, bool> RandomAccepts(QuestGuideCatalog catalog)
        {
            if (killTasks == null || KillTaskFeed.NoProgressLine(env.Facts) == null)
                return null;

            var tasks = KillTaskCatalog.Of(catalog);
            return g => tasks.Get(g.Id) == null;
        }

        /// <summary>A typed /quest random answers instead of a Random still waiting for the world quest rows, and of an offer still waiting for its reward.</summary>
        internal void CancelPendingRandom()
        {
            randomRetryAtMs = 0;
            randomFilter = null;
            EndOfferWait();
        }

        /// <summary>
        /// Below v9, a Random was answered with <paramref name="pick"/> (null: nothing fits). The last kill task it put on the list goes; a kill task
        /// picked now joins it, and then this returns true: nothing is to be tracked.
        /// </summary>
        internal bool TakeRandomPick(QuestGuideCatalog catalog, QuestGuide pick)
        {
            var list = killTasks;

            if (list == null)
                return false;

            list.DropPick();

            if (pick == null || KillTaskCatalog.Of(catalog).Get(pick.Id) is not KillTask task)
                return false;

            list.ShowPicked(task);
            return true;
        }

        /// <summary>Ends the wait for the latest offer's reward summary: no Update is sent for it.</summary>
        internal void EndOfferWait() => pendingOfferId = null;

        /// <summary>v9: sends <paramref name="pick"/> as an offer. It replaces any earlier one, so only this one can be updated.</summary>
        internal void OfferRandom(QuestGuideCatalog catalog, QuestGuide pick)
        {
            EndOfferWait();
            var reward = env.Rewards.Get(pick);
            SendOffer(catalog, pick, reward, update: false);

            if (reward.Status == QuestRewardStatus.Pending)
                pendingOfferId = pick.Id;
        }

        /// <summary>A reward summary finished: the offer that went out as Pending is sent once more, if its own summary is the one.</summary>
        private void UpdatePendingOffer()
        {
            if (pendingOfferId == null)
                return;

            // By id in the live catalog: after a reload the old guide object is never derived again, and would read Unknown.
            var catalog = env.Catalog();
            var guide = catalog.Get(pendingOfferId);

            if (guide == null)
            {
                EndOfferWait();
                return;
            }

            var reward = env.Rewards.Get(guide);

            if (reward.Status == QuestRewardStatus.Pending)
                return;

            EndOfferWait();
            SendOffer(catalog, guide, reward, update: true);
        }

        private void SendOffer(QuestGuideCatalog catalog, QuestGuide g, QuestRewardBlock reward, bool update)
        {
            var flags = (g.Exclusive ? RandomOfferFlags.Exclusive : 0)
                | (g.NeedsGroup ? RandomOfferFlags.Group : 0)
                | (KillTaskCatalog.Of(catalog).Get(g.Id) != null ? RandomOfferFlags.KillTask : 0)
                | (update ? RandomOfferFlags.Update : 0);
            var recommended = g.Level?.Recommended;

            Emit(QuestTrackerWire.EncodeRandomOffer(env.NowUnix(), new RandomOfferView(flags,
                QuestEvaluation.LevelOf(recommended), QuestEvaluation.LevelOf(recommended == null ? null : g.Level.RecommendedMax), g.Id, g.Title,
                QuestEvaluation.LevelOf(g.Level?.Min), QuestEvaluation.LevelOf(g.Level?.Max), QuestKindResolver.Resolve(g, env.Facts), reward), WireVersion), countAsTracker: false);
        }

        private void ApplyKillTaskVersion()
        {
            if (WireVersion < QuestTrackerWire.V8)
                killTasks = null;
            else
                (killTasks ??= new KillTaskFeed(env, () => WireVersion)).Resubscribe();
        }

        /// <summary>Any thread: a kill was counted on <paramref name="stamp"/>. Only a counter no guide reads is kept; guides hear of it by the stamp hook.</summary>
        public void OnLooseKillCount(string stamp, string creatureName, int have, int need)
            => killTasks?.NoteLooseKill(stamp, creatureName, have, need);

        /// <summary>QuestStarted updates sent so far. For tests.</summary>
        internal int StartedSendCount;

        /// <summary>Evaluations run so far. For tests: proves hooks coalesce.</summary>
        internal int EvaluationCount;

        /// <summary>Tracker or Disabled updates sent so far. For tests.</summary>
        internal int SendCount;

        /// <summary>Times the pin planner was asked. For tests: proves the pin is not resolved on every tick.</summary>
        internal int PinResolveCount;

        public const int KillTaskPlacesMaxRetryMs = 300_000;

        public QuestTrackerFeed(QuestTrackerFeedEnvironment env)
        {
            this.env = env ?? throw new ArgumentNullException(nameof(env));
            wireVersion = (int)QuestTrackerWire.Negotiate(env.WireVersion);

            if (env.Facts == null || env.ReadPrimary == null || env.WritePrimary == null || env.Location == null || env.Send == null || env.Pins == null)
                throw new ArgumentException("A quest tracker feed needs facts, a primary reader and writer, a location, a sender and a pin planner.", nameof(env));

            seenEpoch = env.ReloadEpoch();
            seenSeasonEpoch = env.SeasonEpoch();
            Volatile.Write(ref stampsForce, 1);
            Volatile.Write(ref catalogStateForce, 1);
            seenRewardEpoch = env.Rewards.Epoch;
            seenCatalogReload = seenEpoch;
            seenCatalogReward = seenRewardEpoch;
            ApplyKillTaskVersion();
            Resync();
        }

        /// <summary>The wire version this session is answered in (1, 2, 3 or 4).</summary>
        public uint WireVersion => (uint)Volatile.Read(ref wireVersion);

        /// <summary>
        /// A Subscribe's version: the session is answered in <c>min(version, QuestTrackerWire.MaxVersion)</c> from the next flush, which is forced. Raising it to 2 starts
        /// the Quest started cache; it is never lowered below 1.
        /// </summary>
        public void SetClientVersion(uint clientVersion)
        {
            var negotiated = (int)QuestTrackerWire.Negotiate(clientVersion);

            // The started cache is only kept while the session is v2: any change of version rebuilds it (silently) on the next v2 flush.
            if (Interlocked.Exchange(ref wireVersion, negotiated) != negotiated)
                Volatile.Write(ref startedReset, 1);

            // A Subscribe (and so any change of version) starts the client over: an offer it was shown is not updated.
            EndOfferWait();

            // A Subscribe is a resync of everything the session shows, the stamp ladder and the catalog hash included (they follow the tracker).
            Volatile.Write(ref stampsForce, 1);
            Volatile.Write(ref catalogStateForce, 1);
            ApplyKillTaskVersion();
            Resync();
        }

        /// <summary>The guide whose stamps and items the hooks currently watch (null when there is no primary quest). For tests.</summary>
        internal QuestGuide HookGuide => hook?.Guide;

        /// <summary>True when a hook (or anything else) has asked for an evaluation that has not run yet. For tests.</summary>
        internal bool IsDirty => Volatile.Read(ref dirty) != 0;

        private sealed class HookTarget
        {
            public HookTarget(QuestGuide guide, QuestGuideCatalog catalog)
            {
                Guide = guide;
                Catalog = catalog;
            }

            public QuestGuide Guide { get; }
            public QuestGuideCatalog Catalog { get; }
        }

        // ------------------------------------------------------------------ hooks (any thread, no evaluation)

        /// <summary>QuestManager write sites: a registry row of this quest changed. Ignored unless the primary guide reads the stamp; returns whether it does.</summary>
        public bool OnQuestChanged(string questName)
        {
            NoteStartedCandidate(questName);
            NoteGemClaimCandidate(questName);
            killTasks?.NoteQuest(questName);

            var target = hook;

            if (target != null && !string.IsNullOrEmpty(questName) && target.Catalog.TrackedWatchesStamp(target.Guide, questName))
            {
                MarkDirty();
                return true;
            }

            return false;
        }

        /// <summary>QuestManager.EraseAll: several registry rows changed.</summary>
        public void OnQuestsChanged(IEnumerable<string> questNames)
        {
            var target = hook;

            if (questNames == null)
                return;

            if (IsV2)
            {
                foreach (var name in questNames)
                {
                    NoteStartedCandidate(name);
                    NoteGemClaimCandidate(name);
                    killTasks?.NoteQuest(name);
                }
            }

            if (target == null)
                return;

            foreach (var name in questNames)
            {
                if (!string.IsNullOrEmpty(name) && target.Catalog.TrackedWatchesStamp(target.Guide, name))
                {
                    MarkDirty();
                    return;
                }
            }
        }

        /// <summary>
        /// A container add or remove, a stack change: the count of this item's wcid may have changed. A container moving in or out
        /// changes the counts of everything inside it, so it counts as a change whenever the guide reads any item.
        /// </summary>
        public void OnItemChanged(WorldObject item)
        {
            if (item != null && IsV2)
            {
                if (item is Container)
                {
                    NoteStartedContainerMoved();
                    killTasks?.NoteContainer();
                }
                else
                {
                    NoteStartedItemCandidate(item.WeenieClassId);
                    killTasks?.NoteItem(item.WeenieClassId);
                }
            }

            var target = hook;

            if (target == null || item == null)
                return;

            if (item is Container)
            {
                if (target.Catalog.TrackedReadsAnyItem(target.Guide))
                    MarkDirty();
            }
            else
                OnItemChanged(item.WeenieClassId);
        }

        /// <summary>Test seam for <see cref="OnItemChanged(WorldObject)"/>.</summary>
        public void OnItemChanged(uint wcid)
        {
            NoteStartedItemCandidate(wcid);
            killTasks?.NoteItem(wcid);

            var target = hook;

            if (target != null && target.Catalog.TrackedReadsItem(target.Guide, (int)wcid))
                MarkDirty();
        }

        private void MarkDirty() => Interlocked.Exchange(ref dirty, 1);

        /// <summary>
        /// Any thread: this character's quest stamp count, the account total or high-water mark moved, or a milestone was crossed. The next flush at
        /// least <see cref="CoalesceMs"/> after the last kind 4 re-sends it, so a burst of stamps is one message. A flag write only.
        /// </summary>
        public void OnStampsChanged() => Interlocked.Exchange(ref stampsDirty, 1);

        /// <summary>v2 only, any thread: a gem's claim quest changed (a claim at Deed-Counter Watari Jun), which flips a row's GemClaimed bit.</summary>
        private void NoteGemClaimCandidate(string questName)
        {
            if (env.Stamps != null && IsV2 && ACE.Server.Entity.QuestStampMilestones.IsGemClaimQuest(questName))
                OnStampsChanged();
        }

        /// <summary>v2 only, any thread: an item some guide reads changed, so those guides are re-checked for "started" (a hasItem step can start a quest).</summary>
        private void NoteStartedItemCandidate(uint wcid)
        {
            if (!IsV2)
                return;

            var index = startedItemIndex;

            if (index != null && index.TryGetValue((int)wcid, out var guides))
                foreach (var g in guides)
                    pendingStartedGuides[g.Id] = 1;
        }

        /// <summary>v2 only, any thread: a container moved, which changes the counts of everything inside it, so every guide that reads an item is re-checked.</summary>
        private void NoteStartedContainerMoved()
        {
            var all = startedItemGuides;

            if (all != null)
                foreach (var g in all)
                    pendingStartedGuides[g.Id] = 1;
        }

        /// <summary>v2 only, any thread: a stamp some guide watches changed, so those guides are re-checked for "started" on the next flush.</summary>
        private void NoteStartedCandidate(string questName)
        {
            if (string.IsNullOrEmpty(questName) || !IsV2)
                return;

            var index = startedIndex;

            if (index != null && index.ContainsKey(questName))
                pendingStarted[questName] = 1;
        }

        /// <summary>A second Subscribe, or construction: the next flush sends the full tracker whatever changed.</summary>
        public void Resync() => Volatile.Write(ref force, 1);

        // ------------------------------------------------------------------ requests (the player's action queue)

        /// <summary>
        /// A QuestTrackerRequest from a subscribed session. Track and Untrack change the primary quest; Done latches a manual-finish guide; MarkStep and UnmarkStep tick or untick a markable step by hand; ChoosePart (v10) puts the pin on one part of the current step; Random is the picker's (QuestRandomPicker, shared with /quest random), RandomFiltered (v7) the same pick limited by a search text and a reward mask (from v9 either only offers the pick); Log answers a log page. Every
        /// other op is answered with the tracker. While the kill switch is off every op is answered with Disabled.
        /// </summary>
        public void HandleRequest(QuestTrackerRequest req)
        {
            try
            {
                // Ops 9 and up are out of range below v3: dropped without a reply, as an old server drops them, whatever the kill switch says.
                if (req.Op >= QuestTrackerOp.CatalogRequest && !IsV3)
                    return;

                // Op 11 is out of range below v7: dropped the same way.
                if (req.Op == QuestTrackerOp.RandomFiltered && !IsV7)
                    return;

                if (!env.Enabled())
                {
                    Resync();
                    return;
                }

                switch (req.Op)
                {
                    case QuestTrackerOp.Track:
                    {
                        randomRetryAtMs = 0;
                        randomFilter = null;
                        EndOfferWait();
                        var guide = QuestGuideLookup.Find(env.Catalog(), req.QuestId);

                        if (guide?.UntrackOnLeave != null && CurrentLandblock() is ushort lb && QuestTrackerLeave.HasLeft(guide, lb))
                            env.Say?.Invoke(QuestTrackerCommandService.CannotTrackHere(guide));
                        else if (QuestPrerequisites.RefusalLine(guide, env.Catalog(), env.Facts, QuestPrerequisites.LatchedDoneId(env.ReadPrimary())) is string locked)
                            env.Say?.Invoke(locked);
                        else if (QuestSeason.TrackRefusal(guide, env.Catalog(), env.Facts, QuestPrerequisites.LatchedDoneId(env.ReadPrimary())) is string closed)
                            env.Say?.Invoke(closed);
                        else if (guide != null)
                        {
                            // A kill task is not a primary quest in v8: its row joins the list, and nothing is written.
                            if (!ShowKillTask(env.Catalog(), guide.Id, out var refusal))
                                env.WritePrimary(QuestTrackerPrimary.Format(guide.Id));
                            else if (refusal != null)
                                env.Say?.Invoke(refusal);
                        }

                        Resync();
                        break;
                    }

                    case QuestTrackerOp.Untrack:
                        EndOfferWait();

                        // v8 may name the quest it means to drop: only a finished one the server will not move on from is dropped. An empty id,
                        // and any id below v8, clears as before.
                        if (WireVersion < QuestTrackerWire.V8 || string.IsNullOrEmpty(req.QuestId) || MayUntrackFinished(req.QuestId))
                        {
                            randomRetryAtMs = 0;
                            randomFilter = null;
                            env.WritePrimary(null);
                        }

                        Resync();
                        break;

                    case QuestTrackerOp.Random:
                        randomFilter = null;
                        EndOfferWait();
                        RandomQuest(env.NowMs(), isRetry: false);
                        Resync();
                        break;

                    case QuestTrackerOp.RandomFiltered:
                        randomFilter = RandomFilter.Of(req.QuestId, req.RewardMask);
                        EndOfferWait();
                        RandomQuest(env.NowMs(), isRetry: false);
                        Resync();
                        break;

                    case QuestTrackerOp.Done:
                    {
                        // The same rule as /quest done. The reply goes to chat as the command's does: the tracker update shows the
                        // change, but a refusal (a stale button) would otherwise be a silent no-op.
                        QuestTrackerCommandService.TryFinishManual(env.Facts, env.Catalog(), env.ReadPrimary, env.WritePrimary, out var reply);
                        env.Say?.Invoke(reply);
                        Resync();
                        break;
                    }

                    case QuestTrackerOp.MarkStep:
                    case QuestTrackerOp.UnmarkStep:
                    {
                        // The same rules as /quest mark and /quest unmark; page is the zero-based step, questId the guide the click was made on
                        // (a mismatch is a stale click). Every answer, a refusal too, is a Tracker update plus the chat line.
                        string reply;

                        // A v6 session addresses a wrapped step's sub-step in the page's high byte (D7); a v1-v5 session passes the page through whole.
                        QuestTrackerMarks.SplitPage(req.Page, WireVersion, out var markStep, out var markSub);

                        if (req.Op == QuestTrackerOp.MarkStep)
                            QuestTrackerCommandService.TryMarkStep(env.Facts, env.Catalog(), env.ReadPrimary, env.ApplyWrites, markStep, req.QuestId ?? "", out reply, markSub);
                        else
                            QuestTrackerCommandService.TryUnmarkStep(env.Facts, env.Catalog(), env.ReadPrimary, env.ApplyWrites, markStep, req.QuestId ?? "", out reply, markSub);

                        env.Say?.Invoke(reply);
                        Resync();
                        break;
                    }

                    case QuestTrackerOp.ChoosePart:
                    {
                        // v10. Below it the op is unknown: the tracker alone. Accepted or not, nothing is said in chat and the forced update is the
                        // answer; an accepted choice moves the current part, so that same update resolves the pin again.
                        if (WireVersion >= QuestTrackerWire.V10 && env.ChoosePart != null)
                        {
                            QuestTrackerMarks.SplitPage(req.Page, WireVersion, out var chooseStep, out var choosePart);

                            if (QuestTrackerCommandService.TryChoosePart(env.Facts, env.Catalog(), env.ReadPrimary, chooseStep, choosePart, req.QuestId, out var choice))
                                env.ChoosePart(choice);
                        }

                        Resync();
                        break;
                    }

                    case QuestTrackerOp.Log:
                        SendLog(req.Page, env.NowMs(), isRetry: false);
                        break;

                    case QuestTrackerOp.List:
                        // Op 8 is out of range for a v1 session: answered like any unknown op, with the tracker.
                        if (!IsV2)
                            Resync();
                        else
                            SendList(env.NowMs(), isRetry: false);

                        break;

                    case QuestTrackerOp.CatalogRequest:
                        SendCatalog(req.CatalogHash, env.NowMs());
                        break;

                    case QuestTrackerOp.StatusRequest:
                        SendStatus(req.CatalogHash, env.NowMs(), isRetry: false);
                        break;

                    default:
                        Resync();
                        break;
                }
            }
            catch (Exception ex)
            {
                LogOnce("request failed", ex);
            }
        }

        /// <summary>
        /// v8 Untrack by id: the named quest is still the primary, is complete now, and has nothing to hand on to. What hands on is asked of the
        /// same rules that do it (<see cref="QuestTrackerLeave"/>, <see cref="QuestTrackerChain.NextGuide"/>).
        /// </summary>
        private bool MayUntrackFinished(string questId)
        {
            if (QuestTrackerPrimary.Parse(env.ReadPrimary(), out var primaryId, out var latched) != PrimaryKind.Quest
                || !string.Equals(primaryId, questId, StringComparison.OrdinalIgnoreCase))
                return false;

            var catalog = env.Catalog();
            var guide = catalog.Get(primaryId);

            if (guide == null || guide.UntrackOnLeave != null || guide.Next?.On == QuestGuideNextOn.Leave)
                return false;

            if (guide.WarmStamps.Count > 0 && !env.EnsureWorldQuests(guide.WarmStamps) && QuestTrackerEvaluator.MayBeANewRun(guide, env.Facts))
                return false;

            latched = latched && QuestTrackerEvaluator.LatchStands(guide, latched, env.Facts);

            if (!QuestTrackerEvaluator.Evaluate(guide, env.Facts, latched, includeEarnsStamp: false).Complete)
                return false;

            if (guide.Next?.On != QuestGuideNextOn.Complete || !env.ChainEnabled())
                return true;

            return CurrentLandblock() is ushort landblock
                && QuestTrackerChain.NextGuide(guide, QuestGuideNextOn.Complete, landblock, catalog, env.Facts) == null;
        }

        private ushort? CurrentLandblock()
        {
            var loc = env.Location();
            return loc == null ? null : (ushort)(loc.Cell >> 16);
        }

        /// <summary>What a RandomFiltered asked for: a trimmed search text of the title and a reward category mask (0: any reward).</summary>
        private sealed record RandomFilter(string Search, uint Mask)
        {
            /// <summary>Null when neither narrows anything: the pick is then a plain Random.</summary>
            public static RandomFilter Of(string search, uint mask)
            {
                var text = (search ?? "").Trim();
                return text.Length == 0 && mask == 0 ? null : new RandomFilter(text, mask);
            }

            public bool Matches(QuestGuide g, IQuestRewardSource rewards)
            {
                if (!(g.Title ?? "").Contains(Search, StringComparison.OrdinalIgnoreCase))
                    return false;

                if (Mask == 0)
                    return true;

                // The reward source the catalog snapshot reads. Only a derived summary has categories to match; a Pending or Unknown one matches no mask.
                var reward = rewards.Get(g);
                return reward.Status == QuestRewardStatus.Derived && (reward.Categories & Mask) != 0;
            }
        }

        /// <summary>
        /// Op Random: the same picker as /quest random. A v9 session is only offered the pick (<see cref="OfferRandom"/>); below v9 it is tracked, or listed as a kill task, at once. Nothing eligible leaves the primary as it is. While the world quest rows load the
        /// pick waits, on the same retry cadence and give-up as the Quest Log reply (<see cref="WorldQuestWarmRetryMs"/>,
        /// <see cref="LogWarmGiveUpMs"/>): a pick over a cold cache would see every cooldown guide as unsolvable. On give-up the click is dropped and the player is told, with the same chat lines /quest random uses.
        /// </summary>
        private void RandomQuest(long now, bool isRetry)
        {
            var catalog = env.Catalog();

            if (!isRetry)
                randomGiveUpAtMs = now + LogWarmGiveUpMs;

            var tasks = KillTaskCatalog.Of(catalog);

            if (!env.EnsureWorldQuests(StampsOf(catalog).Concat(tasks.WorldStamps).Distinct(StringComparer.OrdinalIgnoreCase)))
            {
                if (now < randomGiveUpAtMs)
                    randomRetryAtMs = now + WorldQuestWarmRetryMs;
                else
                {
                    randomRetryAtMs = 0;
                    env.Say?.Invoke(QuestTrackerCommandService.StillLoadingLine);
                }

                return;
            }

            randomRetryAtMs = 0;

            QuestTrackerPrimary.Parse(env.ReadPrimary(), out var primaryId);

            var filter = randomFilter;
            Func<QuestGuide, bool> accept = filter == null ? null : g => filter.Matches(g, env.Rewards);

            // The reply below still goes by what the player filtered.
            if (RandomAccepts(catalog) is { } own)
            {
                var asked = accept;
                accept = g => own(g) && (asked == null || asked(g));
            }

            var pick = QuestRandomPicker.Pick(catalog.Guides, env.Facts, primaryId, env.Rerolls.Snapshot(), env.Rng,
                QuestRandomPicker.AnyAreaBound(catalog.Guides) ? CurrentLandblock() : null, accept, tasks);

            var offer = OffersRandom;
            var asKillTask = !offer && TakeRandomPick(catalog, pick);

            if (pick == null)
            {
                env.Say?.Invoke(filter == null ? QuestTrackerCommandService.NoEligibleLine : QuestTrackerCommandService.NoFilteredLine);
                return;
            }

            env.Rerolls.Add(pick.Id);

            if (offer)
                OfferRandom(catalog, pick);
            else if (asKillTask)
                env.Say?.Invoke(QuestTrackerCommandService.KillTaskPickLine(pick));
            else
                env.WritePrimary(QuestTrackerPrimary.Format(pick.Id));
        }

        /// <summary>
        /// Answers a Quest Log request. The cooldown stamps of the page's own guides are warmed (not the whole catalog's), and while they
        /// load the reply waits: a page built from a cold cache would show every quest as not eligible and without a cooldown, and nothing
        /// would correct it. The wait is retried every <see cref="WorldQuestWarmRetryMs"/> and ends after <see cref="LogWarmGiveUpMs"/>, so a
        /// world database that never answers still gets a reply.
        /// </summary>
        private void SendLog(int page, long now, bool isRetry)
        {
            QuestTrackerPrimary.Parse(env.ReadPrimary(), out var primaryId, out var primaryDone);
            var catalog = env.Catalog();
            var selected = QuestTrackerLog.Select(catalog.Guides, page);

            if (!isRetry)
                logGiveUpAtMs = now + LogWarmGiveUpMs;

            if (!WarmCooldownStamps(selected.Guides) && now < logGiveUpAtMs)
            {
                pendingLogPage = page;
                logRetryAtMs = now + WorldQuestWarmRetryMs;
                return;
            }

            logRetryAtMs = 0;

            var view = QuestTrackerLog.BuildPage(catalog.Guides, env.Facts, primaryId, page, primaryDone: primaryDone);
            Emit(QuestTrackerWire.EncodeLog(env.NowUnix(), view, WireVersion), countAsTracker: false);
        }

        /// <summary>
        /// Answers op List: the whole catalog (page 0 of 1) in one Log reply. Same warm and retry as <see cref="SendLog"/> but over every
        /// guide's cooldown stamp, and with its own pending slot.
        /// </summary>
        private void SendList(long now, bool isRetry)
        {
            QuestTrackerPrimary.Parse(env.ReadPrimary(), out var primaryId, out var primaryDone);
            var catalog = env.Catalog();
            var selected = QuestTrackerLog.Select(catalog.Guides, 0, QuestTrackerWire.MaxLogEntries);

            if (!isRetry)
                listGiveUpAtMs = now + LogWarmGiveUpMs;

            if (!WarmCooldownStamps(selected.Guides) && now < listGiveUpAtMs)
            {
                pendingList = true;
                listRetryAtMs = now + WorldQuestWarmRetryMs;
                return;
            }

            pendingList = false;
            listRetryAtMs = 0;

            var view = QuestTrackerLog.BuildAll(catalog.Guides, env.Facts, primaryId, primaryDone);
            Emit(QuestTrackerWire.EncodeLog(env.NowUnix(), view, WireVersion), countAsTracker: false);
        }

        // ------------------------------------------------------------------ v3 catalog and status

        /// <summary>
        /// Answers op CatalogRequest: "unchanged" (a CatalogState) when the client's hash is the server's, otherwise every chunk of the catalog, back to back.
        /// The snapshot is built once per catalog and reward step for all sessions; here a request only copies bytes. The same hash is sent to one session at
        /// most once per <see cref="CatalogResendMinMs"/>: a repeat inside that window is answered with a CatalogState (never with silence), which a
        /// client that failed to verify the chunks reads as "retry later".
        /// </summary>
        private void SendCatalog(ulong knownHash, long now)
        {
            var snap = QuestTrackerCatalog.Snapshot(env.Catalog(), env.Rewards, env.NowUnix());

            // The session's own encoding: a v3 session is sent the v3 hash and entries whatever requiresGuides says, a v4 session the v4 ones.
            var version = WireVersion;
            var hash = snap.HashFor(version);
            var chunks = snap.ChunksFor(version);
            var entries = snap.EntriesFor(version);

            if (knownHash != 0 && knownHash == hash)
            {
                EmitCatalogState(snap);
                return;
            }

            if (hash == lastFullHash && now - lastFullAtMs < CatalogResendMinMs)
            {
                EmitCatalogState(snap);
                return;
            }

            lastFullHash = hash;
            lastFullAtMs = now;

            var nowUnix = env.NowUnix();

            for (var i = 0; i < chunks.Count; i++)
            {
                var (start, count) = chunks[i];
                Emit(QuestTrackerWire.EncodeCatalogChunk(nowUnix, hash, (ushort)i, (ushort)chunks.Count, (ushort)snap.Guides.Count, entries, start, count, version), countAsTracker: false);
            }

            CatalogSendCount++;

            // The client holds this catalog now: only a change of hash needs a push.
            haveCatalogState = true;
            lastStateHash = hash;
            lastStatePending = snap.RewardsPending;
        }

        private void EmitCatalogState(QuestCatalogSnapshot snap)
        {
            var version = WireVersion;
            var hash = snap.HashFor(version);
            Emit(QuestTrackerWire.EncodeCatalogState(env.NowUnix(), hash, (ushort)Math.Min(snap.Guides.Count, ushort.MaxValue), snap.RewardsPending, version), countAsTracker: false);
            CatalogStateSendCount++;
            haveCatalogState = true;
            lastStateHash = hash;
            lastStatePending = snap.RewardsPending;
        }

        /// <summary>
        /// Answers op StatusRequest: one record per guide of the catalog the client holds. A stale hash gets a CatalogState instead (the client then asks for the
        /// catalog). Like the Quest Log reply it waits for the world quest rows of every cooldown stamp (so no record reads as unsolvable from a cold cache),
        /// retrying every <see cref="WorldQuestWarmRetryMs"/> and giving up after <see cref="LogWarmGiveUpMs"/>; it has its own pending slot.
        /// </summary>
        private void SendStatus(ulong clientHash, long now, bool isRetry)
        {
            var snap = QuestTrackerCatalog.Snapshot(env.Catalog(), env.Rewards, env.NowUnix());

            var version = WireVersion;
            var hash = snap.HashFor(version);

            if (clientHash == 0 || clientHash != hash)
            {
                pendingStatus = false;
                statusRetryAtMs = 0;
                EmitCatalogState(snap);
                return;
            }

            // The give-up deadline belongs to the wait, not to the request: a client that asks again while the cache is still cold
            // must not push it back, or a world database that never answers would never let the wait end.
            if (!isRetry && !pendingStatus)
                statusGiveUpAtMs = now + LogWarmGiveUpMs;

            if (!WarmCooldownStamps(snap.Guides) && now < statusGiveUpAtMs)
            {
                pendingStatus = true;
                pendingStatusHash = clientHash;
                statusRetryAtMs = now + WorldQuestWarmRetryMs;
                return;
            }

            pendingStatus = false;
            statusRetryAtMs = 0;

            QuestTrackerPrimary.Parse(env.ReadPrimary(), out var primaryId, out var primaryDone);
            var records = QuestTrackerCatalog.BuildStatus(snap.Guides, env.Facts, primaryId, primaryDone, includeLocked: version >= QuestTrackerWire.V4, includeSeason: version >= QuestTrackerWire.V5);
            var nowUnix = env.NowUnix();
            var per = QuestTrackerWire.StatusRecordsPerMessage;

            for (var start = 0; start < records.Length || start == 0; start += per)
            {
                var count = Math.Min(per, records.Length - start);
                Emit(QuestTrackerWire.EncodeStatus(nowUnix, hash, (ushort)Math.Min(records.Length, ushort.MaxValue), records, start, count, version), countAsTracker: false);

                if (records.Length == 0)
                    break;
            }

            StatusSendCount++;
        }

        /// <summary>
        /// The CatalogState pushes: after a Subscribe (forced), when the guide catalog or portal content was reloaded (at once, summaries pending or not), and
        /// when a reward step moved and no summary is Pending any more. A step in the middle of a pass sends nothing: the client is told once, when it finishes.
        /// A state identical to the last one the session was told (or sent) is not sent.
        /// </summary>
        private void CheckCatalogState()
        {
            var force = Interlocked.Exchange(ref catalogStateForce, 0) != 0;
            var reload = env.ReloadEpoch();
            var reward = env.Rewards.Epoch;
            var reloaded = reload != seenCatalogReload;
            var rewarded = reward != seenCatalogReward;

            if (!force && !reloaded && !rewarded)
                return;

            seenCatalogReload = reload;
            seenCatalogReward = reward;

            try
            {
                var catalog = env.Catalog();

                if (!force && !reloaded && QuestTrackerCatalog.PendingCount(catalog, env.Rewards) > 0)
                    return;

                var snap = QuestTrackerCatalog.Snapshot(catalog, env.Rewards, env.NowUnix());

                if (!force && haveCatalogState && snap.HashFor(WireVersion) == lastStateHash && snap.RewardsPending == lastStatePending)
                    return;

                EmitCatalogState(snap);
            }
            catch
            {
                // The flags were cleared before the build: put the request back so the next flush tries again (Flush logs it once).
                if (force)
                    Volatile.Write(ref catalogStateForce, 1);

                seenCatalogReload = reload - 1;
                throw;
            }
        }

        /// <summary>Warms the rows these guides are judged by (<see cref="QuestGuide.WarmStamps"/>); false while any is still loading.</summary>
        private bool WarmCooldownStamps(IEnumerable<QuestGuide> guides)
        {
            var stamps = DistinctCooldownStamps(guides);
            return stamps.Count == 0 || env.EnsureWorldQuests(stamps);
        }

        /// <summary>
        /// The cooldown stamps of these guides (and, for a guide the repeat-run rule covers, the stamps its steps read), each once, in
        /// first-seen order. A hash set, not a list scan: the v3 status asks for the whole catalog.
        /// </summary>
        internal static List<string> DistinctCooldownStamps(IEnumerable<QuestGuide> guides)
        {
            var stamps = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var g in guides)
                for (var i = 0; i < g.WarmStamps.Count; i++)
                    if (seen.Add(g.WarmStamps[i]))
                        stamps.Add(g.WarmStamps[i]);

            return stamps;
        }

        private static IEnumerable<string> StampsOf(QuestGuideCatalog catalog)
        {
            foreach (var g in catalog.Guides)
                foreach (var stamp in g.WarmStamps)
                    yield return stamp;
        }

        // ------------------------------------------------------------------ flush (the player's tick only)

        /// <summary>Called every player tick. Never throws: a failure is logged once per feed and the tick continues.</summary>
        public void Flush()
        {
            try
            {
                FlushCore();
            }
            catch (Exception ex)
            {
                LogOnce("flush failed; the feed for this session keeps running and tries again shortly", ex);

                // The state this flush meant to send was not sent, and its dirty flag is already cleared: force the next try, and make
                // sure it is not suppressed as "already sent".
                lastBody = null;
                failRetryAtMs = env.NowMs() + FailureRetryMs;
            }
        }

        private void FlushCore()
        {
            var now = env.NowMs();
            var forced = Interlocked.Exchange(ref force, 0) != 0;

            if (failRetryAtMs != 0 && now >= failRetryAtMs)
            {
                failRetryAtMs = 0;
                forced = true;
            }

            if (forced || now >= nextEnabledCheckMs)
            {
                nextEnabledCheckMs = now + CoalesceMs;
                var on = env.Enabled();

                if (on != enabled)
                {
                    enabled = on;

                    if (on)
                    {
                        forced = true;
                        Volatile.Write(ref stampsForce, 1);
                        Volatile.Write(ref catalogStateForce, 1);
                    }
                    else
                        disabledPending = true;
                }
            }

            if (!enabled)
            {
                Interlocked.Exchange(ref dirty, 0);
                hook = null;
                logRetryAtMs = 0;
                listRetryAtMs = 0;
                pendingList = false;
                pendingStatus = false;
                statusRetryAtMs = 0;
                randomRetryAtMs = 0;
                EndOfferWait();

                if (forced || disabledPending)
                {
                    disabledPending = false;
                    lastBody = null;
                    killTasks?.Cleared();
                    Emit(QuestTrackerWire.EncodeDisabled(env.NowUnix(), WireVersion), countAsTracker: true);
                }

                return;
            }

            if (IsV2)
                CheckStarted(now);

            if (logRetryAtMs != 0 && now >= logRetryAtMs)
                SendLog(pendingLogPage, now, isRetry: true);

            if (listRetryAtMs != 0 && now >= listRetryAtMs)
                SendList(now, isRetry: true);

            if (statusRetryAtMs != 0 && now >= statusRetryAtMs)
                SendStatus(pendingStatusHash, now, isRetry: true);

            if (randomRetryAtMs != 0 && now >= randomRetryAtMs)
            {
                RandomQuest(now, isRetry: true);

                // The primary may have changed: the next evaluation sends it.
                MarkDirty();
            }

            WatchSpaceAndTimers(now);

            if (forced || (IsDirty && now >= nextEvalMs))
            {
                // Cleared before reading any state, so a hook that fires during the evaluation asks for the next one. A full fence
                // (Interlocked, not a release store): the reads below must not be satisfied before this clear becomes visible, or a hook
                // thread that wrote its row and then set the flag could be lost between the two.
                Interlocked.Exchange(ref dirty, 0);
                nextEvalMs = now + CoalesceMs;
                EvaluateAndSend(now, forced | (Interlocked.Exchange(ref seasonResend, 0) != 0));
            }

            // After the tracker, so a Subscribe is answered tracker first, then the kill tasks.
            killTasks?.Flush(now);

            // After the tracker, so a Subscribe is answered tracker first, then the ladder.
            if (IsV2 && env.Stamps != null)
                CheckStamps(now);

            // v3 only; a v1 or v2 session never builds or sends a CatalogState.
            if (IsV3)
                CheckCatalogState();
        }

        /// <summary>
        /// v2 kind 4 Stamps. Sent when forced (a Subscribe, the feed coming back on), and otherwise when a hook marked the stamps dirty or the
        /// ladder / milestone switch signature changed, at most once per <see cref="CoalesceMs"/> (a burst is one message), and only when the
        /// body differs from the last one sent (the header clock aside). Never sent to a v1 session.
        /// </summary>
        private void CheckStamps(long now)
        {
            // Local guard: a v1 session never builds or encodes a kind 4 (the encoder refuses version 1, and a throw here would force a tracker resend every retry).
            if (WireVersion < 2)
                return;

            var force = Volatile.Read(ref stampsForce) != 0;

            if (!force && now >= nextStampsSignatureMs)
            {
                nextStampsSignatureMs = now + CoalesceMs;
                var signature = env.StampsSignature();

                if (haveStampsSignature && !Equals(signature, stampsSignature))
                    Interlocked.Exchange(ref stampsDirty, 1);

                stampsSignature = signature;
                haveStampsSignature = true;
            }

            if (!force && !(Volatile.Read(ref stampsDirty) != 0 && now >= nextStampsMs))
                return;

            Volatile.Write(ref stampsForce, 0);
            Interlocked.Exchange(ref stampsDirty, 0);
            nextStampsMs = now + CoalesceMs;

            byte[] body;

            try
            {
                stampsSignature = env.StampsSignature();
                haveStampsSignature = true;
                body = QuestTrackerWire.EncodeStamps(env.NowUnix(), env.Stamps(), WireVersion);
            }
            catch
            {
                // The flags were cleared before the read (so a hook racing the build is not lost); a failed build puts the request back, and the
                // next window tries again. Flush logs it once.
                Interlocked.Exchange(ref stampsDirty, 1);

                if (force)
                    Volatile.Write(ref stampsForce, 1);

                throw;
            }

            if (!force && lastStampsBody != null && SameBody(lastStampsBody, body))
                return;

            StampsSendCount++;
            Emit(body, countAsTracker: false);
            lastStampsBody = body;
        }

        /// <summary>The per-tick checks that can ask for an evaluation: a space change, a reload, and the retry timers.</summary>
        private void WatchSpaceAndTimers(long now)
        {
            var loc = env.Location();

            if (loc != null)
            {
                var landblock = (ushort)(loc.Cell >> 16);

                // In the north-west corner one landblock holds outdoor cells and dungeon cells, so the space can change inside it.
                if (!haveSpace || landblock != lastLandblock || loc.Instance != lastInstance || PinPlaceRule.IsNorthWestCorner(landblock))
                {
                    var key = SpaceKey.Of(loc.Cell, loc.Instance, env.Pins.IsDungeon);

                    if (haveSpace && key != lastSpace)
                    {
                        MarkDirty();
                        pinDirty = true;
                    }
                    else if (haveSpace && landblock != lastLandblock && pinUsesLandblock)
                    {
                        // Same space, other landblock: a relative or by-wcid pin picks its copy by the player's landblock.
                        MarkDirty();
                        pinDirty = true;
                    }

                    lastLandblock = landblock;
                    lastInstance = loc.Instance;
                    lastSpace = key;
                    haveSpace = true;
                }
            }

            var epoch = env.ReloadEpoch();

            if (epoch != seenEpoch)
            {
                seenEpoch = epoch;
                MarkDirty();
                pinDirty = true;
            }

            // A world event started or stopped: a seasonal guide opened or closed, so the Eligible / OutOfSeason bits the client holds are stale. The tracker is
            // re-sent even when its own bytes did not change (the unchanged-body suppression would otherwise swallow it), because the web client asks for a fresh
            // status on every tracker message. Below v3 there is no status and no season bit, so nothing to refresh.
            var seasonEpoch = env.SeasonEpoch();

            if (seasonEpoch != seenSeasonEpoch)
            {
                seenSeasonEpoch = seasonEpoch;

                // The placement lookup prefers the places that spawn now over those of an event-gated generator whose event is not running (GeneratorEventGate), and reads the
                // event live at each ask: an event that just started or stopped can add or drop the copies the pin walks to, so the pin is asked for again (the cached answer is the other
                // layer between the lookup and the player). The question is cheap: the expansion is cached, only the event filter runs again.
                // MarkDirty reaches every client version: below v3 the re-built tracker is byte-identical unless the pin moved, and an unchanged body is not sent.
                pinDirty = true;
                MarkDirty();

                if (IsV3)
                    Volatile.Write(ref seasonResend, 1);
            }

            // A background reward computation finished: the tail that went out as Pending is re-sent as Derived (or Unknown).
            var rewardEpoch = env.Rewards.Epoch;

            if (rewardEpoch != seenRewardEpoch)
            {
                seenRewardEpoch = rewardEpoch;
                MarkDirty();
                UpdatePendingOffer();
            }

            if (pinRetryAtMs != 0 && now >= pinRetryAtMs)
            {
                pinRetryAtMs = 0;
                MarkDirty();
                pinDirty = true;
            }

            if (warmRetryAtMs != 0 && now >= warmRetryAtMs)
            {
                warmRetryAtMs = 0;
                MarkDirty();
            }

            if (cooldownEndsAtMs != 0 && now >= cooldownEndsAtMs)
            {
                cooldownEndsAtMs = 0;
                MarkDirty();
            }
        }

        private void EvaluateAndSend(long now, bool forced)
        {
            EvaluationCount++;
            cooldownEndsAtMs = 0;

            var kind = QuestTrackerPrimary.Parse(env.ReadPrimary(), out var questId, out var latched);
            QuestTrackerView view;

            switch (kind)
            {
                case PrimaryKind.None:
                    hook = null;
                    ClearPin();
                    view = QuestTrackerView.Empty;
                    break;

                case PrimaryKind.Unknown:
                    hook = null;
                    ClearPin();
                    view = MissingView("", "", "");
                    break;

                default:
                {
                    var evalCatalog = env.Catalog();
                    var guide = evalCatalog.Get(questId);

                    // v8: a stored kill task (from an older client or /quest track) is not the quest here. The value is left as it is.
                    if (guide != null && IsKillTask(evalCatalog, guide.Id))
                    {
                        hook = null;
                        ClearPin();
                        view = QuestTrackerView.Empty;
                        break;
                    }

                    if (guide == null)
                    {
                        hook = null;
                        ClearPin();
                        var known = string.Equals(knownId, questId, StringComparison.OrdinalIgnoreCase);
                        view = MissingView(questId, known ? knownTitle : questId, known ? knownWiki : "");
                        break;
                    }

                    knownId = guide.Id;
                    knownTitle = guide.Title;
                    knownWiki = guide.WikiUrl ?? "";

                    if (hook == null || !ReferenceEquals(hook.Guide, guide) || !ReferenceEquals(hook.Catalog, evalCatalog))
                        hook = new HookTarget(guide, evalCatalog);

                    var warm = guide.WarmStamps.Count == 0 || env.EnsureWorldQuests(guide.WarmStamps);

                    if (!warm)
                        warmRetryAtMs = now + WorldQuestWarmRetryMs;

                    // A new run beats the latch: write the primary back to not-done, once.
                    if (latched && !QuestTrackerEvaluator.LatchStands(guide, latched, env.Facts))
                    {
                        env.WritePrimary(QuestTrackerPrimary.Format(guide.Id));
                        latched = false;
                    }

                    var ev = QuestTrackerEvaluator.Evaluate(guide, env.Facts, latched);

                    // Seen complete: remember it with the primary, so erased stamps (a retail hand-in) cannot un-complete it. Not while the
                    // rows are still loading and a new run may have begun: that "complete" would be the last run's.
                    if (ev.Complete && !latched && (warm || !QuestTrackerEvaluator.MayBeANewRun(guide, env.Facts)))
                        env.WritePrimary(QuestTrackerPrimary.Format(guide.Id, done: true));

                    // The pin follows the focus: the current sub-step of a wrapped step, else the tracked guide's own current step.
                    var focus = QuestTrackerFocus.Of(ev, evalCatalog, env.Facts, includeEarnsStamp: true);

                    view = ev.ToView(ResolvePin(now, focus)) with
                    {
                        Kind = QuestKindResolver.Resolve(guide, env.Facts),
                        Reward = env.Rewards.Get(guide),
                    };

                    // v5: the raw "season closed" fact (not the out-of-season rule), so the HUD can note an in-progress run whose event stopped. Never on a v1-v4 block.
                    if (WireVersion >= QuestTrackerWire.V5 && QuestSeason.Closed(guide, env.Facts))
                        view = view with { Flags = view.Flags | QuestBlockFlags.SeasonClosed };

                    // v6: the wrapped step's sub-steps, or the step's parts, from the focus already resolved above (one evaluation of the bound guide per flush). Never on a v1-v5 session.
                    if (WireVersion >= QuestTrackerWire.V6 && focus.Wrap != null)
                        view = view with { SubSteps = new QuestTrackerSubStepsView(
                            (byte)ev.CurrentIndex,
                            focus.Sub.CurrentIndex >= 0 ? (byte)focus.Sub.CurrentIndex : QuestTrackerSubStepsView.NoCurrentSub,
                            focus.Wrap.InnerQuestId, focus.Wrap.InnerTitle, focus.Sub.Steps, focus.Wrap.AnyOrder, PlaceMaskOf(focus)) };

                    if (env.SubStepsHook != null && view.SubSteps != null)
                        view = view with { SubSteps = env.SubStepsHook(view.SubSteps) };

                    // A cooldown ends by itself: look again when it does, or the flag stays on until some unrelated trigger.
                    var untilAvailable = (long)ev.AvailableAtUnix - env.Facts.NowUnix;

                    if (ev.Cooldown && untilAvailable > 0)
                        cooldownEndsAtMs = now + Math.Max(1000L, untilAvailable * 1000L);

                    break;
                }
            }

            byte[] body;

            try
            {
                body = QuestTrackerWire.EncodeTracker(env.NowUnix(), view, WireVersion);
            }
            catch (ArgumentException ex) when (view.Pin != null || view.SubSteps != null)
            {
                // A pin or a sub-steps block the wire refuses must not freeze the whole tracker: send the quest without the culprit (the pin first,
                // then the sub-steps, then both), so one bad block never costs the other.
                var variants = new List<(string What, QuestTrackerView View)>();

                if (view.Pin != null)
                    variants.Add(("the pin", view with { Pin = null }));

                if (view.SubSteps != null)
                    variants.Add(("the sub-steps", view with { SubSteps = null }));

                if (view.Pin != null && view.SubSteps != null)
                    variants.Add(("the pin and the sub-steps", view with { Pin = null, SubSteps = null }));

                body = null;

                foreach (var (what, v) in variants)
                {
                    try
                    {
                        body = QuestTrackerWire.EncodeTracker(env.NowUnix(), v, WireVersion);
                        LogOnce($"the tracker could not be encoded; it is sent without {what}", ex);
                        break;
                    }
                    catch (ArgumentException)
                    {
                    }
                }

                if (body == null)
                    throw;
            }

            if (!forced && lastBody != null && SameBody(lastBody, body))
                return;

            // Recorded only once the send went through: a send that threw must not suppress the identical state later.
            Emit(body, countAsTracker: true);
            lastBody = body;
        }

        // ------------------------------------------------------------------ v2 Quest started (the flushing thread)

        /// <summary>
        /// Builds the started set (silently, nothing is sent) the first time, again whenever the catalog instance changed and again after the
        /// session's version changed, then re-checks only the guides that read a stamp or an item a hook queued. A guide that was not started
        /// and is now, and is not the tracked guide, sends one kind 3 update (once its cooldown stamp row is loaded, or after
        /// <see cref="LogWarmGiveUpMs"/>); a guide that stopped being started is dropped from the set but stays announced, so it is never announced twice in a session.
        /// </summary>
        private void CheckStarted(long now)
        {
            var catalog = env.Catalog();

            if (Interlocked.Exchange(ref startedReset, 0) != 0)
                started = null;

            if (started == null || !ReferenceEquals(catalog, startedCatalog))
            {
                BuildStarted(catalog);
                pendingStarted.Clear();
                pendingStartedGuides.Clear();
                startedWarming.Clear();
                startedWarmRetryAtMs = 0;
                locationPending = null;
                return;
            }

            if (locationPending != null && now >= locationRetryAtMs)
                RetryLocationPending(now);

            if (startedWarming.Count > 0 && now >= startedWarmRetryAtMs)
                RetryStartedWarming(now);

            if (pendingStarted.IsEmpty && pendingStartedGuides.IsEmpty)
                return;

            var index = startedIndex;
            var recheck = new Dictionary<string, QuestGuide>(StringComparer.OrdinalIgnoreCase);

            foreach (var stamp in pendingStarted.Keys.ToList())
            {
                pendingStarted.TryRemove(stamp, out _);

                if (index != null && index.TryGetValue(stamp, out var guides))
                    foreach (var g in guides)
                        recheck[g.Id] = g;
            }

            foreach (var id in pendingStartedGuides.Keys.ToList())
            {
                pendingStartedGuides.TryRemove(id, out _);

                if (catalog.Get(id) is QuestGuide byItem)
                    recheck[byItem.Id] = byItem;
            }

            if (recheck.Count == 0)
                return;

            var kind = QuestTrackerPrimary.Parse(env.ReadPrimary(), out var trackedId, out var trackedDone);
            var inSeries = IsInSeries(catalog, kind, trackedId);
            List<QuestGuide> fresh = null;

            foreach (var g in recheck.Values)
            {
                var tracked = kind == PrimaryKind.Quest && string.Equals(trackedId, g.Id, StringComparison.OrdinalIgnoreCase);
                var isStarted = QuestTrackerEvaluator.Evaluate(g, env.Facts, tracked && trackedDone, includeEarnsStamp: false).Started;
                var was = started.Contains(g.Id);

                if (isStarted == was)
                    continue;

                if (!isStarted)
                {
                    started.Remove(g.Id);
                    startedWarming.Remove(g.Id);
                    continue;
                }

                started.Add(g.Id);

                // Announce purposes only: once announced (or already started at the baseline) a guide is never announced again this session.
                // Rule 1: while the tracked primary is a guide of the new-player series, nothing is offered (the guide is recorded as announced all the same).
                if (announced.Add(g.Id) && !tracked && !inSeries && !IsKillTask(catalog, g.Id))
                    (fresh ??= new List<QuestGuide>()).Add(g);
            }

            if (fresh == null)
                return;

            // Rule 2: one guide is announced as it is; several started by one pass (siblings sharing a stamp) only if their giver stands on the player's landblock.
            if (fresh.Count == 1 || env.Placements == null)
            {
                foreach (var g in fresh)
                    EmitStarted(g, now, isRetry: false);

                return;
            }

            if (locationPending == null)
            {
                locationPending = new List<QuestGuide>();
                locationGiveUpAtMs = now + LogWarmGiveUpMs;
            }

            locationPending.AddRange(fresh);
            RetryLocationPending(now);
        }

        /// <summary>
        /// Announces, from a group of newly started guides, those whose giver wcid is placed on the player's current landblock (landblock only, the placement's
        /// realm is ignored). While any giver's placements are still loading the group waits and is asked again every <see cref="WorldQuestWarmRetryMs"/>; at
        /// <see cref="LogWarmGiveUpMs"/> the guides whose placements did arrive are judged as usual and those still unknown are not announced (silence is the safe side).
        /// </summary>
        private void RetryLocationPending(long now)
        {
            var catalog = env.Catalog();
            var kind = QuestTrackerPrimary.Parse(env.ReadPrimary(), out var trackedId);

            // Dropped when it stopped being started meanwhile, or the player began tracking it (or a guide of the series).
            // A group that began as several siblings stays location-filtered even when only one survives the drops (deliberate, owner decision).
            var group = locationPending
                .Where(g => started.Contains(g.Id) && !string.Equals(trackedId, g.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (group.Count == 0 || IsInSeries(catalog, kind, trackedId))
            {
                locationPending = null;
                return;
            }

            var landblock = CurrentLandblock();
            var loading = false;
            var match = new List<QuestGuide>();

            foreach (var g in group)
            {
                if (landblock == null || g.Giver == null || g.Giver.Wcid <= 0)
                    continue;

                if (!env.Placements.TryGet((uint)g.Giver.Wcid, out var list))
                {
                    loading = true;
                    continue;
                }

                if (list != null && list.Any(p => (ushort)(p.Cell >> 16) == landblock.Value))
                    match.Add(g);
            }

            if (loading && now < locationGiveUpAtMs)
            {
                locationRetryAtMs = now + WorldQuestWarmRetryMs;
                return;
            }

            locationPending = null;

            // Deliberate (owner decision): at the give-up with some givers still unresolved, the guides whose placements DID arrive and sit on the
            // player's landblock are announced, and only the unresolved ones stay silent.
            foreach (var g in match)
                EmitStarted(g, now, isRetry: false);
        }

        /// <summary>True when the primary names a guide of the new-player series (a latched-done one included).</summary>
        private bool IsInSeries(QuestGuideCatalog catalog, PrimaryKind kind, string trackedId)
        {
            if (kind != PrimaryKind.Quest || trackedId == null)
                return false;

            if (!ReferenceEquals(catalog, seriesCatalog))
            {
                seriesIds = QuestTrackerSeries.Derive(catalog);
                seriesCatalog = catalog;
            }

            return seriesIds.Contains(trackedId);
        }

        /// <summary>
        /// Sends one kind 3 for a newly started guide. Its cooldown stamp row is warmed first (the kind is read from it) and the send waits
        /// for the load up to <see cref="LogWarmGiveUpMs"/>, on the same cadence as the Log reply; after that it goes out with the kind known.
        /// </summary>
        private void EmitStarted(QuestGuide g, long now, bool isRetry)
        {
            var deadline = isRetry && startedWarming.TryGetValue(g.Id, out var w) ? w.GiveUpAtMs : now + LogWarmGiveUpMs;

            if (!WarmCooldownStamps(new[] { g }) && now < deadline)
            {
                startedWarming[g.Id] = (g, deadline);
                startedWarmRetryAtMs = now + WorldQuestWarmRetryMs;
                return;
            }

            startedWarming.Remove(g.Id);
            StartedSendCount++;
            Emit(QuestTrackerWire.EncodeQuestStarted(env.NowUnix(),
                new QuestStartedView(g.Id, g.Title, QuestEvaluation.LevelOf(g.Level?.Min), QuestKindResolver.Resolve(g, env.Facts)), WireVersion), countAsTracker: false);
        }

        private void RetryStartedWarming(long now)
        {
            var kind = QuestTrackerPrimary.Parse(env.ReadPrimary(), out var trackedId);
            var inSeries = IsInSeries(env.Catalog(), kind, trackedId);

            foreach (var (id, entry) in startedWarming.ToList())
            {
                // Dropped when it stopped being started meanwhile, or the player began tracking it (or a guide of the new-player series).
                if (inSeries || !started.Contains(id) || string.Equals(trackedId, id, StringComparison.OrdinalIgnoreCase))
                {
                    startedWarming.Remove(id);
                    continue;
                }

                EmitStarted(entry.Guide, now, isRetry: true);
            }
        }

        private void BuildStarted(QuestGuideCatalog catalog)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = new Dictionary<string, List<QuestGuide>>(StringComparer.OrdinalIgnoreCase);
            var itemIndex = new Dictionary<int, List<QuestGuide>>();
            var itemGuides = new List<QuestGuide>();

            QuestTrackerPrimary.Parse(env.ReadPrimary(), out var trackedId, out var trackedDone);

            foreach (var g in catalog.Guides)
            {
                var tracked = trackedId != null && string.Equals(trackedId, g.Id, StringComparison.OrdinalIgnoreCase);

                if (QuestTrackerEvaluator.Evaluate(g, env.Facts, tracked && trackedDone, includeEarnsStamp: false).Started)
                    set.Add(g.Id);

                foreach (var name in g.ReferencedStamps.Concat(g.DetectorStamps).Concat(g.MarkStamps).Concat(g.LatchStamps))
                {
                    if (!index.TryGetValue(name, out var list))
                        index[name] = list = new List<QuestGuide>();

                    if (!list.Contains(g))
                        list.Add(g);
                }

                if (g.ReferencedItemWcids.Count > 0)
                    itemGuides.Add(g);

                foreach (var wcid in g.ReferencedItemWcids)
                {
                    if (!itemIndex.TryGetValue(wcid, out var list))
                        itemIndex[wcid] = list = new List<QuestGuide>();

                    list.Add(g);
                }
            }

            started = set;
            announced = new HashSet<string>(set, StringComparer.OrdinalIgnoreCase);
            startedCatalog = catalog;
            startedIndex = index.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
            startedItemIndex = itemIndex.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());
            startedItemGuides = itemGuides.ToArray();
        }

        private static QuestTrackerView MissingView(string id, string title, string wiki)
            => new QuestTrackerView(QuestBlockFlags.HasQuest | QuestBlockFlags.GuideMissing, QuestTier.None, QuestTrackerView.NoCurrentStep, 0,
                id, title, wiki, "", Array.Empty<QuestTrackerStepView>(), null);

        private void ClearPin()
        {
            lastPin = null;
            lastWaypoint = null;
            pinKeyGuide = null;
            pinKeyStep = int.MinValue;
            pinRetryAtMs = 0;
            pinUsesLandblock = false;
            pinDirty = true;
        }

        /// <summary>
        /// The pin for the focus step (the current sub-step of a wrapped step, else the tracked guide's current step). Resolved only when
        /// something that changes the answer happened since the last time (a space change, a new step or guide, a reload, a retry timer);
        /// otherwise the previous answer stands.
        /// </summary>
        private QuestTrackerPinView ResolvePin(long now, QuestFocus focus)
        {
            if (!pinDirty && focus.Guide.Id == pinKeyGuide && focus.Index == pinKeyStep)
                return lastPin;

            pinDirty = false;
            pinKeyGuide = focus.Guide.Id;
            pinKeyStep = focus.Index;
            pinRetryAtMs = 0;

            var step = focus.Step;
            var loc = env.Location();

            pinUsesLandblock = QuestPinPlanner.DependsOnPlayerLandblock(step);

            if (step == null || loc == null)
            {
                lastPin = null;
                lastWaypoint = null;
                return null;
            }

            PinResolveCount++;
            var plan = env.Pins.Plan(focus.Guide, focus.Step, loc, lastWaypoint);

            if (plan.Pending)
            {
                pinRetryAtMs = now + PinPendingRetryMs;
                lastPin = null;
                return null;
            }

            lastPin = plan.View;
            lastWaypoint = plan.Waypoint;
            return lastPin;
        }

        /// <summary>v10 placeMask: bit i set when sub-step i is not done, not Hidden and has a place (<see cref="QuestGuideStep.EffectivePin"/>).</summary>
        private static uint PlaceMaskOf(QuestFocus focus)
        {
            var mask = 0u;
            var steps = focus.Sub.Steps;

            for (var i = 0; i < steps.Count && i < QuestTrackerWire.MaxSubSteps; i++)
                if (steps[i].State != QuestStepState.Done && steps[i].State != QuestStepState.Hidden && focus.Wrap.Bound.Steps[i].EffectivePin != null)
                    mask |= 1u << i;

            return mask;
        }

        /// <summary>The header carries the clock and the rest is the state: two updates equal but for the clock are one update.</summary>
        internal static bool SameBody(byte[] a, byte[] b)
        {
            if (a.Length != b.Length || a.Length < QuestTrackerWire.HeaderLength)
                return false;

            for (var i = 0; i < a.Length; i++)
            {
                if (i >= 8 && i < QuestTrackerWire.HeaderLength)
                    continue; // serverNowUnix

                if (a[i] != b[i])
                    return false;
            }

            return true;
        }

        private void Emit(byte[] body, bool countAsTracker)
        {
            if (countAsTracker)
                SendCount++;

            env.Send(body);
        }

        private void LogOnce(string what, Exception ex)
        {
            if (!logged.Add(what))
                return;

            log.Error($"[QuestTracker] {what}", ex);
        }
    }
}
