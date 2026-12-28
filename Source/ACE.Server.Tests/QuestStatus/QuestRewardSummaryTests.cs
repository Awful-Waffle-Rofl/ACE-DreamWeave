using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.QuestStatus;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestStatus.RewardKit;
using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>The reward summary: a dry run over hand-built emote trees, then the wire lines. Pure; no database, no player.</summary>
    [TestClass]
    public class QuestRewardSummaryTests
    {
        private const uint Npc = 9001;
        private const string Anchor = "DoneStamp";

        private static QuestGuide GuideOf(string anchor = Anchor, uint giver = Npc, uint? stepNpc = null)
            => Guide("Rewarded", new[] { Step("a", Stamp(anchor), npc: (int?)stepNpc) }, complete: Stamp(anchor), giver: new QuestGuideGiver((int)giver, "Giver"));

        private static QuestRewardBlock Derive(FakeRewardWorld world, QuestGuide guide = null) => QuestRewardSummary.Derive(guide ?? GuideOf(), world, null);

        private static FakeRewardWorld WorldWith(params PropertiesEmote[] emotes) => new FakeRewardWorld().Npc(Npc, false, emotes);

        private static IReadOnlyList<string> LinesOf(FakeRewardWorld world, QuestGuide guide = null)
        {
            var block = Derive(world, guide);
            Assert.AreEqual(QuestRewardStatus.Derived, block.Status, string.Join(" | ", block.Lines));
            return block.Lines;
        }

        // ------------------------------------------------------------------ the Gaerlan shape (retail chest 21720, local ace_world)

        private static PropertiesEmote[] Gaerlan() => new[]
        {
            Set(EmoteCategory.Use, null, InqQuest("GaerlanDefeated")),
            Set(EmoteCategory.QuestSuccess, "GaerlanDefeated", Tell("Already done")),
            Set(EmoteCategory.QuestFailure, "GaerlanDefeated", InqQuest("GaerlanKiller")),

            // 2327 and 2328: each stamps the anchor, gives a robe and the sword, then runs the skill chain.
            Set(EmoteCategory.QuestSuccess, "GaerlanKiller", Stmp("GaerlanDefeated"), Give(21374), Give(21434), InqTrained("war_magic_trained", Skill.WarMagic)),
            Set(EmoteCategory.QuestFailure, "GaerlanKiller", InqQuest("GaerlanCrit")),
            Set(EmoteCategory.QuestSuccess, "GaerlanCrit", Stmp("GaerlanDefeated"), Give(21375), Give(21434), InqTrained("war_magic_trained", Skill.WarMagic)),

            // The chain: war magic trained and no staff yet -> one of four staves at 25% each; else on to life magic.
            Set(EmoteCategory.TestSuccess, "war_magic_trained", InqQuest("GaerlanWar1")),
            Set(EmoteCategory.TestFailure, "war_magic_trained", InqTrained("life_magic_trained", Skill.LifeMagic)),
            Set(EmoteCategory.QuestSuccess, "GaerlanWar1", InqTrained("life_magic_trained", Skill.LifeMagic)),
            Set(EmoteCategory.QuestFailure, "GaerlanWar1", 0.25f, Stmp("GaerlanWar1"), Give(21912)),
            Set(EmoteCategory.QuestFailure, "GaerlanWar1", 0.5f, Stmp("GaerlanWar1"), Give(21911)),
            Set(EmoteCategory.QuestFailure, "GaerlanWar1", 0.75f, Stmp("GaerlanWar1"), Give(21910)),
            Set(EmoteCategory.QuestFailure, "GaerlanWar1", 1f, Stmp("GaerlanWar1"), Give(21395)),
            Set(EmoteCategory.TestSuccess, "life_magic_trained", InqQuest("GaerlanLife")),
            Set(EmoteCategory.TestFailure, "life_magic_trained", Tell("No gift for you")),
            Set(EmoteCategory.QuestSuccess, "GaerlanLife", Tell("You have it")),
            Set(EmoteCategory.QuestFailure, "GaerlanLife", Stmp("GaerlanLife"), Give(21500)),
        };

        private static FakeRewardWorld GaerlanWorld() => WorldWith(Gaerlan())
            .Item(21374, "Black Robe").Item(21375, "Red Robe").Item(21434, "Empyrean Sword of Gaerlan")
            .Item(21912, "Frost Stave").Item(21911, "Fire Stave").Item(21910, "Ice Stave").Item(21395, "Lightning Stave").Item(21500, "Life Ring");

        [TestMethod]
        public void Gaerlan_RobesVary_SwordIsAlways_ChainIsOneGroupOfSkills()
        {
            var block = QuestRewardSummary.Derive(GuideOf("GaerlanDefeated"), GaerlanWorld(), null, out var form);

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            Assert.AreEqual(QuestRewardFlags.Varies | QuestRewardFlags.Random, block.Flags);

            CollectionAssert.AreEqual(new[]
            {
                "Empyrean Sword of Gaerlan",
                "One of 3 (by trained skill): first time only: Life Ring, +2 more",
                "One of 2: Black Robe, Red Robe",
            }, block.Lines.ToList(), string.Join(" | ", block.Lines));

            // The members behind the lines: the chain is one group of three, and its war-magic option is the 4-way random ladder.
            Assert.AreEqual(new[] { "Empyrean Sword of Gaerlan" }.Single(), form.Items.Single().Text);

            var chain = form.Groups.Single(g => g.Hint == "by trained skill");
            var staves = chain.Options.Select(o => o.Form).Single(f => f.Groups.Count == 1 && f.Groups[0].Kind == RewardGroupKind.Random).Groups[0];
            CollectionAssert.AreEquivalent(new[] { "Frost Stave", "Fire Stave", "Ice Stave", "Lightning Stave" }, staves.Options.Select(o => o.Form.Items.Single().Text).ToList());
            Assert.IsTrue(staves.Options.All(o => Math.Abs(o.Weight - 0.25) < 1e-9), "25% each");

            var robes = form.Groups.Single(g => g.Hint == null);
            CollectionAssert.AreEquivalent(new[] { "Black Robe", "Red Robe" }, robes.Options.Select(o => o.Form.Items.Single().Text).ToList());
        }

        [TestMethod]
        public void Gaerlan_TheFourStaves_AreOneRandomGroupOfFour_WithTheRightMembers()
        {
            // The same ladder reached directly: exactly the four staves, each a quarter.
            var world = WorldWith(
                Set(EmoteCategory.Use, null, Stmp(Anchor), Act(EmoteType.Goto, "War1")),
                Set(EmoteCategory.GotoSet, "War1", 0.25f, Give(21912)),
                Set(EmoteCategory.GotoSet, "War1", 0.5f, Give(21911)),
                Set(EmoteCategory.GotoSet, "War1", 0.75f, Give(21910)),
                Set(EmoteCategory.GotoSet, "War1", 1f, Give(21395)))
                .Item(21912, "Frost Stave").Item(21911, "Fire Stave").Item(21910, "Ice Stave").Item(21395, "Lightning Stave");

            var block = Derive(world);

            Assert.AreEqual(QuestRewardFlags.Random, block.Flags);
            CollectionAssert.AreEqual(new[] { "One of 4 (random): Frost Stave, Fire Stave, Ice Stave, +1 more" }, block.Lines.ToList());
        }

        [TestMethod]
        public void ARandomLadder_SaysTheOddsWhenTheyAreNotEqual_LikeliestFirst()
        {
            // Probabilities .5 / .75 / 1 are slices of 50%, 25% and 25% of the roll: p_i - p_(i-1), not p_i.
            var world = WorldWith(
                Set(EmoteCategory.Use, null, Stmp(Anchor), Act(EmoteType.Goto, "Roll")),
                Set(EmoteCategory.GotoSet, "Roll", 0.5f, Give(1)),
                Set(EmoteCategory.GotoSet, "Roll", 0.75f, Give(2)),
                Set(EmoteCategory.GotoSet, "Roll", 1f, Give(3)))
                .Item(1, "Alpha").Item(2, "Beta").Item(3, "Gamma");

            CollectionAssert.AreEqual(new[] { "One of 3 (random): Alpha 50%, Beta 25%, Gamma 25%" }, LinesOf(world).ToList());
        }

        [TestMethod]
        public void ALadderListedOutOfOrder_IsWeighedInProbabilityOrder_AndAShadowedSetIsNotAnOption()
        {
            // Listed 1.0, .25: sorted .25 then 1.0 -> 25% / 75%. A second p=1 set can never be rolled (the first at 1.0 takes the rest).
            var world = WorldWith(
                Set(EmoteCategory.Use, null, Stmp(Anchor), Act(EmoteType.Goto, "Roll")),
                Set(EmoteCategory.GotoSet, "Roll", 1f, Give(2)),
                Set(EmoteCategory.GotoSet, "Roll", 0.25f, Give(1)),
                Set(EmoteCategory.GotoSet, "Roll", 1f, Give(3)))
                .Item(1, "Alpha").Item(2, "Beta").Item(3, "Shadowed");

            CollectionAssert.AreEqual(new[] { "One of 2 (random): Beta 75%, Alpha 25%" }, LinesOf(world).ToList());
        }

        [TestMethod]
        public void ALadderThatCanPickNothing_PastTheAnchorWrite_ListsNothingWithItsShare()
        {
            var world = WorldWith(
                Set(EmoteCategory.Use, null, Stmp(Anchor), Act(EmoteType.Goto, "Roll")),
                Set(EmoteCategory.GotoSet, "Roll", 0.3f, Give(1)),
                Set(EmoteCategory.GotoSet, "Roll", 0.6f, Give(2)))
                .Item(1, "Alpha").Item(2, "Beta");

            CollectionAssert.AreEqual(new[] { "One of 3 (random): nothing 40%, Alpha 30%, Beta 30%" }, LinesOf(world).ToList());
        }

        // ------------------------------------------------------------------ varies, labels, ordering

        [TestMethod]
        public void ASkillChain_IsOneVariesGroup_NamedByTheSkill()
        {
            var world = WorldWith(
                Set(EmoteCategory.Use, null, Stmp(Anchor), InqTrained("s1", Skill.WarMagic)),
                Set(EmoteCategory.TestSuccess, "s1", Give(1)),
                Set(EmoteCategory.TestFailure, "s1", InqTrained("s2", Skill.LifeMagic)),
                Set(EmoteCategory.TestSuccess, "s2", Give(2)),
                Set(EmoteCategory.TestFailure, "s2", InqTrained("s3", Skill.ItemEnchantment)),
                Set(EmoteCategory.TestSuccess, "s3", Give(3)))
                .Item(1, "Ring A").Item(2, "Ring B").Item(3, "Ring C");

            var block = Derive(world);

            Assert.AreEqual(QuestRewardFlags.Varies, block.Flags);
            // The player with none of the three skills gets nothing (s3 has no failure set): an alternative, not a dropped branch.
            CollectionAssert.AreEqual(new[] { "One of 4 (by trained skill): Ring A, Ring B, Ring C, nothing" }, block.Lines.ToList());
        }

        [TestMethod]
        public void FirstTimeAndRepeat_AreLabelled_WhenTheFailureBranchStampsTheQuestItTested()
        {
            // Sergeant Brigitta 35603: the repeat flag fails the first time (30,000,000 XP) and holds afterwards (20% of a level, max 13,765,337).
            var world = WorldWith(
                Set(EmoteCategory.Use, null, InqQuest("Repeat")),
                Set(EmoteCategory.QuestSuccess, "Repeat", Act(EmoteType.AwardLevelProportionalXP, percent: 0.2, max64: 13765337), Stmp(Anchor)),
                Set(EmoteCategory.QuestFailure, "Repeat", Xp(30000000), Stmp("Repeat"), Stmp(Anchor)));

            var block = Derive(world);

            Assert.AreEqual(QuestRewardFlags.Varies, block.Flags);
            CollectionAssert.AreEqual(new[] { "First time: 30,000,000 XP", "Repeat: 20% of a level's XP (max 13.8M)" }, block.Lines.ToList());
        }

        [TestMethod]
        public void ABranchThatCompletesNothing_IsDropped_NotListedAsAnAlternative()
        {
            // "Already did it" and "come back later" never write the anchor, so they are not rewards of finishing.
            var world = WorldWith(
                Set(EmoteCategory.Use, null, InqQuest("Done")),
                Set(EmoteCategory.QuestSuccess, "Done", Tell("You already did this")),
                Set(EmoteCategory.QuestFailure, "Done", Stmp(Anchor), Xp(5000)));

            CollectionAssert.AreEqual(new[] { "5,000 XP" }, LinesOf(world).ToList());
        }

        [TestMethod]
        public void AlwaysPresentAwardsComeFirst_ThenTheChoiceGroups()
        {
            var world = WorldWith(
                Set(EmoteCategory.Use, null, Stmp(Anchor), Xp(1000), Give(1), InqQuest("Pick")),
                Set(EmoteCategory.QuestSuccess, "Pick", Give(2)),
                Set(EmoteCategory.QuestFailure, "Pick", Give(3)))
                .Item(1, "Token").Item(2, "Black Robe").Item(3, "Red Robe");

            CollectionAssert.AreEqual(new[] { "1,000 XP, Token", "One of 2: Black Robe, Red Robe" }, LinesOf(world).ToList());
        }

        [TestMethod]
        public void AnAwardEveryBranchGives_IsHoistedOutOfTheChoice()
        {
            var world = WorldWith(
                Set(EmoteCategory.Use, null, Stmp(Anchor), InqQuest("Pick")),
                Set(EmoteCategory.QuestSuccess, "Pick", Give(9), Give(2)),
                Set(EmoteCategory.QuestFailure, "Pick", Give(9), Give(3)))
                .Item(9, "Sword").Item(2, "Black Robe").Item(3, "Red Robe");

            CollectionAssert.AreEqual(new[] { "Sword", "One of 2: Black Robe, Red Robe" }, LinesOf(world).ToList());
        }

        [TestMethod]
        public void TheItemHandedIn_IsARefund_NotAReward()
        {
            var world = new FakeRewardWorld().Npc(Npc, true,
                Set(EmoteCategory.Give, null, 1f, Stmp(Anchor), Xp(100), Give(777), Give(888)));
            world.Npcs[Npc].Emotes.First().WeenieClassId = 777;
            world.Item(777, "Handed In Thing").Item(888, "Real Reward");

            CollectionAssert.AreEqual(new[] { "100 XP, Real Reward" }, LinesOf(world).ToList());
        }

        [TestMethod]
        public void AGiveEntry_IsIgnored_WhenTheNpcDoesNotAcceptGifts()
        {
            var world = new FakeRewardWorld().Npc(Npc, false, Set(EmoteCategory.Give, null, 1f, Stmp(Anchor), Xp(100)));
            world.Npcs[Npc].Emotes.First().WeenieClassId = 777;

            Assert.AreEqual(QuestRewardStatus.Unknown, Derive(world).Status);
        }

        [TestMethod]
        public void UpdateQuest_StampsTheAnchorOnlyInItsSuccessBranch()
        {
            // The failure branch is the cooldown text: nothing is stamped there, so it is not an alternative way to finish.
            var world = WorldWith(
                Set(EmoteCategory.Use, null, Act(EmoteType.UpdateQuest, Anchor)),
                Set(EmoteCategory.QuestSuccess, Anchor, Xp(2500)),
                Set(EmoteCategory.QuestFailure, Anchor, Tell("Come back later")));

            var block = Derive(world);

            Assert.AreEqual((QuestRewardFlags)0, block.Flags);
            CollectionAssert.AreEqual(new[] { "2,500 XP" }, block.Lines.ToList());
        }

        // ------------------------------------------------------------------ award wording

        [TestMethod]
        public void AwardWording_XpLevelXpLootAndTitles()
        {
            var world = WorldWith(Set(EmoteCategory.Use, null, Stmp(Anchor),
                    Act(EmoteType.AwardLevelProportionalXP, percent: 0.2, max64: 13765337),
                    Act(EmoteType.CreateTreasure),
                    Give(5),
                    Act(EmoteType.AwardLuminance, amount64: 250000)))
                .Item(5, "Loot Chest Generator", lootGenerator: true);

            var block = Derive(world);

            Assert.AreEqual(QuestRewardFlags.Random, block.Flags, "random loot is a random reward");
            CollectionAssert.AreEqual(new[] { "20% of a level's XP (max 13.8M), 2x random loot", "250,000 luminance" }, block.Lines.ToList());
        }

        [TestMethod]
        public void AnItemWeCannotName_IsPartial_NotGuessed()
        {
            var world = WorldWith(Set(EmoteCategory.Use, null, Stmp(Anchor), Xp(10), Give(404)));

            var block = Derive(world);

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            Assert.IsTrue(block.Flags.HasFlag(QuestRewardFlags.Partial));
        }

        // ------------------------------------------------------------------ Unknown, never "no reward"

        [TestMethod]
        public void NoAnchor_ManualGuide_IsUnknown_WithNoLines()
        {
            var guide = Guide("Manual", new[] { Step("a", new ManualCondition()) }, complete: new ManualCondition(), giver: new QuestGuideGiver((int)Npc, "Giver"), cooldownStamp: null);
            var world = WorldWith(Set(EmoteCategory.Use, null, Stmp(Anchor), Xp(10)));

            var block = Derive(world, guide);

            Assert.AreEqual(QuestRewardStatus.Unknown, block.Status);
            Assert.AreEqual(0, block.Lines.Count);
            Assert.AreEqual((QuestRewardFlags)0, block.Flags);
        }

        [TestMethod]
        public void NoCandidateWritesTheAnchor_IsUnknown()
        {
            var world = WorldWith(Set(EmoteCategory.Use, null, Stmp("SomethingElse"), Xp(10)));

            Assert.AreEqual(QuestRewardStatus.Unknown, Derive(world).Status);
            Assert.AreEqual(QuestRewardStatus.Unknown, Derive(new FakeRewardWorld()).Status, "no weenie at all");
        }

        [TestMethod]
        public void ZeroAwardsOnEveryPath_IsUnknown_NotNoReward()
        {
            var world = WorldWith(Set(EmoteCategory.Use, null, Stmp(Anchor), Tell("Well done")));

            var block = Derive(world);

            Assert.AreEqual(QuestRewardStatus.Unknown, block.Status);
            Assert.AreEqual(0, block.Lines.Count);
        }

        [TestMethod]
        public void ADeathOnlyStamp_IsNotACompletion()
        {
            // The walk starts from Use / Give / Refuse; a Death set's stamp is not a way the player finishes the quest here.
            var world = WorldWith(Set(EmoteCategory.Death, null, Stmp(Anchor), Xp(10)));

            Assert.AreEqual(QuestRewardStatus.Unknown, Derive(world).Status);
        }

        // ------------------------------------------------------------------ anchors and the reverse index

        [TestMethod]
        public void Anchors_AreTheCompleteStampLeaves_ElseTheLastRequiredStep_ElseTheCooldownStamp()
        {
            var any = Guide("A", new[] { Step("a", Stamp("X")) }, complete: Any(Stamp("P"), Stamp("Q")));
            CollectionAssert.AreEquivalent(new[] { "P", "Q" }, QuestRewardSummary.Anchors(any).ToList());

            var allSteps = Guide("B", new[] { Step("a", Stamp("First")), Step("b", Stamp("Last")), Step("c", Stamp("Extra"), optional: true) }, complete: new AllStepsCondition());
            CollectionAssert.AreEquivalent(new[] { "Last" }, QuestRewardSummary.Anchors(allSteps).ToList());

            var cooldown = Guide("C", new[] { Step("a", Stamp("X")) }, complete: new ManualCondition(), cooldownStamp: "Wait");
            CollectionAssert.AreEquivalent(new[] { "Wait" }, QuestRewardSummary.Anchors(cooldown).ToList());

            var none = Guide("D", new[] { Step("a", Stamp("X")) }, complete: new ManualCondition());
            Assert.AreEqual(0, QuestRewardSummary.Anchors(none).Count);
        }

        [TestMethod]
        public void TheReverseIndex_IsUsedOnlyWhenNoCandidateWritesTheAnchor_AndOnlyForThreeWcidsOrFewer()
        {
            var writer = Set(EmoteCategory.Use, null, Stmp(Anchor), Xp(77));

            var world = new FakeRewardWorld();
            world.Npc(50, false, writer).Npc(51, false, Set(EmoteCategory.Use, null, Tell("hi")));
            world.Reverse[Anchor] = new uint[] { 50, 51 };

            var block = QuestRewardSummary.Derive(GuideOf(giver: 1), world, () => world.Reverse);
            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            CollectionAssert.AreEqual(new[] { "77 XP" }, block.Lines.ToList());

            // A candidate that writes the anchor makes the index unnecessary: it is never even built.
            var direct = WorldWith(writer);
            var calls = 0;
            Assert.AreEqual(QuestRewardStatus.Derived, QuestRewardSummary.Derive(GuideOf(), direct, () => { calls++; return null; }).Status);
            Assert.AreEqual(0, calls);

            // More than three writers is a shared stamp, not this quest's payer.
            var shared = new FakeRewardWorld();
            for (uint w = 50; w < 54; w++)
                shared.Npc(w, false, writer);
            shared.Reverse[Anchor] = new uint[] { 50, 51, 52, 53 };
            Assert.AreEqual(QuestRewardStatus.Unknown, QuestRewardSummary.Derive(GuideOf(giver: 1), shared, () => shared.Reverse).Status);
        }

        // ------------------------------------------------------------------ line budget

        [TestMethod]
        public void ManyAlwaysAwards_FitFourLines_AndTheRestIsPlusNMore()
        {
            var world = new FakeRewardWorld();
            var actions = new List<ACE.Entity.Models.PropertiesEmoteAction> { Stmp(Anchor) };

            for (uint i = 1; i <= 24; i++)
            {
                world.Item(i, $"Reward Item Number {i:00}");
                actions.Add(Give(i));
            }

            world.Npc(Npc, false, Set(EmoteCategory.Use, null, actions.ToArray()));

            var lines = LinesOf(world);

            Assert.AreEqual(4, lines.Count);
            Assert.IsTrue(lines.All(l => Encoding.UTF8.GetByteCount(l) <= 64), string.Join(" | ", lines));
            StringAssert.Matches(lines[3], new System.Text.RegularExpressions.Regex(@", \+\d+ more$"));
            Assert.AreEqual("Reward Item Number 01, Reward Item Number 02", lines[0]);
            Assert.AreEqual("Reward Item Number 07, Reward Item Number 08, +16 more", lines[3]);
        }

        [TestMethod]
        public void MoreGroupsThanLines_EndWithPlusNMore()
        {
            var actions = new List<ACE.Entity.Models.PropertiesEmoteAction> { Stmp(Anchor) };
            var emotes = new List<ACE.Entity.Models.PropertiesEmote>();
            var world = new FakeRewardWorld();

            for (var g = 0; g < 6; g++)
            {
                actions.Add(InqQuest("pick" + g));
                emotes.Add(Set(EmoteCategory.QuestSuccess, "pick" + g, Give((uint)(100 + g * 2))));
                emotes.Add(Set(EmoteCategory.QuestFailure, "pick" + g, Give((uint)(101 + g * 2))));
                world.Item((uint)(100 + g * 2), "Left " + g).Item((uint)(101 + g * 2), "Right " + g);
            }

            emotes.Insert(0, Set(EmoteCategory.Use, null, actions.ToArray()));
            world.Npc(Npc, false, emotes.ToArray());

            var lines = LinesOf(world);

            Assert.AreEqual(4, lines.Count);
            Assert.AreEqual("One of 2: Left 0, Right 0", lines[0]);
            Assert.AreEqual("+3 more", lines[3]);
        }

        [TestMethod]
        public void ALineIsCutOnACharacterBoundary_NeverInsideAMultiByteCharacter()
        {
            foreach (var (ch, bytesPer) in new[] { ('\u00e9', 2), ('\u4e2d', 3) })
            {
                var name = new string(ch, 40);
                var world = WorldWith(Set(EmoteCategory.Use, null, Stmp(Anchor), Give(1))).Item(1, name);

                var line = LinesOf(world).Single();
                var bytes = Encoding.UTF8.GetByteCount(line);

                Assert.IsTrue(bytes <= 64, $"{bytes} bytes");
                Assert.AreEqual(64 / bytesPer, line.Length, "as many whole characters as fit");
                Assert.IsTrue(line.All(c => c == ch), "no replacement character, no half character");
            }
        }

        // ------------------------------------------------------------------ caps

        [TestMethod]
        public void TheVisitCap_MakesTheResultPartial_ButKeepsWhatWasFound()
        {
            // 100 branches of 50 distinct sets each: far over the 4,096 set visits the walk may make. The payer is in the first branch.
            var emotes = new List<ACE.Entity.Models.PropertiesEmote>();
            var useActions = new List<ACE.Entity.Models.PropertiesEmoteAction>();

            for (var i = 0; i < 100; i++)
            {
                useActions.Add(InqQuest("q" + i));
                var inner = new List<ACE.Entity.Models.PropertiesEmoteAction>();

                for (var j = 0; j < 50; j++)
                {
                    inner.Add(InqQuest($"r{i}_{j}"));
                    emotes.Add(i == 0 && j == 0
                        ? Set(EmoteCategory.QuestSuccess, "r0_0", Stmp(Anchor), Xp(42))
                        : Set(EmoteCategory.QuestSuccess, $"r{i}_{j}", Tell("nothing here")));
                }

                emotes.Add(Set(EmoteCategory.QuestSuccess, "q" + i, inner.ToArray()));
            }

            emotes.Insert(0, Set(EmoteCategory.Use, null, useActions.ToArray()));

            var block = Derive(WorldWith(emotes.ToArray()));

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            Assert.IsTrue(block.Flags.HasFlag(QuestRewardFlags.Partial), "visit cap -> Partial");
            CollectionAssert.AreEqual(new[] { "42 XP" }, block.Lines.ToList());
        }

        [TestMethod]
        public void ADeeplyNestedChain_PastTheDepthCap_IsPartial()
        {
            var emotes = new List<ACE.Entity.Models.PropertiesEmote> { Set(EmoteCategory.Use, null, Act(EmoteType.Goto, "g0")) };
            emotes.Add(Set(EmoteCategory.GotoSet, "g0", Stmp(Anchor), Xp(7), Act(EmoteType.Goto, "g1")));

            for (var i = 1; i < 200; i++)
                emotes.Add(Set(EmoteCategory.GotoSet, "g" + i, Act(EmoteType.Goto, "g" + (i + 1))));

            var block = Derive(WorldWith(emotes.ToArray()));

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            Assert.IsTrue(block.Flags.HasFlag(QuestRewardFlags.Partial));
        }

        [TestMethod]
        public void ACycle_Terminates_AndIsNotPartial()
        {
            var world = WorldWith(
                Set(EmoteCategory.Use, null, Stmp(Anchor), Xp(9), Act(EmoteType.Goto, "loop")),
                Set(EmoteCategory.GotoSet, "loop", Act(EmoteType.Goto, "loop")));

            var block = Derive(world);

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            CollectionAssert.AreEqual(new[] { "9 XP" }, block.Lines.ToList());
        }

        // ------------------------------------------------------------------ hand-in / talk guides with no stamp leaf

        private const uint HandedItem = 7001;

        private static QuestGuide HandInGuide(QuestCondition last, bool optionalAfter = false)
        {
            var steps = new List<QuestGuideStep> { Step("kill", Item((int)HandedItem)), Step("return", last, npc: (int)Npc) };

            if (optionalAfter)
                steps.Add(Step("extra", TalkDet(1), optional: true));

            return Guide("TurnIn", steps, complete: AllSteps(), giver: new QuestGuideGiver((int)Npc, "Giver"));
        }

        private static PropertiesEmote[] TurnIn() => new[]
        {
            ForItem(EmoteCategory.Give, HandedItem, Act(EmoteType.TakeItems, wcid: HandedItem, stack: 1), Act(EmoteType.Tell, "Well done"), Xp(5_000_000), Give(7100)),
        };

        [TestMethod]
        public void HandIn_WithNoStampLeaf_DerivesFromTheNpcGiveSet()
        {
            var world = WorldWith(TurnIn()).Item(7100, "Prize Gem");

            var block = Derive(world, HandInGuide(HandInDet(new[] { (int)HandedItem }, new[] { (int)Npc })));

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            CollectionAssert.AreEqual(new[] { "5,000,000 XP, Prize Gem" }, block.Lines.ToList());
        }

        [TestMethod]
        public void HandIn_GivingTheHandedItemBack_IsARefundNotAReward()
        {
            var world = WorldWith(new[]
            {
                ForItem(EmoteCategory.Give, HandedItem, Act(EmoteType.TakeItems, wcid: HandedItem, stack: 1), Xp(300), Give(HandedItem)),
            }).Item(HandedItem, "Handed Thing");

            var block = Derive(world, HandInGuide(HandInDet(new[] { (int)HandedItem }, new[] { (int)Npc })));

            CollectionAssert.AreEqual(new[] { "300 XP" }, block.Lines.ToList());
        }

        [TestMethod]
        public void HandIn_GivingTheHandedItemBackWithoutATakeItems_IsStillARefund()
        {
            var world = WorldWith(new[] { ForItem(EmoteCategory.Give, HandedItem, Xp(300), Give(HandedItem)) }).Item(HandedItem, "Handed Thing");

            var block = Derive(world, HandInGuide(HandInDet(new[] { (int)HandedItem }, new[] { (int)Npc })));

            CollectionAssert.AreEqual(new[] { "300 XP" }, block.Lines.ToList());
        }

        [TestMethod]
        public void HandIn_ARefuseSetKeyedOnTheItemIsAlsoARoot()
        {
            var world = WorldWith(ForItem(EmoteCategory.Refuse, HandedItem, Xp(42))).Item(7100, "Prize Gem");

            var block = Derive(world, HandInGuide(HandInDet(new[] { (int)HandedItem }, new[] { (int)Npc })));

            CollectionAssert.AreEqual(new[] { "42 XP" }, block.Lines.ToList());
        }

        [TestMethod]
        public void HandIn_ASetThatPaysNothingIsUnknown()
        {
            var world = WorldWith(ForItem(EmoteCategory.Give, HandedItem, Act(EmoteType.Tell, "Thanks"), Stmp("SomethingElse")));

            var block = Derive(world, HandInGuide(HandInDet(new[] { (int)HandedItem }, new[] { (int)Npc })));

            Assert.AreEqual(QuestRewardStatus.Unknown, block.Status);
        }

        [TestMethod]
        public void HandIn_ARandomLadderIsAChoiceGroup()
        {
            var world = WorldWith(
                ForItem(EmoteCategory.Give, HandedItem, Act(EmoteType.TakeItems, wcid: HandedItem, stack: 1), Xp(1)),
                ForItem(EmoteCategory.Give, HandedItem, Act(EmoteType.TakeItems, wcid: HandedItem, stack: 1), Give(7100)))
                .Item(7100, "Prize Gem");
            world.Npcs[Npc].Emotes.First().Probability = 0.5f;
            world.Npcs[Npc].Emotes.Last().Probability = 1f;

            var block = Derive(world, HandInGuide(HandInDet(new[] { (int)HandedItem }, new[] { (int)Npc })));

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            Assert.IsTrue(block.Flags.HasFlag(QuestRewardFlags.Random) || block.Flags.HasFlag(QuestRewardFlags.Varies), block.Flags.ToString());
        }

        [TestMethod]
        public void HandIn_NoNpcOrNoItem_IsUnknownAndNeverTouchesTheWorld()
        {
            var world = WorldWith(TurnIn()).Item(7100, "Prize Gem");

            Assert.AreEqual(QuestRewardStatus.Unknown, Derive(world, HandInGuide(HandInDet(new[] { (int)HandedItem }, Array.Empty<int>()))).Status);
            Assert.AreEqual(QuestRewardStatus.Unknown, Derive(world, HandInGuide(HandInDet(Array.Empty<int>(), new[] { (int)Npc }))).Status);
            Assert.AreEqual(0, world.NpcCalls);
        }

        [TestMethod]
        public void HandIn_AnOptionalStepAfterItDoesNotMoveTheRoot()
        {
            var world = WorldWith(TurnIn()).Item(7100, "Prize Gem");

            var block = Derive(world, HandInGuide(HandInDet(new[] { (int)HandedItem }, new[] { (int)Npc }), optionalAfter: true));

            CollectionAssert.AreEqual(new[] { "5,000,000 XP, Prize Gem" }, block.Lines.ToList());
        }

        [TestMethod]
        public void TalkStep_WalksTheNpcUseSets()
        {
            var world = WorldWith(Set(EmoteCategory.Use, null, Tell("Hello"), Xp(77))).Item(7100, "Prize Gem");
            var guide = Guide("TalkTo", new[] { Step("t", TalkDet((int)Npc), npc: (int)Npc) }, complete: AllSteps(), giver: new QuestGuideGiver((int)Npc, "Giver"));

            var block = Derive(world, guide);

            CollectionAssert.AreEqual(new[] { "77 XP" }, block.Lines.ToList());
        }

        [TestMethod]
        public void AGuideWithAStampLeafStillAnchorsOnTheStamp()
        {
            var world = WorldWith(
                Set(EmoteCategory.Use, null, Stmp(Anchor), Xp(9)),
                ForItem(EmoteCategory.Give, HandedItem, Xp(1000)));

            CollectionAssert.AreEqual(new[] { "9 XP" }, LinesOf(world).ToList());
        }

        // ------------------------------------------------------------------ review fixes (PR #2558): real emote shapes from local ace_world

        private static QuestGuide HandInGuideFor(int[] items, params int[] npcs)
            => Guide("TurnIn", new[] { Step("kill", Item(items[0])), Step("return", HandInDet(items, npcs), npc: npcs[0]) }, complete: AllSteps(), giver: new QuestGuideGiver(npcs[0], "Giver"));

        private static PropertiesEmoteAction Goto(string set) => Act(EmoteType.Goto, set);

        private static string Joined(IEnumerable<string> lines) => string.Join(" | ", lines);

        [TestMethod]
        public void CavePenguinEggs_AnOptionWithXp_KeepsItsXp_AndTheNestedRandomShowsItsOdds()
        {
            // Npc 28836: the great egg (28839) gives the cake and 3,000,000 XP (emote 50375); the common egg (28840) goes to a 20/40/40 roll (50377-50379).
            var world = WorldWith(
                ForItem(EmoteCategory.Give, 7001, Act(EmoteType.TakeItems, wcid: 7001, stack: 1), Give(7200), Act(EmoteType.AwardNoShareXP, amount64: 3000000)),
                ForItem(EmoteCategory.Give, 7002, Act(EmoteType.TakeItems, wcid: 7002, stack: 1), Goto("Reward")),
                Set(EmoteCategory.GotoSet, "Reward", 0.2f, Give(7301)),
                Set(EmoteCategory.GotoSet, "Reward", 0.6f, Give(7302)),
                Set(EmoteCategory.GotoSet, "Reward", 1f, Give(7303)))
                .Item(7200, "Cave Penguin Cake").Item(7301, "Essence of Cave Penguin").Item(7302, "Trade Note (75,000)").Item(7303, "Trade Note (5,000)");

            var block = Derive(world, HandInGuideFor(new[] { 7001, 7002 }, (int)Npc));

            CollectionAssert.AreEqual(new[]
            {
                "Either: Cave Penguin Cake, 3,000,000 XP",
                "Or: random: Trade Note (75,000) 40%/Trade Note (5,000) 40%/+1",
            }, block.Lines.ToList(), Joined(block.Lines));
        }

        [TestMethod]
        public void FortTethana_TwoNpcsWithDifferentXp_BothFiguresAreShown()
        {
            // Npc 28700 gives 7,500,000 XP and Renlen's Grace; npc 31284 gives 5,300,000 XP and the Blade on the first hand-in (emotes 50108, 51643).
            var world = new FakeRewardWorld()
                .Npc(9001, false, ForItem(EmoteCategory.Give, 70005, Act(EmoteType.TakeItems, wcid: 70005, stack: 1), Xp(7500000), Give(7400)))
                .Npc(9003, false,
                    ForItem(EmoteCategory.Give, 70005, Act(EmoteType.TakeItems, wcid: 70005, stack: 1), InqQuest("TugOfWar")),
                    Set(EmoteCategory.QuestSuccess, "TugOfWar", Tell("Come back later"), Give(70005)),
                    Set(EmoteCategory.QuestFailure, "TugOfWar", Act(EmoteType.AwardNoShareXP, amount64: 5300000), Give(7401), Stmp("TugOfWar")))
                .Item(7400, "Renlen's Grace").Item(7401, "Blade of the Realm");

            var block = QuestRewardSummary.Derive(HandInGuideFor(new[] { 70005 }, 9001, 9003), world, null);

            CollectionAssert.AreEqual(new[]
            {
                "Either: 7,500,000 XP, Renlen's Grace",
                "Or: 5,300,000 XP, Blade of the Realm",
            }, block.Lines.ToList(), Joined(block.Lines));
        }

        /// <summary>Npc 32217 (Qath al-Haddash): one Give set per notes item, each stamping the one anchor (emotes 52249-52252).</summary>
        private static FakeRewardWorld MukkirWorld() => new FakeRewardWorld().Npc(Npc, true,
            ForItemAt(1f, 70271, Stmp(Anchor), Act(EmoteType.AwardLevelProportionalXP, percent: 1.33, max64: 13000000), Give(32260), Give(70274)),
            ForItemAt(1f, 70259, Stmp(Anchor), Act(EmoteType.AwardLevelProportionalXP, percent: 1.15, min64: 14000000, max64: 30000000), Give(32261), Give(20630, 2), Give(70272)),
            ForItemAt(1f, 70273, Stmp(Anchor), Act(EmoteType.AwardLevelProportionalXP, percent: 1.0, min64: 31000000, max64: 68000000), Give(32262), Give(32226)),
            ForItemAt(1f, 70270, Stmp(Anchor), Act(EmoteType.AwardLevelProportionalXP, percent: 0.85, min64: 69000000, max64: 99000000), Give(32263), Give(20630, 4), Give(32229)))
            .Item(32260, "Plain Mukkir Orb").Item(70274, "Master Alizari's Notes").Item(32261, "Solid Mukkir Orb").Item(20630, "Trade Note (250,000)")
            .Item(70272, "Mistress Halmera's Notes").Item(32262, "Detailed Mukkir Orb").Item(32226, "Master Gabille's Notes").Item(32263, "Intricate Mukkir Orb").Item(32229, "Master Vaserio's Notes");

        private static QuestGuide MukkirGuide(QuestCondition items)
            => Guide("Faces", new[] { Step("talk", Stamp("Notes"), npc: (int)Npc), Step("kill", items), Step("return", Stamp(Anchor), npc: (int)Npc) }, complete: Stamp(Anchor), giver: new QuestGuideGiver((int)Npc, "Qath"));

        [TestMethod]
        public void FacesOfTheMukkirLow_OnlyTheGuidesOwnItemIsPaid_NotTheOtherBrackets()
        {
            var block = Derive(MukkirWorld(), MukkirGuide(Item(70271)));

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            Assert.AreEqual((QuestRewardFlags)0, block.Flags);
            CollectionAssert.AreEqual(new[] { "133% of a level's XP (max 13M), Plain Mukkir Orb", "Master Alizari's Notes" }, block.Lines.ToList(), Joined(block.Lines));
        }

        [TestMethod]
        public void FacesOfTheMukkirMidHigh_TwoItemsOfTheGuide_TwoOptions_NeitherOfTheOtherTwo()
        {
            var block = Derive(MukkirWorld(), MukkirGuide(new AnyOfCondition(new QuestCondition[] { Item(70259), Item(70273) })));

            CollectionAssert.AreEqual(new[]
            {
                "Either: 115% of a level's XP (min 14M, max 30M), +3 more",
                "Or: 100% of a level's XP (min 31M, max 68M), +2 more",
            }, block.Lines.ToList(), Joined(block.Lines));
        }

        [TestMethod]
        public void AGuideThatNamesNoItemTheNpcTakes_AndTheItemsPayDifferently_IsUnknown()
        {
            var block = Derive(MukkirWorld(), MukkirGuide(Item(1)));

            Assert.AreEqual(QuestRewardStatus.Unknown, block.Status, Joined(block.Lines));
        }

        [TestMethod]
        public void AGuideThatNamesNoItem_AndTheItemsPaySame_StaysDerived()
        {
            var world = new FakeRewardWorld().Npc(Npc, true,
                ForItemAt(1f, 70271, Stmp(Anchor), Xp(5), Give(32260)),
                ForItemAt(1f, 70259, Stmp(Anchor), Xp(5), Give(32260))).Item(32260, "Plain Mukkir Orb");

            CollectionAssert.AreEqual(new[] { "5 XP, Plain Mukkir Orb" }, Derive(world, MukkirGuide(Item(1))).Lines.ToList());
        }

        [TestMethod]
        public void ANamedItemThatOnlyStartsTheQuest_DoesNotHideTheItemThatPays()
        {
            // King Toad Idol: the guide names scrolls and a start hand-in; the NPC's reward is keyed on the idol, which the guide does not name.
            var world = new FakeRewardWorld().Npc(Npc, true,
                ForItemAt(1f, 70271, Tell("Thanks, now go")),
                ForItemAt(1f, 70259, Stmp(Anchor), Xp(7)));

            CollectionAssert.AreEqual(new[] { "7 XP" }, Derive(world, MukkirGuide(Item(70271))).Lines.ToList());
        }

        [TestMethod]
        public void CycleBelowAnInquiry_IsPartial_AndNeverReadAsOnce()
        {
            var world = WorldWith(
                Set(EmoteCategory.Use, null, Stmp(Anchor), Goto("A")),
                Set(EmoteCategory.GotoSet, "A", InqQuest("Q")),
                Set(EmoteCategory.QuestSuccess, "Q", Goto("A")),
                Set(EmoteCategory.QuestFailure, "Q", Stmp("Q"), Xp(5)));

            var block = Derive(world);

            Assert.IsTrue(block.Flags.HasFlag(QuestRewardFlags.Partial), block.Flags.ToString());
            Assert.IsFalse(block.Lines.Any(l => l.StartsWith("Once", StringComparison.Ordinal)), Joined(block.Lines));
        }

        [TestMethod]
        public void BitsSetThatDoNotCoverTheBitsTested_IsNotOnce()
        {
            // The inquiry tests bit 4096; the failure set sets bit 1 of the same quest: a player can pass it twice, so it is not first-time-only.
            var world = WorldWith(
                Set(EmoteCategory.Use, null, Stmp(Anchor), Act(EmoteType.InqQuestBitsOn, "Contracts", amount: 4096)),
                Set(EmoteCategory.QuestFailure, "Contracts", Act(EmoteType.SetQuestBitsOn, "Contracts", amount: 1), Xp(3)));

            Assert.IsFalse(Derive(world).Lines.Any(l => l.StartsWith("Once", StringComparison.Ordinal)));
        }

        [TestMethod]
        public void AnOptionLongerThanTheLine_StillNamesItsXp_AndSaysHowManyAwardsWereLeftOut()
        {
            var world = WorldWith(
                Set(EmoteCategory.Use, null, 0.5f, Stmp(Anchor), Xp(4000000), Give(7501), Give(7502), Give(7503)),
                Set(EmoteCategory.Use, null, 1f, Stmp(Anchor), Xp(9000000), Give(7504)))
                .Item(7501, "Solid Mukkir Orb").Item(7502, "Intricate Mukkir Orb").Item(7503, "Plain Mukkir Orb").Item(7504, "Detailed Mukkir Orb");

            var lines = LinesOf(world).ToList();

            Assert.IsTrue(lines.Any(l => l.Contains("4,000,000 XP")), Joined(lines));
            Assert.IsTrue(lines.Any(l => l.Contains("9,000,000 XP")), Joined(lines));
            Assert.IsTrue(lines.Any(l => l.Contains("more")), "the dropped awards are counted: " + Joined(lines));
            Assert.IsTrue(lines.All(l => Encoding.UTF8.GetByteCount(l) <= QuestRewardBlock.MaxLineBytes), Joined(lines));
        }

        private static PropertiesEmote[] CrystallineLadder() => new[]
        {
            // Npc 40097 (emotes 57661-57683): each tier is an InqQuest on its own marker; the failure side asks for the counter and, when it
            // is enough, pays the tier once, stamps the marker and goes on to the next tier. The last tier writes the anchor.
            Set(EmoteCategory.Use, null, Goto("Found_5")),
            Set(EmoteCategory.GotoSet, "Found_5", InqQuest("M5x")),
            Set(EmoteCategory.QuestSuccess, "M5x", Goto("Found_10")),
            Set(EmoteCategory.QuestFailure, "M5x", InqQuest("Counter@5x")),
            Set(EmoteCategory.QuestSuccess, "Counter@5x", Stmp("M5x"), Xp(14000000), Goto("Found_10")),
            Set(EmoteCategory.QuestFailure, "Counter@5x", Tell("Not enough")),
            Set(EmoteCategory.GotoSet, "Found_10", InqQuest("M10x")),
            Set(EmoteCategory.QuestSuccess, "M10x", Goto("Found_15")),
            Set(EmoteCategory.QuestFailure, "M10x", InqQuest("Counter@10x")),
            Set(EmoteCategory.QuestSuccess, "Counter@10x", Stmp("M10x"), Xp(33000000), Goto("Found_15")),
            Set(EmoteCategory.QuestFailure, "Counter@10x", Tell("Not enough")),
            Set(EmoteCategory.GotoSet, "Found_15", InqQuest("M15x")),
            Set(EmoteCategory.QuestSuccess, "M15x", Tell("You have found all")),
            Set(EmoteCategory.QuestFailure, "M15x", InqQuest("Counter@15x")),
            Set(EmoteCategory.QuestSuccess, "Counter@15x", Stmp("M15x"), Xp(200000000), Give(7600)),
            Set(EmoteCategory.QuestFailure, "Counter@15x", Tell("Not enough")),
        };

        [TestMethod]
        public void CrystallineMarkers_TierPayoutsPaidOnce_AreNeverFirstTimeLines()
        {
            var world = WorldWith(CrystallineLadder()).Item(7600, "Mana Forge Key");

            var block = Derive(world, GuideOf("M15x"));

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status, Joined(block.Lines));
            CollectionAssert.AreEqual(new[]
            {
                "On completion: 200,000,000 XP, Mana Forge Key",
                "Each paid once: 33,000,000 XP, 14,000,000 XP",
            }, block.Lines.ToList(), Joined(block.Lines));
            Assert.IsFalse(block.Lines.Any(l => l.StartsWith("First time", StringComparison.Ordinal)));
        }

        [TestMethod]
        public void TierPayoutsThatDoNotFitInFull_AreShortened_NotCut()
        {
            var tiers = new List<PropertiesEmote> { Set(EmoteCategory.Use, null, Goto("Found_1")) };

            for (var i = 1; i <= 5; i++)
            {
                var next = i == 5 ? Stmp(Anchor) : Goto($"Found_{i + 1}");
                tiers.Add(Set(EmoteCategory.GotoSet, $"Found_{i}", InqQuest($"T{i}")));
                tiers.Add(Set(EmoteCategory.QuestSuccess, $"T{i}", i == 5 ? Tell("done") : Goto($"Found_{i + 1}")));
                tiers.Add(Set(EmoteCategory.QuestFailure, $"T{i}", Stmp($"T{i}"), Xp(i * 20_000_000L), next));
            }

            var lines = LinesOf(WorldWith(tiers.ToArray())).ToList();

            Assert.AreEqual(1, lines.Count(l => l.StartsWith("Each paid once: ", StringComparison.Ordinal)), Joined(lines));
            Assert.IsTrue(lines.Single(l => l.StartsWith("Each paid once: ", StringComparison.Ordinal)).Contains("20M XP"), Joined(lines));
            Assert.IsTrue(lines.All(l => Encoding.UTF8.GetByteCount(l) <= QuestRewardBlock.MaxLineBytes), Joined(lines));
        }

        [TestMethod]
        public void DecrepitTower_ARewardGuardedByBitsNotSet_IsPaidOnlyTheFirstTime()
        {
            // Ufet (11810, emote 47397): the anchor is stamped, then InqQuestBitsOn; only the "bits not set" set (47404) has the reward (Goto 47409..47421).
            var world = WorldWith(
                Set(EmoteCategory.Use, null, Stmp(Anchor), Act(EmoteType.InqQuestBitsOn, "Contracts", amount: 4096)),
                Set(EmoteCategory.QuestFailure, "Contracts", Act(EmoteType.SetQuestBitsOn, "Contracts", amount: 4096), Stmp("Counter"), Goto("Reward")),
                Set(EmoteCategory.GotoSet, "Reward", 0.5f, Give(7701, 2), Give(7702)),
                Set(EmoteCategory.GotoSet, "Reward", 1f, Give(7701, 2), Give(7703)))
                .Item(7701, "Trade Note (250,000)").Item(7702, "Pyreal Bar").Item(7703, "Steel Key");

            var block = Derive(world);

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            CollectionAssert.AreEqual(new[] { "Once: 2x Trade Note (250,000), random: Pyreal Bar/Steel Key" }, block.Lines.ToList(), Joined(block.Lines));
            Assert.IsTrue(block.Flags.HasFlag(QuestRewardFlags.Random));
        }

        [TestMethod]
        public void ABranchWithNoSetInsideAnAnchoredSet_IsAnEmptyAlternative_NotDropped()
        {
            var world = WorldWith(
                Set(EmoteCategory.Use, null, Stmp(Anchor), Xp(1000), InqQuest("Pick")),
                Set(EmoteCategory.QuestFailure, "Pick", Give(7801)))
                .Item(7801, "Red Robe");

            var block = Derive(world);

            Assert.IsTrue(block.Flags.HasFlag(QuestRewardFlags.Varies), "the robe is not unconditional");
            Assert.IsFalse(block.Lines.Contains("1,000 XP, Red Robe"), Joined(block.Lines));
            Assert.IsTrue(block.Lines.Any(l => l.Contains("Red Robe")), Joined(block.Lines));
        }

        [TestMethod]
        public void ElysasFavor_FourRingsOfOneName_AreARandomChoice_NotOneCertainItem()
        {
            // Npcs 14413-14415: Menacet's Orders (14438) at 25/50/75/100% gives one of four different rings, all named "Elysa's Favor", and two keys (emotes 11056-11059).
            var world = new FakeRewardWorld().Npc(Npc, true,
                ForItemAt(0.25f, 14438, Stmp(Anchor), Give(14452), Give(14400), Give(14400)),
                ForItemAt(0.5f, 14438, Stmp(Anchor), Give(14485), Give(14400), Give(14400)),
                ForItemAt(0.75f, 14438, Stmp(Anchor), Give(14486), Give(14400), Give(14400)),
                ForItemAt(1f, 14438, Stmp(Anchor), Give(14487), Give(14400), Give(14400)))
                .Item(14452, "Elysa's Favor").Item(14485, "Elysa's Favor").Item(14486, "Elysa's Favor").Item(14487, "Elysa's Favor").Item(14400, "Sturdy Iron Key");

            var block = Derive(world);

            Assert.IsTrue(block.Flags.HasFlag(QuestRewardFlags.Random), "a 25% roll among four rings");
            CollectionAssert.AreEqual(new[] { "2x Sturdy Iron Key", "Elysa's Favor (one of 4 versions)" }, block.Lines.ToList(), Joined(block.Lines));
        }

        private static PropertiesEmote ForItemAt(float probability, uint item, params PropertiesEmoteAction[] actions)
        {
            var e = Set(EmoteCategory.Give, null, probability, actions);
            e.WeenieClassId = item;
            return e;
        }

        [TestMethod]
        public void ANestedFirstTimeRepeatSplit_PrintsBothSides()
        {
            var split = RewardForm.Choice(RewardGroupKind.Varies, null, new[]
            {
                new RewardOption("First time", 1, RewardForm.Of(new RewardItem("5 XP"))),
                new RewardOption("Repeat", 1, RewardForm.Of(new RewardItem("1 XP"))),
            });
            var form = RewardForm.Choice(RewardGroupKind.Varies, null, new[]
            {
                new RewardOption(null, 1, split),
                new RewardOption(null, 1, RewardForm.Of(new RewardItem("Gem"))),
            });

            var lines = QuestRewardSummary.Lines(form);

            Assert.IsTrue(lines.Any(l => l.Contains("first time: 5 XP; repeat: 1 XP")), Joined(lines));
        }

        [TestMethod]
        public void TwoXpAwardsOfOneTurnIn_AreOneFigure()
        {
            // Npc 10842 (emote 47108): AwardXP 1,600,000 and AwardNoShareXP 3,400,000 in one set; both are paid.
            var world = WorldWith(ForItem(EmoteCategory.Give, HandedItem, Act(EmoteType.TakeItems, wcid: HandedItem, stack: 1), Xp(1600000), Act(EmoteType.AwardNoShareXP, amount64: 3400000), Give(7100)))
                .Item(7100, "Prize Gem");

            var block = Derive(world, HandInGuide(HandInDet(new[] { (int)HandedItem }, new[] { (int)Npc })));

            CollectionAssert.AreEqual(new[] { "5,000,000 XP, Prize Gem" }, block.Lines.ToList(), Joined(block.Lines));
        }

        [TestMethod]
        public void APredicateWithNoMessage_MakesTheSummaryPartial()
        {
            var world = WorldWith(Set(EmoteCategory.Use, null, Stmp(Anchor), Xp(9), Act(EmoteType.InqQuest, null)));

            var block = Derive(world);

            Assert.IsTrue(block.Flags.HasFlag(QuestRewardFlags.Partial));
        }

        // ------------------------------------------------------------------ a wide golden over the shipped-shape tree

        [TestMethod]
        public void TheWalkerNeverMutatesTheEmoteLists()
        {
            var emotes = Gaerlan();
            var before = emotes.Select(e => (e.Quest, e.Probability, e.PropertiesEmoteAction.Count)).ToList();

            Derive(GaerlanWorld(), GuideOf("GaerlanDefeated"));

            CollectionAssert.AreEqual(before, emotes.Select(e => (e.Quest, e.Probability, e.PropertiesEmoteAction.Count)).ToList());
        }
    }
}
