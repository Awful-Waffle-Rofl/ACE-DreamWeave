using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Recipe = ACE.Database.Models.World.Recipe;
using RecipeRequirementsInt = ACE.Database.Models.World.RecipeRequirementsInt;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The retail tinker Hammers (Steel, Iron, Granite, Brass, Mahogany, Green Garnet, Velvet; wcids 1008850-1008856): a multi-charge Hammer that stands
    /// in for its material's BAG on the shared retail tinker recipe path. Only two things differ from the bag: the
    /// Source requirement on Structure (92) accepts a Hammer with a charge left, and paying spends one charge instead
    /// of destroying the item. Everything else (recipe, roll, mutation, cap, tinker log) is the bag's.
    ///
    /// A Player cannot be constructed in this harness, so the runtime paths that need one are covered two ways: the
    /// requirement check runs for real through RecipeManager.VerifyRequirements with its failure-message sink
    /// swapped, and the call sites that act on a decision (GetRecipe, GetNewRecipe, CreateDestroyItems,
    /// TryForgeHammer, TinkerLock) are pinned on their source text.
    /// </summary>
    [TestClass]
    public class RetailTinkerHammerTests
    {
        private static uint nextGuid = 0x7A100000;

        private const string NotComplete = "The material is not complete!";

        // (material, skill, hammer wcid, retail bag wcid, retail recipe id) - bags and recipes read off local ace_world 2026-12-03
        private static readonly (MaterialType Material, Skill Skill, uint HammerWcid, uint BagWcid, uint RecipeId)[] Rows =
        {
            (MaterialType.Steel,   Skill.ArmorTinkering,  1008850, 20993, 3860),
            (MaterialType.Iron,    Skill.WeaponTinkering, 1008851, 20986, 3853),
            (MaterialType.Granite, Skill.WeaponTinkering, 1008852, 20985, 3852),
            (MaterialType.Brass,   Skill.WeaponTinkering, 1008853, 21042, 3848),
            (MaterialType.Mahogany, Skill.WeaponTinkering, 1008854, 20988, 3855),
            (MaterialType.GreenGarnet, Skill.MagicItemTinkering, 1008855, 21050, 5202),
            (MaterialType.Velvet, Skill.WeaponTinkering, 1008856, 20994, 3861),
        };

        private static WorldObject Make(uint wcid, string name, MaterialType material, int structure, int maxStructure, int? charges,
            int? itemWorkmanship = null, int? numItems = null)
        {
            var ints = new Dictionary<PropertyInt, int>
            {
                { PropertyInt.ItemType, (int)ItemType.TinkeringMaterial },
                { PropertyInt.MaterialType, (int)material },
                { PropertyInt.Structure, structure },
                { PropertyInt.MaxStructure, maxStructure },
            };

            if (charges.HasValue) ints[PropertyInt.SalvageToolCharges] = charges.Value;
            if (itemWorkmanship.HasValue) ints[PropertyInt.ItemWorkmanship] = itemWorkmanship.Value;
            if (numItems.HasValue) ints[PropertyInt.NumItemsInMaterial] = numItems.Value;

            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                WeenieType = WeenieType.Generic,
                PropertiesInt = ints,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, name } },
            };

            return ACE.Server.Factories.WorldObjectFactory.CreateWorldObject(weenie, new ObjectGuid(nextGuid++));
        }

        private static WorldObject Hammer(MaterialType material, int remaining = 10)
        {
            var row = Rows.First(r => r.Material == material);
            return Make(row.HammerWcid, $"{material} Hammer", material, remaining, 10, 10);
        }

        private static WorldObject Bag(MaterialType material, int structure = 100, int? itemWorkmanship = null, int? numItems = null)
        {
            var row = Rows.First(r => r.Material == material);
            return Make(row.BagWcid, "Salvage", material, structure, 100, null, itemWorkmanship, numItems);
        }

        /// <summary>The retail recipe's one Source requirement, exactly as ace_world carries it on 3860/3853/3852/3848.</summary>
        private static Recipe RetailBagRecipe(params RecipeRequirementsInt[] extra)
        {
            var recipe = new Recipe { Id = 3860 };
            recipe.RecipeRequirementsInt.Add(new RecipeRequirementsInt { Index = (sbyte)RequirementType.Source, Stat = (int)PropertyInt.Structure, Value = 100, Enum = (int)CompareType.LessThan, Message = NotComplete });

            foreach (var e in extra)
                recipe.RecipeRequirementsInt.Add(e);

            return recipe;
        }

        /// <summary>Runs the real per-object requirement check, capturing failure messages instead of sending them.</summary>
        private static bool VerifySource(Recipe recipe, WorldObject source, out List<string> messages)
        {
            var captured = new List<string>();
            var saved = RecipeManager.RequirementFailureSink;

            try
            {
                RecipeManager.RequirementFailureSink = (player, msg) => captured.Add(msg);
                var ok = RecipeManager.VerifyRequirements(recipe, null, source, RequirementType.Source);
                messages = captured;
                return ok;
            }
            finally
            {
                RecipeManager.RequirementFailureSink = saved;
            }
        }

        // ---------------- the MaterialTable rows ----------------

        [TestMethod]
        public void MaterialTable_CarriesTheSevenRetailRows()
        {
            foreach (var row in Rows)
            {
                Assert.IsTrue(SalvageForge.MaterialTable.TryGetValue(row.Material, out var info), $"{row.Material} is a forge material");
                Assert.AreEqual(row.Skill, info.Skill, $"{row.Material} skill");
                Assert.AreEqual(row.HammerWcid, info.HammerWcid, $"{row.Material} Hammer wcid");
                Assert.IsTrue(info.RetailRecipe, $"{row.Material} runs the retail recipe");
            }

            foreach (var material in new[] { MaterialType.TigerEye, MaterialType.Obsidian, MaterialType.Tourmaline, MaterialType.Amethyst, MaterialType.Serpentine, MaterialType.GreenJade })
                Assert.IsFalse(SalvageForge.MaterialTable[material].RetailRecipe, $"{material} keeps its own fork system");

            Assert.AreEqual(13, SalvageForge.MaterialTable.Count);
        }

        // ---------------- recipe source wcid ----------------

        [TestMethod]
        public void RecipeSourceWcid_StandIn_ResolvesToItsBag()
        {
            foreach (var row in Rows)
            {
                var hammer = Hammer(row.Material);

                Assert.IsTrue(RetailTinkerHammer.IsStandIn(hammer), $"{row.Material} Hammer is a stand-in");
                Assert.AreEqual(row.BagWcid, RetailTinkerHammer.RecipeSourceWcid(hammer), $"{row.Material} Hammer resolves to bag {row.BagWcid}");
            }
        }

        [TestMethod]
        public void RecipeSourceWcid_TheBagsResolveToTheirRetailRecipes()
        {
            // Steel, Iron, Granite and Velvet dispatch through SourceToRecipe; Brass, Mahogany and Green Garnet are literal ids in
            // GetNewRecipe's own cases.
            var literal = new[] { MaterialType.Brass, MaterialType.Mahogany, MaterialType.GreenGarnet };
            foreach (var row in Rows.Where(r => !literal.Contains(r.Material)))
                Assert.AreEqual(row.RecipeId, RecipeManager.SourceToRecipe[(WeenieClassName)row.BagWcid], $"{row.Material} bag recipe");

            Assert.AreEqual(WeenieClassName.W_MATERIALBRASS_CLASS, (WeenieClassName)21042);
            Assert.AreEqual(WeenieClassName.W_MATERIALMAHOGANY_CLASS, (WeenieClassName)20988);
            Assert.AreEqual(WeenieClassName.W_MATERIALGREENGARNET_CLASS, (WeenieClassName)21050);
            Assert.AreEqual(WeenieClassName.W_MATERIALVELVET_CLASS, (WeenieClassName)20994);
            var recipeNew = PooledLootSourceText.Read("Source/ACE.Server/Managers/RecipeManager_New.cs");
            StringAssert.Contains(recipeNew, "GetCachedRecipe(3848)");
            StringAssert.Contains(recipeNew, "GetCachedRecipe(3855)");
            StringAssert.Contains(recipeNew, "GetCachedRecipe(5202)");
        }

        [TestMethod]
        public void RecipeSourceWcid_NonStandIns_KeepTheirOwnWcid()
        {
            var bag = Bag(MaterialType.Steel);
            Assert.IsFalse(RetailTinkerHammer.IsStandIn(bag), "an ordinary bag is not a stand-in");
            Assert.AreEqual(20993u, RetailTinkerHammer.RecipeSourceWcid(bag));

            var jade = Make(1008001, "Green Jade Hammer", MaterialType.GreenJade, 10, 10, 10);
            Assert.IsFalse(RetailTinkerHammer.IsStandIn(jade), "a fork-system Hammer is not a retail stand-in");
            Assert.AreEqual(1008001u, RetailTinkerHammer.RecipeSourceWcid(jade));

            var pine = Make(1008899, "Pine Thing", MaterialType.Pine, 10, 10, 10);
            Assert.IsFalse(RetailTinkerHammer.IsStandIn(pine), "a tool of a material with no MaterialTable row is not a stand-in");

            Assert.IsFalse(RetailTinkerHammer.IsStandIn(null));
            Assert.AreEqual(0u, RetailTinkerHammer.RecipeSourceWcid(null));
        }

        // ---------------- the Source requirement ----------------

        [TestMethod]
        public void Requirement_StandInWithOneCharge_Passes()
        {
            Assert.IsTrue(VerifySource(RetailBagRecipe(), Hammer(MaterialType.Steel, remaining: 1), out var messages));
            Assert.AreEqual(0, messages.Count);

            Assert.IsTrue(VerifySource(RetailBagRecipe(), Hammer(MaterialType.Brass, remaining: 10), out _));
        }

        /// <summary>The Mahogany, Green Garnet and Velvet Hammers: judged by charge, never by Structure >= 100, and refused with none left.</summary>
        [DataTestMethod]
        [DataRow(MaterialType.Mahogany, 20988u)]
        [DataRow(MaterialType.GreenGarnet, 21050u)]
        [DataRow(MaterialType.Velvet, 20994u)]
        public void MahoganyGreenGarnetAndVelvetHammers_StandInForTheirBag_JudgedByCharge(MaterialType material, uint bagWcid)
        {
            var hammer = Hammer(material, remaining: 1);

            Assert.IsTrue(RetailTinkerHammer.IsStandIn(hammer), $"{material} Hammer is a stand-in");
            Assert.AreEqual(bagWcid, RetailTinkerHammer.RecipeSourceWcid(hammer), $"{material} Hammer resolves to bag {bagWcid}");
            Assert.IsTrue(RetailTinkerHammer.ReplacesRequirement(hammer, RequirementType.Source, (int)PropertyInt.Structure, out var passes), $"{material} Hammer replaces the Structure requirement");
            Assert.IsTrue(passes, $"{material} Hammer with a charge left passes");
            Assert.IsTrue(RetailTinkerHammer.ReplacesRequirement(Hammer(material, remaining: 0), RequirementType.Source, (int)PropertyInt.Structure, out var passesEmpty));
            Assert.IsFalse(passesEmpty, $"{material} Hammer with no charge fails");

            Assert.IsTrue(VerifySource(RetailBagRecipe(), hammer, out var messages), $"{material} Hammer with one charge passes");
            Assert.AreEqual(0, messages.Count);

            Assert.IsFalse(VerifySource(RetailBagRecipe(), Hammer(material, remaining: 0), out var refused), $"{material} Hammer with no charge is refused");
            CollectionAssert.AreEqual(new[] { NotComplete }, refused);

            // the same material as an ordinary bag still needs Structure >= 100
            Assert.IsFalse(RetailTinkerHammer.IsStandIn(Bag(material)));
            Assert.IsFalse(VerifySource(RetailBagRecipe(), Bag(material, structure: 10), out _));
        }

        [TestMethod]
        public void Requirement_StandInWithNoCharges_IsRefusedWithTheRecipeMessage()
        {
            Assert.IsFalse(VerifySource(RetailBagRecipe(), Hammer(MaterialType.Iron, remaining: 0), out var messages));
            CollectionAssert.AreEqual(new[] { NotComplete }, messages);
        }

        /// <summary>REGRESSION: the shared retail path must still judge an ordinary bag on Structure >= 100.</summary>
        [TestMethod]
        public void Requirement_OrdinaryBag_StillNeedsStructure100()
        {
            Assert.IsTrue(VerifySource(RetailBagRecipe(), Bag(MaterialType.Steel, structure: 100), out var full));
            Assert.AreEqual(0, full.Count);

            Assert.IsFalse(VerifySource(RetailBagRecipe(), Bag(MaterialType.Steel, structure: 99), out var partial), "a partial bag stays refused");
            CollectionAssert.AreEqual(new[] { NotComplete }, partial);

            // a bag carrying only ten units of Structure is NOT rescued by looking like a Hammer's count
            Assert.IsFalse(VerifySource(RetailBagRecipe(), Bag(MaterialType.Granite, structure: 10), out _));
        }

        [TestMethod]
        public void Requirement_StandIn_SkipsOnlyTheStructureRequirement()
        {
            // a second Source requirement on another stat still applies to the Hammer
            var extra = new RecipeRequirementsInt { Index = (sbyte)RequirementType.Source, Stat = (int)PropertyInt.Value, Value = 1, Enum = (int)CompareType.LessThan, Message = "needs value" };

            Assert.IsFalse(VerifySource(RetailBagRecipe(extra), Hammer(MaterialType.Steel), out var messages));
            CollectionAssert.AreEqual(new[] { "needs value" }, messages);
        }

        [TestMethod]
        public void Requirement_TargetSideStructure_IsNeverSkipped()
        {
            var recipe = new Recipe { Id = 1 };
            recipe.RecipeRequirementsInt.Add(new RecipeRequirementsInt { Index = (sbyte)RequirementType.Target, Stat = (int)PropertyInt.Structure, Value = 100, Enum = (int)CompareType.LessThan, Message = NotComplete });

            var saved = RecipeManager.RequirementFailureSink;
            try
            {
                var captured = new List<string>();
                RecipeManager.RequirementFailureSink = (player, msg) => captured.Add(msg);
                Assert.IsFalse(RecipeManager.VerifyRequirements(recipe, null, Hammer(MaterialType.Steel), RequirementType.Target));
                CollectionAssert.AreEqual(new[] { NotComplete }, captured);
            }
            finally
            {
                RecipeManager.RequirementFailureSink = saved;
            }
        }

        // ---------------- paying ----------------

        /// <summary>
        /// The decision CreateDestroyItems branches on: a stand-in pays through SalvageTool.TryConsume (one charge), an
        /// ordinary bag through DestroyItem (destroyed whole, as before). Pinned together with the call site below.
        /// </summary>
        [TestMethod]
        public void Payment_BagIsDestroyed_StandInSpendsACharge()
        {
            Assert.IsFalse(RetailTinkerHammer.IsStandIn(Bag(MaterialType.Iron)), "an ordinary bag takes the DestroyItem branch");
            Assert.IsTrue(RetailTinkerHammer.IsStandIn(Hammer(MaterialType.Iron, remaining: 7)), "a Hammer takes the charge branch");

            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Managers/RecipeManager.cs"),
                "public static HashSet<uint> CreateDestroyItems(");

            var decision = body.IndexOf("RetailTinkerHammer.IsStandIn(source)", StringComparison.Ordinal);
            var charge = body.IndexOf("SalvageTool.TryConsume(player, source,", StringComparison.Ordinal);
            var destroy = body.IndexOf("DestroyItem(player, recipe, source,", StringComparison.Ordinal);

            Assert.IsTrue(decision >= 0, "CreateDestroyItems must branch on RetailTinkerHammer.IsStandIn(source)");
            Assert.IsTrue(charge > decision, "the stand-in branch pays with SalvageTool.TryConsume");
            Assert.IsTrue(destroy > decision, "the bag branch still calls DestroyItem on the source");
            StringAssert.Contains(body, "SalvageTool.GetChargeMessage(");
        }

        // ---------------- wiring pins ----------------

        [TestMethod]
        public void Wiring_GetRecipe_KeysTheCookbookOnTheRecipeSourceWcid()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Managers/RecipeManager.cs"),
                "public static Recipe GetRecipe(Player player, WorldObject source, WorldObject target)");

            StringAssert.Contains(body, "GetCachedCookbook(RetailTinkerHammer.RecipeSourceWcid(source), target.WeenieClassId)");
        }

        [TestMethod]
        public void Wiring_GetNewRecipe_ReadsOneSourceWcid()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Managers/RecipeManager_New.cs"),
                "public static Recipe GetNewRecipe(Player player, WorldObject source, WorldObject target)");

            StringAssert.Contains(body, "var sourceWcid = RetailTinkerHammer.RecipeSourceWcid(source);");
            Assert.IsFalse(body.Contains("source.WeenieClassId"), "every source-wcid read in GetNewRecipe must go through sourceWcid");
            StringAssert.Contains(body, "switch ((WeenieClassName)sourceWcid)");
        }

        [TestMethod]
        public void Wiring_VerifyRequirements_UsesTheStandInAllowance()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Managers/RecipeManager.cs"),
                "public static bool VerifyRequirements(Recipe recipe, Player player, WorldObject obj, RequirementType reqType)");

            StringAssert.Contains(body, "RetailTinkerHammer.ReplacesRequirement(obj, reqType, requirement.Stat, out var standInPasses)");
        }

        [TestMethod]
        public void Wiring_TinkerLock_CookbookRowKeyedOnTheRecipeSourceWcid()
        {
            var text = PooledLootSourceText.Read("Source/ACE.Server/Entity/TinkerLock.cs");

            Assert.IsFalse(text.Contains("HasCookbookRow(source.WeenieClassId"), "TinkerLock must key cook_book on RecipeSourceWcid");
            Assert.AreEqual(2, Regex.Matches(text, Regex.Escape("HasCookbookRow(RetailTinkerHammer.RecipeSourceWcid(source), target.WeenieClassId)")).Count);
        }

        // ---------------- forge workmanship ----------------

        [TestMethod]
        public void Forge_StandInWorkmanship_IsTheWeightedMeanOfTheBagsSpent()
        {
            var bags = new[]
            {
                Bag(MaterialType.Steel, itemWorkmanship: 60, numItems: 10),   // 6.0
                Bag(MaterialType.Steel, itemWorkmanship: 70, numItems: 10),   // 7.0
            };

            // 130 / 20 = 6.5, rounded away from zero like a full bag -> 7 * 20
            Assert.IsTrue(RetailTinkerHammer.ForgedWorkmanship(bags, out var itemWorkmanship, out var numItems));
            Assert.AreEqual(140, itemWorkmanship);
            Assert.AreEqual(20, numItems);

            var hammer = Hammer(MaterialType.Steel);
            Assert.IsTrue(RetailTinkerHammer.StampForgedWorkmanship(hammer, bags));
            Assert.AreEqual(7.0f, hammer.Workmanship.Value, 1e-6, "the getter reads 7 off the stamp");
            Assert.AreEqual(140, hammer.ItemWorkmanship, "and the Structure-based legacy rewrite did not fire");
            Assert.AreEqual(20, hammer.GetProperty(PropertyInt.NumItemsInMaterial));
        }

        [TestMethod]
        public void Forge_StandInWorkmanship_WeightsByItemCount()
        {
            var bags = new[]
            {
                Bag(MaterialType.Iron, itemWorkmanship: 10 * 90, numItems: 90),   // 10.0 over 90 items
                Bag(MaterialType.Iron, itemWorkmanship: 1 * 10, numItems: 10),    // 1.0 over 10 items
            };

            // weighted: 910 / 100 = 9.1 -> 9; an unweighted mean of the two bags would be 5.5 -> 6
            Assert.IsTrue(RetailTinkerHammer.ForgedWorkmanship(bags, out var itemWorkmanship, out var numItems));
            Assert.AreEqual(900, itemWorkmanship);
            Assert.AreEqual(100, numItems);
        }

        [TestMethod]
        public void Forge_BagsWithNoWorkmanship_LeaveTheAuthoredValue()
        {
            var hammer = Make(1008850, "Steel Hammer", MaterialType.Steel, 10, 10, 10, itemWorkmanship: 5);

            Assert.IsFalse(RetailTinkerHammer.StampForgedWorkmanship(hammer, new[] { Bag(MaterialType.Steel), Bag(MaterialType.Steel) }));
            Assert.AreEqual(5, hammer.ItemWorkmanship);
            Assert.IsNull(hammer.GetProperty(PropertyInt.NumItemsInMaterial));
        }

        [TestMethod]
        public void Wiring_TryForgeHammer_StampsRetailRowsBeforePlacing()
        {
            var text = PooledLootSourceText.Read("Source/ACE.Server/Entity/SalvageForge.cs");
            var body = PooledLootSourceText.MethodBody(text,
                "Func<WorldObject, HammerOverflowResult> overflow, out string message, out bool overflowed)");

            var create = body.IndexOf("WorldObjectFactory.CreateNewWorldObject(info.HammerWcid)", StringComparison.Ordinal);
            var stamp = body.IndexOf("RetailTinkerHammer.StampForgedWorkmanship(hammer, toConsume)", StringComparison.Ordinal);
            var place = body.IndexOf("player.TryCreateInInventoryWithNetworking(hammer)", StringComparison.Ordinal);

            Assert.IsTrue(create >= 0 && stamp > create && place > stamp, "create, stamp, then place");
            StringAssert.Contains(body.Substring(create, stamp - create), "info.RetailRecipe");
        }

        // ---------------- forge refuses a missing Hammer weenie ----------------

        /// <summary>
        /// The bags are spent before the Hammer is created, so a Hammer weenie missing from the world database (code
        /// deployed ahead of content) must be refused BEFORE anything is consumed. Driven with a null Player: the guard
        /// must return before the method touches the player at all, which is also what proves nothing was spent.
        /// </summary>
        [TestMethod]
        public void Forge_MissingHammerWeenie_IsRefusedBeforeAnyBagIsConsumed()
        {
            var saved = SalvageForge.HammerWeenieExists;

            try
            {
                foreach (var info in SalvageForge.MaterialTable.Values)
                {
                    var asked = new List<uint>();
                    SalvageForge.HammerWeenieExists = wcid => { asked.Add(wcid); return false; };

                    var bag = Make(9000000 + (uint)info.Material, "Salvage", info.Material, 100, 100, null);
                    var afterBagsConsumedRan = false;

                    var forged = SalvageForge.TryForgeHammer(null, bag, info, 7, () => { afterBagsConsumedRan = true; return true; }, out var message);

                    Assert.IsFalse(forged, $"{info.DisplayName}: refused");
                    Assert.AreEqual("The forge cannot make that Hammer yet.", message, $"{info.DisplayName}: message");
                    CollectionAssert.AreEqual(new[] { info.HammerWcid }, asked, $"{info.DisplayName}: asked about its own Hammer wcid");
                    Assert.IsFalse(afterBagsConsumedRan, $"{info.DisplayName}: the post-consume step never ran");
                    Assert.AreEqual(100, (int?)bag.Structure, $"{info.DisplayName}: the bag is untouched");
                }
            }
            finally
            {
                SalvageForge.HammerWeenieExists = saved;
            }
        }

        // ---------------- TinkerLock behaves for a Hammer exactly as for its bag ----------------

        [TestMethod]
        public void TinkerLock_StandIn_AsksTheSameCookbookPairAndGetsTheSameVerdictAsItsBag()
        {
            var savedCookbook = TinkerLock.HasCookbookRow;

            try
            {
                PropertyManager.ModifyBool("weapon_mods_enabled", true);
                PropertyManager.ModifyBool("equipment_mods_enabled", true);

                foreach (var rowExists in new[] { false, true })
                {
                    var target = Make(9100000, "Locked Breastplate", MaterialType.Iron, 1, 1, null);
                    target.SetProperty(PropertyBool.TinkerLocked, true);

                    var hammerPairs = new List<(uint, uint)>();
                    TinkerLock.HasCookbookRow = (src, tgt) => { hammerPairs.Add((src, tgt)); return rowExists; };
                    var hammerVerdict = TinkerLock.IsRefused(Hammer(MaterialType.Steel), target);

                    var bagPairs = new List<(uint, uint)>();
                    TinkerLock.HasCookbookRow = (src, tgt) => { bagPairs.Add((src, tgt)); return rowExists; };
                    var bagVerdict = TinkerLock.IsRefused(Bag(MaterialType.Steel), target);

                    Assert.IsTrue(hammerPairs.Count > 0, "the lock consulted cook_book for the Hammer");
                    CollectionAssert.AreEqual(bagPairs, hammerPairs, $"row={rowExists}: same (source, target) pairs");
                    Assert.IsTrue(hammerPairs.All(p => p == (20993u, 9100000u)), $"row={rowExists}: keyed on the Steel bag wcid 20993");
                    Assert.AreEqual(bagVerdict, hammerVerdict, $"row={rowExists}: same verdict");
                    Assert.AreEqual(!rowExists, hammerVerdict, $"row={rowExists}: a locked target admits only a cook_book source");
                }
            }
            finally
            {
                TinkerLock.HasCookbookRow = savedCookbook;
                PropertyManager.ModifyBool("weapon_mods_enabled", DefaultPropertyManager.DefaultBooleanProperties["weapon_mods_enabled"].Item);
                PropertyManager.ModifyBool("equipment_mods_enabled", DefaultPropertyManager.DefaultBooleanProperties["equipment_mods_enabled"].Item);
            }
        }

        // ---------------- workmanship is stable as charges are spent ----------------

        /// <summary>
        /// The Workmanship getter rewrites an out-of-range value using Structure, which on a Hammer is the charge count. Neither
        /// an unforged Hammer (5, no NumItemsInMaterial) nor a forged one may move as Structure falls.
        /// </summary>
        [TestMethod]
        public void Workmanship_IsUnchangedAsChargesAreSpent()
        {
            var unforged = Make(1008850, "Steel Hammer", MaterialType.Steel, 10, 10, 10, itemWorkmanship: 5);

            var forged = Hammer(MaterialType.Steel);
            Assert.IsTrue(RetailTinkerHammer.StampForgedWorkmanship(forged, new[]
            {
                Bag(MaterialType.Steel, itemWorkmanship: 60, numItems: 10),
                Bag(MaterialType.Steel, itemWorkmanship: 70, numItems: 10),
            }));

            foreach (var structure in new[] { 10, 5, 1 })
            {
                unforged.Structure = (ushort)structure;
                forged.Structure = (ushort)structure;

                Assert.AreEqual(5.0f, unforged.Workmanship.Value, 1e-6, $"unforged at {structure}");
                Assert.AreEqual(5, unforged.ItemWorkmanship, $"unforged ItemWorkmanship at {structure}");

                Assert.AreEqual(7.0f, forged.Workmanship.Value, 1e-6, $"forged at {structure}");
                Assert.AreEqual(140, forged.ItemWorkmanship, $"forged ItemWorkmanship at {structure}");
            }
        }

        // ---------------- content ----------------

        [TestMethod]
        public void Content_TheSevenHammerWeenies_MatchTheInvariants()
        {
            // TargetType and IconOverlay read off the retail bags (local ace_world, 2026-12-03)
            var expected = new Dictionary<uint, (int Material, int TargetType, string Name, uint Overlay)>
            {
                { 1008850, ((int)MaterialType.Steel,   6,     "Steel Hammer",   0x060026D5) },
                { 1008851, ((int)MaterialType.Iron,    257,   "Iron Hammer",    0x060026CE) },
                { 1008852, ((int)MaterialType.Granite, 257,   "Granite Hammer", 0x060026CD) },
                { 1008853, ((int)MaterialType.Brass,   33025, "Brass Hammer",   0x060026C9) },
                { 1008854, ((int)MaterialType.Mahogany, 256,  "Mahogany Hammer", 0x060026D0) },
                { 1008855, ((int)MaterialType.GreenGarnet, 32768, "Green Garnet Hammer", 0x060026FA) },
                { 1008856, ((int)MaterialType.Velvet,  257,   "Velvet Hammer",  0x060026D6) },
            };

            foreach (var kvp in expected)
            {
                var file = $"Content/sql/weenies/{kvp.Key} {kvp.Value.Name}.sql";
                var sql = PooledLootSourceText.ReadRaw(file);

                StringAssert.Contains(sql, $"VALUES ({kvp.Key}, 'ace{kvp.Key}-", $"{file}: class name");
                StringAssert.Contains(sql, "', 44, '0001-01-01 00:00:00')", $"{file}: WeenieType 44 CraftTool");

                var ints = ParseWeenieInts(sql);

                Assert.AreEqual(1073741824, ints[1], $"{file}: ItemType TinkeringMaterial");
                Assert.AreEqual(524296, ints[16], $"{file}: ItemUseable");
                Assert.AreEqual(1, ints[33], $"{file}: Bonded");
                Assert.AreEqual(10, ints[91], $"{file}: MaxStructure");
                Assert.AreEqual(10, ints[92], $"{file}: Structure");
                Assert.AreEqual(10, ints[9035], $"{file}: SalvageToolCharges");
                Assert.AreEqual(kvp.Value.TargetType, ints[94], $"{file}: TargetType copied from the bag");
                Assert.AreEqual(5, ints[105], $"{file}: ItemWorkmanship");
                Assert.IsFalse(ints.ContainsKey(170), $"{file}: no NumItemsInMaterial (a forged Hammer gets its own)");
                Assert.AreEqual(kvp.Value.Material, ints[131], $"{file}: MaterialType");

                StringAssert.Contains(sql, $"({kvp.Key},   1, '{kvp.Value.Name}')", $"{file}: Name");
                StringAssert.Contains(sql, $"({kvp.Key},  50, 0x{kvp.Value.Overlay:X8})", $"{file}: IconOverlay = the bag's material chip");
                StringAssert.Contains(sql, $"({kvp.Key},   8, 0x06001689)", $"{file}: War Hammer icon");
            }
        }

        [TestMethod]
        public void Content_MahoganyAndGreenGarnetUseText_DescribesTheirOwnTinker()
        {
            var mahogany = PooledLootSourceText.ReadRaw("Content/sql/weenies/1008854 Mahogany Hammer.sql");
            var garnet = PooledLootSourceText.ReadRaw("Content/sql/weenies/1008855 Green Garnet Hammer.sql");

            StringAssert.Contains(mahogany, "missile launcher");
            StringAssert.Contains(mahogany, "4%");
            StringAssert.Contains(garnet, "elemental damage");

            StringAssert.DoesNotMatch(mahogany, new Regex("melee defense"));
            StringAssert.DoesNotMatch(garnet, new Regex("melee defense"));
        }

        [TestMethod]
        public void Content_VelvetUseText_DescribesItsOwnTinker()
        {
            var sql = PooledLootSourceText.ReadRaw("Content/sql/weenies/1008856 Velvet Hammer.sql");
            var use = Regex.Match(sql, @"\(1008856,\s+14, '((?:[^']|'')*)'\)").Groups[1].Value;
            var longDesc = Regex.Match(sql, @"\(1008856,\s+16, '((?:[^']|'')*)'\)").Groups[1].Value;

            StringAssert.Contains(use, "treasure-generated melee weapon");
            StringAssert.Contains(use, "increasing its attack skill bonus by 1%");
            StringAssert.Contains(use, "full bag of velvet salvage");
            StringAssert.Contains(longDesc, "ten bags'' worth of velvet salvage");
            StringAssert.Contains(longDesc, "ordinary velvet tinker");

            StringAssert.DoesNotMatch(use + longDesc, new Regex("brass|melee defense", RegexOptions.IgnoreCase));
        }

        private static Dictionary<int, int> ParseWeenieInts(string sql)
        {
            sql = Regex.Replace(sql, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);

            var start = sql.IndexOf("`weenie_properties_int`", StringComparison.Ordinal);
            Assert.IsTrue(start >= 0, "no weenie_properties_int block");

            var end = sql.IndexOf(';', start);
            var block = end < 0 ? sql.Substring(start) : sql.Substring(start, end - start);

            var result = new Dictionary<int, int>();
            foreach (Match m in Regex.Matches(block, @"\(\s*\d+\s*,\s*(\d+)\s*,\s*(-?\d+)\s*\)"))
                result[int.Parse(m.Groups[1].Value)] = int.Parse(m.Groups[2].Value);

            return result;
        }
    }
}
