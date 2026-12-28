using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Entity.Enum;
using ACE.Server.QuestStatus;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// Parity census between the quest-status dry run and the live emote path. The evaluator keeps its own
    /// copies of the branch choices (the live path is deliberately untouched), so a new branching EmoteType
    /// must be either mirrored or declared undecidable before it can silently fall through as "no branch".
    /// </summary>
    [TestClass]
    public class QuestStatusCensusTests
    {
        /// <summary>
        /// The EmoteTypes EmoteManager.EmoteIsBranchingType returns true for (EmoteManager.cs, a private method).
        /// UPDATE THIS LIST WHEN THAT METHOD CHANGES, then classify the new type in QuestStatusEvaluator:
        /// MirroredBranchTypes (with a case that reproduces the live branch choice) or UndecidableBranchTypes.
        /// <see cref="PinnedList_MatchesTheLiveMethod"/> fails when the two drift.
        /// </summary>
        private static readonly EmoteType[] LiveBranchingTypes =
        {
            EmoteType.UpdateQuest,
            EmoteType.InqQuest,
            EmoteType.InqQuestSolves,
            EmoteType.InqBoolStat,
            EmoteType.InqIntStat,
            EmoteType.InqFloatStat,
            EmoteType.InqStringStat,
            EmoteType.InqAttributeStat,
            EmoteType.InqRawAttributeStat,
            EmoteType.InqSecondaryAttributeStat,
            EmoteType.InqRawSecondaryAttributeStat,
            EmoteType.InqSkillStat,
            EmoteType.InqRawSkillStat,
            EmoteType.InqSkillTrained,
            EmoteType.InqSkillSpecialized,
            EmoteType.InqEvent,
            EmoteType.InqFellowQuest,
            EmoteType.InqFellowNum,
            EmoteType.UpdateFellowQuest,
            EmoteType.Goto,
            EmoteType.InqNumCharacterTitles,
            EmoteType.InqYesNo,
            EmoteType.InqOwnsItems,
            EmoteType.UpdateMyQuest,
            EmoteType.InqMyQuest,
            EmoteType.InqMyQuestSolves,
            EmoteType.InqPackSpace,
            EmoteType.InqQuestBitsOn,
            EmoteType.InqQuestBitsOff,
            EmoteType.InqMyQuestBitsOn,
            EmoteType.InqMyQuestBitsOff,
            EmoteType.InqInt64Stat,
            EmoteType.InqContractsFull,
            EmoteType.ClaimRewardOnce,
        };

        [TestMethod]
        public void EveryLiveBranchingType_IsMirroredOrUndecidable()
        {
            var unclassified = LiveBranchingTypes
                .Where(t => !QuestStatusEvaluator.MirroredBranchTypes.Contains(t) && !QuestStatusEvaluator.UndecidableBranchTypes.Contains(t))
                .ToList();

            Assert.AreEqual(0, unclassified.Count, "classify in QuestStatusEvaluator: " + string.Join(", ", unclassified));
        }

        [TestMethod]
        public void NoTypeIsBothMirroredAndUndecidable_AndNothingExtraIsClassified()
        {
            var both = QuestStatusEvaluator.MirroredBranchTypes.Intersect(QuestStatusEvaluator.UndecidableBranchTypes).ToList();
            Assert.AreEqual(0, both.Count, string.Join(", ", both));

            var extra = QuestStatusEvaluator.MirroredBranchTypes.Concat(QuestStatusEvaluator.UndecidableBranchTypes).Except(LiveBranchingTypes).ToList();
            Assert.AreEqual(0, extra.Count, "classified but not branching live: " + string.Join(", ", extra));
        }

        [TestMethod]
        public void EveryClassifiedType_HasBranchTargets()
        {
            foreach (var type in LiveBranchingTypes)
                Assert.IsTrue(QuestStatusEvaluator.BranchTargets(type).Count > 0, $"{type} has no branch categories");
        }

        [TestMethod]
        public void PinnedList_MatchesTheLiveMethod()
        {
            var body = PooledLootSourceText.MethodBody(
                PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Managers/EmoteManager.cs"),
                "private bool EmoteIsBranchingType(PropertiesEmoteAction emote)");

            var live = Regex.Matches(body, @"case\s+EmoteType\.(\w+)\s*:")
                .Select(m => m.Groups[1].Value)
                .ToList();

            Assert.IsTrue(live.Count > 0, "parsed no cases - this test's anchor has moved, it is not evidence about behaviour");

            CollectionAssert.AreEquivalent(
                LiveBranchingTypes.Select(t => t.ToString()).ToList(),
                live,
                "EmoteManager.EmoteIsBranchingType changed: update LiveBranchingTypes here and classify the type in QuestStatusEvaluator");
        }

        /// <summary>
        /// ExecuteEmote cases allowed to run or look up an emote set without being branching types. Neither runs
        /// one today; they are listed by review decision so a future change to either is a deliberate edit here.
        /// </summary>
        private static readonly EmoteType[] SetRunningWhitelist = { EmoteType.Motion, EmoteType.Tell };

        [TestMethod]
        public void EveryExecuteEmoteCaseThatRunsASet_IsPinnedAsBranching()
        {
            // The reverse direction of PinnedList_MatchesTheLiveMethod: a case that calls ExecuteEmoteSet( or
            // GetEmoteSet( is a branch whether or not EmoteIsBranchingType lists it, and the evaluator must classify it.
            var body = PooledLootSourceText.MethodBody(
                PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Managers/EmoteManager.cs"),
                "public float ExecuteEmote(PropertiesEmote emoteSet, PropertiesEmoteAction emote, WorldObject targetObject = null)");

            var runs = Regex.Matches(body, @"(?:case\s+EmoteType\.\w+\s*:\s*)+").Cast<Match>().ToList();

            Assert.IsTrue(runs.Count > 50, "parsed too few case runs - this test's anchor has moved");

            var setRunning = new List<EmoteType>();

            for (var r = 0; r < runs.Count; r++)
            {
                var codeStart = runs[r].Index + runs[r].Length;
                var codeEnd = r + 1 < runs.Count ? runs[r + 1].Index : body.Length;
                var chunk = body.Substring(codeStart, codeEnd - codeStart);

                if (!chunk.Contains("ExecuteEmoteSet(") && !chunk.Contains("GetEmoteSet("))
                    continue;

                setRunning.AddRange(Regex.Matches(runs[r].Value, @"EmoteType\.(\w+)").Select(m => System.Enum.Parse<EmoteType>(m.Groups[1].Value)));
            }

            Assert.IsTrue(setRunning.Count > 20, "found too few set-running cases - the scan is broken, not evidence");

            var unpinned = setRunning.Where(t => !LiveBranchingTypes.Contains(t) && !SetRunningWhitelist.Contains(t)).ToList();

            Assert.AreEqual(0, unpinned.Count, "ExecuteEmote runs an emote set for these types, but LiveBranchingTypes does not list them: " + string.Join(", ", unpinned));
        }

        [TestMethod]
        public void BranchTargets_MatchTheCategoriesTheLiveCasesExecute()
        {
            // Every ExecuteEmoteSet(EmoteCategory.X ...) inside a live case must appear in BranchTargets for that
            // case's types. Scans ExecuteEmote case by case.
            var source = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Managers/EmoteManager.cs");
            var body = PooledLootSourceText.MethodBody(source, "public float ExecuteEmote(PropertiesEmote emoteSet, PropertiesEmoteAction emote, WorldObject targetObject = null)");

            // Each run of consecutive case labels owns the code up to the next run.
            var runs = Regex.Matches(body, @"(?:case\s+EmoteType\.\w+\s*:\s*)+").Cast<Match>().ToList();

            Assert.IsTrue(runs.Count > 50, "parsed too few case runs - this test's anchor has moved");

            var checkedTypes = new HashSet<EmoteType>();

            for (var r = 0; r < runs.Count; r++)
            {
                var codeStart = runs[r].Index + runs[r].Length;
                var codeEnd = r + 1 < runs.Count ? runs[r + 1].Index : body.Length;
                var chunk = body.Substring(codeStart, codeEnd - codeStart);

                var types = Regex.Matches(runs[r].Value, @"EmoteType\.(\w+)").Select(m => System.Enum.Parse<EmoteType>(m.Groups[1].Value)).ToList();

                var executed = Regex.Matches(chunk, @"EmoteCategory\.(\w+)")
                    .Select(m => System.Enum.Parse<EmoteCategory>(m.Groups[1].Value))
                    .Distinct()
                    .ToList();

                foreach (var type in types.Where(t => LiveBranchingTypes.Contains(t)))
                {
                    if (type == EmoteType.ClaimRewardOnce)
                        continue; // its branches live in ExecuteClaimRewardOnce, checked below

                    var targets = QuestStatusEvaluator.BranchTargets(type);

                    foreach (var category in executed)
                        Assert.IsTrue(targets.Contains(category), $"{type} executes {category} live but BranchTargets omits it");

                    checkedTypes.Add(type);
                }
            }

            var claim = PooledLootSourceText.MethodBody(source, "private void ExecuteClaimRewardOnce(PropertiesEmoteAction emote, Player player, WorldObject targetObject)");
            foreach (Match m in Regex.Matches(claim, @"EmoteCategory\.(\w+)"))
                Assert.IsTrue(QuestStatusEvaluator.BranchTargets(EmoteType.ClaimRewardOnce).Contains(System.Enum.Parse<EmoteCategory>(m.Groups[1].Value)), m.Value);

            checkedTypes.Add(EmoteType.ClaimRewardOnce);

            CollectionAssert.AreEquivalent(LiveBranchingTypes.ToList(), checkedTypes.ToList(), "every branching type must have been found and checked in ExecuteEmote");
        }
    }
}
