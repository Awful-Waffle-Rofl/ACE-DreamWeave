using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using ACE.Database.Models.World;
using ACE.Entity.Enum.Properties;

using log4net;
using Microsoft.EntityFrameworkCore;

namespace ACE.Server.QuestTracker
{
    /// <summary>The creature and NPC names a kill task row shows. Read from any thread.</summary>
    public interface IKillTaskNames
    {
        /// <summary>False while they are being read; the names are null until then.</summary>
        bool Ready { get; }

        /// <summary>The creature whose kills this stamp counts, or null.</summary>
        string Creature(string stamp);

        string Npc(int wcid);
    }

    /// <summary>A creature that credits a kill stamp.</summary>
    public readonly record struct KillCreatureRow(uint Wcid, string Stamp, string Name);

    /// <summary>
    /// The names of one kill task catalog, read from the world database once, on a background thread: creature names by KillQuest, KillQuest2
    /// and KillQuest3 stamp, and the names of the first and last step NPCs. A failed read is tried again after a minute.
    /// </summary>
    public sealed class KillTaskNames : IKillTaskNames
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        private const long RetryMs = 60_000;

        private sealed record Snapshot(IReadOnlyDictionary<string, string> Creatures, IReadOnlyDictionary<int, string> Npcs);

        private sealed class NoNames : IKillTaskNames
        {
            public bool Ready => true;
            public string Creature(string stamp) => null;
            public string Npc(int wcid) => null;
        }

        /// <summary>No names at all: what a feed with no source wired uses.</summary>
        public static readonly IKillTaskNames None = new NoNames();

        private static readonly ConditionalWeakTable<KillTaskCatalog, KillTaskNames> built = new();

        private readonly IReadOnlyCollection<uint> npcs;
        private readonly Func<IReadOnlyCollection<uint>, (IEnumerable<KillCreatureRow> Creatures, IReadOnlyDictionary<int, string> Npcs)> read;
        private Snapshot snapshot;
        private int loading;
        private long failedAtMs;

        public static IKillTaskNames For(KillTaskCatalog tasks) => built.GetValue(tasks, t => new KillTaskNames(t, ReadWorld));

        internal KillTaskNames(KillTaskCatalog tasks, Func<IReadOnlyCollection<uint>, (IEnumerable<KillCreatureRow>, IReadOnlyDictionary<int, string>)> read)
        {
            this.read = read;
            npcs = NpcWcids(tasks);
        }

        public bool Ready
        {
            get
            {
                if (Volatile.Read(ref snapshot) != null)
                    return true;

                Start();
                return false;
            }
        }

        public string Creature(string stamp)
            => stamp != null && Volatile.Read(ref snapshot)?.Creatures.TryGetValue(stamp, out var name) == true ? name : null;

        public string Npc(int wcid) => Volatile.Read(ref snapshot)?.Npcs.TryGetValue(wcid, out var name) == true ? name : null;

        internal static IReadOnlyCollection<uint> NpcWcids(KillTaskCatalog tasks)
        {
            var wcids = new HashSet<uint>();

            foreach (var task in tasks.Tasks)
                foreach (var step in new[] { task.Guide.Steps.First(s => !s.Optional), task.Guide.Steps[task.LastStep] })
                    if (step.Npc is int npc && npc > 0)
                        wcids.Add((uint)npc);

            return wcids;
        }

        private void Start()
        {
            var failed = Volatile.Read(ref failedAtMs);

            if ((failed != 0 && Environment.TickCount64 - failed < RetryMs) || Interlocked.CompareExchange(ref loading, 1, 0) != 0)
                return;

            Task.Run(Load);
        }

        internal void Load()
        {
            try
            {
                var (creatures, npcNames) = read(npcs);
                Volatile.Write(ref snapshot, new Snapshot(CreatureByStamp(creatures), npcNames));
            }
            catch (Exception ex)
            {
                Volatile.Write(ref failedAtMs, Math.Max(1, Environment.TickCount64));
                log.Warn("[QuestTracker] could not read the kill task names; they stay empty until a later try", ex);
            }
            finally
            {
                Volatile.Write(ref loading, 0);
            }
        }

        /// <summary>One name per stamp: the one most creatures share, then the shortest, then the first in ordinal order. An <c>@comment</c> is cut off the stamp.</summary>
        internal static IReadOnlyDictionary<string, string> CreatureByStamp(IEnumerable<KillCreatureRow> rows)
            => rows.Where(r => !string.IsNullOrWhiteSpace(r.Stamp) && !string.IsNullOrWhiteSpace(r.Name))
                .GroupBy(r => r.Stamp.Split('@')[0].Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.GroupBy(r => r.Name, StringComparer.Ordinal)
                    .OrderByDescending(n => n.Select(r => r.Wcid).Distinct().Count())
                    .ThenBy(n => n.Key.Length)
                    .ThenBy(n => n.Key, StringComparer.Ordinal)
                    .First().Key, StringComparer.OrdinalIgnoreCase);

        /// <summary>Every weenie that credits a kill stamp, with its name.</summary>
        internal static IQueryable<KillCreatureRow> CreatureQuery(WorldDbContext context)
        {
            var nameType = (ushort)PropertyString.Name;
            var kill = (ushort)PropertyString.KillQuest;
            var kill2 = (ushort)PropertyString.KillQuest2;
            var kill3 = (ushort)PropertyString.KillQuest3;

            return from k in context.WeeniePropertiesString.AsNoTracking()
                   join n in context.WeeniePropertiesString.AsNoTracking() on k.ObjectId equals n.ObjectId
                   where (k.Type == kill || k.Type == kill2 || k.Type == kill3) && n.Type == nameType
                   select new KillCreatureRow(k.ObjectId, k.Value, n.Value);
        }

        internal static IQueryable<WeeniePropertiesString> NameQuery(WorldDbContext context, List<uint> wcids)
        {
            var nameType = (ushort)PropertyString.Name;
            return context.WeeniePropertiesString.AsNoTracking().Where(s => s.Type == nameType && wcids.Contains(s.ObjectId));
        }

        private static (IEnumerable<KillCreatureRow>, IReadOnlyDictionary<int, string>) ReadWorld(IReadOnlyCollection<uint> npcWcids)
        {
            using var context = new WorldDbContext();

            var creatures = CreatureQuery(context).ToList();
            var npcNames = NameQuery(context, npcWcids.ToList()).ToList().ToDictionary(s => (int)s.ObjectId, s => s.Value);

            return (creatures, npcNames);
        }
    }
}
