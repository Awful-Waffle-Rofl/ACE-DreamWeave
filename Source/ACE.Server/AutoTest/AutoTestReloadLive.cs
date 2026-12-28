using System;
using System.Collections.Generic;

using ACE.Database;
using ACE.Entity;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Managers;

namespace ACE.Server.AutoTest
{
    /// <summary>
    /// The live side of <c>reload lb</c>: realm 0 (instance 0) landblocks only, found with <see cref="LandblockManager.GetLoadedLandblock"/>, which never
    /// loads one. Each loaded landblock does what the developer command <c>reload-landblock</c> does, but on its OWN action queue (so it never races that
    /// landblock's tick, whichever thread the caller is on): destroy every non-player object (saved biotas are removed from memory and come back from the
    /// shard), clear the cached world instances of the landblock, then one tick later <c>Init(true)</c> so the generators repopulate.
    /// </summary>
    internal static class AutoTestReloadLive
    {
        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>Realm 0, no short instance, not temporary: the non-instanced world.</summary>
        internal const uint BaseInstance = 0;

        public static Landblock FindLoaded(ushort id)
            => LandblockManager.GetLoadedLandblock(new LandblockId(((uint)id << 16) | 0xFFFF), BaseInstance);

        /// <summary>The real world side of <see cref="AutoTestReloadPlan.ReloadOne"/>: each delegate is the engine call the sequence names.</summary>
        internal static readonly AutoTestReloadSteps<Landblock> Steps = new AutoTestReloadSteps<Landblock>
        {
            IsCurrent = LandblockManager.IsCurrentInstance,
            IsSettled = lb => lb.PopulationSettled,
            HasFaulted = lb => lb.CreateWorldObjectsFaulted,
            Begin = lb => lb.BeginReloadPopulation(),
            Abort = lb => lb.AbortReloadPopulation(),
            Destroy = lb => lb.DestroyAllNonPlayerObjects(),
            ClearCache = lb => DatabaseManager.World.ClearCachedInstancesByLandblock(lb.Id.Landblock),
            Init = lb => lb.Init(true),
            RunOnLandblock = (lb, action) => lb.EnqueueAction(new ActionEventDelegate(action)),
            // DestroyAllNonPlayerObjects clears the landblock's action queue, so Init is queued after a world tick (as reload-landblock does).
            AfterOneTick = (lb, action) =>
            {
                var chain = new ActionChain();
                chain.AddDelayForOneTick();
                chain.AddAction(lb, action);
                chain.EnqueueChain();
            },
            AfterPollInterval = (lb, action) =>
            {
                var chain = new ActionChain();
                chain.AddDelaySeconds(AutoTestReloadPlan.PollSeconds);
                chain.AddAction(lb, action);
                chain.EnqueueChain();
            },
            OnError = (lb, ex) => log.Error($"[AutoTest] reload lb: 0x{lb.Id.Landblock:X4} reload threw", ex),
            Now = () => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency,
        };

        /// <summary>
        /// Queues the reload of every loaded landblock in <paramref name="ids"/>; <paramref name="done"/> runs once every one has finished repopulating (or
        /// <see cref="AutoTestReloadPlan.ExpireSeconds"/> after the last was queued, counting the silent ones timed out, or not loaded if they have unloaded
        /// since). <paramref name="watchdog"/> is the actor the expiry timer runs on (the caller's player).
        /// </summary>
        public static void Run(IReadOnlyList<ushort> ids, IActor watchdog, Action<AutoTestReloadOutcome> done)
        {
            var tally = AutoTestReloadPlan.Run(ids, FindLoaded, LandblockManager.IsCurrentInstance,
                (lb, report) => AutoTestReloadPlan.ReloadOne(lb, Steps, report), done);

            var expiry = new ActionChain();
            expiry.AddDelaySeconds(AutoTestReloadPlan.ExpireSeconds);
            expiry.AddAction(watchdog, tally.Expire);
            expiry.EnqueueChain();
        }
    }
}
