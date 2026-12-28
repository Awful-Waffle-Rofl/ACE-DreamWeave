using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.QuestStatus;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>Hand-built emote lists and a fake world for the reward summary tests.</summary>
    internal static class RewardKit
    {
        public static PropertiesEmoteAction Act(EmoteType type, string message = null, uint? wcid = null, int? stack = null, long? amount64 = null, int? amount = null, int? stat = null, double? percent = null, long? max64 = null, long? min64 = null)
            => new PropertiesEmoteAction
            {
                Type = (uint)type,
                Message = message,
                WeenieClassId = wcid,
                StackSize = stack,
                Amount64 = amount64,
                Amount = amount,
                Stat = stat,
                Percent = percent,
                Max64 = max64,
                Min64 = min64,
            };

        public static PropertiesEmote Set(EmoteCategory category, string quest, float probability, params PropertiesEmoteAction[] actions)
            => new PropertiesEmote
            {
                Category = category,
                Quest = quest,
                Probability = probability,
                PropertiesEmoteAction = actions.ToList(),
            };

        public static PropertiesEmote Set(EmoteCategory category, string quest, params PropertiesEmoteAction[] actions) => Set(category, quest, 1f, actions);

        /// <summary>A Give / Refuse set keyed on the item the player hands over.</summary>
        public static PropertiesEmote ForItem(EmoteCategory category, uint item, params PropertiesEmoteAction[] actions)
        {
            var e = Set(category, null, 1f, actions);
            e.WeenieClassId = item;
            return e;
        }

        public static PropertiesEmoteAction Stmp(string quest) => Act(EmoteType.StampQuest, quest);
        public static PropertiesEmoteAction Give(uint wcid, int stack = 1) => Act(EmoteType.Give, wcid: wcid, stack: stack);
        public static PropertiesEmoteAction Xp(long amount) => Act(EmoteType.AwardXP, amount64: amount);
        public static PropertiesEmoteAction InqQuest(string quest) => Act(EmoteType.InqQuest, quest);
        public static PropertiesEmoteAction InqTrained(string key, Skill skill) => Act(EmoteType.InqSkillTrained, key, stat: (int)skill);
        public static PropertiesEmoteAction Tell(string text) => Act(EmoteType.Tell, text);
    }

    /// <summary>A world of NPCs and items held in dictionaries.</summary>
    internal sealed class FakeRewardWorld : IQuestRewardWorld
    {
        public readonly Dictionary<uint, QuestRewardNpc> Npcs = new();
        public readonly Dictionary<uint, QuestRewardItem> Items = new();
        public readonly Dictionary<string, IReadOnlyList<uint>> Reverse = new(StringComparer.OrdinalIgnoreCase);
        public int ReverseCalls;
        public int NpcCalls;

        public FakeRewardWorld Npc(uint wcid, bool allowGive, params PropertiesEmote[] emotes)
        {
            Npcs[wcid] = new QuestRewardNpc(emotes.ToList(), allowGive);
            return this;
        }

        public FakeRewardWorld Item(uint wcid, string name, bool lootGenerator = false)
        {
            Items[wcid] = new QuestRewardItem(name, lootGenerator);
            return this;
        }

        public FakeRewardWorld Item(uint wcid, QuestRewardItem item)
        {
            Items[wcid] = item;
            return this;
        }

        public QuestRewardNpc GetNpc(uint wcid)
        {
            NpcCalls++;
            return Npcs.TryGetValue(wcid, out var n) ? n : null;
        }

        public QuestRewardItem GetItem(uint wcid) => Items.TryGetValue(wcid, out var i) ? i : null;

        public IReadOnlyDictionary<string, IReadOnlyList<uint>> WcidsByStamp(IReadOnlyCollection<string> stamps)
        {
            ReverseCalls++;
            return Reverse;
        }
    }
}
