using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.QuestStatus;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// A character for the evaluator. Quest rows model QuestManager: a world quest table (MinDelta, MaxSolves)
    /// and per-character rows (NumTimesCompleted, LastTimeCompleted), with GetNextSolveUnix computed the way
    /// QuestManager.GetNextSolveTime does (quest_mindelta_rate taken as 1). Items live in a REAL main pack
    /// Container and an equipped list, counted through QuestStatusItemCount, so the count rule under test is
    /// the shipped one. Not thread-safe; each test builds its own.
    /// </summary>
    internal sealed class FakeQuestFacts : IQuestStatusFacts
    {
        public long NowUnix { get; set; } = 1_000_000;
        public bool IsMule { get; set; }
        public bool IsPvpTemplate { get; set; }
        public int Level { get; set; } = 50;

        public Container MainPack { get; }
        public List<WorldObject> Equipped { get; } = new List<WorldObject>();

        private readonly Dictionary<string, (uint MinDelta, int MaxSolves)> worldQuests = new Dictionary<string, (uint, int)>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (int Solves, long Last)> rows = new Dictionary<string, (int, long)>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<PropertyInt, int> Ints { get; } = new Dictionary<PropertyInt, int>();
        public Dictionary<PropertyBool, bool> Bools { get; } = new Dictionary<PropertyBool, bool>();
        public Dictionary<PropertyInt64, long> Int64s { get; } = new Dictionary<PropertyInt64, long>();
        public Dictionary<PropertyFloat, double> Floats { get; } = new Dictionary<PropertyFloat, double>();
        public Dictionary<PropertyString, string> Strings { get; } = new Dictionary<PropertyString, string>();
        public Dictionary<Skill, (long Current, long Base, SkillAdvancementClass Advancement)> Skills { get; } = new Dictionary<Skill, (long, long, SkillAdvancementClass)>();
        public Dictionary<PropertyAttribute, (long Current, long Base)> Attributes { get; } = new Dictionary<PropertyAttribute, (long, long)>();
        public Dictionary<PropertyAttribute2nd, (long Current, long Base)> Vitals { get; } = new Dictionary<PropertyAttribute2nd, (long, long)>();

        /// <summary>Every CountItems call, so a test can prove which wcids the evaluator looked at.</summary>
        public List<uint> CountCalls { get; } = new List<uint>();

        public FakeQuestFacts()
        {
            MainPack = MakePack(102, 7);
        }

        public static Container MakePack(int items, int containers) => FakeVaultWorld.MakeContainer(items, containers);

        public FakeQuestFacts WorldQuest(string name, uint minDelta = 0, int maxSolves = -1)
        {
            worldQuests[name] = (minDelta, maxSolves);
            return this;
        }

        public FakeQuestFacts Row(string name, int solves, long? lastCompleted = null)
        {
            rows[name] = (solves, lastCompleted ?? NowUnix);
            return this;
        }

        public Stackable AddToPack(uint wcid, int stack)
        {
            var item = FakeVaultWorld.MakeStack(wcid, stack, 1000);
            if (!MainPack.TryAddToInventory(item))
                throw new InvalidOperationException("sanity: the main pack must accept the stack");
            return item;
        }

        public long CountItems(uint wcid)
        {
            CountCalls.Add(wcid);
            return QuestStatusItemCount.Count(MainPack, Equipped, wcid);
        }

        public bool HasQuest(string questName) => rows.ContainsKey(questName);

        public int GetQuestSolves(string questName) => rows.TryGetValue(questName, out var row) ? row.Solves : 0;

        public bool IsMaxSolves(string questName)
        {
            if (!worldQuests.TryGetValue(questName, out var quest)) return false;
            if (!rows.TryGetValue(questName, out var row)) return false;
            return quest.MaxSolves > -1 && row.Solves >= quest.MaxSolves;
        }

        public long? GetNextSolveUnix(string questName)
        {
            if (!worldQuests.TryGetValue(questName, out var quest)) return null;
            if (!rows.TryGetValue(questName, out var row)) return 0;
            if (quest.MaxSolves > -1 && row.Solves >= quest.MaxSolves) return null;
            return row.Last + quest.MinDelta;
        }

        public int? GetMaxSolves(string questName) => worldQuests.TryGetValue(questName, out var quest) ? quest.MaxSolves : (int?)null;

        public int? GetIntStat(PropertyInt property) => Ints.TryGetValue(property, out var v) ? v : (int?)null;
        public long? GetInt64Stat(PropertyInt64 property) => Int64s.TryGetValue(property, out var v) ? v : (long?)null;
        public double? GetFloatStat(PropertyFloat property) => Floats.TryGetValue(property, out var v) ? v : (double?)null;
        public bool? GetBoolStat(PropertyBool property) => Bools.TryGetValue(property, out var v) ? v : (bool?)null;
        public string GetStringStat(PropertyString property) => Strings.TryGetValue(property, out var v) ? v : null;
        public long? GetAttribute(PropertyAttribute attribute, bool raw) => Attributes.TryGetValue(attribute, out var v) ? (raw ? v.Base : v.Current) : (long?)null;
        public long? GetVital(PropertyAttribute2nd vital, bool raw) => Vitals.TryGetValue(vital, out var v) ? (raw ? v.Base : v.Current) : (long?)null;
        public long? GetSkill(Skill skill, bool raw) => Skills.TryGetValue(skill, out var v) ? (raw ? v.Base : v.Current) : (long?)null;
        public SkillAdvancementClass? GetSkillAdvancement(Skill skill) => Skills.TryGetValue(skill, out var v) ? v.Advancement : (SkillAdvancementClass?)null;
    }

    /// <summary>Hand-built emote rows, shaped like ace_world weenie_properties_emote(_action).</summary>
    internal static class E
    {
        public static PropertiesEmote Set(EmoteCategory category, string quest = null, uint? wcid = null, float probability = 1f, params PropertiesEmoteAction[] actions)
        {
            var set = new PropertiesEmote { Category = category, Quest = quest, WeenieClassId = wcid, Probability = probability };
            foreach (var a in actions)
                set.PropertiesEmoteAction.Add(a);
            return set;
        }

        public static PropertiesEmote Use(params PropertiesEmoteAction[] actions) => Set(EmoteCategory.Use, null, null, 1f, actions);
        public static PropertiesEmote Give(uint wcid, params PropertiesEmoteAction[] actions) => Set(EmoteCategory.Give, null, wcid, 1f, actions);
        public static PropertiesEmote Refuse(uint wcid, params PropertiesEmoteAction[] actions) => Set(EmoteCategory.Refuse, null, wcid, 1f, actions);
        public static PropertiesEmote On(EmoteCategory category, string quest, params PropertiesEmoteAction[] actions) => Set(category, quest, null, 1f, actions);

        public static PropertiesEmoteAction A(EmoteType type, string message = null, int? min = null, int? max = null, int? amount = null, uint? wcid = null, int? stackSize = null, int? stat = null,
            long? amount64 = null, long? min64 = null, long? max64 = null, double? minDbl = null, double? maxDbl = null, string testString = null)
            => new PropertiesEmoteAction
            {
                Type = (uint)type, Message = message, Min = min, Max = max, Amount = amount, WeenieClassId = wcid, StackSize = stackSize, Stat = stat,
                Amount64 = amount64, Min64 = min64, Max64 = max64, MinDbl = minDbl, MaxDbl = maxDbl, TestString = testString,
            };

        public static PropertiesEmoteAction Tell(string text = "...") => A(EmoteType.Tell, text);
        public static PropertiesEmoteAction AwardXP(int amount = 1000) => A(EmoteType.AwardXP, amount: amount);
        public static PropertiesEmoteAction GiveItem(uint wcid, int stack = 1) => A(EmoteType.Give, wcid: wcid, stackSize: stack);
        public static PropertiesEmoteAction Stamp(string quest) => A(EmoteType.StampQuest, quest);
        public static PropertiesEmoteAction Erase(string quest) => A(EmoteType.EraseQuest, quest);
        public static PropertiesEmoteAction InqQuest(string quest) => A(EmoteType.InqQuest, quest);
        public static PropertiesEmoteAction InqSolves(string quest, int? min, int? max) => A(EmoteType.InqQuestSolves, quest, min, max);
        public static PropertiesEmoteAction InqOwns(string key, uint wcid, int count) => A(EmoteType.InqOwnsItems, key, wcid: wcid, stackSize: count);
        public static PropertiesEmoteAction Take(uint wcid, int count) => A(EmoteType.TakeItems, wcid: wcid, stackSize: count);
        public static PropertiesEmoteAction Goto(string key) => A(EmoteType.Goto, key);

        public static List<PropertiesEmote> List(params PropertiesEmote[] sets) => sets.ToList();
    }
}
