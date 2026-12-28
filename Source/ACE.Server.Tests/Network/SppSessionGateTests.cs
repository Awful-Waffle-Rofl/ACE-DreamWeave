using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using ACE.Server.Network;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Network
{
    /// <summary>
    /// The Simple Proxy Protocol mismatch rules (SppSessionGate), the reply-header choice, and source pins that the three
    /// NetworkManager routing sites actually consult the gate. Sessions stay keyed by the relay's endpoint, so a packet
    /// that matches the endpoint but names a different client must be dropped.
    /// </summary>
    [TestClass]
    public class SppSessionGateTests
    {
        private static readonly IPEndPoint RelayEp = new IPEndPoint(IPAddress.Parse("172.30.0.10"), 50000);
        private static readonly IPAddress Alice = IPAddress.Parse("203.0.113.7");
        private static readonly IPAddress Bob = IPAddress.Parse("198.51.100.23");

        private static SimpleProxyProtocolHeader HeaderFor(IPAddress client) => SimpleProxyProtocolHeader.Create(client, 0, RelayEp.Address, 8080);

        [TestMethod]
        public void ProxiedSession_SameClient_Passes()
        {
            Assert.IsTrue(SppSessionGate.SameClient(Alice, true, HeaderFor(Alice), RelayEp));
        }

        [TestMethod]
        public void ProxiedSession_DifferentClient_IsDropped()
        {
            Assert.IsFalse(SppSessionGate.SameClient(Alice, true, HeaderFor(Bob), RelayEp));
        }

        [TestMethod]
        public void ProxiedSession_PacketWithoutHeader_IsDropped()
        {
            Assert.IsFalse(SppSessionGate.SameClient(Alice, true, null, RelayEp));
        }

        [TestMethod]
        public void PlainSession_PacketWithHeader_IsDropped()
        {
            Assert.IsFalse(SppSessionGate.SameClient(RelayEp.Address, false, HeaderFor(RelayEp.Address), RelayEp));
        }

        [TestMethod]
        public void PlainSession_ReducesToTheEndpointAddressMatch()
        {
            var native = new IPEndPoint(IPAddress.Parse("192.0.2.44"), 61000);
            Assert.IsTrue(SppSessionGate.SameClient(native.Address, false, null, native));
            Assert.IsTrue(SppSessionGate.SameClient(native.Address, false, null, new IPEndPoint(native.Address, 1)), "the port is the caller's check, as before");
            Assert.IsFalse(SppSessionGate.SameClient(native.Address, false, null, new IPEndPoint(Bob, native.Port)));
        }

        [TestMethod]
        public void SessionOverload_ReadsTheSessionsClientAndProxiedness()
        {
            var session = FakeSession(RelayEp, HeaderFor(Alice));

            Assert.IsTrue(SppSessionGate.SameClient(session, HeaderFor(Alice), RelayEp));
            Assert.IsFalse(SppSessionGate.SameClient(session, HeaderFor(Bob), RelayEp));
            Assert.IsFalse(SppSessionGate.SameClient(session, null, RelayEp));
            Assert.IsFalse(SppSessionGate.SameClient((Session)null, HeaderFor(Alice), RelayEp));
        }

        [TestMethod]
        public void Describe_IsTheBareEndpointWhenNotProxied()
        {
            Assert.AreEqual(RelayEp.ToString(), SppSessionGate.Describe(RelayEp, null));
            Assert.AreEqual("203.0.113.7 via proxy 172.30.0.10:50000", SppSessionGate.Describe(RelayEp, HeaderFor(Alice)));
        }

        [TestMethod]
        public void ReplyHeader_IsC2SUntilTheS2CEndpointExists_ThenS2C()
        {
            var c2s = HeaderFor(Alice);
            var s2c = HeaderFor(Alice);

            Assert.AreSame(c2s, NetworkSession.ReplyProxyHeader(false, c2s, null));
            Assert.AreSame(c2s, NetworkSession.ReplyProxyHeader(false, c2s, s2c));
            Assert.AreSame(s2c, NetworkSession.ReplyProxyHeader(true, c2s, s2c));
            Assert.AreSame(c2s, NetworkSession.ReplyProxyHeader(true, c2s, null), "a proxied reply never goes out header-less");
            Assert.IsNull(NetworkSession.ReplyProxyHeader(true, null, null));
            Assert.IsNull(NetworkSession.ReplyProxyHeader(false, null, null));
        }

        // ---------------------------------------------------------------- consumer pins

        private static string ProcessPacketBody()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/Network/Managers/NetworkManager.cs");
            return PooledLootSourceText.MethodBody(source, "public static void ProcessPacket(ConnectionListener connectionListener, ClientPacket packet, IPEndPoint endPoint, int dataSize, SimpleProxyProtocolHeader proxyHeader = null)");
        }

        [TestMethod]
        public void NetworkManager_NoSppWorkRunsPerPacket_BeforeTheListenerBranch()
        {
            // With TrustedProxyAddresses empty there must be no new per-packet work: the source text (an
            // endPoint.ToString() allocation) is built only in the LoginRequest branch and the two cold mismatch logs.
            var body = ProcessPacketBody();
            var firstBranch = body.IndexOf("if (connectionListener.ListenerEndpoint.Port == ConfigManager.Config.Server.Network.Port + 1)", System.StringComparison.Ordinal);
            Assert.IsTrue(firstBranch > 0, "the listener-port branch moved; update this pin");

            var prologue = body.Substring(0, firstBranch);
            Assert.IsFalse(prologue.Contains("Describe("), "SppSessionGate.Describe runs for every packet");
            Assert.IsFalse(prologue.Contains("ClientAddress"), "client-address work runs for every packet");

            Assert.AreEqual(3, Regex.Matches(body, @"SppSessionGate\.Describe\(").Count, "Describe: the LoginRequest source, plus the two mismatch log lines");

            var login = body.IndexOf("if (packet.Header.HasFlag(PacketHeaderFlags.LoginRequest))", System.StringComparison.Ordinal);
            var source = body.IndexOf("var source = SppSessionGate.Describe(endPoint, proxyHeader);", System.StringComparison.Ordinal);
            Assert.IsTrue(login > 0 && source > login, "the source text is built inside the LoginRequest branch");
            StringAssert.Matches(body, new Regex(@"log\.DebugFormat\(""ConnectResponse from \{0\} dropped\. The session has client IP \{1\}\."", SppSessionGate\.Describe\(endPoint, proxyHeader\), session\.ClientAddressText\);"));
            StringAssert.Matches(body, new Regex(@"log\.DebugFormat\(""Session for Id \{0\} has client IP \{1\} but packet is from \{2\}"", packet\.Header\.Id, session\.ClientAddressText, SppSessionGate\.Describe\(endPoint, proxyHeader\)\);"));
        }

        [TestMethod]
        public void NetworkManager_ConnectResponse_IsGatedBeforeTheS2CEndpointIsSet()
        {
            var body = ProcessPacketBody();

            StringAssert.Matches(body, new Regex(@"if \(session != null && !SppSessionGate\.SameClient\(session, proxyHeader, endPoint\)\)\s*\{\s*log\.DebugFormat\(""ConnectResponse from"));
            StringAssert.Matches(body, new Regex(@"else if \(session != null\)\s*\{\s*session\.SetS2CEndpoint\(endPoint, proxyHeader\);"));
            // the endpoint-address match stays
            StringAssert.Contains(body, "k.EndPointC2S.Address.Equals(endPoint.Address)");
        }

        [TestMethod]
        public void NetworkManager_LoginRequest_IsGatedOnAnExistingEndpoint_AndUsesTheClientAddressForTheCap()
        {
            var body = ProcessPacketBody();

            StringAssert.Contains(body, "var clientAddress = proxyHeader?.ClientAddress ?? endPoint.Address;");
            StringAssert.Contains(body, "AllowUnlimitedSessionsFromIPAddresses.Contains(clientAddress.ToString())");
            StringAssert.Contains(body, "GetSessionEndpointTotalByAddressCount(clientAddress)");
            StringAssert.Matches(body, new Regex(@"var session = FindOrCreateSession\(connectionListener, endPoint, proxyHeader\);\s*if \(session != null && !SppSessionGate\.SameClient\(session, proxyHeader, endPoint\)\)"));
            Assert.AreEqual(5, Regex.Matches(body, @"SendLoginRequestReject\(connectionListener, endPoint, proxyHeader, CharacterError\.").Count, "every login rejection carries the header");
            Assert.AreEqual(0, Regex.Matches(body, @"SendLoginRequestReject\(connectionListener, endPoint, CharacterError").Count);
        }

        [TestMethod]
        public void NetworkManager_SessionPacket_NeedsTheEndpointAndTheClient()
        {
            var body = ProcessPacketBody();

            StringAssert.Matches(body, new Regex(@"if \(!session\.EndPointC2S\.Equals\(endPoint\)\)\s*log\.DebugFormat\(""Session for Id \{0\} has IP \{1\} but packet has IP \{2\}"", packet\.Header\.Id, session\.EndPointC2S, endPoint\);\s*else if \(!SppSessionGate\.SameClient\(session, proxyHeader, endPoint\)\)\s*log\.DebugFormat\([^;]*\);\s*else\s*session\.ProcessPacket\(packet, dataSize\);"));
        }

        [TestMethod]
        public void NetworkManager_TempRejectSession_AndNewSessions_AreBuiltWithTheHeader()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/Network/Managers/NetworkManager.cs");

            StringAssert.Contains(source, "var tempSession = new Session(connectionListener, endPoint, (ushort)(sessionMap.Length + 1), ServerId, proxyHeader);");
            StringAssert.Contains(source, "session = new Session(connectionListener, endPoint, i, ServerId, proxyHeader);");
            StringAssert.Contains(source, "ipAddresses.Add(s.ClientAddress);");
            StringAssert.Contains(source, "if (s != null && Equals(s.ClientAddress, address))");
        }

        [TestMethod]
        public void ConnectionListener_UnwrapsBeforeUnpack_AndPassesTheAcPacketSize()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/Network/ConnectionListener.cs");
            var body = PooledLootSourceText.MethodBody(source, "private void OnDataReceive(IAsyncResult result)");

            var metrics = body.IndexOf("ServerMetrics.BytesReceived.Add(dataSize);", System.StringComparison.Ordinal);
            var unwrap = body.IndexOf("SimpleProxyProtocolHeader.TryUnwrap(buffer, dataSize, ipEndpoint.Address, trustedProxies, out var proxyHeader)", System.StringComparison.Ordinal);
            var unpack = body.IndexOf("packet.Unpack(buffer, packetSize, offset)", System.StringComparison.Ordinal);

            Assert.IsTrue(metrics >= 0 && unwrap > metrics && unpack > unwrap, "wire size recorded, then unwrap, then Unpack");
            StringAssert.Contains(body, "var packetSize = dataSize - offset;");
            StringAssert.Contains(body, "NetworkManager.ProcessPacket(this, packet, ipEndpoint, packetSize, proxyHeader);");
            StringAssert.Contains(body, "SimpleProxyProtocolDrops.Note(verdict, ipEndpoint, dataSize);");
        }

        internal static Session FakeSession(IPEndPoint endPoint, SimpleProxyProtocolHeader header)
        {
            var session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));

            void Set(string property, object value)
            {
                var field = typeof(Session).GetField($"<{property}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(field, $"Session.{property} is no longer an auto-property; update this fake");
                field.SetValue(session, value);
            }

            // exactly what the constructor does
            Set("EndPointC2S", endPoint);
            Set("ProxyHeaderC2S", header);
            Set("ClientAddress", header?.ClientAddress ?? endPoint?.Address);
            return session;
        }
    }
}
