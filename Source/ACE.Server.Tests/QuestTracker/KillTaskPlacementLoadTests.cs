using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;

using ACE.Database.Models.World;
using ACE.Server.QuestTracker;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The one grouped read of many NPCs' placements. The queries are real EF queries on the world context; an interceptor answers them in
    /// place of a server, so they are counted as they would be sent.
    /// </summary>
    [TestClass]
    public class KillTaskPlacementLoadTests
    {
        private sealed class NoConnection : DbConnectionInterceptor
        {
            public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
                => InterceptionResult.Suppress();

            public override InterceptionResult ConnectionClosing(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
                => InterceptionResult.Suppress();
        }

        private sealed class Answers : DbCommandInterceptor
        {
            public readonly List<string> Sql = new();

            /// <summary>Base landblock_instance rows the grouped read is answered with: wcid and cell.</summary>
            public readonly List<(uint Wcid, uint Cell)> Placed = new();

            /// <summary>landblock_instance_realm rows it is answered with.</summary>
            public readonly List<(uint Wcid, ushort Realm, uint Cell)> RealmPlaced = new();

            public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
            {
                var sql = command.CommandText;
                Sql.Add(sql);
                var table = new DataTable();

                if (sql.Contains("`landblock_instance` AS", StringComparison.Ordinal) && !sql.Contains("weenie_properties_generator", StringComparison.Ordinal))
                {
                    table.Columns.Add("weenie_Class_Id", typeof(uint));
                    table.Columns.Add("obj_Cell_Id", typeof(uint));

                    foreach (var name in new[] { "x", "y", "z", "ax", "ay", "az", "aw" })
                        table.Columns.Add(name, typeof(float));

                    foreach (var (wcid, cell) in Placed)
                        table.Rows.Add(wcid, cell, 1f, 2f, 3f, 0f, 0f, 0f, 1f);
                }
                else if (sql.Contains("`landblock_instance_realm` AS", StringComparison.Ordinal) && !sql.Contains("weenie_properties_generator", StringComparison.Ordinal))
                {
                    table.Columns.Add("weenie_Class_Id", typeof(uint));
                    table.Columns.Add("realm_id", typeof(ushort));
                    table.Columns.Add("obj_Cell_Id", typeof(uint));

                    foreach (var name in new[] { "x", "y", "z", "ax", "ay", "az", "aw" })
                        table.Columns.Add(name, typeof(float));

                    foreach (var (wcid, realm, cell) in RealmPlaced)
                        table.Rows.Add(wcid, realm, cell, 1f, 2f, 3f, 0f, 0f, 0f, 1f);
                }
                else
                    table.Columns.Add("unused", typeof(int));

                return InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader());
            }
        }

        private static WorldDatabaseWcidRows Rows(Answers answers)
        {
            var options = new DbContextOptionsBuilder<WorldDbContext>()
                .UseMySql("server=127.0.0.1;port=1;user=none;password=none;database=none", new MySqlServerVersion(new System.Version(8, 0, 36)))
                .AddInterceptors(answers, new NoConnection())
                .Options;

            return new WorldDatabaseWcidRows(() => new WorldDbContext(options));
        }

        private static uint[] ShippedNpcs()
            => KillTaskCatalog.Of(QuestGuideCatalog.Load(ShippedGuides.Folder())).Tasks
                .SelectMany(t => t.Guide.Steps.Select(s => s.Npc ?? 0).Append(t.Guide.Giver?.Wcid ?? 0))
                .Where(w => w > 0).Select(w => (uint)w).Distinct().ToArray();

        [TestMethod]
        public void ManyNpcs_AreOneQueryPerPlacementTable_AndEmptyAnswersAreKept()
        {
            var answers = new Answers();
            var npcs = ShippedNpcs();
            answers.Placed.Add((npcs[0], 0xA9B40021));
            answers.Placed.Add((npcs[0], 0xA9B40022));
            answers.RealmPlaced.Add((npcs[1], 7, 0xA9B40023));
            var rows = Rows(answers);

            rows.PrimeDirect(npcs);

            // Five for the generator snapshot, one per placement table for every npc together.
            Assert.AreEqual(7, answers.Sql.Count);
            Assert.AreEqual(7, rows.QueryCount);

            // Both placement reads are narrowed to the NPCs asked about (an unfiltered one reads the whole table), and the realm one to real realms.
            var grouped = answers.Sql.Where(s => !s.Contains("weenie_properties_generator", StringComparison.Ordinal)
                && s.Contains("`landblock_instance", StringComparison.Ordinal)).ToList();
            Assert.AreEqual(2, grouped.Count);

            foreach (var sql in grouped)
                StringAssert.Matches(sql, new System.Text.RegularExpressions.Regex($@"`weenie_Class_Id` IN \([^)]*\b{npcs[0]}\b"));

            StringAssert.Matches(grouped.Single(s => s.Contains("`landblock_instance_realm`", StringComparison.Ordinal)),
                new System.Text.RegularExpressions.Regex($@"`realm_id` <= {ACE.Server.Realms.LandblockRealmList.MaxRealmId}\b"));

            foreach (var wcid in npcs)
                Assert.AreEqual(wcid == npcs[0] ? 2 : wcid == npcs[1] ? 1 : 0, rows.Direct(wcid).Count, $"wcid {wcid}");

            Assert.AreEqual((ushort?)7, rows.Direct(npcs[1])[0].Place.Realm, "a realm row keeps its realm");
            Assert.IsNull(rows.Direct(npcs[0])[0].Place.Realm, "a base row has none");

            Assert.AreEqual(7, answers.Sql.Count, "no npc is read on its own afterwards, the unplaced ones included");

            rows.PrimeDirect(npcs);
            Assert.AreEqual(7, answers.Sql.Count, "nothing to read twice");
        }

        [TestMethod]
        public void Priming_AnswersEveryNpcAtOnce_AndOneThatFailsHoldsUpNoOther()
        {
            var grouped = new List<uint[]>();
            var placements = WorldWcidPlacements.Gated(
                w => w == 2 ? throw new InvalidOperationException("this one cannot be expanded") : GatedPlacements.Ungated(new[] { new WcidPlacement(w, 0, 0, 0) }),
                _ => false, () => 1000, w => grouped.Add(w.ToArray()));

            placements.Prime(new uint[] { 1, 2, 3 });

            Assert.AreEqual(1, grouped.Count);
            CollectionAssert.AreEquivalent(new uint[] { 1, 2, 3 }, grouped[0]);
            Assert.IsTrue(placements.TryGet(1, out var one) && one.Count == 1, "in at once");
            Assert.IsTrue(placements.TryGet(3, out var three) && three.Count == 1, "in at once");
            Assert.IsFalse(placements.TryGet(2, out _), "the failed one reads as not in, and is retried on its own");

            placements.Prime(new uint[] { 1, 3 });
            Assert.AreEqual(1, grouped.Count, "what is in is not read again");
        }

        [TestMethod]
        public void AFailedGroupedRead_Throws_AndLeavesNothingBehind()
        {
            var placements = WorldWcidPlacements.Gated(w => GatedPlacements.Ungated(Array.Empty<WcidPlacement>()), _ => false, () => 1000,
                _ => throw new InvalidOperationException("no database"));

            Assert.ThrowsExactly<InvalidOperationException>(() => placements.Prime(new uint[] { 1, 2 }));
            Assert.AreEqual(0, placements.CachedCount);
        }
    }
}
