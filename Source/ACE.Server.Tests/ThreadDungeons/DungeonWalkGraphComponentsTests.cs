using System.Collections.Generic;
using System.Numerics;

using ACE.Server.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>DungeonWalkGraph.Components: the undirected connected components of a dungeon's portal links.</summary>
    [TestClass]
    public class DungeonWalkGraphComponentsTests
    {
        private const uint A = 0x72020100;
        private const uint B = 0x72020101;
        private const uint C = 0x72020102;
        private const uint D = 0x72020103;
        private const uint Lone = 0x72020104;

        private static DungeonWalkGraph.Portal Link(uint from, uint to) => new DungeonWalkGraph.Portal(from, to, new Vector3(1, 2, 3));

        private static DungeonWalkGraph Clusters(params DungeonWalkGraph.Portal[] extra)
        {
            var links = new List<DungeonWalkGraph.Portal> { Link(A, B), Link(B, A), Link(C, D), Link(D, C) };
            links.AddRange(extra);
            return new DungeonWalkGraph(new uint[] { A, B, C, D, Lone }, links);
        }

        [TestMethod]
        public void Two_separate_clusters_are_two_components_and_an_unlinked_cell_is_its_own()
        {
            var parts = Clusters().Components();

            Assert.AreEqual(5, parts.Count, "every cell gets a component");
            Assert.AreEqual(parts[A], parts[B]);
            Assert.AreEqual(parts[C], parts[D]);
            Assert.AreNotEqual(parts[A], parts[C]);
            Assert.AreNotEqual(parts[Lone], parts[A]);
            Assert.AreNotEqual(parts[Lone], parts[C]);

            var distinct = new HashSet<int>(parts.Values);
            Assert.AreEqual(3, distinct.Count);
        }

        [TestMethod]
        public void One_added_link_merges_two_clusters_and_a_one_way_link_is_enough()
        {
            var parts = Clusters(Link(B, C)).Components();

            Assert.AreEqual(parts[A], parts[D], "a one-sided link still joins its two cells");
            Assert.AreNotEqual(parts[Lone], parts[A]);

            var distinct = new HashSet<int>(parts.Values);
            Assert.AreEqual(2, distinct.Count);
        }

        [TestMethod]
        public void Numbering_is_stable_and_follows_the_lowest_cell_id()
        {
            var parts = Clusters().Components();

            Assert.AreEqual(0, parts[A]);
            Assert.AreEqual(1, parts[C]);
            Assert.AreEqual(2, parts[Lone]);

            var again = Clusters().Components();

            foreach (var pair in parts)
                Assert.AreEqual(pair.Value, again[pair.Key]);
        }

        [TestMethod]
        public void A_graph_with_no_links_gives_every_cell_its_own_component_and_an_empty_graph_none()
        {
            var parts = new DungeonWalkGraph(new uint[] { A, B, C }, null).Components();
            Assert.AreEqual(3, new HashSet<int>(parts.Values).Count);

            Assert.AreEqual(0, new DungeonWalkGraph(null, null).Components().Count);
        }
    }
}
