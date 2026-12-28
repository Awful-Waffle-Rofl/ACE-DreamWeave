using System;
using System.Collections.Generic;
using System.Linq;

using ACE.DatLoader.Entity;
using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;
using ACE.Server.Factories;

namespace ACE.Server.WebChargen
{
    /// <summary>
    /// Builds the catalog's <c>rules</c> layer from the portal dat's CharGen and SkillTable. Names and
    /// counts only: nothing here copies an icon id, palette, RGB value or any other dat bytes into the output.
    /// </summary>
    internal static class ChargenRulesBuilder
    {
        /// <summary>The CharacterCreate skill array length PlayerFactory insists on (ClientServerSkillsMismatch otherwise).</summary>
        public const int SkillSlots = 55;

        /// <summary>
        /// The dat marks a skill the creator cannot specialize by an upgrade cost of 999 (Salvaging; the three
        /// tinkering skills carry 1001/1003 against a trained cost of 2/4, which is the same 999 upgrade).
        /// [obs probe of client_portal.dat, 2026-11-28: skills 18, 28, 29, 30 and 40 all have SpecializedCost - TrainedCost = 999]
        /// </summary>
        public const int UnavailableUpgradeCost = 999;

        /// <summary>
        /// <paramref name="skinShadeCount"/> maps a PaletteSet id (SexCG.SkinPalSet) to its palette count, so
        /// this class never reads the dat itself and a test can supply any count. <paramref name="clothingTemplateIds"/>
        /// maps a ClothingTable id to the keys of its ClothingSubPalEffects in the dat's order.
        /// </summary>
        public static ChargenRules Build(CharGen charGen, SkillTable skillTable, Func<uint, int> skinShadeCount, Func<uint, IReadOnlyList<uint>> clothingTemplateIds, bool olthoiDisabled)
        {
            var rules = new ChargenRules
            {
                AttributeMin = (int)PlayerFactory.MinAttributeValue,
                AttributeMax = (int)PlayerFactory.MaxAttributeValue,
                SkillSlots = SkillSlots,
            };

            for (var i = 0; i < SkillSlots; i++)
                rules.Skills.Add(BuildSkill(skillTable, i));

            for (var i = 0; i < charGen.StarterAreas.Count; i++)
                rules.StartAreas.Add(new ChargenStartArea { Index = i, Name = charGen.StarterAreas[i].Name });

            foreach (var group in charGen.HeritageGroups.OrderBy(g => g.Key))
            {
                var heritage = group.Value;

                var row = new ChargenHeritage
                {
                    Id = (int)group.Key,
                    Name = heritage.Name,
                    Enabled = !(olthoiDisabled && IsOlthoi(group.Key)),
                    AttributeCredits = (int)heritage.AttributeCredits,
                    SkillCredits = (int)heritage.SkillCredits,
                    PrimaryStartAreas = heritage.PrimaryStartAreas.ToList(),
                    SecondaryStartAreas = heritage.SecondaryStartAreas.ToList(),
                };

                for (var i = 0; i < heritage.Templates.Count; i++)
                    row.Templates.Add(new ChargenTemplate { Index = i, Name = heritage.Templates[i].Name });

                foreach (var sex in heritage.Genders.OrderBy(g => g.Key))
                {
                    // The server never reads clothing for these heritages (PlayerFactory.Create skips it), so publish none.
                    var clothing = ClothingIgnored(group.Key) ? null : sex.Value;

                    row.Genders.Add(new ChargenGender
                    {
                        Id = sex.Key,
                        Name = sex.Value.Name,
                        Counts = new ChargenAppearanceCounts
                        {
                            HairStyles = sex.Value.HairStyleList.Count,
                            HairColors = sex.Value.HairColorList.Count,
                            EyeColors = sex.Value.EyeColorList.Count,
                            Eyes = sex.Value.EyeStripList.Count,
                            Noses = sex.Value.NoseStripList.Count,
                            Mouths = sex.Value.MouthStripList.Count,
                            SkinShades = skinShadeCount(sex.Value.SkinPalSet),
                            Headgear = clothing?.HeadgearList.Count ?? 0,
                            Shirts = clothing?.ShirtList.Count ?? 0,
                            Pants = clothing?.PantsList.Count ?? 0,
                            Footwear = clothing?.FootwearList.Count ?? 0,
                        },
                        ClothingColorIds = new ChargenClothingColorIds
                        {
                            Headgear = ColorIds(clothing, clothing?.HeadgearList, clothingTemplateIds),
                            Shirts = ColorIds(clothing, clothing?.ShirtList, clothingTemplateIds),
                            Pants = ColorIds(clothing, clothing?.PantsList, clothingTemplateIds),
                            Footwear = ColorIds(clothing, clothing?.FootwearList, clothingTemplateIds),
                        },
                    });
                }

                for (var i = 0; i < SkillSlots; i++)
                {
                    if (!rules.Skills[i].Trainable)
                        continue;

                    var (trained, specialize) = PlayerFactory.ResolveSkillCosts(skillTable.SkillBaseHash[(uint)i], heritage.Skills, i);
                    row.SkillCosts.Add(new ChargenSkillCost { Skill = i, Trained = trained, Specialize = specialize });
                }

                rules.Heritages.Add(row);
            }

            return rules;
        }

