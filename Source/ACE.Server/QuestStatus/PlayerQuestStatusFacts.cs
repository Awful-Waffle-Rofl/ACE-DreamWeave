using System;

using ACE.Common;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Pvp.Templates;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Entity;

namespace ACE.Server.QuestStatus
{
    /// <summary>
    /// <see cref="IQuestStatusFacts"/> over a live Player. Read only: nothing here changes the player, its biota, its
    /// quest registry or any shared state. Called only from the player's own tick (QuestStatusTracker.Flush).
    ///
    /// - Item counts: the live InqOwnsItems rule, main pack + side packs + equipped, summing StackSize
    ///   (<see cref="QuestStatusItemCount"/>). The account vault is a separate store, never in Player.Inventory, so it
    ///   never counts.
    /// - Quest reads go through the player's QuestManager, whose GetQuest takes the CharacterDatabaseLock read lock
    ///   (CharacterExtensions.GetQuest), the same lock every live quest read takes.
    /// - Mule and PvP-template status use the exact QuestManager guards (MuleBlocked(AdvanceQuest, notify: false),
    ///   PvpTemplateBlocked(QuestStamp)), so a character that cannot make quest progress gets no entries.
    /// </summary>
    public sealed class PlayerQuestStatusFacts : IQuestStatusFacts, ACE.Server.QuestTracker.IQuestTrackerFacts
    {
        private readonly Player player;
        private readonly IQuestStatusQuestCache questCache;
        private readonly Func<double> minDeltaRate;
        private readonly Func<string, ACE.Database.Models.Shard.CharacterPropertiesQuestRegistry> row;
        private readonly Func<uint, long> count;

        /// <summary>This is a batch view: <see cref="row"/> answers from the index, ledger rows included.</summary>
        private readonly bool indexed;

        /// <param name="questCache">World quest rows; never queried on the caller's thread (a miss reads as "no world quest").</param>
        /// <param name="minDeltaRate">quest_mindelta_rate; defaults to the live setting, 1 when it cannot be read.</param>
        public PlayerQuestStatusFacts(Player player, IQuestStatusQuestCache questCache = null, Func<double> minDeltaRate = null)
        {
            this.player = player ?? throw new ArgumentNullException(nameof(player));
            this.questCache = questCache ?? WorldQuestStatusQuestCache.Instance;
            this.minDeltaRate = minDeltaRate ?? LiveMinDeltaRate;
            row = name => player.QuestManager.GetQuest(name);
            count = wcid => QuestStatusItemCount.Count(player, player.EquippedObjects.Values, wcid);
        }

        private PlayerQuestStatusFacts(PlayerQuestStatusFacts source, Func<string, ACE.Database.Models.Shard.CharacterPropertiesQuestRegistry> row, Func<uint, long> count)
        {
            player = source.player;
            questCache = source.questCache;
            minDeltaRate = source.minDeltaRate;
            this.row = row;
            this.count = count;
            indexed = true;
        }

        /// <summary>
        /// The same facts with the character's quest registry indexed once: <c>QuestManager.GetQuest</c> is a linear scan under the character lock, and a
        /// status reply for the whole catalog asks several times per guide. The index is built under the lock in one pass and holds the live rows, so a
        /// value read through it is the value the scan would read. Item counts are indexed the same way, on the first count asked
        /// (<see cref="QuestStatusItemCount.CountAll"/>): the pack is walked once per batch, not once per have-item condition. Valid for one batch on the player's thread (see <see cref="ACE.Server.QuestTracker.IQuestTrackerFacts.BatchView"/>).
        /// </summary>
        public ACE.Server.QuestTracker.IQuestTrackerFacts BatchView()
        {
            var index = new System.Collections.Generic.Dictionary<string, ACE.Database.Models.Shard.CharacterPropertiesQuestRegistry>(StringComparer.OrdinalIgnoreCase);

            // A duplicate name keeps the first row, as the scan's FirstOrDefault does.
            foreach (var q in player.QuestManager.GetQuests())
                index.TryAdd(q.QuestName, q);

            System.Collections.Generic.Dictionary<uint, long> counts = null;

            return new PlayerQuestStatusFacts(this,
                name => name != null && index.TryGetValue(name, out var found) ? found : null,
                wcid =>
                {
                    counts ??= QuestStatusItemCount.CountAll(player, player.EquippedObjects.Values);
                    return counts.TryGetValue(wcid, out var n) ? n : 0;
                });
        }

