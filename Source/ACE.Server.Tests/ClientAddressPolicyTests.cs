using System.Linq;
using System.Net;

using ACE.Server.Entity.RewardClaims;
using ACE.Server.Managers;
using ACE.Server.Managers.Analytics;
using ACE.Server.Network;
using ACE.Server.Tests.Network;
using ACE.Server.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Every per-IP policy reads Session.ClientAddress, the real client behind a trusted relay, never EndPointC2S (the
    /// relay's endpoint). The session here is proxied exactly as the constructor would build it: endpoint
    /// 172.30.0.10:50000 (the relay), ClientAddress 203.0.113.7 (the header's client). Each test is mutation-proven by
    /// reverting its consumer to <c>EndPointC2S?.Address</c>.
    /// </summary>
    [TestClass]
    public class ClientAddressPolicyTests
    {
        private const string ExemptLevelKey = "ip_limit_exempt_access_level";

        private static readonly IPEndPoint RelayEp = new IPEndPoint(IPAddress.Parse("172.30.0.10"), 50000);
        private static readonly IPEndPoint LoopbackRelayEp = new IPEndPoint(IPAddress.Loopback, 50000);
        private static readonly IPAddress Client = IPAddress.Parse("203.0.113.7");

        private static Session Proxied(IPEndPoint relay, IPAddress client)
            => SppSessionGateTests.FakeSession(relay, SimpleProxyProtocolHeader.Create(client, 0, relay.Address, 8080));

        [TestMethod]
        public void HouseholdKey_IsTheClientAddressKey_NotTheRelays()
        {
            var session = Proxied(RelayEp, Client);

            Assert.AreEqual(RewardClaimRules.NormalizeIpKey(Client, false), IpLimitManager.HouseholdKey(session, IpLimitManager.HouseholdLists.Empty));
            Assert.AreNotEqual(RewardClaimRules.NormalizeIpKey(RelayEp.Address, false), IpLimitManager.HouseholdKey(session, IpLimitManager.HouseholdLists.Empty));
        }

        [TestMethod]
        public void HouseholdKey_TwoPlayersBehindOneRelay_AreTwoHouseholds()
        {
            var a = Proxied(RelayEp, Client);
            var b = Proxied(new IPEndPoint(RelayEp.Address, 50001), IPAddress.Parse("198.51.100.23"));

            Assert.AreNotEqual(IpLimitManager.HouseholdKey(a, IpLimitManager.HouseholdLists.Empty), IpLimitManager.HouseholdKey(b, IpLimitManager.HouseholdLists.Empty));
        }

        [TestMethod]
        public void IsExempt_ALoopbackRelay_DoesNotExemptItsPlayers()
        {
            WithExemptLevelDisabled(() =>
            {
                Assert.IsFalse(IpLimitManager.IsExempt(Proxied(LoopbackRelayEp, Client)), "a relay on loopback would exempt every browser player");
            });
        }

        [TestMethod]
        public void IsExempt_ALoopbackClient_IsStillExempt()
        {
            WithExemptLevelDisabled(() =>
            {
                // local dev: relay and client both on loopback (SimpleProxyProtocolHeader only allows this from a loopback relay)
                Assert.IsTrue(IpLimitManager.IsExempt(Proxied(LoopbackRelayEp, IPAddress.Loopback)));
                // and a native loopback client, unchanged
                Assert.IsTrue(IpLimitManager.IsExempt(SppSessionGateTests.FakeSession(LoopbackRelayEp, null)));
            });
        }

        [TestMethod]
        public void PuzzleKey_IsKeyedByTheClient()
        {
            var session = Proxied(RelayEp, Client);

            Assert.AreEqual(ThreadPuzzleIpKey.For(Client, 0, null, IpLimitManager.HouseholdLists.Empty), ThreadPuzzleIpKey.For(session, IpLimitManager.HouseholdLists.Empty));
            Assert.AreNotEqual(ThreadPuzzleIpKey.For(RelayEp.Address, 0, null, IpLimitManager.HouseholdLists.Empty), ThreadPuzzleIpKey.For(session, IpLimitManager.HouseholdLists.Empty));
        }

        [TestMethod]
        public void AnalyticsSessionRow_RecordsTheClient()
        {
            AnalyticsManager.SetEnabledForTests(true);
            AnalyticsManager.ResetSessionQueueForTests();
            try
            {
                AnalyticsManager.RecordSessionLogin(Proxied(RelayEp, Client), 0x50000001, "Wren");

                CollectionAssert.AreEqual(new byte[] { 203, 0, 113, 7 }, AnalyticsManager.DrainSessionQueueForTests().Single().Ip);
            }
            finally
            {
                AnalyticsManager.SetEnabledForTests(false);
                AnalyticsManager.ResetSessionQueueForTests();
            }
        }

        [TestMethod]
        public void ClientAddressText_ShowsTheRelayOnlyWhenProxied()
        {
            Assert.AreEqual("203.0.113.7 via proxy 172.30.0.10:50000", Proxied(RelayEp, Client).ClientAddressText);

            var native = SppSessionGateTests.FakeSession(new IPEndPoint(IPAddress.Parse("192.0.2.44"), 61000), null);
            Assert.AreEqual("192.0.2.44", native.ClientAddressText, "byte-identical to the old EndPointC2S.Address display");
            Assert.IsFalse(native.ViaProxy);
            Assert.AreEqual(IPAddress.Parse("192.0.2.44"), native.ClientAddress);
        }

        private static void WithExemptLevelDisabled(System.Action body)
        {
            Assert.IsTrue(PropertyManager.ModifyLong(ExemptLevelKey, -1));
            try
            {
                body();
            }
            finally
            {
                PropertyManager.ModifyLong(ExemptLevelKey, DefaultPropertyManager.DefaultLongProperties[ExemptLevelKey].Item);
            }
        }
    }
}
