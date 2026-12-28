using System.Collections.Generic;
using System.Linq;

using ACE.Server.AutoTest;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoTest
{
    [TestClass]
    public class AutoTestInvPlanTests
    {
        private static AutoTestInvItem Item(uint guid, uint wcid, bool equipped = false, bool side = false) => new AutoTestInvItem(guid, wcid, equipped, side);

        private static readonly AutoTestInvItem[] Pack =
        {
            Item(1, 100),
            Item(2, 100),
            Item(3, 200),
            Item(4, 300, equipped: true),
            Item(5, 400, side: true),
            Item(6, 500),
        };

        [TestMethod]
        public void Select_NeverTakesEquippedOrSidePacks()
        {
            var (toConsume, kept) = AutoTestInvPlan.Select(Pack, new HashSet<uint>());

            CollectionAssert.AreEqual(new uint[] { 1, 2, 3, 6 }, toConsume.Select(i => i.Guid).ToArray());
            Assert.AreEqual(0, kept);
        }

        [TestMethod]
        public void Select_KeepWcids_AreCountedAndNeverSelected()
        {
            var (toConsume, kept) = AutoTestInvPlan.Select(Pack, new HashSet<uint> { 100, 300, 400 });

            CollectionAssert.AreEqual(new uint[] { 3, 6 }, toConsume.Select(i => i.Guid).ToArray());
            Assert.AreEqual(2, kept, "two pack items of a kept wcid; the equipped and side-pack items are not counted");
        }

        [TestMethod]
        public void Select_ADuplicateGuid_IsTakenOnce()
        {
            var (toConsume, _) = AutoTestInvPlan.Select(new[] { Item(1, 100), Item(1, 100), Item(2, 100) }, null);

            CollectionAssert.AreEqual(new uint[] { 1, 2 }, toConsume.Select(i => i.Guid).ToArray());
        }

        [TestMethod]
        public void Select_NullKeep_KeepsNothing()
        {
            Assert.AreEqual(4, AutoTestInvPlan.Select(Pack, null).ToConsume.Count);
        }

        [TestMethod]
        public void Run_AccountsRemovedKeptAndFailed()
        {
            var consumed = new List<uint>();
            var result = AutoTestInvPlan.Run(Pack, new HashSet<uint> { 200 }, i => { consumed.Add(i.Guid); return i.Guid != 2; });

            CollectionAssert.AreEqual(new uint[] { 1, 2, 6 }, consumed);
            Assert.AreEqual((2, 1, 1), result);
        }

        [TestMethod]
        public void Run_DoesNotConsumeWhatItDoesNotSelect()
        {
            var consumed = new List<uint>();
            AutoTestInvPlan.Run(Pack, new HashSet<uint>(), i => { consumed.Add(i.Guid); return true; });

            CollectionAssert.DoesNotContain(consumed, 4u);
            CollectionAssert.DoesNotContain(consumed, 5u);
        }
    }
}
