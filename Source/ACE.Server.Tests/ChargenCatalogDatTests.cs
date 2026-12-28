using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.DatLoader;
using ACE.DatLoader.Entity;
using ACE.DatLoader.FileTypes;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Factories;
using ACE.Server.WebChargen;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The chargen catalog against the real client_portal.dat. RequiresDatFiles: needs ACE_DAT_PATH (CI skips
    /// these, which is why ChargenShippedPresetsTests and ChargenPresetValidatorTests pin the same behaviour
    /// without a dat). Reads no PropertyManager value.
    /// </summary>
    [TestClass]
    public class ChargenCatalogDatTests
    {
        private static readonly object initLock = new object();
        private static bool initialized;
        private static string skipReason;

        private static void RequireDats()
        {
            lock (initLock)
            {
                if (!initialized)
                {
                    initialized = true;
                    skipReason = InitializeDats();
                }
            }

            if (skipReason != null)
                Assert.Inconclusive(skipReason);
        }

        private static string InitializeDats()
        {
            if (DatManager.PortalDat != null)
                return null;

            var candidates = new List<string>();
            var fromEnv = System.Environment.GetEnvironmentVariable("ACE_DAT_PATH");

            if (!string.IsNullOrWhiteSpace(fromEnv))
                candidates.Add(fromEnv);

            candidates.Add(@"C:\ACE\Dats\");
            candidates.Add(@"C:\Turbine\Asheron's Call\");

            var datDir = candidates.FirstOrDefault(c => File.Exists(Path.Combine(c, "client_portal.dat")));

            if (datDir == null)
                return $"Skipped: client_portal.dat not found in any of [{string.Join(", ", candidates)}]. Set ACE_DAT_PATH to a directory containing the client .dat files.";

            try
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                DatManager.Initialize(datDir, true, false);
            }
            catch (Exception ex)
            {
                return $"Skipped: DatManager.Initialize({datDir}) failed: {ex.Message}";
            }

            return DatManager.PortalDat == null ? "Skipped: DatManager.Initialize did not produce a PortalDat." : null;
        }

        private static int SkinShades(uint id) => DatManager.PortalDat.ReadFromDat<PaletteSet>(id).PaletteList.Count;

        private static ChargenRules Rules(bool olthoiDisabled = false)
            => ChargenRulesBuilder.Build(DatManager.PortalDat.CharGen, DatManager.PortalDat.SkillTable, SkinShades, ClothingKeys, olthoiDisabled);

        private static IReadOnlyList<uint> ClothingKeys(uint clothingTableId) => DatManager.PortalDat.ReadFromDat<ClothingTable>(clothingTableId).ClothingSubPalEffects.Keys.ToList();

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void Rules_CoverEveryHeritageSkillAndStartArea()
        {
            RequireDats();

            var rules = Rules();
            var cg = DatManager.PortalDat.CharGen;

            Assert.AreEqual(cg.HeritageGroups.Count, rules.Heritages.Count);
            Assert.AreEqual(cg.StarterAreas.Count, rules.StartAreas.Count);
            Assert.AreEqual(55, rules.Skills.Count);
            CollectionAssert.AreEqual(Enumerable.Range(0, 55).ToArray(), rules.Skills.Select(s => s.Id).ToArray());

            foreach (var heritage in rules.Heritages)
            {
                var source = cg.HeritageGroups[(uint)heritage.Id];

                Assert.AreEqual((int)source.AttributeCredits, heritage.AttributeCredits);
                Assert.AreEqual((int)source.SkillCredits, heritage.SkillCredits);
                Assert.AreEqual(source.Templates.Count, heritage.Templates.Count);
                Assert.AreEqual(source.Genders.Count, heritage.Genders.Count);
            }
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void TrainableSkills_AreExactlyTheRetiredFreeOnesExcluded()
        {
            RequireDats();

            var rules = Rules();
            var trainable = rules.Skills.Where(s => s.Trainable).Select(s => s.Id).ToArray();

            // observed 2026-11-28: 38 skills carry ChargenUse 1; the ten AddRetiredSkills entries (1-5, 9-13) carry 0
            Assert.AreEqual(38, trainable.Length);
            CollectionAssert.DoesNotContain(trainable, (int)Skill.Axe);
            CollectionAssert.DoesNotContain(trainable, (int)Skill.UnarmedCombat);
            CollectionAssert.Contains(trainable, (int)Skill.WarMagic);

            // the dat's 999 upgrade marks (salvaging, the tinkering skills) are trainable but not specializable
            foreach (var skill in new[] { Skill.Salvaging, Skill.ItemTinkering, Skill.WeaponTinkering, Skill.ArmorTinkering, Skill.MagicItemTinkering })
            {
                Assert.IsTrue(rules.Skills[(int)skill].Trainable, skill.ToString());
                Assert.IsFalse(rules.Skills[(int)skill].Specializable, skill.ToString());
            }

            Assert.IsTrue(rules.Skills[(int)Skill.WarMagic].Specializable);
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void OlthoiEnabled_FollowsTheFlag()
        {
            RequireDats();

            Assert.IsTrue(Rules(false).Heritages.All(h => h.Enabled));

            var disabled = Rules(true).Heritages.Where(h => !h.Enabled).Select(h => h.Id).OrderBy(i => i).ToArray();

            CollectionAssert.AreEqual(new[] { (int)HeritageGroup.Olthoi, (int)HeritageGroup.OlthoiAcid }, disabled);
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void HeritageSkillCosts_MatchTheDatPrecedence()
        {
            RequireDats();

            var rules = Rules();

            // every heritage group in the dat carries exactly one override, skill 14 (Arcane Lore): trained 0, upgrade 2,
            // where the SkillTable has 4 and 2 (6 total): the override must win over the table
            foreach (var heritage in rules.Heritages)
            {
                var arcane = heritage.SkillCosts.Single(c => c.Skill == (int)Skill.ArcaneLore);
                var group = DatManager.PortalDat.CharGen.HeritageGroups[(uint)heritage.Id];
                var over = group.Skills.Single(s => s.SkillNum == (int)Skill.ArcaneLore);

                Assert.AreEqual(over.NormalCost, arcane.Trained);
                Assert.AreEqual(over.PrimaryCost, arcane.Specialize);

                var table = DatManager.PortalDat.SkillTable.SkillBaseHash[(uint)Skill.WarMagic];
                var war = heritage.SkillCosts.Single(c => c.Skill == (int)Skill.WarMagic);

                Assert.AreEqual(table.TrainedCost, war.Trained, "no override: the SkillTable wins");
                Assert.AreEqual(table.UpgradeCostFromTrainedToSpecialized, war.Specialize);
            }
        }

        /// <summary>
        /// Every list's last index (count - 1) goes through the same SexCG getters and list indexers
        /// PlayerFactory.Create uses, without throwing, and the count the catalog publishes is the list's length.
        /// </summary>
        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void EveryListsLastIndex_PassesPlayerFactoryIndexing()
        {
            RequireDats();

            var rules = Rules();
            var cg = DatManager.PortalDat.CharGen;

            foreach (var heritage in rules.Heritages)
            {
                var group = cg.HeritageGroups[(uint)heritage.Id];
                var where = $"heritage {heritage.Id} ({heritage.Name})";

                Assert.IsTrue(group.Templates[heritage.Templates.Count - 1].Name.Length > 0, where + " template");

                foreach (var area in heritage.PrimaryStartAreas.Concat(heritage.SecondaryStartAreas))
                    Assert.IsTrue(area >= 0 && area < rules.StartAreas.Count, where + " start area " + area);

                foreach (var gender in heritage.Genders)
                {
                    var sex = group.Genders[gender.Id];
                    var c = gender.Counts;
                    var at = where + " gender " + gender.Id;

                    Assert.IsTrue(c.HairStyles > 0 && c.HairColors > 0 && c.EyeColors > 0 && c.Eyes > 0 && c.Noses > 0 && c.Mouths > 0 && c.SkinShades > 0, at + " has an empty appearance list");

                    var hairStyle = (uint)(c.HairStyles - 1);
                    var hair = sex.HairStyleList[(int)hairStyle];

                    sex.GetHeadObject(hairStyle);
                    sex.GetHairTexture(hairStyle);
                    sex.GetDefaultHairTexture(hairStyle);
                    _ = hair.Bald;

                    foreach (var bald in new[] { false, true })
                    {
                        sex.GetEyeTexture((uint)(c.Eyes - 1), bald);
                        sex.GetDefaultEyeTexture((uint)(c.Eyes - 1), bald);
                    }

                    sex.GetNoseTexture((uint)(c.Noses - 1));
                    sex.GetDefaultNoseTexture((uint)(c.Noses - 1));
                    sex.GetMouthTexture((uint)(c.Mouths - 1));
                    sex.GetDefaultMouthTexture((uint)(c.Mouths - 1));

                    // PlayerFactory.Create: HairColorList[hairColor] is a PaletteSet id read from the dat; EyeColorList[eyeColor] is a palette id
                    Assert.IsTrue(DatManager.PortalDat.ReadFromDat<PaletteSet>(sex.HairColorList[c.HairColors - 1]).PaletteList.Count > 0, at + " hair colour");
                    _ = sex.EyeColorList[c.EyeColors - 1];

                    // skin: PlayerFactory reads the PaletteSet and calls GetPaletteID(hue) for a hue in 0..1
                    var skin = DatManager.PortalDat.ReadFromDat<PaletteSet>(sex.SkinPalSet);
                    Assert.AreEqual(c.SkinShades, skin.PaletteList.Count, at);
                    skin.GetPaletteID(0f);
                    skin.GetPaletteID(1f);

                    if (ChargenRulesBuilder.ClothingIgnored((uint)heritage.Id))
                    {
                        // F4: PlayerFactory.Create never reads clothing for these, so none is published
                        Assert.AreEqual(0, c.Headgear + c.Shirts + c.Pants + c.Footwear, at + " clothing counts");
                        Assert.AreEqual(0, gender.ClothingColorIds.Headgear.Count + gender.ClothingColorIds.Shirts.Count + gender.ClothingColorIds.Pants.Count + gender.ClothingColorIds.Footwear.Count, at + " clothing colour ids");
                    }
                    else
                    {
                        Assert.AreEqual(sex.HeadgearList.Count, c.Headgear, at);
                        Assert.AreEqual(sex.ShirtList.Count, c.Shirts, at);
                        Assert.AreEqual(sex.PantsList.Count, c.Pants, at);
                        Assert.AreEqual(sex.FootwearList.Count, c.Footwear, at);
                    }

                    if (c.Headgear > 0) sex.GetHeadgearWeenie((uint)(c.Headgear - 1));
                    if (c.Shirts > 0) sex.GetShirtWeenie((uint)(c.Shirts - 1));
                    if (c.Pants > 0) sex.GetPantsWeenie((uint)(c.Pants - 1));
                    if (c.Footwear > 0) sex.GetFootwearWeenie((uint)(c.Footwear - 1));
                }
            }

            foreach (var area in rules.StartAreas)
                Assert.IsTrue(cg.StarterAreas[area.Index].Locations.Count > 0, "start area " + area.Index + " has a location (PlayerFactory reads Locations[0])");
        }

        private static readonly uint[] ClothingIgnoredHeritages = { (uint)HeritageGroup.Gearknight, (uint)HeritageGroup.Olthoi, (uint)HeritageGroup.OlthoiAcid };

        /// <summary>dreamweave-web's storeColorInformation (CharGenState::StoreColorInformation @ 005c44d0), re-derived from the dat.</summary>
        private static List<int> WebAcDerivation(SexCG sex, GearCG garment)
            => DatManager.PortalDat.ReadFromDat<ClothingTable>(garment.ClothingTable).ClothingSubPalEffects.Keys.Where(k => sex.ClothingColorsList.Contains(k)).Select(k => (int)k).ToList();

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void ClothingColorIds_AreClothingSubPalEffectsKeys_InWebAcOrder_ForEveryGarmentOfEveryHeritage()
        {
            RequireDats();

            var rules = Rules();
            var total = 0;

            foreach (var heritage in rules.Heritages.Where(h => !ClothingIgnoredHeritages.Contains((uint)h.Id)))
            {
                foreach (var gender in heritage.Genders)
                {
                    var sex = DatManager.PortalDat.CharGen.HeritageGroups[(uint)heritage.Id].Genders[gender.Id];
                    var at = $"heritage {heritage.Id} gender {gender.Id}";

                    foreach (var (published, garments, kind) in new[]
                    {
                        (gender.ClothingColorIds.Headgear, sex.HeadgearList, "headgear"),
                        (gender.ClothingColorIds.Shirts, sex.ShirtList, "shirt"),
                        (gender.ClothingColorIds.Pants, sex.PantsList, "pants"),
                        (gender.ClothingColorIds.Footwear, sex.FootwearList, "footwear"),
                    })
                    {
                        Assert.AreEqual(garments.Count, published.Count, $"{at} {kind} style count");

                        for (var style = 0; style < garments.Count; style++)
                        {
                            var keys = DatManager.PortalDat.ReadFromDat<ClothingTable>(garments[style].ClothingTable).ClothingSubPalEffects.Keys;

                            foreach (var id in published[style])
                            {
                                Assert.IsTrue(keys.Contains((uint)id), $"{at} {kind} style {style}: published id {id} is not a key of the garment's ClothingSubPalEffects");
                                Assert.IsTrue(sex.ClothingColorsList.Contains((uint)id), $"{at} {kind} style {style}: id {id} is not in the sex's ClothingColorsList");
                                Assert.AreNotEqual(0, id, "0 is never a palette template key (the 'black cap' bug)");
                                total++;
                            }

                            CollectionAssert.AreEqual(WebAcDerivation(sex, garments[style]), published[style], $"{at} {kind} style {style}: order and content must equal webAC's derivation");
                        }
                    }
                }
            }

            Assert.IsTrue(total > 100, "the check must have exercised real ids, saw " + total);
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void ClothingColorIds_GoldenForAluvianMale()
        {
            RequireDats();

            var male = Rules().Heritages.Single(h => h.Id == (int)HeritageGroup.Aluvian).Genders.Single(g => g.Id == 1).ClothingColorIds;

            // observed from client_portal.dat on 2026-11-28 (style 0 of each garment)
            var expected = new[] { 2, 3, 4, 5, 6, 7, 8, 9, 13 };

            Assert.AreEqual(2, male.Headgear.Count);
            Assert.AreEqual(6, male.Shirts.Count);
            Assert.AreEqual(3, male.Pants.Count);
            Assert.AreEqual(2, male.Footwear.Count);

            foreach (var style in male.Headgear.Concat(male.Shirts).Concat(male.Pants).Concat(male.Footwear))
                CollectionAssert.AreEqual(expected, style);
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void ClothingIgnoredHeritages_PublishNoClothing()
        {
            RequireDats();

            foreach (var heritage in Rules().Heritages.Where(h => ClothingIgnoredHeritages.Contains((uint)h.Id)))
            {
                Assert.AreEqual(3, ClothingIgnoredHeritages.Length);

                foreach (var gender in heritage.Genders)
                {
                    var c = gender.Counts;

                    Assert.AreEqual(0, c.Headgear + c.Shirts + c.Pants + c.Footwear, $"heritage {heritage.Id}");
                    Assert.AreEqual(0, gender.ClothingColorIds.Headgear.Count + gender.ClothingColorIds.Shirts.Count + gender.ClothingColorIds.Pants.Count + gender.ClothingColorIds.Footwear.Count);
                }
            }

            // and every other heritage publishes clothing
            Assert.IsTrue(Rules().Heritages.Where(h => !ClothingIgnoredHeritages.Contains((uint)h.Id)).All(h => h.Genders.All(g => g.Counts.Shirts > 0)));
        }

        /// <summary>
        /// Golden costs (trained, upgrade) per offered skill, taken from the PRE-extraction code: the inline loop
        /// in PlayerFactory.Create on origin/master (bc1de1277) applied to client_portal.dat, i.e. the SkillTable's
        /// TrainedCost and UpgradeCostFromTrainedToSpecialized, with the heritage group's one SkillCG override
        /// (skill 14: 0 / 2) replacing both. Not computed from ResolveSkillCosts.
        /// </summary>
        private static readonly Dictionary<int, (int Trained, int Specialize)> GoldenCosts = new Dictionary<int, (int, int)>
        {
            [6] = (10, 10), [7] = (6, 4), [14] = (0, 2), [15] = (0, 12), [16] = (6, 6), [18] = (2, 999), [19] = (2, 2), [20] = (4, 2),
            [21] = (6, 4), [22] = (0, 4), [23] = (6, 4), [24] = (0, 4), [27] = (4, 2), [28] = (4, 999), [29] = (4, 999), [30] = (4, 999),
            [31] = (8, 8), [32] = (8, 8), [33] = (12, 8), [34] = (16, 12), [35] = (4, 2), [36] = (0, 2), [37] = (4, 4), [38] = (6, 6),
            [39] = (4, 4), [40] = (0, 999), [41] = (8, 8), [43] = (16, 12), [44] = (6, 6), [45] = (4, 4), [46] = (4, 4), [47] = (6, 6),
            [48] = (2, 2), [49] = (2, 2), [50] = (4, 2), [51] = (4, 2), [52] = (2, 2), [54] = (8, 4),
        };

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void ResolveSkillCosts_MatchesTheGoldenCostsOfTheOldLoop_ForEveryHeritage()
        {
            RequireDats();

            Assert.AreEqual(38, GoldenCosts.Count);

            foreach (var heritage in DatManager.PortalDat.CharGen.HeritageGroups)
            {
                foreach (var golden in GoldenCosts)
                {
                    var actual = PlayerFactory.ResolveSkillCosts(DatManager.PortalDat.SkillTable.SkillBaseHash[(uint)golden.Key], heritage.Value.Skills, golden.Key);

                    Assert.AreEqual(golden.Value, actual, $"heritage {heritage.Key} skill {golden.Key}");
                }
            }

            // and the published catalog carries exactly those numbers
            foreach (var heritage in Rules().Heritages)
            {
                Assert.AreEqual(GoldenCosts.Count, heritage.SkillCosts.Count);

                foreach (var cost in heritage.SkillCosts)
                    Assert.AreEqual(GoldenCosts[cost.Skill], (cost.Trained, cost.Specialize), $"heritage {heritage.Id} skill {cost.Skill}");
            }
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void ShippedPresets_ValidateForEveryHeritageTheyAllow()
        {
            RequireDats();

            var catalog = WebClientChargenCatalog.Create(File.ReadAllText(ChargenShippedPresetsTests.PresetsPath()));

            Assert.IsNull(catalog.LoadResult.FileError);
            Assert.AreEqual(0, catalog.LoadResult.Rejected.Count, string.Join("; ", catalog.LoadResult.Rejected.Select(r => r.Id + ": " + r.Reason)));
            Assert.AreEqual(7, catalog.LoadResult.Accepted.Count);

            // and it serializes to JSON a client can read back
            var root = JsonDocument.Parse(catalog.GetJson(false)).RootElement;
            Assert.AreEqual(7, root.GetProperty("presets").GetArrayLength());
            Assert.AreEqual(13, root.GetProperty("rules").GetProperty("heritages").GetArrayLength());
        }

        // ---- the calculator against PlayerFactory's own skill loop ----

        /// <summary>
        /// The pure part of PlayerFactory.Create's skill loop (PlayerFactory.cs ~167-213), copied statement for
        /// statement: the credit pool starts at the heritage's SkillCredits, Player.TrainSkill and
        /// Player.SpecializeSkill each refuse when their cost exceeds what is left and otherwise subtract it,
        /// and the cost precedence is the heritage group's SkillCG override, else the SkillTable. Driving the real
        /// PlayerFactory.Create needs a Player, weenies and a database, so this is the closest pure part.
        /// </summary>
        private static bool PlayerFactoryAccepts(HeritageGroupCG heritageGroup, IReadOnlyList<SkillAdvancementClass> classes, out int spent)
        {
            var available = (int)heritageGroup.SkillCredits;

            if (classes.Count != 55)
            {
                spent = 0;
                return false;
            }

            for (var i = 0; i < classes.Count; i++)
            {
                var sac = classes[i];

                if (sac == SkillAdvancementClass.Inactive)
                    continue;

                if (!DatManager.PortalDat.SkillTable.SkillBaseHash.ContainsKey((uint)i))
                {
                    spent = (int)heritageGroup.SkillCredits - available;
                    return false;
                }

                var skill = DatManager.PortalDat.SkillTable.SkillBaseHash[(uint)i];

                var trainedCost = skill.TrainedCost;
                var specializedCost = skill.UpgradeCostFromTrainedToSpecialized;

                foreach (var skillGroup in heritageGroup.Skills)
                {
                    if (skillGroup.SkillNum == i)
                    {
                        trainedCost = skillGroup.NormalCost;
                        specializedCost = skillGroup.PrimaryCost;
                        break;
                    }
                }

                if (sac == SkillAdvancementClass.Specialized)
                {
                    if (trainedCost > available) { spent = (int)heritageGroup.SkillCredits - available; return false; }
                    available -= trainedCost;
                    if (specializedCost > available) { spent = (int)heritageGroup.SkillCredits - available; return false; }
                    available -= specializedCost;
                }
                else if (sac == SkillAdvancementClass.Trained)
                {
                    if (trainedCost > available) { spent = (int)heritageGroup.SkillCredits - available; return false; }
                    available -= trainedCost;
                }
            }

            spent = (int)heritageGroup.SkillCredits - available;
            return true;
        }

        /// <summary>
        /// The array a creator sends: Untrained for every skill the catalog offers, Inactive for the rest.
        /// PlayerFactory answers InvalidSkillRequested for an Untrained entry whose index is not in the
        /// SkillTable (ids 0, 8, 17, 25, 26, 42, 53), so a client that sent Untrained everywhere would be refused.
        /// </summary>
        private static List<SkillAdvancementClass> Classes(IEnumerable<int> trained, IEnumerable<int> specialized)
        {
            var offered = Rules().Skills.Where(s => s.Trainable).Select(s => s.Id).ToHashSet();
            var list = Enumerable.Range(0, 55).Select(i => offered.Contains(i) ? SkillAdvancementClass.Untrained : SkillAdvancementClass.Inactive).ToList();

            foreach (var i in trained) list[i] = SkillAdvancementClass.Trained;
            foreach (var i in specialized) list[i] = SkillAdvancementClass.Specialized;

            return list;
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void SkillCalculator_AgreesWithPlayerFactory_OnEveryShippedPreset_ForEveryAllowedHeritage()
        {
            RequireDats();

            var rules = Rules();
            var catalog = WebClientChargenCatalog.Create(File.ReadAllText(ChargenShippedPresetsTests.PresetsPath()));

            Assert.AreEqual(7, catalog.LoadResult.Accepted.Count);

            foreach (var preset in catalog.LoadResult.Accepted)
            {
                foreach (var heritageId in preset.Heritages)
                {
                    var heritage = rules.Heritages.Single(h => h.Id == heritageId);
                    var group = DatManager.PortalDat.CharGen.HeritageGroups[(uint)heritageId];
                    var at = $"{preset.Id} / heritage {heritageId}";

                    Assert.IsTrue(ChargenSkillCredits.TryTotal(rules, heritage, preset.Skills.Trained, preset.Skills.Specialized, out var total, out var error), at + ": " + error);

                    var accepted = PlayerFactoryAccepts(group, Classes(preset.Skills.Trained, preset.Skills.Specialized), out var spent);

                    Assert.IsTrue(accepted, at + ": PlayerFactory refuses a preset the validator accepted");
                    Assert.AreEqual(spent, total, at + ": credits spent");

                    // attributes: the very function PlayerFactory calls, with the dat's own credit pool
                    var info = new CharacterCreateInfo
                    {
                        StrengthAbility = (uint)preset.Attributes.Strength,
                        EnduranceAbility = (uint)preset.Attributes.Endurance,
                        CoordinationAbility = (uint)preset.Attributes.Coordination,
                        QuicknessAbility = (uint)preset.Attributes.Quickness,
                        FocusAbility = (uint)preset.Attributes.Focus,
                        SelfAbility = (uint)preset.Attributes.Self,
                    };

                    Assert.AreEqual(PlayerFactory.CreateResult.Success, PlayerFactory.ValidateAttributeCredits(info, group.AttributeCredits), at);
                }
            }
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void SkillCalculator_AgreesWithPlayerFactory_OnRandomSelections_AcceptAndReject()
        {
            RequireDats();

            var rules = Rules();
            var offered = rules.Skills.Where(s => s.Trainable).Select(s => s.Id).ToList();
            var random = new Random(20261128);
            var rejects = 0;
            var accepts = 0;

            foreach (var heritage in rules.Heritages)
            {
                var group = DatManager.PortalDat.CharGen.HeritageGroups[(uint)heritage.Id];

                for (var round = 0; round < 150; round++)
                {
                    var trained = new List<int>();
                    var specialized = new List<int>();

                    foreach (var id in offered)
                    {
                        var roll = random.Next(10);

                        if (roll < 3) trained.Add(id);
                        else if (roll == 3 && rules.Skills[id].Specializable) specialized.Add(id);
                    }

                    Assert.IsTrue(ChargenSkillCredits.TryTotal(rules, heritage, trained, specialized, out var total, out var error), error);

                    var factoryAccepts = PlayerFactoryAccepts(group, Classes(trained, specialized), out _);
                    var calculatorAccepts = total <= heritage.SkillCredits;

                    Assert.AreEqual(factoryAccepts, calculatorAccepts, $"heritage {heritage.Id} round {round}: total {total} of {heritage.SkillCredits}");

                    if (factoryAccepts) accepts++; else rejects++;
                }
            }

            // the control: the sample must exercise BOTH outcomes or the agreement above proves nothing
            Assert.IsTrue(accepts > 100 && rejects > 100, $"accepts {accepts}, rejects {rejects}");
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void OverspentPreset_IsRejectedByTheValidator_AndByPlayerFactory()
        {
            RequireDats();

            var rules = Rules();
            var everything = rules.Skills.Where(s => s.Specializable).Select(s => s.Id).ToList();

            var preset = System.Text.Json.Nodes.JsonNode.Parse("""
            { "id": "greedy", "name": "Greedy", "art_key": "greedy", "order": 1, "heritages": [1], "genders": [1], "template_option": 0,
              "attributes": { "strength": 55, "endurance": 55, "coordination": 55, "quickness": 55, "focus": 55, "self": 55 },
              "skills": { "specialized": [], "trained": [] },
              "editable": { "attributes": false, "skills": "none", "appearance": false }, "start_area": 0 }
            """).AsObject();

            var array = new System.Text.Json.Nodes.JsonArray();
            foreach (var id in everything) array.Add(id);
            preset["skills"]["specialized"] = array;

            var result = ChargenPresetValidator.Load(ChargenTestRules.File(preset), rules);

            Assert.AreEqual(0, result.Accepted.Count);
            StringAssert.Contains(result.Rejected[0].Reason, "skills cost");

            Assert.IsFalse(PlayerFactoryAccepts(DatManager.PortalDat.CharGen.HeritageGroups[1], Classes(Array.Empty<int>(), everything), out _));
        }
    }
}