        /// <summary>
        /// For each garment style, the palette template ids retail's creator offers: the keys of that garment's
        /// ClothingTable.ClothingSubPalEffects, in the dat's order, that are also in the sex's ClothingColorsList
        /// (CharGenState::StoreColorInformation, which dreamweave-web's storeColorInformation mirrors).
        /// </summary>
        private static List<List<int>> ColorIds(SexCG sex, List<GearCG> garments, Func<uint, IReadOnlyList<uint>> clothingTemplateIds)
        {
            var result = new List<List<int>>();

            if (sex == null || garments == null)
                return result;

            foreach (var garment in garments)
                result.Add(clothingTemplateIds(garment.ClothingTable).Where(sex.ClothingColorsList.Contains).Select(id => (int)id).ToList());

            return result;
        }

        /// <summary>Heritages whose clothing PlayerFactory.Create never reads: Gear Knights (pcap verified) and both Olthoi (the whole block is skipped).</summary>
        internal static bool ClothingIgnored(uint heritageId)
            => heritageId == (uint)HeritageGroup.Gearknight || IsOlthoi(heritageId);

        internal static ChargenSkill BuildSkill(SkillTable skillTable, int id)
        {
            var known = skillTable.SkillBaseHash.TryGetValue((uint)id, out var skill);

            // The dat's ChargenUse is 1 on every skill the retail creator lists and 0 on the ten retired skills
            // AddRetiredSkills appends with zero costs (Axe, Bow, ...). PlayerFactory itself would accept a
            // retired skill for 0 credits; the catalog never offers one.
            var trainable = known && skill.ChargenUse != 0;

            var name = known && !string.IsNullOrEmpty(skill.Name) ? skill.Name : ((Skill)id).ToSentence();

            return new ChargenSkill
            {
                Id = id,
                Name = name,
                Trainable = trainable,
                // Table-derived on purpose: a heritage's SkillCG override changes what a skill COSTS, not whether the creator
                // lets it be specialized (retail's UI keys off the SkillTable's costs). Pinned by ChargenRulesBuilderTests.
                Specializable = trainable && skill.UpgradeCostFromTrainedToSpecialized > 0 && skill.UpgradeCostFromTrainedToSpecialized < UnavailableUpgradeCost,
            };
        }

        private static bool IsOlthoi(uint heritageId) => heritageId == (uint)HeritageGroup.Olthoi || heritageId == (uint)HeritageGroup.OlthoiAcid;
    }
}
