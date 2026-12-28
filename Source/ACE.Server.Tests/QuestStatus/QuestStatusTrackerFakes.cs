using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.QuestStatus;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>Monotonic ms plus a budget timestamp in ms units that advances by <see cref="StepPerRead"/> on every read.</summary>
    internal sealed class FakeQuestStatusClock : IQuestStatusClock
    {
        public long NowMs { get; set; } = 10_000;

        public long StepPerRead { get; set; }

        private long timestamp;

        public long Timestamp
        {
            get
            {
                timestamp += StepPerRead;
                return timestamp;
            }
        }

        public long TimestampFrequency => 1000;
    }

    internal sealed class FakeCandidate : IQuestStatusCandidate
    {
        public uint Guid { get; set; }
        public ICollection<PropertiesEmote> Emotes { get; set; }
        public QuestIndicatorSpec Spec { get; set; } = QuestIndicatorSpec.Default;
        public bool AllowGive { get; set; } = true;
    }

    /// <summary>A tracker wired to fakes, recording every encoded body it sends.</summary>
    internal sealed class TrackerRig
    {
        public readonly List<byte[]> Sent = new List<byte[]>();
        public readonly FakeQuestStatusClock Clock = new FakeQuestStatusClock();
        public readonly List<IQuestStatusCandidate> Held = new List<IQuestStatusCandidate>();
        public bool Enabled = true;
        public readonly IQuestStatusFacts Facts;
        public readonly QuestStatusTracker Tracker;

        /// <summary>When set, replaces <see cref="Held"/> as the tracker's seed (for real WorldObjects).</summary>
        public Func<IEnumerable<(uint Guid, object Source)>> Seed;

        /// <summary>How many further sends throw (as a failing network send would) instead of being recorded.</summary>
        public int FailSends;

        public TrackerRig(IQuestStatusFacts facts, TimeSpan? budget = null, uint version = 1, params IQuestStatusCandidate[] held)
            : this(facts, null, budget, version, held)
        {
        }

        public TrackerRig(IQuestStatusFacts facts, IQuestStatusQuestCache questCache, TimeSpan? budget, uint version, params IQuestStatusCandidate[] held)
        {
            Facts = facts;
            Held.AddRange(held);
            Tracker = new QuestStatusTracker(facts, () => Seed != null ? Seed() : Held.Select(c => (c.Guid, (object)c)).ToList(), Record, () => Enabled, version, Clock, budget ?? TimeSpan.FromHours(1), questCache);
        }

        private void Record(byte[] body)
        {
            if (FailSends > 0)
            {
                FailSends--;
                throw new InvalidOperationException("simulated send failure");
            }

            Sent.Add(body);
        }

        /// <summary>Advances the monotonic clock, then flushes.</summary>
        public void FlushAfter(long ms)
        {
            Clock.NowMs += ms;
            Tracker.Flush();
        }

        public byte[] Last => Sent[Sent.Count - 1];
    }

    /// <summary>
    /// A world quest cache that never blocks: a miss is recorded as pending, and <see cref="Load"/> (the stand-in for the
    /// EF query) runs only when a test completes the warm, on a thread of its choosing. Every Load records its thread.
    /// </summary>
    internal sealed class FakeQuestCache : IQuestStatusQuestCache
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ACE.Database.Models.World.Quest> cached = new System.Collections.Concurrent.ConcurrentDictionary<string, ACE.Database.Models.World.Quest>(StringComparer.Ordinal);
        private readonly Dictionary<string, ACE.Database.Models.World.Quest> database = new Dictionary<string, ACE.Database.Models.World.Quest>(StringComparer.Ordinal);
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Pending = new System.Collections.Concurrent.ConcurrentQueue<string>();
        public readonly System.Collections.Concurrent.ConcurrentQueue<int> LoadThreads = new System.Collections.Concurrent.ConcurrentQueue<int>();

        public FakeQuestCache InDatabase(string name, uint minDelta = 0, int maxSolves = -1)
        {
            database[name] = new ACE.Database.Models.World.Quest { Name = name, MinDelta = minDelta, MaxSolves = maxSolves };
            return this;
        }

        public FakeQuestCache Cached(string name, uint minDelta = 0, int maxSolves = -1)
        {
            InDatabase(name, minDelta, maxSolves);
            cached[name] = database[name];
            return this;
        }

        public bool TryGet(string questName, out ACE.Database.Models.World.Quest quest)
        {
            if (cached.TryGetValue(questName, out quest))
                return true;

            Pending.Enqueue(questName);
            return false;
        }

        public bool EnsureCached(IEnumerable<string> questNames)
        {
            var all = true;
            foreach (var name in questNames)
                if (!TryGet(name, out _))
                    all = false;
            return all;
        }

        /// <summary>The synchronous "database query". Only ever called by <see cref="CompleteWarm"/>.</summary>
        private void Load(string name)
        {
            LoadThreads.Enqueue(Environment.CurrentManagedThreadId);
            database.TryGetValue(name, out var quest);
            cached[name] = quest;
        }

        /// <summary>
        /// Completes every pending warm on another thread, as WorldQuestStatusQuestCache does. A dedicated Thread, not
        /// Task.Run(...).Wait(): Wait may inline the task onto the waiting (test) thread, which made this fixture report
        /// a "load on the tick thread" that production (which never waits on the warm) cannot have.
        /// </summary>
        public void CompleteWarm()
        {
            var worker = new Thread(() =>
            {
                while (Pending.TryDequeue(out var name))
                    Load(name);
            });
            worker.Start();
            worker.Join();
        }
    }

    internal static class Hex
    {
        public static byte[] Bytes(string hex)
        {
            hex = new string(hex.Where(Uri.IsHexDigit).ToArray());
            return Enumerable.Range(0, hex.Length / 2).Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray();
        }

        public static string Of(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", " ");
    }

    /// <summary>
    /// A Player built without its constructor (the constructors need the auth database), with only the state the hook
    /// paths under test read: the quest registry (Character + CharacterDatabaseLock), a ContractManager over it, and an
    /// inventory / equipped set. Fields are written through UnsafeAccessor, never FieldInfo.SetValue (which runs Player's
    /// static initializer against the world database), and the type initializer is primed first.
    /// </summary>
    internal static class QuestStatusPlayerKit
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Character>k__BackingField")]
        private static extern ref Character CharacterField(Player player);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "CharacterDatabaseLock")]
        private static extern ref ReaderWriterLockSlim CharacterLockField(Player player);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Inventory>k__BackingField")]
        private static extern ref Dictionary<ObjectGuid, WorldObject> InventoryField(Container container);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<EquippedObjects>k__BackingField")]
        private static extern ref Dictionary<ObjectGuid, WorldObject> EquippedField(Creature creature);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Biota>k__BackingField")]
        private static extern ref ACE.Entity.Models.Biota BiotaField(WorldObject worldObject);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "BiotaDatabaseLock")]
        private static extern ref ReaderWriterLockSlim BiotaLockField(WorldObject worldObject);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<PositionType, Position> EphemeralPositionsField(WorldObject worldObject);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<PositionType, Position> PositionCacheField(WorldObject worldObject);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "Skills")]
        private static extern ref Dictionary<Skill, ACE.Server.WorldObjects.Entity.CreatureSkill> SkillsField(Creature creature);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ForgetObjectAndEquipped")]
        public static extern void ForgetObjectAndEquipped(Player player, WorldObject worldObject);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "AdjustStack")]
        public static extern bool AdjustStack(Player player, WorldObject stack, int amount, Container container, Container rootContainer);

        /// <summary>Gives a bare player an empty biota, its lock and an empty skill cache, for the skill reads.</summary>
        public static ACE.Entity.Models.Biota GiveBiota(Player player)
        {
            var biota = new ACE.Entity.Models.Biota();
            BiotaField(player) = biota;
            BiotaLockField(player) = new ReaderWriterLockSlim();
            SkillsField(player) = new Dictionary<Skill, ACE.Server.WorldObjects.Entity.CreatureSkill>();
            return biota;
        }

        public static Dictionary<Skill, ACE.Server.WorldObjects.Entity.CreatureSkill> Skills(Player player) => SkillsField(player);

        private static uint nextNpcGuid = 0x7E500000;

        /// <summary>A real non-player Creature carrying these emotes (no database, TestGameTables formulas).</summary>
        public static Creature NpcCreature(ICollection<PropertiesEmote> emotes)
        {
            TestGameTables.EnsureInitialized();

            var weenie = new Weenie
            {
                WeenieClassId = 996_800,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Quest Npc" } },
                PropertiesEmote = emotes == null ? null : new List<PropertiesEmote>(emotes),
            };

            return new Creature(weenie, new ObjectGuid(nextNpcGuid++));
        }

        public static Player BarePlayer()
        {
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();

            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));

            CharacterField(player) = new Character();
            CharacterLockField(player) = new ReaderWriterLockSlim();
            // An empty biota, so a hook that reads a PropertyString (the world-pins quest-erase hook) finds nothing instead of throwing.
            BiotaField(player) = new ACE.Entity.Models.Biota();
            BiotaLockField(player) = new ReaderWriterLockSlim();
            // Empty position dictionaries, so a read of Location (a feed flush) finds nowhere instead of throwing.
            EphemeralPositionsField(player) = new Dictionary<PositionType, Position>();
            PositionCacheField(player) = new Dictionary<PositionType, Position>();
            InventoryField(player) = new Dictionary<ObjectGuid, WorldObject>();
            EquippedField(player) = new Dictionary<ObjectGuid, WorldObject>();
            player.ContractManager = new ACE.Server.WorldObjects.Managers.ContractManager(player);

            return player;
        }

        public static void AddRow(Player player, string quest, int solves, uint lastCompleted)
            => player.Character.CharacterPropertiesQuestRegistry.Add(new CharacterPropertiesQuestRegistry { QuestName = quest, NumTimesCompleted = solves, LastTimeCompleted = lastCompleted });

        public static void PutInMainPack(Player player, WorldObject item)
        {
            player.Inventory[item.Guid] = item;
            item.Container = player;
        }

        public static void Wear(Player player, WorldObject item)
        {
            player.EquippedObjects[item.Guid] = item;
            item.Wielder = player;
        }
    }

    /// <summary>
    /// Facts whose quest rows are the REAL registry of a bare Player (so a QuestManager write is what the evaluator then
    /// reads), and whose items are counted over a real Container through the shipped rule. World quests, as declared:
    /// MinDelta 0 and one solve each (a row with a solve is at max solves; a row with 0 solves can be solved now).
    /// </summary>
    internal sealed class RegistryFacts : IQuestStatusFacts
    {
        private readonly Player player;
        private readonly HashSet<string> worldQuests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public Container MainPack { get; }

        public RegistryFacts(Player player, params string[] worldQuestNames)
        {
            this.player = player;
            foreach (var q in worldQuestNames)
                worldQuests.Add(q);
            MainPack = FakeQuestFacts.MakePack(102, 7);
        }

        public long NowUnix { get; set; } = 1_000_000;
        public bool IsMule => false;
        public bool IsPvpTemplate => false;
        public int Level => 50;

        public long CountItems(uint wcid) => QuestStatusItemCount.Count(MainPack, null, wcid);

        private CharacterPropertiesQuestRegistry Row(string quest) => player.Character.CharacterPropertiesQuestRegistry.FirstOrDefault(r => r.QuestName.Equals(quest, StringComparison.OrdinalIgnoreCase));

        public bool HasQuest(string questName) => Row(questName) != null;
        public int GetQuestSolves(string questName) => Row(questName)?.NumTimesCompleted ?? 0;
        public bool IsMaxSolves(string questName) => worldQuests.Contains(questName) && (Row(questName)?.NumTimesCompleted ?? 0) >= 1;

        public long? GetNextSolveUnix(string questName)
        {
            if (!worldQuests.Contains(questName)) return null;
            var row = Row(questName);
            if (row == null) return 0;
            return row.NumTimesCompleted >= 1 ? null : 0;
        }

        public int? GetMaxSolves(string questName) => worldQuests.Contains(questName) ? 1 : (int?)null;

        public int? GetIntStat(PropertyInt property) => null;
        public long? GetInt64Stat(PropertyInt64 property) => null;
        public double? GetFloatStat(PropertyFloat property) => null;
        public bool? GetBoolStat(PropertyBool property) => null;
        public string GetStringStat(PropertyString property) => null;
        public long? GetAttribute(PropertyAttribute attribute, bool raw) => null;
        public long? GetVital(PropertyAttribute2nd vital, bool raw) => null;
        public long? GetSkill(Skill skill, bool raw) => null;
        public SkillAdvancementClass? GetSkillAdvancement(Skill skill) => null;
    }
}
