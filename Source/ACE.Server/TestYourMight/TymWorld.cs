using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using ACE.Common;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WorldEvents;
using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.TestYourMight
{
    /// <summary>The anti-farm switches the roster reads: one contestant per account and per household, minus the exempt households.</summary>
    public readonly record struct TymGates(bool ByAccount, bool ByIp, ISet<string> ExemptIps);

    /// <summary>
    /// The seam between the contest state machine and the live world (live: <see cref="LiveTymWorld"/>; tests: a fake). Every call
    /// is made on the world thread. Anything that touches a world object is enqueued on the anchor landblock's action queue and
    /// is guarded by the run's validity, so work that lands after a cancel does nothing.
    /// </summary>
    public interface ITymWorld
    {
        /// <summary>The run clock in seconds. Monotonic enough for timers; the tests script it.</summary>
        double Now { get; }

        /// <summary>
        /// Called once when a contest enters Countdown, before any Spawn or OnAnchorQueue: <paramref name="isLive"/> answers
        /// whether the contest may still change the world (false from the moment it starts closing).
        /// </summary>
        void Bind(uint contestId, Position anchor, Func<bool> isLive);

        bool IsOnline(uint guid);
        Position LocationOf(uint guid);

        /// <summary>Where the player's client last reported itself on the ground (never mid-air) and since when, or null. May be old: a player in the air keeps the last one.</summary>
        StoodReport StoodOf(uint guid);
        string NameOf(uint guid);
        void Tell(uint guid, string line);
        void Local(Position at, float radius, string line);
        void Global(string line);

        /// <summary>
        /// True when the landblock at the anchor (and instance) is loaded. Never loads one. For a bound contest (<paramref name="contestId"/>
        /// from <see cref="Bind"/>) it must be the very landblock object captured at Bind, so an unload and reload (a different object) reads false.
        /// Pass 0 for "no contest yet".
        /// </summary>
        bool AnchorLoaded(uint contestId, Position anchor);

        /// <summary>The loaded landblock at the anchor (LandblockManager.GetLoadedLandblock), or null. A pure test returns null.</summary>
        Landblock AnchorLandblock(Position anchor);

        /// <summary>Online characters within <paramref name="radius"/> of <paramref name="at"/> on the ground plane, same instance. Admin contests admit these.</summary>
        IReadOnlyList<uint> PlayersNear(Position at, float radius);

        TymGates RosterGates();

        /// <summary>The live session's identity, for the roster gates. Null when offline. Never AccountId 0 for a real session.</summary>
        TymCandidate? CandidateOf(uint guid);

        /// <summary>Runs <paramref name="work"/> on the anchor landblock's queue, only if the contest is still live when it runs.</summary>
        void OnAnchorQueue(uint contestId, Action work);

        /// <summary>
        /// The ONE way a challenge puts an object in the world: creates <paramref name="wcid"/> at <paramref name="at"/> on that
        /// landblock's queue, under the contest's validity, with IsTransientSpawn = true and TimeToRot = -1 set before EnterWorld,
        /// and records it so <see cref="DestroyAll"/> removes it. <paramref name="beforeEnter"/> runs before EnterWorld,
        /// <paramref name="afterEnter"/> after a successful one; both run on the landblock thread. Returns false (and spawns nothing)
        /// when the contest is not live, or when <paramref name="at"/> is not on the anchor's own landblock and instance: every contest object
        /// shares one queue, which is what lets <see cref="DestroyAll"/> drain safely.
        /// </summary>
        bool Spawn(uint contestId, uint wcid, Position at, Action<WorldObject> beforeEnter, Action<WorldObject> afterEnter = null);

        /// <summary>Destroys every object <see cref="Spawn"/> placed for this contest, on the landblock queue. Idempotent.</summary>
        void DestroyAll(uint contestId);

        /// <summary>
        /// Plays <paramref name="script"/> on the world object <paramref name="objectGuid"/> for ONE player: a single message to that player's
        /// own session, never a broadcast, so nobody else sees it. Does nothing when the player is offline.
        /// </summary>
        void PlayEffectFor(uint playerGuid, uint objectGuid, PlayScript script);

        /// <summary>Gives <paramref name="guid"/> a contest crate (pack, else ground) on the player's own queue. See <see cref="TymRewards"/>.</summary>
        void GrantCrate(uint guid, string profile, double multiplier);
    }

    /// <summary>The live <see cref="ITymWorld"/>: PlayerManager, the landblock queues, the announcer.</summary>
    public sealed class LiveTymWorld : ITymWorld
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        private sealed class Contest
        {
            public Position Anchor;
            public Landblock Block;
            public Func<bool> Live;
            public readonly object Gate = new object();
            public readonly List<WorldObject> Objects = new List<WorldObject>();
            public readonly HashSet<Landblock> Blocks = new HashSet<Landblock>();
        }

        private readonly object contestsLock = new object();
        private readonly Dictionary<uint, Contest> contests = new Dictionary<uint, Contest>();

        public double Now => Time.GetUnixTime();

        private Contest Find(uint contestId)
        {
            lock (contestsLock)
                return contests.TryGetValue(contestId, out var c) ? c : null;
        }

        public void Bind(uint contestId, Position anchor, Func<bool> isLive)
        {
            lock (contestsLock)
                contests[contestId] = new Contest { Anchor = anchor == null ? null : new Position(anchor), Block = AnchorLandblock(anchor), Live = isLive };
        }

        public bool IsOnline(uint guid) => PlayerManager.GetOnlinePlayer(guid) != null;

        public Position LocationOf(uint guid) => PlayerManager.GetOnlinePlayer(guid)?.Location;

        public StoodReport StoodOf(uint guid) => PlayerManager.GetOnlinePlayer(guid)?.LastStood;

        public string NameOf(uint guid) => PlayerManager.GetOnlinePlayer(guid)?.Name ?? PlayerManager.FindByGuid(guid)?.Name ?? "someone";

        public void Tell(uint guid, string line)
        {
            PlayerManager.GetOnlinePlayer(guid)?.SendMessage(line, WorldEventAnnouncer.DefaultAnnounceChatType);
        }

        /// <summary>
        /// Every online player in the instance within <paramref name="radius"/> of <paramref name="at"/> on the ground plane (the leave rule's
        /// measure, so a contestant high on the Jump course still hears it). Sent here rather than through the announcer's radius send, which
        /// is reserved for WorldEvent.AnnounceLocal (the quiet-Avatar allegiance rule; WorldEventAudienceTests pins that) and measures in 3D.
        /// </summary>
        public void Local(Position at, float radius, string line)
        {
            if (at == null || radius <= 0 || string.IsNullOrEmpty(line))
                return;

            var recipients = 0;

            foreach (var player in PlayerManager.GetAllOnline())
            {
                var loc = player?.Location;

                if (loc == null || loc.Instance != at.Instance || loc.Distance2D(at) > radius)
                    continue;

                player.SendMessage(line, WorldEventAnnouncer.DefaultAnnounceChatType);
                recipients++;
            }

            log.Info($"[TYM] local recipients={recipients} radius={radius:F1} text={line}");
        }

        public void Global(string line) => WorldEventAnnouncer.Broadcast(line);

        public bool AnchorLoaded(uint contestId, Position anchor)
        {
            var captured = Find(contestId)?.Block;

            return captured != null ? LandblockManager.IsCurrentInstance(captured) : AnchorLandblock(anchor) != null;
        }

        /// <summary>Pure: is <paramref name="at"/> on the anchor's landblock and instance (the one queue every contest object shares)?</summary>
        internal static bool OnAnchorBlock(Position anchor, Position at)
            => anchor != null && at != null && at.Instance == anchor.Instance && at.LandblockId == anchor.LandblockId;

        /// <summary>
        /// Everything every contest object gets before it enters the world: IsTransientSpawn (no save path keeps it) and TimeToRot -1 (it has no
        /// Generator back-reference, so the heartbeat would otherwise rot it at DefaultTimeToRot). Set AFTER the caller's beforeEnter callback.
        /// </summary>
        internal static void StampContestObject(WorldObject wo)
        {
            wo.IsTransientSpawn = true;
            wo.TimeToRot = -1;
        }

        public Landblock AnchorLandblock(Position anchor)
        {
            return anchor == null ? null : LandblockManager.GetLoadedLandblock(anchor.LandblockId, anchor.Instance);
        }

        public IReadOnlyList<uint> PlayersNear(Position at, float radius)
        {
            var list = new List<uint>();

            foreach (var player in PlayerManager.GetAllOnline())
            {
                var loc = player?.Location;

                if (loc != null && loc.Instance == at.Instance && loc.Distance2D(at) <= radius)
                    list.Add(player.Guid.Full);
            }

            return list;
        }

        public TymGates RosterGates()
        {
            return new TymGates(
                PropertyManager.GetBool("world_events_account_gate_enabled").Item,
                PropertyManager.GetBool("world_events_ip_gate_enabled").Item,
                WorldEventClaimRules.ParseExemptIps(PropertyManager.GetString("world_events_ip_exempt").Item));
        }

        public TymCandidate? CandidateOf(uint guid)
        {
            var session = PlayerManager.GetOnlinePlayer(guid)?.Session;

            if (session == null)
                return null;

            // Live session values, as the Weave Cache claim reads them (WorldEventCacheHandler.Handle): a presence-only qualifier
            // has no participation record, and AccountId 0 or an empty key would bypass the account and household gates.
            return new TymCandidate(guid, session.AccountId, session.ClientAddress?.ToString(), IpLimitManager.HouseholdKey(session));
        }

        public void OnAnchorQueue(uint contestId, Action work)
        {
            var c = Find(contestId);

            if (c == null || work == null || !c.Live())
                return;

            var landblock = AnchorLandblock(c.Anchor);

            if (landblock == null)
                return;

            lock (c.Gate)
                c.Blocks.Add(landblock);

            landblock.EnqueueAction(new ActionEventDelegate(() =>
            {
                if (!c.Live())
                    return;

                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    log.Error($"[TYM] contest {contestId} anchor-queue work threw", ex);
                }
            }));
        }

        public bool Spawn(uint contestId, uint wcid, Position at, Action<WorldObject> beforeEnter, Action<WorldObject> afterEnter = null)
        {
            var c = Find(contestId);

            if (c == null || at == null || !c.Live())
                return false;

            if (!OnAnchorBlock(c.Anchor, at))
            {
                log.Warn($"[TYM] contest {contestId} wcid {wcid} not spawned: {at.ToLOCString()} is not on the anchor's landblock and instance ({c.Anchor?.ToLOCString()})");
                return false;
            }

            var landblock = LandblockManager.GetLoadedLandblock(at.LandblockId, at.Instance);

            if (landblock == null)
            {
                log.Warn($"[TYM] contest {contestId} wcid {wcid} not spawned: no loaded landblock at {at.ToLOCString()}");
                return false;
            }

            // Registered BEFORE the work is queued, so a DestroyAll that follows always reaches this block's queue after the spawn.
            lock (c.Gate)
                c.Blocks.Add(landblock);

            var position = new Position(at);

            landblock.EnqueueAction(new ActionEventDelegate(() =>
            {
                if (!c.Live())
                    return;

                WorldObject wo = null;
                var entered = false;

                try
                {
                    wo = WorldObjectFactory.CreateNewWorldObject(wcid);

                    if (wo == null)
                    {
                        log.Error($"[TYM] contest {contestId} wcid {wcid} did not create");
                        return;
                    }

                    wo.Location = position;
                    beforeEnter?.Invoke(wo);

                    // After the callback, so nothing it does can undo them: no Generator back-reference means the heartbeat would
                    // rot the object at DefaultTimeToRot, and a persisted contest object would outlive the contest.
                    StampContestObject(wo);

                    entered = wo.EnterWorld();

                    if (!entered)
                    {
                        log.Info($"[TYM] contest {contestId} wcid {wcid} did not enter the world at {position.ToLOCString()}");
                        return;
                    }

                    lock (c.Gate)
                        c.Objects.Add(wo);

                    afterEnter?.Invoke(wo);
                }
                catch (Exception ex)
                {
                    log.Error($"[TYM] contest {contestId} spawn of wcid {wcid} threw", ex);
                }
                finally
                {
                    if (wo != null && !wo.IsDestroyed)
                    {
                        bool tracked;

                        lock (c.Gate)
                            tracked = c.Objects.Contains(wo);

                        if (!tracked)
                            wo.Destroy();
                    }
                }
            }));

            return true;
        }

        public void DestroyAll(uint contestId)
        {
            Contest c;

            lock (contestsLock)
            {
                if (!contests.Remove(contestId, out c))
                    return;
            }

            List<Landblock> blocks;

            lock (c.Gate)
                blocks = c.Blocks.ToList();

            foreach (var landblock in blocks)
            {
                landblock.EnqueueAction(new ActionEventDelegate(() =>
                {
                    List<WorldObject> take;

                    lock (c.Gate)
                    {
                        take = c.Objects.ToList();
                        c.Objects.Clear();
                    }

                    foreach (var wo in take)
                    {
                        try
                        {
                            if (!wo.IsDestroyed)
                                wo.Destroy();
                        }
                        catch (Exception ex)
                        {
                            log.Error($"[TYM] contest {contestId} destroy of 0x{wo.Guid.Full:X8} threw", ex);
                        }
                    }
                }));
            }
        }

        public void PlayEffectFor(uint playerGuid, uint objectGuid, PlayScript script)
        {
            if (objectGuid == 0 || script == PlayScript.Invalid)
                return;

            PlayerManager.GetOnlinePlayer(playerGuid)?.Session?.Network.EnqueueSend(new GameMessageScript(new ObjectGuid(objectGuid), script, 1.0f));
        }

        public void GrantCrate(uint guid, string profile, double multiplier)
        {
            var player = PlayerManager.GetOnlinePlayer(guid);

            if (player == null)
            {
                log.Warn($"[TYM] crate for 0x{guid:X8} ({profile} x{multiplier:0.##}) not given: the player is offline");
                return;
            }

            var chain = new ActionChain();
            chain.AddAction(player, () => TymRewards.Grant(player, profile, multiplier));
            chain.EnqueueChain();
        }
    }
}