        private static double LiveMinDeltaRate()
        {
            try
            {
                return PropertyManager.GetDouble("quest_mindelta_rate", 1).Item;
            }
            catch
            {
                return 1;
            }
        }

        public long NowUnix => (long)Time.GetUnixTime();

        public bool IsMule => player.MuleBlocked(MuleAction.AdvanceQuest, notify: false);

        public bool IsPvpTemplate => player.PvpTemplateBlocked(PvpTemplateAction.QuestStamp) != null;

        public int Level => player.Level ?? 0;

        /// <summary>A null test of the reference field, never a dereference: a recruit or a dismissal writes it from the leader's thread.</summary>
        public bool InFellowship => player.Fellowship != null;

        /// <summary>The player's in-memory choice (Player.QuestPartChoice), when it names this step.</summary>
        public string ChosenPart(string guideId, string stepId)
            => player.QuestPartChoice is { } c && c.GuideId == guideId && c.StepId == stepId ? c.PartId : null;

        public long CountItems(uint wcid) => count(wcid);

        public bool HasQuest(string questName) => row(questName) != null;

        public int GetQuestSolves(string questName) => row(questName)?.NumTimesCompleted ?? 0;

        /// <summary>LastTimeCompleted of the registry row (unix seconds), 0 when the character does not hold the quest. The quest tracker's repeat-run start.</summary>
        public long GetQuestLastSolvedUnix(string questName) => row(questName)?.LastTimeCompleted ?? 0;

