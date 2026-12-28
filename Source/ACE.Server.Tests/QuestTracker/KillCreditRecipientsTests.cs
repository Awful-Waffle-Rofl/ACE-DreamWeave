using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Who earns a kill for the quest tracker: the damagers (a pet's owner for a pet), plus every fellow of one in range, each once.
    /// The reference is Creature.OnDeath_HandleKillTask without its fellow_kt_killer gate.
    /// </summary>
    [TestClass]
    public class KillCreditRecipientsTests
    {
        private sealed class P
        {
            public readonly string Name;
            public P(string name) => Name = name;
            public override string ToString() => Name;
        }

        private static readonly P Alice = new("alice"), Bob = new("bob"), Cara = new("cara"), Dan = new("dan");

        private static Func<P, IEnumerable<P>> Fellowship(params (P, P[])[] map)
            => p => map.Where(m => m.Item1 == p).SelectMany(m => m.Item2).ToList();

        private static string Names(IEnumerable<P> ps) => string.Join(",", ps.Select(p => p.Name));

        [TestMethod]
        public void ADamagerIsCredited()
        {
            var r = KillCreditRecipients.Resolve(new[] { (Alice, 10f) }, Fellowship());

            Assert.AreEqual("alice", Names(r));
        }

        [TestMethod]
        public void ADamagerWithNoDamage_IsNotCredited_AndNeitherAreItsFellows()
        {
            var r = KillCreditRecipients.Resolve(new[] { (Alice, 0f) }, Fellowship((Alice, new[] { Bob })));

            Assert.AreEqual("", Names(r));
        }

        [TestMethod]
        public void AFellowInRange_IsCredited_WhetherOrNotTheDamagerIsTrackingTheGuide()
        {
            // nothing here knows who is tracking: the recipient list is the same either way, and each one is judged on its own primary later
            var r = KillCreditRecipients.Resolve(new[] { (Alice, 10f) }, Fellowship((Alice, new[] { Bob, Cara })));

            Assert.AreEqual("alice,bob,cara", Names(r));
        }

        [TestMethod]
        public void ADamagerWhoIsAlsoAnotherDamagersFellow_IsCreditedOnce()
        {
            var r = KillCreditRecipients.Resolve(new[] { (Alice, 10f), (Bob, 5f) },
                Fellowship((Alice, new[] { Bob }), (Bob, new[] { Alice, Cara })));

            Assert.AreEqual("alice,bob,cara", Names(r));
        }

        [TestMethod]
        public void ANonPlayerDamager_IsSkipped_AndAPetsOwnerIsTheCreditedPlayer()
        {
            // the caller resolves a pet to its owner; a damage row that is neither a player nor a pet arrives as null
            var r = KillCreditRecipients.Resolve(new[] { (null as P, 50f), (Dan, 3f) }, Fellowship());

            Assert.AreEqual("dan", Names(r));
        }

        [TestMethod]
        public void AFellowOutOfRange_IsNotCredited()
        {
            // WithinRange returned only Cara: Bob is in the fellowship but not close enough
            var r = KillCreditRecipients.Resolve(new[] { (Alice, 10f) }, Fellowship((Alice, new[] { Cara })));

            Assert.AreEqual("alice,cara", Names(r));
        }

        [TestMethod]
        public void NoFellowship_IsFine()
        {
            Assert.AreEqual("alice", Names(KillCreditRecipients.Resolve(new[] { (Alice, 1f) }, p => null)));
            Assert.AreEqual("alice", Names(KillCreditRecipients.Resolve(new[] { (Alice, 1f) }, null)));
        }
    }
}
