using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ACE.Server.TestYourMight;
using ACE.Server.WorldEvents;

namespace ACE.Server.Tests.TestYourMight
{
    [TestClass]
    public class TymRosterTests
    {
        private static readonly ISet<string> NoExempt = new HashSet<string>();

        private static TymCandidate C(uint guid, uint acct, string ip) => new TymCandidate(guid, acct, ip, ip);

        [TestMethod]
        public void SecondCharacterOnSameAccount_IsRefused_FirstArrivalKeepsPlace()
        {
            var admitted = TymRoster.Admit(new[] { C(1, 5, "1.1.1.1"), C(2, 5, "2.2.2.2") }, new HashSet<uint> { 1, 2 },
                NoExempt, true, true, out var refused);
            CollectionAssert.AreEqual(new uint[] { 1 }, admitted.ToArray());
            Assert.AreEqual(1, refused.Count);
            Assert.AreEqual(2u, refused[0].Guid);
            Assert.AreEqual(ClaimDenial.AlreadyClaimedAccount, refused[0].Why);
        }

        [TestMethod]
        public void SameHousehold_Refused_UnlessExempt()
        {
            var cands = new[] { C(1, 5, "1.2.3.4"), C(2, 6, "1.2.3.4") };
            var q = new HashSet<uint> { 1, 2 };

            var admitted = TymRoster.Admit(cands, q, NoExempt, true, true, out var refused);
            CollectionAssert.AreEqual(new uint[] { 1 }, admitted.ToArray());
            Assert.AreEqual(ClaimDenial.AlreadyClaimedIp, refused.Single().Why);

            admitted = TymRoster.Admit(cands, q, new HashSet<string> { "1.2.3.4" }, true, true, out refused);
            CollectionAssert.AreEqual(new uint[] { 1, 2 }, admitted.ToArray());
            Assert.AreEqual(0, refused.Count);
        }

        [TestMethod]
        public void NonQualifier_NeverAdmitted()
        {
            var admitted = TymRoster.Admit(new[] { C(1, 5, "1.1.1.1"), C(2, 6, "2.2.2.2") }, new HashSet<uint> { 2 },
                NoExempt, true, true, out var refused);
            CollectionAssert.AreEqual(new uint[] { 2 }, admitted.ToArray());
            Assert.AreEqual(0, refused.Count);
        }

        [TestMethod]
        public void AdminRoster_NullQualifiers_AdmitsAllButStillOnePerAccount()
        {
            var admitted = TymRoster.Admit(new[] { C(1, 5, "1.1.1.1"), C(2, 6, "2.2.2.2"), C(3, 5, "3.3.3.3") }, null,
                NoExempt, true, true, out var refused);
            CollectionAssert.AreEqual(new uint[] { 1, 2 }, admitted.ToArray());
            Assert.AreEqual(3u, refused.Single().Guid);
        }

        [TestMethod]
        public void SharedHouseholdKey_DifferentIps_SecondRefused()
        {
            var admitted = TymRoster.Admit(new[] { new TymCandidate(1, 5, "1.1.1.1", "cluster:x"), new TymCandidate(2, 6, "2.2.2.2", "cluster:x") },
                null, NoExempt, true, true, out var refused);
            CollectionAssert.AreEqual(new uint[] { 1 }, admitted.ToArray());
            Assert.AreEqual(ClaimDenial.AlreadyClaimedIp, refused.Single().Why);
        }

        [TestMethod]
        public void ExemptRawIp_WithSharedHouseholdKey_Admitted()
        {
            var admitted = TymRoster.Admit(new[] { new TymCandidate(1, 5, "1.1.1.1", "cluster:x"), new TymCandidate(2, 6, "2.2.2.2", "cluster:x") },
                null, new HashSet<string> { "2.2.2.2" }, true, true, out var refused);
            CollectionAssert.AreEqual(new uint[] { 1, 2 }, admitted.ToArray());
            Assert.AreEqual(0, refused.Count);
        }

        [TestMethod]
        public void RefusedCandidate_DoesNotClaimItsIpOrAccount()
        {
            // c2 is refused on account 5; its IP must not then block c3.
            var admitted = TymRoster.Admit(new[] { C(1, 5, "1.1.1.1"), C(2, 5, "9.9.9.9"), C(3, 7, "9.9.9.9") }, null,
                NoExempt, true, true, out _);
            CollectionAssert.AreEqual(new uint[] { 1, 3 }, admitted.ToArray());
        }
    }
}