        /// <summary>Player.QuestStampsActive: the feature gate is on and this character is not a mule or PvP-templated. Asked once per evaluation.</summary>
        public bool QuestStampsActive
        {
            get
            {
                try
                {
                    return player.QuestStampsActive();
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>Player.QuestStampNamePayable for a row that does not exist yet: the name half of the one payout decision (Player.CanEarnQuestStamp).</summary>
        /// <remarks>A batch view answers the same from its index (no row, and no ledger row), so a whole catalog costs no registry scan.</remarks>
        public bool QuestStampWouldPay(string questName)
            => !string.IsNullOrEmpty(questName) && (indexed
                ? row(questName) == null && QuestStamps.WouldPay(questName, () => row(QuestStamps.LedgerName(questName)) != null)
                : player.QuestStampNamePayable(questName, rowJustCreated: false));

        /// <summary>QuestManager.IsMaxSolves, reading the world row from the non-blocking cache.</summary>
        public bool IsMaxSolves(string questName)
        {
            if (!questCache.TryGet(questName, out var quest) || quest == null)
                return false;

            var playerQuest = row(questName);
            if (playerQuest == null)
                return false;

            return quest.MaxSolves > -1 && playerQuest.NumTimesCompleted >= quest.MaxSolves;
        }

        /// <summary>
        /// QuestManager.GetNextSolveTime, as an absolute unix time instead of a remaining span, reading the world row
        /// from the non-blocking cache (a miss reads as "no world quest": null, the same as a missing row).
        /// </summary>
        public long? GetNextSolveUnix(string questName)
        {
            if (!questCache.TryGet(questName, out var quest) || quest == null)
                return null;

            var playerQuest = row(questName);
            if (playerQuest == null)
                return 0;

            if (quest.MaxSolves > -1 && playerQuest.NumTimesCompleted >= quest.MaxSolves)
                return null;

            uint nextSolveTime;

            if (QuestManager.CanScaleQuestMinDelta(quest))
                nextSolveTime = playerQuest.LastTimeCompleted + (uint)(quest.MinDelta * minDeltaRate());
            else
                nextSolveTime = playerQuest.LastTimeCompleted + quest.MinDelta;

            return nextSolveTime;
        }

        /// <summary>The world row's MaxSolves from the non-blocking cache; a miss reads as "no world quest" (null).</summary>
        public int? GetMaxSolves(string questName) => questCache.TryGet(questName, out var quest) && quest != null ? quest.MaxSolves : (int?)null;

        /// <summary>The world row's raw MinDelta (never the quest_mindelta_rate-scaled value) from the non-blocking cache; a miss is null.</summary>
        public int? GetRawMinDelta(string questName) => questCache.TryGet(questName, out var quest) && quest != null ? (int)Math.Min(quest.MinDelta, int.MaxValue) : (int?)null;

        /// <summary>
        /// <c>EventManager.GetEventStatus(name) == On</c>. A READ: <c>IsEventStarted</c> would be wrong here, it can start or stop a timed event. Folds the Drift
        /// Tier retail lock (a held event reads Off) and answers false for an unknown event. Never throws: <c>@import-sql</c> of an event swaps rows in the
        /// plain dictionary while player threads read it, and a failed read must close the guide, never break the tracker.
        /// </summary>
        public bool IsEventActive(string eventName)
        {
            try
            {
                return !string.IsNullOrEmpty(eventName) && EventManager.GetEventStatus(eventName) == GameEventState.On;
            }
            catch (Exception ex)
            {
                NoteEventReadFailure(eventName, Environment.TickCount64, ex);
                return false;
            }
        }

        private static readonly log4net.ILog eventLog = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> eventFailureLoggedAt = new();

        /// <summary>A persistent failure closes every seasonal guide silently, so the first failure per event name is logged at Warn, then at most once per <see cref="EventFailureLogIntervalMs"/> per name.</summary>
        internal const long EventFailureLogIntervalMs = 10 * 60 * 1000;

        /// <summary>Test seam for the log line.</summary>
        internal static Action<string> EventFailureSink = msg => eventLog.Warn(msg);

        internal static void ResetEventFailureLog() => eventFailureLoggedAt.Clear();

        /// <summary>True when the failure was logged (first for this name, or the interval has passed). Never throws.</summary>
        internal static bool NoteEventReadFailure(string eventName, long nowMs, Exception ex)
        {
            try
            {
                var key = eventName ?? string.Empty;
                var last = eventFailureLoggedAt.GetOrAdd(key, long.MinValue);

                if (last != long.MinValue && nowMs - last < EventFailureLogIntervalMs)
                    return false;

                if (!eventFailureLoggedAt.TryUpdate(key, nowMs, last))
                    return false;

                EventFailureSink($"[QUESTGUIDE] reading the state of event '{key}' threw, so its seasonal guides read out of season: {ex.GetType().Name}: {ex.Message}");
                return true;
            }
            catch
            {
                return false;
            }
        }

        public int? GetIntStat(PropertyInt property) => player.GetProperty(property);

        /// <summary>The same special-cased reads as EmoteManager InqInt64Stat.</summary>
        public long? GetInt64Stat(PropertyInt64 property)
        {
            switch (property)
            {
                case PropertyInt64.AvailableLuminance:
                    return player.GetSpendableLuminance();

                case PropertyInt64.BestSpeedRunCenti:
                    return Player.GetSeasonAwareSpeedBest(player.SpeedChallengeSeasonId, player.GetProperty(property), SpeedSeasonManager.GetActiveSeason()?.Id);

                case PropertyInt64.BestWaveScoreCenti:
                    return Player.GetBestWaveScoreCenti(player);

                default:
                    return player.GetProperty(property);
            }
        }

        public double? GetFloatStat(PropertyFloat property) => player.GetProperty(property);

        public bool? GetBoolStat(PropertyBool property) => player.GetProperty(property);

        public string GetStringStat(PropertyString property) => player.GetProperty(property);

        public long? GetAttribute(PropertyAttribute attribute, bool raw)
        {
            if (!player.Attributes.TryGetValue(attribute, out var attr) || attr == null)
                return null;

            return raw ? attr.Base : attr.Current;
        }

        public long? GetVital(PropertyAttribute2nd vital, bool raw)
        {
            if (!player.Vitals.TryGetValue(vital, out var v) || v == null)
                return null;

            return raw ? v.Base : v.Current;
        }

        public long? GetSkill(Skill skill, bool raw)
        {
            var s = ReadSkill(skill);
            return raw ? s.Base : s.Current;
        }

        public SkillAdvancementClass? GetSkillAdvancement(Skill skill) => ReadSkill(skill).AdvancementClass;

        /// <summary>
        /// The live Inq*Skill* emotes call GetCreatureSkill(skill), whose default add: true writes an Untrained row into
        /// the biota when the skill is missing, and which caches a wrapper in Creature.Skills either way. A read-only
        /// view must do neither: an existing wrapper is used as is, otherwise a transient one is built over the biota row
        /// (or, when there is none, over an unattached Untrained row) - the values the live call would produce, without
        /// the writes.
        /// </summary>
        private CreatureSkill ReadSkill(Skill skill)
        {
            if (player.Skills.TryGetValue(skill, out var cached) && cached != null)
                return cached;

            var row = player.Biota.GetSkill(skill, player.BiotaDatabaseLock) ?? new PropertiesSkill { SAC = SkillAdvancementClass.Untrained };

            return new CreatureSkill(player, skill, row);
        }
    }
}
