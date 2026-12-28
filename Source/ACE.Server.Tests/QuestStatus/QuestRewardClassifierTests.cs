using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.QuestStatus;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestStatus.RewardKit;
using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>The reward category mask: the frozen bit contract, the item classifier, and the mask on the block the real build path produces.</summary>
    [TestClass]
    public class QuestRewardClassifierTests
    {
        private static uint Bit(QuestRewardCategory c) => (uint)c;

        private static QuestRewardItem Item(WeenieType wt = WeenieType.Generic, ItemType it = ItemType.Misc, EquipMask loc = EquipMask.None, Skill? skill = null, AmmoType? ammo = null, WeaponType? wtype = null)
            => new QuestRewardItem("x", false, wt, it, loc, skill == null ? null : (int)skill.Value, ammo == null ? null : (int)ammo.Value, wtype == null ? null : (int)wtype.Value);

        [TestMethod]
        public void BitPositions_AreTheFrozenContract()
        {
            var expected = new[]
            {
                "heavyWeapon", "lightWeapon", "finesseWeapon", "twoHandedWeapon", "missileWeapon", "caster", "shield", "head", "chest", "arms",
                "hands", "legs", "feet", "clothing", "cloak", "ring", "bracelet", "necklace", "trinket", "sigil", "xp", "luminance", "skill",
                "currency", "key", "randomLoot", "title", "consumable", "otherItem",
            };

            CollectionAssert.AreEqual(expected, QuestRewardCategories.Tokens.ToList());

            for (var i = 0; i < expected.Length; i++)
            {
                Assert.AreEqual(1u << i, (uint)QuestRewardCategories.FromToken(expected[i]).Value, expected[i]);
                Assert.AreEqual(expected[i], QuestRewardCategories.Token((QuestRewardCategory)(1u << i)));
            }

            Assert.IsNull(QuestRewardCategories.Token((QuestRewardCategory)(1u << 29)), "reserved");
            Assert.IsNull(QuestRewardCategories.FromToken("nope"));
        }

        public static IEnumerable<object[]> Rows()
        {
            yield return new object[] { "heavy", Item(WeenieType.MeleeWeapon, ItemType.MeleeWeapon, EquipMask.MeleeWeapon, Skill.HeavyWeapons), QuestRewardCategory.HeavyWeapon };
            yield return new object[] { "light", Item(WeenieType.MeleeWeapon, ItemType.MeleeWeapon, EquipMask.MeleeWeapon, Skill.LightWeapons), QuestRewardCategory.LightWeapon };
            yield return new object[] { "finesse", Item(WeenieType.MeleeWeapon, ItemType.MeleeWeapon, EquipMask.MeleeWeapon, Skill.FinesseWeapons), QuestRewardCategory.FinesseWeapon };
            yield return new object[] { "two-handed", Item(WeenieType.MeleeWeapon, ItemType.MeleeWeapon, EquipMask.TwoHanded, Skill.TwoHandedCombat), QuestRewardCategory.TwoHandedWeapon };
            yield return new object[] { "retired sword", Item(WeenieType.MeleeWeapon, ItemType.MeleeWeapon, EquipMask.MeleeWeapon, Skill.Sword), QuestRewardCategory.HeavyWeapon | QuestRewardCategory.LightWeapon | QuestRewardCategory.FinesseWeapon };
            yield return new object[] { "retired unarmed", Item(WeenieType.MeleeWeapon, ItemType.MeleeWeapon, EquipMask.MeleeWeapon, Skill.UnarmedCombat), QuestRewardCategory.HeavyWeapon | QuestRewardCategory.LightWeapon | QuestRewardCategory.FinesseWeapon };
            yield return new object[] { "off-hand melee weapon in the Shield slot (46373) is a weapon, not a Shield", Item(WeenieType.MeleeWeapon, ItemType.MeleeWeapon, EquipMask.Shield, Skill.HeavyWeapons), QuestRewardCategory.HeavyWeapon };
            yield return new object[] { "melee weapon with no skill (hatchet)", Item(WeenieType.MeleeWeapon, ItemType.MeleeWeapon, EquipMask.MeleeWeapon), QuestRewardCategory.HeavyWeapon | QuestRewardCategory.LightWeapon | QuestRewardCategory.FinesseWeapon };
            yield return new object[] { "launcher with no ammo type", Item(WeenieType.MissileLauncher, ItemType.MissileWeapon, EquipMask.MissileWeapon), QuestRewardCategory.MissileWeapon };
            yield return new object[] { "caster by ItemType only", Item(WeenieType.Generic, ItemType.Caster, EquipMask.Held), QuestRewardCategory.Caster };
            yield return new object[] { "bow", Item(WeenieType.MissileLauncher, ItemType.MissileWeapon, EquipMask.MissileWeapon, null, AmmoType.Arrow), QuestRewardCategory.MissileWeapon };
            yield return new object[] { "thrown", Item(WeenieType.Missile, ItemType.MissileWeapon, EquipMask.MissileWeapon), QuestRewardCategory.MissileWeapon };
            yield return new object[] { "caster", Item(WeenieType.Caster, ItemType.Caster, EquipMask.Held), QuestRewardCategory.Caster };
            yield return new object[] { "ammunition", Item(WeenieType.Ammunition, ItemType.MissileWeapon, EquipMask.MissileAmmo, null, AmmoType.Arrow), QuestRewardCategory.Consumable };
            yield return new object[] { "shield", Item(WeenieType.Generic, ItemType.Armor, EquipMask.Shield), QuestRewardCategory.Shield };
            yield return new object[] { "helm", Item(WeenieType.Clothing, ItemType.Armor, EquipMask.HeadWear), QuestRewardCategory.Head };
            yield return new object[] { "chest", Item(WeenieType.Clothing, ItemType.Armor, EquipMask.ChestArmor), QuestRewardCategory.Chest };
            yield return new object[] { "abdomen", Item(WeenieType.Clothing, ItemType.Armor, EquipMask.AbdomenArmor), QuestRewardCategory.Chest };
            yield return new object[] { "upper arm", Item(WeenieType.Clothing, ItemType.Armor, EquipMask.UpperArmArmor), QuestRewardCategory.Arms };
            yield return new object[] { "gloves", Item(WeenieType.Clothing, ItemType.Armor, EquipMask.HandWear), QuestRewardCategory.Hands };
            yield return new object[] { "greaves", Item(WeenieType.Clothing, ItemType.Armor, EquipMask.LowerLegArmor), QuestRewardCategory.Legs };
            yield return new object[] { "boots", Item(WeenieType.Clothing, ItemType.Armor, EquipMask.FootWear), QuestRewardCategory.Feet };
            yield return new object[] { "multi-slot coat", Item(WeenieType.Clothing, ItemType.Armor, EquipMask.ChestArmor | EquipMask.AbdomenArmor | EquipMask.UpperArmArmor | EquipMask.LowerArmArmor), QuestRewardCategory.Chest | QuestRewardCategory.Arms };
            yield return new object[] { "clothing hat sets Head", Item(WeenieType.Clothing, ItemType.Clothing, EquipMask.HeadWear), QuestRewardCategory.Head };
            yield return new object[] { "shirt", Item(WeenieType.Clothing, ItemType.Clothing, EquipMask.ChestWear | EquipMask.AbdomenWear | EquipMask.UpperArmWear | EquipMask.LowerArmWear), QuestRewardCategory.Clothing };
            yield return new object[] { "pants", Item(WeenieType.Clothing, ItemType.Clothing, EquipMask.AbdomenWear | EquipMask.UpperLegWear | EquipMask.LowerLegWear), QuestRewardCategory.Clothing };
            yield return new object[] { "cloak", Item(WeenieType.Clothing, ItemType.Clothing, EquipMask.Cloak), QuestRewardCategory.Cloak };
            yield return new object[] { "ring", Item(WeenieType.Generic, ItemType.Jewelry, EquipMask.FingerWearLeft | EquipMask.FingerWearRight), QuestRewardCategory.Ring };
            yield return new object[] { "bracelet", Item(WeenieType.Generic, ItemType.Jewelry, EquipMask.WristWearLeft | EquipMask.WristWearRight), QuestRewardCategory.Bracelet };
            yield return new object[] { "necklace", Item(WeenieType.Generic, ItemType.Jewelry, EquipMask.NeckWear), QuestRewardCategory.Necklace };
            yield return new object[] { "trinket", Item(WeenieType.Generic, ItemType.Jewelry, EquipMask.TrinketOne), QuestRewardCategory.Trinket };
            yield return new object[] { "sigil", Item(WeenieType.Generic, ItemType.Misc, EquipMask.SigilOne), QuestRewardCategory.Sigil };
            yield return new object[] { "money", Item(WeenieType.Coin, ItemType.Money), QuestRewardCategory.Currency };
            yield return new object[] { "promissory note", Item(WeenieType.Generic, ItemType.PromissoryNote), QuestRewardCategory.Currency };
            yield return new object[] { "key", Item(WeenieType.Key, ItemType.Key), QuestRewardCategory.Key };
            yield return new object[] { "food", Item(WeenieType.Food, ItemType.Food), QuestRewardCategory.Consumable };
            yield return new object[] { "mana stone", Item(WeenieType.ManaStone, ItemType.ManaStone), QuestRewardCategory.Consumable };
            yield return new object[] { "components", Item(WeenieType.SpellComponent, ItemType.SpellComponents), QuestRewardCategory.Consumable };
            yield return new object[] { "container", Item(WeenieType.Container, ItemType.Container), QuestRewardCategory.OtherItem };
            yield return new object[] { "gem", Item(WeenieType.Generic, ItemType.Gem), QuestRewardCategory.OtherItem };
        }

        [TestMethod]
        public void Classify_EachRow_GivesExactlyTheExpectedBits()
        {
            foreach (var row in Rows())
                Assert.AreEqual(Bit((QuestRewardCategory)row[2]), QuestRewardClassifier.Classify((QuestRewardItem)row[1]), (string)row[0]);
        }

        [TestMethod]
        public void Classify_LootGenerator_IsRandomLoot_AndNullIsNothing()
        {
            Assert.AreEqual(Bit(QuestRewardCategory.RandomLoot), QuestRewardClassifier.Classify(new QuestRewardItem("Loot", true)));
            Assert.AreEqual(0u, QuestRewardClassifier.Classify(null));
        }

        // ------------------------------------------------------------------ the real build path

        private const uint Npc = 9001;
        private const string Anchor = "DoneStamp";

        private static QuestGuide GuideOf()
            => Guide("Rewarded", new[] { Step("a", Stamp(Anchor)) }, complete: Stamp(Anchor), giver: new QuestGuideGiver((int)Npc, "Giver"));

        private static QuestRewardBlock Derive(FakeRewardWorld world) => QuestRewardSummary.Derive(GuideOf(), world, null);

        [TestMethod]
        public void NonItemAwards_CarryTheirOwnBits()
        {
            var world = new FakeRewardWorld().Npc(Npc, false, Set(EmoteCategory.Use, null,
                Stmp(Anchor), Xp(1000), Act(EmoteType.AwardLuminance, amount64: 500), Act(EmoteType.AwardSkillPoints, stat: (int)Skill.WarMagic, amount: 2),
                Act(EmoteType.AddCharacterTitle, amount: 5), Act(EmoteType.CreateTreasure)));

            var block = Derive(world);

            Assert.AreEqual(Bit(QuestRewardCategory.Xp | QuestRewardCategory.Luminance | QuestRewardCategory.Skill | QuestRewardCategory.Title | QuestRewardCategory.RandomLoot), block.Categories);
        }

        [TestMethod]
        public void HiddenPickListOptions_BehindPlusNMore_StillSetTheirBits()
        {
            // Twelve equal options: the printed lines name only a few ("+N more"); the ring and the axe are two of the twelve.
            var emotes = new List<ACE.Entity.Models.PropertiesEmote> { Set(EmoteCategory.Use, null, Stmp(Anchor), Act(EmoteType.Goto, "Pick")) };
            var world = new FakeRewardWorld();

            for (uint i = 1; i <= 12; i++)
            {
                emotes.Add(Set(EmoteCategory.GotoSet, "Pick", i / 12f, Give(i)));

                if (i == 11)
                    world.Item(i, new QuestRewardItem("Zed Ring", false, WeenieType.Generic, ItemType.Jewelry, EquipMask.FingerWearLeft));
                else if (i == 12)
                    world.Item(i, new QuestRewardItem("Zed Axe", false, WeenieType.MeleeWeapon, ItemType.MeleeWeapon, EquipMask.MeleeWeapon, (int)Skill.HeavyWeapons));
                else
                    world.Item(i, $"Pebble {i:00}");
            }

            world.Npc(Npc, false, emotes.ToArray());

            var block = Derive(world);
            var printed = string.Join(" | ", block.Lines);

            Assert.IsTrue(printed.Contains("more"), printed);
            Assert.IsFalse(printed.Contains("Zed Ring") && printed.Contains("Zed Axe"), "at least one of the two is hidden behind +N more: " + printed);
            Assert.AreEqual(Bit(QuestRewardCategory.OtherItem | QuestRewardCategory.Ring | QuestRewardCategory.HeavyWeapon), block.Categories, printed);
        }

        [TestMethod]
        public void ItemFrom_MapsEachWeenieProperty_ToItsOwnField()
        {
            var weenie = new ACE.Entity.Models.Weenie
            {
                WeenieType = WeenieType.MissileLauncher,
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = "Probe Bow" },
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ItemType] = (int)ItemType.MissileWeapon,
                    [PropertyInt.ValidLocations] = (int)EquipMask.MissileWeapon,
                    [PropertyInt.WeaponSkill] = 1001,
                    [PropertyInt.AmmoType] = 1002,
                    [PropertyInt.WeaponType] = 1003,
                },
            };

            var item = DatabaseQuestRewardWorld.ItemFrom(weenie);

            Assert.AreEqual("Probe Bow", item.Name);
            Assert.IsFalse(item.IsLootGenerator);
            Assert.AreEqual(WeenieType.MissileLauncher, item.WeenieType);
            Assert.AreEqual(ItemType.MissileWeapon, item.ItemType);
            Assert.AreEqual(EquipMask.MissileWeapon, item.ValidLocations);
            Assert.AreEqual(1001, item.WeaponSkill);
            Assert.AreEqual(1002, item.AmmoType);
            Assert.AreEqual(1003, item.WeaponType);
        }

        [TestMethod]
        public void ItemFrom_AbsentProperties_AreNullOrNone()
        {
            var item = DatabaseQuestRewardWorld.ItemFrom(new ACE.Entity.Models.Weenie
            {
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = "Bare" },
            });

            Assert.AreEqual(ItemType.None, item.ItemType);
            Assert.AreEqual(EquipMask.None, item.ValidLocations);
            Assert.IsNull(item.WeaponSkill);
            Assert.IsNull(item.AmmoType);
            Assert.IsNull(item.WeaponType);
        }

        [TestMethod]
        public void Categories_DoNotChangeAnItemsKey_ButDoChangeRecordEquality()
        {
            var a = new RewardItem("Thing", false, 7, 0);
            var b = new RewardItem("Thing", false, 7, Bit(QuestRewardCategory.Ring));

            Assert.AreEqual(a.Key, b.Key);
            Assert.AreNotEqual(a, b, "Categories is in the generated Equals; merging uses Key");
        }

        [TestMethod]
        public void UnknownBlock_HasNoCategories()
            => Assert.AreEqual(0u, QuestRewardBlock.Unknown.Categories);
    }
}
