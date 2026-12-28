using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Database.Models.World;
using ACE.Server.QuestTracker;

using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The creature and NPC names of kill task rows: which name a stamp gets, when they are there, and that the two queries translate.</summary>
    [TestClass]
    public class KillTaskNamesTests
    {
        private static KillTaskCatalog Tasks() => KillTaskCatalog.Of(Catalog(Guide("Hunt", new[]
        {
            Step("start", Stamp("HuntCount"), npc: 5),
            Step("kill", Count("HuntCount", 50), npc: 99),
            Step("return", Stamp("HuntWait"), npc: 6),
        }, Stamp("HuntWait"))));

        [TestMethod]
        public void AStampGetsTheNameMostCreaturesShare_ThenTheShortest()
        {
            var names = KillTaskNames.CreatureByStamp(new[]
            {
                new KillCreatureRow(1, "Shared@note", "Olthoi Soldier"),
                new KillCreatureRow(2, "shared", "Olthoi Soldier"),
                new KillCreatureRow(3, "Shared", "Olthoi"),
                new KillCreatureRow(4, "Tied", "Longer Name"),
                new KillCreatureRow(5, "Tied", "Short"),
                new KillCreatureRow(6, " ", "Nobody"),
            });

            Assert.AreEqual("Olthoi Soldier", names["Shared"]);
            Assert.AreEqual("Short", names["tied"]);
            Assert.AreEqual(2, names.Count);
        }

        [TestMethod]
        public void TheNamesAreThereOnlyOnceRead_AndTheStepNpcsAreTheFirstAndLast()
        {
            IReadOnlyCollection<uint> asked = null;
            var names = new KillTaskNames(Tasks(), wcids =>
            {
                asked = wcids;
                return (new[] { new KillCreatureRow(1, "HuntCount", "Drudge") }, new Dictionary<int, string> { [6] = "Taker" });
            });

            Assert.IsNull(names.Creature("HuntCount"));
            names.Load();

            Assert.IsTrue(names.Ready);
            Assert.AreEqual("Drudge", names.Creature("HuntCount"));
            Assert.AreEqual("Taker", names.Npc(6));
            Assert.IsNull(names.Npc(5));
            CollectionAssert.AreEquivalent(new uint[] { 5, 6 }, asked.ToArray());
        }

        [TestMethod]
        public void AFailedRead_LeavesThemEmpty()
        {
            var names = new KillTaskNames(Tasks(), _ => throw new InvalidOperationException("no database"));

            names.Load();

            Assert.IsFalse(names.Ready);
            Assert.IsNull(names.Creature("HuntCount"));
        }

        /// <summary>No server is reached: the provider only has to turn each query into SQL.</summary>
        [TestMethod]
        public void TheQueries_TranslateToSql()
        {
            var options = new DbContextOptionsBuilder<WorldDbContext>()
                .UseMySql("server=127.0.0.1;port=1;user=none;password=none;database=none", new MySqlServerVersion(new System.Version(8, 0, 36)))
                .Options;
            using var context = new WorldDbContext(options);

            var creatures = KillTaskNames.CreatureQuery(context).ToQueryString();
            var npcs = KillTaskNames.NameQuery(context, new List<uint> { 5, 6 }).ToQueryString();

            StringAssert.Contains(creatures, "JOIN");
            StringAssert.Contains(creatures, "weenie_properties_string");
            StringAssert.Contains(npcs, "IN ");
        }
    }
}
