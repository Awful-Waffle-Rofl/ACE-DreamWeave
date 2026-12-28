using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Shard;


namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules schema shape - the account_mule_level table created by
    /// Database/Updates/Shard/2026-12-17-01-Add-Account-Mule-Level.sql.
    ///
    /// Same split as AccountMuleFormSchemaTests: these assertions catch an entity/migration mismatch
    /// at build time, and the expensive half (that the SQL applies twice in a row against a real
    /// MySQL) stays a manual step, because ACE.Server.Tests deliberately has no database.
    /// </summary>
    [TestClass]
    public class AccountMuleLevelSchemaTests
    {
        private const string MigrationFile = "2026-12-17-01-Add-Account-Mule-Level.sql";

        /// <summary>
        /// CLR property name -> the quoted column name plus type the migration must declare. Kept
        /// explicit rather than derived, so adding a property to the entity without adding its column
        /// here fails the equivalence assertion instead of passing silently.
        /// </summary>
        private static readonly Dictionary<string, string> ExpectedColumns = new Dictionary<string, string>
        {
            { "AccountId",          "`account_Id`            int unsigned" },
            { "FormWcid",           "`form_Wcid`             int unsigned" },
            { "Level",              "`level`                 int          NOT NULL" },
            { "TotalXp",            "`total_Xp`              bigint unsigned NOT NULL" },
            { "MonsterKills",       "`monster_Kills`         int unsigned NOT NULL" },
            { "DuelKills",          "`duel_Kills`            int unsigned NOT NULL" },
            { "LastCharacterGuid",  "`last_Character_Guid`   int unsigned NOT NULL" },
            { "LastCharacterName",  "`last_Character_Name`   varchar(255) NOT NULL" },
            { "UpdatedUnixTime",    "`updated_Unix_Time`     double       NOT NULL" },
        };

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "Database", "Updates", "Shard")))
                dir = dir.Parent;

            Assert.IsNotNull(dir, $"Could not find Database/Updates/Shard by walking up from {AppContext.BaseDirectory}");

            return dir.FullName;
        }

        private static string MigrationText()
        {
            var path = Path.Combine(RepoRoot(), "Database", "Updates", "Shard", MigrationFile);
            Assert.IsTrue(File.Exists(path), $"migration file missing: {path}");
            return File.ReadAllText(path);
        }

        private static string Normalize(string s) => Regex.Replace(s, @"\s+", " ");

        private static Type ResultType()
            => typeof(ValueTuple<,>).MakeGenericType(typeof(bool), typeof(List<>).MakeGenericType(EntityType()));

        private static Type EntityType()
        {
            var t = typeof(ShardDbContext).Assembly.GetType("ACE.Database.Models.Shard.AccountMuleLevel");
            Assert.IsNotNull(t, "ACE.Database.Models.Shard.AccountMuleLevel is missing");
            return t;
        }

        [TestMethod]
        public void Migration_CreatesTheTable_Idempotently()
        {
            var sql = MigrationText();

            StringAssert.Contains(sql, "CREATE TABLE IF NOT EXISTS `account_mule_level`", "missing idempotent create for account_mule_level");

            Assert.IsFalse(sql.Contains("DROP TABLE"), "a shard migration must never DROP");
            Assert.IsFalse(Regex.IsMatch(sql, @"CREATE TABLE\s+`"), "every CREATE TABLE must be IF NOT EXISTS");
            Assert.IsFalse(Regex.IsMatch(sql, @"\bALTER\s+TABLE\b", RegexOptions.IgnoreCase), "no unguarded ALTER TABLE");
        }

        [TestMethod]
        public void Migration_ContainsNoTransactionControl()
        {
            var sql = MigrationText();

            // The boot patcher runs the file as one command; explicit transaction control in it is
            // never needed for a single CREATE TABLE IF NOT EXISTS and invites a half-applied state.
            Assert.IsFalse(Regex.IsMatch(sql, @"\bBEGIN\b", RegexOptions.IgnoreCase), "migration must not contain BEGIN");
            Assert.IsFalse(Regex.IsMatch(sql, @"\bSTART\s+TRANSACTION\b", RegexOptions.IgnoreCase), "migration must not contain START TRANSACTION");
        }

        [TestMethod]
        public void Migration_DeclaresNoForeignKey()
        {
            Assert.IsFalse(MigrationText().Contains("FOREIGN KEY"),
                "account_mule_level takes no FK - a deleted character must not cascade away an account's mule levels");
        }

        [TestMethod]
        public void Migration_HasCompositePrimaryKeyAndLevelIndex()
        {
            var sql = Normalize(MigrationText());

            StringAssert.Contains(sql, "PRIMARY KEY (`account_Id`, `form_Wcid`)", "composite primary key (account_Id, form_Wcid) missing");
            StringAssert.Contains(sql, "KEY `idx_account_mule_level_level` (`level`)", "index on level missing");
        }

        [TestMethod]
        public void Entity_ColumnNamesMatchTheMigration()
        {
            var sql = Normalize(MigrationText());
            var entity = EntityType();

            var clrProperties = entity
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .ToList();

            CollectionAssert.AreEquivalent(ExpectedColumns.Keys.ToList(), clrProperties,
                "AccountMuleLevel's CLR properties and the expected column map have diverged");

            foreach (var pair in ExpectedColumns)
                StringAssert.Contains(sql, Normalize(pair.Value), $"migration does not declare {pair.Value} for {pair.Key}");

            Assert.AreEqual(typeof(ulong), entity.GetProperty("TotalXp").PropertyType, "total_Xp is BIGINT UNSIGNED");
            Assert.AreEqual(typeof(int), entity.GetProperty("Level").PropertyType, "level is signed INT");
            Assert.AreEqual(typeof(double), entity.GetProperty("UpdatedUnixTime").PropertyType);

            Assert.IsNotNull(typeof(ShardDbContext).GetProperty("AccountMuleLevel", BindingFlags.Public | BindingFlags.Instance),
                "ShardDbContext.AccountMuleLevel DbSet is missing");
        }

        [TestMethod]
        public void Configure_IsRegisteredInOnModelCreatingPartial_AndMapsKeyAndIndex()
        {
            // Without this registration the DbSet still compiles and every query against it throws at
            // runtime; ACE.Server.Tests never builds a model, so the guard reads the source text.
            var partial = File.ReadAllText(Path.Combine(RepoRoot(), "Source", "ACE.Database", "Models", "Shard", "BiotaPropertiesPositionPartial.cs"));
            StringAssert.Contains(partial, "ConfigureAccountMuleLevel(modelBuilder)",
                "ConfigureAccountMuleLevel is not called from ShardDbContext.OnModelCreatingPartial");

            var model = Normalize(File.ReadAllText(Path.Combine(RepoRoot(), "Source", "ACE.Database", "Models", "Shard", "AccountMuleLevelPartial.cs")));
            StringAssert.Contains(model, "entity.HasKey(e => new { e.AccountId, e.FormWcid })", "composite key not configured");
            StringAssert.Contains(model, "entity.HasIndex(e => e.Level, \"idx_account_mule_level_level\")", "level index not configured");
            StringAssert.Contains(model, ".ToTable(\"account_mule_level\")");
        }

        [TestMethod]
        public void DatabaseMethods_ExistWithTheAgreedSignatures_AndOpenNoTransaction()
        {
            var db = typeof(ACE.Database.ShardDatabase);

            var get = db.GetMethod("GetAccountMuleLevels", new[] { typeof(uint) });
            Assert.IsNotNull(get, "GetAccountMuleLevels(uint) missing");
            Assert.AreEqual(ResultType(), get.ReturnType);

            var upsert = db.GetMethod("UpsertAccountMuleLevel", new[] { EntityType() });
            Assert.IsNotNull(upsert, "UpsertAccountMuleLevel(AccountMuleLevel) missing");
            Assert.AreEqual(typeof(bool), upsert.ReturnType);

            var boardType = typeof(ShardDbContext).Assembly.GetType("ACE.Database.MuleBoard");
            Assert.IsNotNull(boardType, "ACE.Database.MuleBoard enum missing");
            Assert.IsTrue(boardType.IsEnum && boardType.IsPublic);
            CollectionAssert.AreEquivalent(new[] { "MonsterKills", "DuelKills", "Level" }, Enum.GetNames(boardType));

            var top = db.GetMethod("GetTopAccountMuleLevels", new[] { boardType, typeof(int) });
            Assert.IsNotNull(top, "GetTopAccountMuleLevels(MuleBoard, int) missing");
            Assert.AreEqual(ResultType(), top.ReturnType);

            var src = File.ReadAllText(Path.Combine(RepoRoot(), "Source", "ACE.Database", "ShardDatabase_AccountMuleLevel.cs"));
            Assert.IsFalse(src.Contains("BeginTransaction"), "no user-initiated EF transaction (MySqlRetryingExecutionStrategy refuses it)");
            StringAssert.Contains(src, "ON DUPLICATE KEY UPDATE");
        }
    }
}
