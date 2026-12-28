using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A recipe and the cook_book rows that point at it must be ONE content unit (Discord "Blood-Thirst Stone not working",
    /// 2026-12-10).
    ///
    /// cook_book.recipe_Id is a FOREIGN KEY to recipe.id with ON DELETE CASCADE (constraint cookbook_recipe), so a unit that
    /// runs DELETE FROM recipe also deletes every cook_book row of that recipe. The content applier skips a unit whose blob
    /// the content_apply_ledger already holds, so when only the recipe file changes (the 2026-11-21 Epic -> Legendary
    /// correction) only the recipe file is re-applied: the cascade removes the rows and the unchanged cook_book unit is
    /// skipped. The 2026-12-08 prod snapshot held recipes 1005468, 1005469 and 1005490 with the Legendary spells and none
    /// of their 16 cook_book rows, so TinkerLock (an exact (source, target) cook_book pair is the only way past a locked
    /// target) refused the Blood-Thirst, Spirit-Thirst and Defender stones on every Bluespire weapon.
    ///
    /// The model here is deliberately the applier's: parse the units' DELETE/INSERT statements, apply them all in a state
    /// (comments stripped, FK cascade on recipe delete), then re-apply ONE recipe-deleting unit alone and demand that no
    /// cook_book row of its recipes is lost.
    /// </summary>
    [TestClass]
    public class CookbookRecipeUnitTests
    {
        // Recipe units whose cook_book rows still live in other units (the same latent defect: they lose their rows the
        // first time their recipe file changes). Pre-existing and not part of this fix; a ratchet: the entry must keep
        // failing the invariant (so merging one forces its removal here) and nothing new may be added.
        private static readonly string[] KnownLatentRecipeUnits =
        {
            "MLSlayerGemAunRecipe.sql",
            "MLSlayerGemCarenziRecipe.sql",
            "MLSlayerGemSiraluunRecipe.sql",
            "MLSlayerGemGromnieRecipe.sql",
            "ImperilOther8Recipe.sql",
        };

        private const uint BloodThirstStone = 1005460;
        private const uint SpiritThirstStone = 1005461;
        private const uint DefenderStone = 1005493;

        private sealed class Row
        {
            public long Id;
            public long RecipeId;
            public uint Source;
            public uint Target;
        }

        private sealed class Unit
        {
            public string Name;
            public List<(long Lo, long Hi)> RecipeDeletes = new List<(long, long)>();
            public List<(long Lo, long Hi)> CookbookDeletes = new List<(long, long)>();
            public List<Row> Rows = new List<Row>();
        }

        // ---- helpers ----

        private static string FindContentDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "Content");

                if (Directory.Exists(candidate) && Directory.Exists(Path.Combine(candidate, "sql", "recipes")))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail($"Could not locate the repo's Content/ directory by walking up from {AppContext.BaseDirectory}.");
            return null;
        }

        private static string StripComments(string sql)
        {
            sql = Regex.Replace(sql, @"/\*.*?\*/", " ", RegexOptions.Singleline);
            return Regex.Replace(sql, @"(?m)^\s*--.*$", "");
        }

        private static List<(long Lo, long Hi)> ParseDeletes(string sql, string table)
        {
            var result = new List<(long, long)>();
            var pattern = @"DELETE\s+FROM\s+`?" + table + @"`?\s+WHERE\s+`?id`?\s*(?:BETWEEN\s+(\d+)\s+AND\s+(\d+)|=\s*(\d+)|IN\s*\(([^)]*)\))";

            foreach (Match m in Regex.Matches(sql, pattern, RegexOptions.IgnoreCase))
            {
                if (m.Groups[1].Success)
                    result.Add((long.Parse(m.Groups[1].Value), long.Parse(m.Groups[2].Value)));
                else if (m.Groups[3].Success)
                    result.Add((long.Parse(m.Groups[3].Value), long.Parse(m.Groups[3].Value)));
                else
                    foreach (Match n in Regex.Matches(m.Groups[4].Value, @"\d+"))
                        result.Add((long.Parse(n.Value), long.Parse(n.Value)));
            }

            return result;
        }

        private static List<Unit> LoadUnits()
        {
            var units = new List<Unit>();
            var sqlDir = Path.Combine(FindContentDir(), "sql");

            foreach (var file in Directory.GetFiles(sqlDir, "*.sql", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
            {
                var sql = StripComments(File.ReadAllText(file).Replace("\r\n", "\n"));

                var unit = new Unit
                {
                    Name = Path.GetFileName(file),
                    RecipeDeletes = ParseDeletes(sql, "recipe"),
                    CookbookDeletes = ParseDeletes(sql, "cook_book"),
                };

                foreach (Match insert in Regex.Matches(sql, @"INSERT\s+INTO\s+`?cook_book`?\s*\(([^)]*)\)\s*VALUES(.*?);", RegexOptions.IgnoreCase | RegexOptions.Singleline))
                {
                    var cols = insert.Groups[1].Value.Split(',').Select(c => c.Trim(' ', '`', '\n').ToLowerInvariant()).ToList();
                    int iId = cols.IndexOf("id"), iRecipe = cols.IndexOf("recipe_id"), iSource = cols.IndexOf("source_w_c_i_d"), iTarget = cols.IndexOf("target_w_c_i_d");

                    Assert.IsTrue(iId >= 0 && iRecipe >= 0 && iSource >= 0 && iTarget >= 0, $"{unit.Name}: cook_book INSERT column list not understood: {insert.Groups[1].Value}");

                    foreach (Match tuple in Regex.Matches(insert.Groups[2].Value, @"\(([^()]*)\)"))
                    {
                        var parts = tuple.Groups[1].Value.Split(',').Select(p => p.Trim()).ToArray();
                        Assert.AreEqual(cols.Count, parts.Length, $"{unit.Name}: cook_book tuple '{tuple.Value}' does not match its column list.");

                        unit.Rows.Add(new Row
                        {
                            Id = long.Parse(parts[iId]),
                            RecipeId = long.Parse(parts[iRecipe]),
                            Source = uint.Parse(parts[iSource]),
                            Target = uint.Parse(parts[iTarget]),
                        });
                    }
                }

                if (unit.RecipeDeletes.Count > 0 || unit.CookbookDeletes.Count > 0 || unit.Rows.Count > 0)
                    units.Add(unit);
            }

            return units;
        }

        private static bool InAny(IEnumerable<(long Lo, long Hi)> ranges, long id) => ranges.Any(r => r.Lo <= id && id <= r.Hi);

        /// <summary>The applier's effect on cook_book: DELETE FROM recipe cascades to its rows, DELETE FROM cook_book removes by id, INSERT adds.</summary>
        private static void Apply(Dictionary<long, Row> cookbook, Unit unit)
        {
            foreach (var id in cookbook.Where(kv => InAny(unit.RecipeDeletes, kv.Value.RecipeId) || InAny(unit.CookbookDeletes, kv.Key)).Select(kv => kv.Key).ToList())
                cookbook.Remove(id);

            foreach (var row in unit.Rows)
                cookbook[row.Id] = row;
        }

        /// <summary>Full apply (recipe-deleting units first, so a split cook_book unit survives the cascade), then re-apply ONE recipe unit alone.</summary>
        private static (Dictionary<long, Row> Before, Dictionary<long, Row> After) ReapplyAlone(List<Unit> units, Unit reapplied)
        {
            var state = new Dictionary<long, Row>();

            foreach (var unit in units.Where(u => u.RecipeDeletes.Count > 0).Concat(units.Where(u => u.RecipeDeletes.Count == 0)))
                Apply(state, unit);

            var before = new Dictionary<long, Row>(state);
            Apply(state, reapplied);
            return (before, state);
        }

        private static List<string> LostRows(List<Unit> units, Unit recipeUnit)
        {
            var (before, after) = ReapplyAlone(units, recipeUnit);

            return before.Values
                .Where(r => InAny(recipeUnit.RecipeDeletes, r.RecipeId) && !after.ContainsKey(r.Id))
                .Select(r => $"cook_book {r.Id} (recipe {r.RecipeId}: {r.Source} -> {r.Target})")
                .ToList();
        }

        // ---- the invariant ----

        [TestMethod]
        public void ReapplyingARecipeUnitAlone_LosesNoCookbookRow_ExceptTheKnownLatentOnes()
        {
            var units = LoadUnits();
            var recipeUnits = units.Where(u => u.RecipeDeletes.Count > 0).ToList();

            Assert.IsTrue(recipeUnits.Count >= 10, $"expected to model at least 10 recipe-deleting units, found {recipeUnits.Count}: the parser is not seeing the content.");

            var problems = new List<string>();

            foreach (var unit in recipeUnits.Where(u => !KnownLatentRecipeUnits.Contains(u.Name)))
            {
                var lost = LostRows(units, unit);

                if (lost.Count > 0)
                    problems.Add($"{unit.Name}: re-applying it alone (its blob changed, every other unit skipped by the ledger) loses {lost.Count} cook_book row(s) by FK cascade, e.g. {lost[0]}. Put the cook_book rows in the SAME unit as the recipe.");
            }

            Assert.AreEqual(0, problems.Count, string.Join(Environment.NewLine, problems));
        }

        [TestMethod]
        public void KnownLatentRecipeUnits_StillLoseRows_SoTheAllowListShrinksWhenOneIsFixed()
        {
            var units = LoadUnits();
            var stale = new List<string>();

            foreach (var name in KnownLatentRecipeUnits)
            {
                var unit = units.FirstOrDefault(u => u.Name == name);

                if (unit == null)
                {
                    stale.Add($"{name}: no such recipe unit any more - remove it from KnownLatentRecipeUnits.");
                    continue;
                }

                if (LostRows(units, unit).Count == 0)
                    stale.Add($"{name}: no longer loses cook_book rows when re-applied alone - remove it from KnownLatentRecipeUnits.");
            }

            Assert.AreEqual(0, stale.Count, string.Join(Environment.NewLine, stale));
        }

        // ---- the consumer: what TinkerLock receives after the recipe files are re-applied ----

        private static uint nextGuid = 0x7DF00000;

        private static WorldObject Make(uint wcid, string name, WeenieType type, bool locked)
        {
            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                WeenieType = type,
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesBool = locked ? new Dictionary<PropertyBool, bool> { { PropertyBool.TinkerLocked, true } } : new Dictionary<PropertyBool, bool>(),
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, name } },
            };

            return ACE.Server.Factories.WorldObjectFactory.CreateWorldObject(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void BluespireStones_AreAdmittedOnTheirWeapons_AfterTheRecipeUnitsAreReapplied()
        {
            var units = LoadUnits();

            // The deploy that broke prod: every Bluespire recipe unit re-applied on top of the earlier state, nothing else.
            var state = new Dictionary<long, Row>();

            foreach (var unit in units.Where(u => u.RecipeDeletes.Count > 0).Concat(units.Where(u => u.RecipeDeletes.Count == 0)))
                Apply(state, unit);

            foreach (var unit in units.Where(u => u.Name.StartsWith("Bluespire", StringComparison.Ordinal) && u.RecipeDeletes.Count > 0))
                Apply(state, unit);

            var rows = state.Values.ToList();

            var savedCookbook = TinkerLock.HasCookbookRow;

            try
            {
                TinkerLock.HasCookbookRow = (src, tgt) => rows.Any(r => r.Source == src && r.Target == tgt);
                PropertyManager.ModifyBool("weapon_mods_enabled", true);
                PropertyManager.ModifyBool("equipment_mods_enabled", true);

                var bow = 1005450u;
                var casters = new[] { 1005451u, 1005452u, 1005453u };
                var blades = new[] { 1005454u, 1005455u, 1005456u, 1005457u };

                var problems = new List<string>();

                void Expect(uint stoneWcid, string stoneName, uint weaponWcid, bool refused)
                {
                    var stone = Make(stoneWcid, stoneName, WeenieType.CraftTool, false);
                    var weapon = Make(weaponWcid, "Bluespire " + weaponWcid, WeenieType.Generic, true);

                    if (TinkerLock.IsRefused(stone, weapon) != refused)
                        problems.Add($"{stoneName} ({stoneWcid}) on locked weapon {weaponWcid}: expected {(refused ? "refused" : "admitted")}.");
                }

                foreach (var w in new[] { bow }.Concat(blades))
                    Expect(BloodThirstStone, "Blood-Thirst Stone", w, refused: false);

                foreach (var w in casters)
                    Expect(SpiritThirstStone, "Spirit-Thirst Stone", w, refused: false);

                foreach (var w in new[] { bow }.Concat(casters).Concat(blades))
                    Expect(DefenderStone, "Defender Stone", w, refused: false);

                // Controls: each stone stays refused on a role it was never meant for, so the pass above is not "everything is admitted".
                foreach (var w in casters)
                    Expect(BloodThirstStone, "Blood-Thirst Stone", w, refused: true);

                foreach (var w in new[] { bow }.Concat(blades))
                    Expect(SpiritThirstStone, "Spirit-Thirst Stone", w, refused: true);

                Assert.AreEqual(0, problems.Count, string.Join(Environment.NewLine, problems));
            }
            finally
            {
                TinkerLock.HasCookbookRow = savedCookbook;
                PropertyManager.ModifyBool("weapon_mods_enabled", DefaultPropertyManager.DefaultBooleanProperties["weapon_mods_enabled"].Item);
                PropertyManager.ModifyBool("equipment_mods_enabled", DefaultPropertyManager.DefaultBooleanProperties["equipment_mods_enabled"].Item);
            }
        }
    }
}
