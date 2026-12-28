using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using log4net;

using ACE.Entity;
using ACE.Server.QuestTracker.Portals.Nav;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// Whether op 3 has a place for each step of each kill task of one catalog: the row's Directions flag. It is
    /// <see cref="NavTargets.LocateKillTaskStep"/> asked from one fixed position, because whether a step can be placed does not depend on who
    /// asks. The NPCs of the whole catalog are first loaded together, off the calling thread (<see cref="IWcidPlacements.Prime"/>); then each
    /// step is asked until it has an answer and never again, shared by every session. A place still loading reads as none.
    /// </summary>
    internal sealed class KillTaskDirections
    {
        private const byte Unknown = 0, Placed = 1, Nowhere = 2;

        /// <summary>The wait after a failed load of the catalog's NPCs, doubling up to <see cref="QuestTrackerFeed.KillTaskPlacesMaxRetryMs"/>.</summary>
        internal const int FirstRetryMs = 5_000;

        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>Any outdoor position: it only chooses which copy of a place is picked, never whether there is one.</summary>
        private static readonly Position Anywhere = new(0xA9B40021, 84f, 7f, 94f, 0f, 0f, 0f, 1f, 0);

        private sealed class Steps
        {
            public KillTask Task;
            public int First;

            /// <summary>By step index, for a task that is taken.</summary>
            public byte[] Own;

            /// <summary>The first required step of a task that is not (the giver may stand in).</summary>
            public byte Take;
        }

        private static readonly ConditionalWeakTable<QuestPinPlanner, ConditionalWeakTable<KillTaskCatalog, KillTaskDirections>> built = new();

        private readonly QuestPinPlanner planner;
        private readonly Dictionary<KillTask, Steps> byTask = new(ReferenceEqualityComparer.Instance);
        private readonly int epoch;
        private readonly uint[] npcs;
        private bool primed;
        private bool priming;
        private Exception failure;
        private long retryAtMs;
        private int retryDelayMs;
        private int answers;
        private int unknown;

        /// <summary>The answers of one catalog. A new reload epoch (portal content changed) asks again.</summary>
        public static KillTaskDirections For(KillTaskCatalog tasks, QuestPinPlanner planner, int epoch)
        {
            var byCatalog = built.GetValue(planner, _ => new ConditionalWeakTable<KillTaskCatalog, KillTaskDirections>());

            lock (byCatalog)
            {
                if (!byCatalog.TryGetValue(tasks, out var directions) || directions.epoch != epoch)
                    byCatalog.AddOrUpdate(tasks, directions = new KillTaskDirections(tasks, planner, epoch));

                return directions;
            }
        }

        private KillTaskDirections(KillTaskCatalog tasks, QuestPinPlanner planner, int epoch)
        {
            this.planner = planner;
            this.epoch = epoch;

            var wcids = new HashSet<uint>();

            void Npc(int? wcid)
            {
                if (wcid > 0)
                    wcids.Add((uint)wcid.Value);
            }

            foreach (var task in tasks.Tasks)
            {
                Npc(task.Guide.Giver?.Wcid);

                foreach (var step in task.Guide.Steps)
                {
                    Npc(step.Npc);
                    Npc((step.EffectivePin as ByWcidLocation)?.Wcid);
                }

                var first = 0;

                while (first < task.Guide.Steps.Count - 1 && task.Guide.Steps[first].Optional)
                    first++;

                byTask[task] = new Steps { Task = task, First = first, Own = new byte[task.Guide.Steps.Count] };
                unknown += task.Guide.Steps.Count(step => !step.Optional) + 1;
            }

            npcs = wcids.ToArray();
        }

        /// <summary>How many places have an answer. A session reads its rows again when this grew.</summary>
        public int Answers => Volatile.Read(ref answers);

        /// <summary>Starts the load of the catalog's NPCs when it is due, asks what has no answer yet, and returns <see cref="Answers"/>.</summary>
        public int Resolve(long now, Action<Action> background)
        {
            if (Volatile.Read(ref unknown) == 0)
                return Answers;

            bool start;

            lock (byTask)
            {
                if (failure != null)
                {
                    retryDelayMs = retryDelayMs == 0 ? FirstRetryMs : Math.Min(retryDelayMs * 2, QuestTrackerFeed.KillTaskPlacesMaxRetryMs);
                    retryAtMs = now + retryDelayMs;
                    log.Warn($"[QuestTracker] loading the placements of {npcs.Length} kill task NPCs failed; trying again in {retryDelayMs / 1000} s", failure);
                    failure = null;
                }

                start = !primed && !priming && now >= retryAtMs;
                priming |= start;
            }

            if (start)
                background(Prime);

            lock (byTask)
            {
                if (!primed)
                    return answers;

                void Settle(ref byte answer, QuestGuide guide, int step, bool takes)
                {
                    if (answer != Unknown || (answer = Ask(guide, step, takes)) == Unknown)
                        return;

                    answers++;
                    unknown--;
                }

                foreach (var s in byTask.Values)
                {
                    for (var i = 0; i < s.Own.Length; i++)
                    {
                        if (!s.Task.Guide.Steps[i].Optional)
                            Settle(ref s.Own[i], s.Task.Guide, i, takes: false);
                    }

                    Settle(ref s.Take, s.Task.Guide, s.First, takes: true);
                }

                return answers;
            }
        }

        private void Prime()
        {
            try
            {
                planner.PrimePlacements(npcs);

                lock (byTask)
                    primed = true;
            }
            catch (Exception e)
            {
                lock (byTask)
                    failure = e;
            }
            finally
            {
                lock (byTask)
                    priming = false;
            }
        }

        /// <summary>Whether op 3 has somewhere to route to for a task whose next step is <paramref name="step"/> (-1: none).</summary>
        public bool Has(KillTask task, int step, bool takes)
        {
            if (step < 0 || !byTask.TryGetValue(task, out var s) || step >= s.Own.Length)
                return false;

            return (takes && step == s.First ? s.Take : s.Own[step]) == Placed;
        }

        private byte Ask(QuestGuide guide, int step, bool takes)
        {
            var position = NavTargets.LocateKillTaskStep(guide, step, takes, Anywhere, planner, out _, out var pending);
            return pending ? Unknown : position != null ? Placed : Nowhere;
        }
    }
}
