using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// Guards <see cref="QuestRewardService.Fingerprint"/>. The fingerprint is a hand-kept list of the guide fields the reward derivation reads; a field it
    /// misses means a reload of a changed guide could keep showing the old reward block until the background pass ends. This test lists EVERY public
    /// property of the guide types the derivation reads, each with a reviewed verdict, and fails when a type gains one that is not on the list.
    /// </summary>
    [TestClass]
    public class QuestRewardFingerprintGuardTests
    {
        private const string Fp = "in the fingerprint (directly or through the Anchors/Candidates/ItemsOf/RootsOf it joins)";
        private const string No = "reviewed: not read by the reward derivation";

        // type -> property -> verdict. A verdict is only a note for the next reader; what matters is that the property was looked at.
        private static readonly Dictionary<Type, Dictionary<string, string>> Reviewed = new()
        {
            [typeof(QuestGuide)] = new()
            {
                ["Id"] = Fp,
                ["Complete"] = Fp + ": anchors come from its stamp leaves",
                ["Steps"] = Fp + ": anchors, items and hand-in roots come from them",
                ["Giver"] = Fp + ": its wcid is a candidate (AllWcids)",
                ["Repeat"] = Fp + ": the cooldown stamp is the fallback anchor",
                ["Rewards"] = Fp + ": the curated block",
                ["ReferencedItemWcids"] = Fp + ": ItemsOf and Candidates",
                ["KillSteps"] = Fp + ": kill targets are dropped from Candidates",
                ["Version"] = No,
                ["Title"] = No,
                ["Tier"] = No,
                ["Exclusive"] = No,
                ["KillTask"] = No + " (which list a quest shows on, not rewards)",
                ["Level"] = No,
                ["NeedsGroup"] = No + " (what Random offers, not rewards)",
                ["OfferedByRandom"] = No + " (what Random offers, not rewards)",
                ["Requires"] = No + " (eligibility, not rewards)",
                ["Season"] = No + " (the gate and the window; its windowGenerator is excluded from Candidates via ParticipantWcids)",
                ["RequiresGuides"] = No + " (prerequisite display and walk, not rewards)",
                ["Spoilers"] = No,
                ["WikiUrl"] = No,
                ["Source"] = No,
                ["LandblockSets"] = No,
                ["UntrackOnLeave"] = No,
                ["Realm"] = No,
                ["Next"] = No,
                ["CompletionStamp"] = No,
                ["LatchStamps"] = No,
                ["MarkStamps"] = No,
                ["DetectorStamps"] = No,
                ["EnterSteps"] = No,
                ["HandInSteps"] = No + " (the hand-in leaves are read from the step conditions, which are in the fingerprint)",
                ["TalkSteps"] = No + " (as HandInSteps)",
                ["ReferencedStamps"] = No,
                ["RunOwner"] = No + " (the repeat-run rule: whose run a bound wrapped guide follows)",
                ["RepeatFinishStamp"] = No + " (the repeat-run rule, derived from repeat and complete)",
                ["RepeatSignStamps"] = No + " (the repeat-run rule, derived from the step conditions)",
                ["RunMarkerStamp"] = No + " (a derived registry row name)",
                ["AnyOrder"] = No + " (set only on the synthetic guide of a step's parts, which rewards never see)",
                ["WarmStamps"] = No + " (the world quest rows an evaluation waits for)",
            },
            [typeof(QuestGuideStep)] = new()
            {
                ["Done"] = Fp,
                ["Optional"] = Fp + ": the last REQUIRED step is the anchor",
                ["Npc"] = Fp + ": a candidate wcid (AllWcids)",
                ["Pin"] = Fp + ": a by-wcid pin is a candidate wcid",
                ["Via"] = Fp + ": a by-wcid via is a candidate wcid",
                ["Id"] = No,
                ["Text"] = No,
                ["Bypassable"] = No,
                ["Guided"] = No,
                ["Guide"] = No + " (the wrap link: rewards stay on the wrapper, whose own step Done is in the fingerprint)",
                ["Parts"] = No + " (lines and places for the step's Done, which is in the fingerprint; a part's wcids are in PartWcids only, never a reward candidate)",
                ["EffectivePin"] = No + " (derived from Pin, Npc and Text; the map-coordinate branch names no wcid)",
            },
            [typeof(QuestGuideRewards)] = new()
            {
                ["Mode"] = Fp,
                ["Categories"] = Fp + " (through Mask)",
                ["Lines"] = Fp,
                ["Mask"] = Fp,
            },
            [typeof(QuestGuideGiver)] = new()
            {
                ["Wcid"] = Fp,
                ["Name"] = No,
            },
            [typeof(QuestGuideRepeat)] = new()
            {
                ["CooldownStamp"] = Fp + ": the fallback anchor",
                ["ResetOn"] = No,
                ["Kind"] = No + " (how the quest is filed: once or repeatable)",
                ["UntimedFinish"] = No + " (the repeat-run rule's scope; the reward anchors read the stamps, not this)",
            },
        };

        [TestMethod]
        public void EveryPublicPropertyOfTheGuideTypesTheFingerprintReads_IsOnTheReviewedList()
        {
            var problems = new List<string>();

            foreach (var (type, listed) in Reviewed)
            {
                var actual = type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(p => p.Name).ToHashSet();

                foreach (var added in actual.Except(listed.Keys).OrderBy(n => n))
                    problems.Add($"{type.Name}.{added} is new and not on the reviewed list");

                foreach (var gone in listed.Keys.Except(actual).OrderBy(n => n))
                    problems.Add($"{type.Name}.{gone} is on the reviewed list but no longer exists (remove it)");
            }

            Assert.AreEqual(0, problems.Count,
                "A guide type the reward fingerprint reads changed:\n  " + string.Join("\n  ", problems) +
                "\nDecide whether each new field is reward-relevant (does QuestRewardSummary.Anchors, Candidates, ItemsOf, RootsOf or ForGuide read it, or can it change what they return?)." +
                " If it is, add it to QuestRewardService.Fingerprint, otherwise a reload of a guide that changed only that field keeps the old reward block until the pass ends." +
                " Then add the property to the Reviewed list in QuestRewardFingerprintGuardTests with a note saying which it was.");
        }
    }
}
