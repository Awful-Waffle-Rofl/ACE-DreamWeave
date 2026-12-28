using System.Collections.Generic;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.WorldObjects;

namespace ACE.Server.QuestStatus
{
    /// <summary>
    /// A read-only view of one character: everything <see cref="QuestStatusEvaluator"/> reads. An implementation
    /// must not change any state when queried. Quest-name arguments arrive already stripped of their optional
    /// <c>@comment</c> (QuestManager.GetQuestName), and are compared case-insensitively, as the live registry
    /// lookup does (CharacterExtensions.GetQuest).
    ///
    /// CanSolve, HasQuestSolves and the quest-bit tests are deliberately NOT members: the evaluator derives them
    /// from <see cref="HasQuest"/>, <see cref="GetQuestSolves"/> and <see cref="GetNextSolveUnix"/> exactly as
    /// QuestManager does, so that it can also evaluate them at a future clock time for the cooldown flip.
    /// </summary>
    public interface IQuestStatusFacts
    {
        /// <summary>The current server time, unix seconds.</summary>
        long NowUnix { get; }

        /// <summary>A mule makes no quest progress (QuestManager.Update / SetQuestCompletions mule guard), so it gets no marker.</summary>
        bool IsMule { get; }

        /// <summary>A PvP-templated character makes no quest progress (the QuestManager PvP template guard), so it gets no marker.</summary>
        bool IsPvpTemplate { get; }

        /// <summary>The character's level. Used for InqIntStat on PropertyInt.Level.</summary>
        int Level { get; }

        /// <summary>
        /// Total StackSize (1 when unset) of items of this wcid in the main pack, every side pack and the equipped
        /// slots - the InqOwnsItems rule (EmoteManager InqOwnsItems: GetInventoryItemsOfWCID + GetEquippedObjectsOfWCID).
        /// The account vault never counts. <see cref="QuestStatusItemCount.Count"/> is that rule over real containers.
        /// </summary>
        long CountItems(uint wcid);

        /// <summary>True when the character's quest registry holds this quest.</summary>
        bool HasQuest(string questName);

        /// <summary>NumTimesCompleted of the registry row, or 0 when the character does not hold the quest.</summary>
        int GetQuestSolves(string questName);

        /// <summary>QuestManager.IsMaxSolves: the world quest has a solve limit and the character has reached it.</summary>
        bool IsMaxSolves(string questName);

        /// <summary>
        /// When QuestManager.CanSolve becomes true, in unix seconds. Null when it never will (the world quest row
        /// is missing, or max solves are reached). Zero, or any time at or before <see cref="NowUnix"/>, means it
        /// is true now (including "the character has never solved it"). Otherwise LastTimeCompleted plus the
        /// scaled MinDelta, as QuestManager.GetNextSolveTime computes it.
        /// </summary>
        long? GetNextSolveUnix(string questName);

        /// <summary>
        /// The world quest row's MaxSolves (-1 when it has no solve limit), or null when the row is missing. Read only
        /// to recognise a counter that has not reached its limit yet (the kill-task shape).
        /// </summary>
        int? GetMaxSolves(string questName);

        int? GetIntStat(PropertyInt property);

        /// <summary>The value the live InqInt64Stat compares, including its special-cased reads (spendable Luminance, season-aware bests).</summary>
        long? GetInt64Stat(PropertyInt64 property);

        double? GetFloatStat(PropertyFloat property);

        bool? GetBoolStat(PropertyBool property);

        string GetStringStat(PropertyString property);

        /// <summary>Attribute Current (raw: Base), or null when the creature has no such attribute.</summary>
        long? GetAttribute(PropertyAttribute attribute, bool raw);

        /// <summary>Vital Current (raw: Base), or null when the creature has no such vital.</summary>
        long? GetVital(PropertyAttribute2nd vital, bool raw);

        /// <summary>Skill Current (raw: Base), or null when GetCreatureSkill returns null.</summary>
        long? GetSkill(Skill skill, bool raw);

        /// <summary>Skill advancement class, or null when GetCreatureSkill returns null.</summary>
        SkillAdvancementClass? GetSkillAdvancement(Skill skill);
    }

    /// <summary>
    /// The InqOwnsItems item count over real containers, shared so a facts implementation cannot drift from the
    /// live rule: <c>Container.GetInventoryItemsOfWCID</c> (main pack, then every side pack) plus the equipped
    /// objects of that wcid, summing <c>StackSize ?? 1</c> (EmoteManager InqOwnsItems).
    /// </summary>
    public static class QuestStatusItemCount
    {
        public static long Count(Container mainPack, IEnumerable<WorldObject> equipped, uint wcid)
        {
            long total = 0;

            if (mainPack != null)
            {
                foreach (var item in mainPack.GetInventoryItemsOfWCID(wcid))
                    total += item.StackSize ?? 1;
            }

            if (equipped != null)
            {
                foreach (var item in equipped)
                {
                    if (item != null && item.WeenieClassId == wcid)
                        total += item.StackSize ?? 1;
                }
            }

            return total;
        }

        /// <summary>
        /// Every wcid's <see cref="Count"/> in one pass: the main pack, every side pack, then the equipped objects, summing <c>StackSize ?? 1</c>. A status
        /// reply for the whole catalog asks the count of many wcids, and <see cref="Count"/> allocates and sorts a list per call; this walks the pack once.
        /// Sums are order-free, so the values equal <see cref="Count"/>'s for every wcid.
        /// </summary>
        public static System.Collections.Generic.Dictionary<uint, long> CountAll(Container mainPack, IEnumerable<WorldObject> equipped)
        {
            var counts = new System.Collections.Generic.Dictionary<uint, long>();

            if (mainPack != null)
                AddPack(mainPack, counts);

            if (equipped != null)
            {
                foreach (var item in equipped)
                {
                    if (item != null)
                        counts[item.WeenieClassId] = counts.GetValueOrDefault(item.WeenieClassId) + (item.StackSize ?? 1);
                }
            }

            return counts;
        }

        private static void AddPack(Container pack, System.Collections.Generic.Dictionary<uint, long> counts)
        {
            foreach (var item in pack.Inventory.Values)
            {
                counts[item.WeenieClassId] = counts.GetValueOrDefault(item.WeenieClassId) + (item.StackSize ?? 1);

                // The same side packs Container.GetInventoryItemsOfWCID descends into.
                if (item.WeenieType == ACE.Entity.Enum.WeenieType.Container && item is Container side)
                    AddPack(side, counts);
            }
        }
    }
}
