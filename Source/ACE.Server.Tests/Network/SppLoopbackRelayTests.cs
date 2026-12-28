using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;

using ACE.Server.Network;
using ACE.Server.Network.Managers;
using ACE.Server.Network.Packets;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Network
{
    /// <summary>
    /// End to end over real loopback UDP sockets, as far as the harness allows: a socket playing the trusted relay sends
    /// a header-wrapped AC packet to a socket playing the C2S listener; the receive seams (TryUnwrap, Unpack at the
    /// offset) accept it; a real Session is built with the header and NetworkSession.SendPacketRaw (the one send site)
    /// replies; the relay receives the reply wrapped in the same header, byte for byte, with the AC packet behind it
    /// identical to an unproxied send. Then the S2C leg: after SetS2CEndpoint with the S2C header, replies leave the S2C
    /// socket wrapped in the S2C header. Retransmits re-enter SendPacketRaw, so they are covered by sending twice.
    /// <para>Not covered here: ConnectionListener.OnDataReceive and NetworkManager.ProcessPacket themselves (they need the
    /// live config, the session map and the auth handler); SppSessionGateTests pins their wiring by source.</para>
    /// </summary>
    [TestClass]
    public class SppLoopbackRelayTests
    {
        private const int Spp = SimpleProxyProtocolHeader.HeaderSize;
        private static readonly IPAddress Client = IPAddress.Parse("203.0.113.7");

        private static readonly FieldInfo ListenersField = typeof(SocketManager).GetField("listeners", BindingFlags.Static | BindingFlags.NonPublic);

        private static (ConnectionListener Listener, Socket Socket) BoundListener()
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            // SocketManager.GetMatchedConnectionListener pairs listeners by IPAddress REFERENCE (==), as production does
            // with one shared host instance, so both listeners take the same IPAddress.Loopback instance.
            var ep = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)socket.LocalEndPoint).Port);

            var listener = new ConnectionListener(IPAddress.Loopback, (uint)ep.Port);
            typeof(ConnectionListener).GetProperty(nameof(ConnectionListener.Socket)).SetValue(listener, socket);
            typeof(ConnectionListener).GetProperty(nameof(ConnectionListener.ListenerEndpoint)).SetValue(listener, ep);
            return (listener, socket);
        }

        private static byte[] Receive(Socket socket, out EndPoint from)
        {
            socket.ReceiveTimeout = 3000;
            var buffer = new byte[2048];
            from = new IPEndPoint(IPAddress.Any, 0);
            var n = socket.ReceiveFrom(buffer, ref from);
            return buffer.Take(n).ToArray();
        }

        private static void SendRaw(Session session, ServerPacket packet)
        {
            var method = typeof(NetworkSession).GetMethod("SendPacketRaw", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(method, "NetworkSession.SendPacketRaw was renamed; update this test");
            method.Invoke(session.Network, new object[] { packet });
        }

        private static PacketOutboundConnectRequest ConnectRequest()
            => new PacketOutboundConnectRequest(1234.5, 0x1122334455667788UL, 1, new byte[] { 1, 2, 3, 4 }, new byte[] { 5, 6, 7, 8 });

        [TestMethod]
        public void RelayRoundTrip_ReplyCarriesTheSameHeader_AndTheSameAcBytes()
        {
            Assert.IsNotNull(ListenersField, "SocketManager.listeners was renamed; update this test");
            var savedListeners = ListenersField.GetValue(null);

            var (c2s, c2sSocket) = BoundListener();
            var (s2c, s2cSocket) = BoundListener();
            using var relay = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            relay.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            try
            {
                ListenersField.SetValue(null, new[] { c2s, s2c });

                // the relay -> C2S: header (client 203.0.113.7, client port 0, as the bridge writes it) + an AC packet
                var headerC2S = SimpleProxyProtocolHeader.Create(Client, 0, IPAddress.Loopback, 8080);
                var headerBytes = new byte[Spp];
                headerC2S.Pack(headerBytes);

                var ac = new byte[512];
                SppPacketOffsetTests.Cleartext().CreateReadyToSendPacket(ac, out var acSize);
                relay.SendTo(headerBytes.Concat(ac.Take(acSize)).ToArray(), c2s.ListenerEndpoint);

                var datagram = Receive(c2sSocket, out var fromEp);
                var from = (IPEndPoint)fromEp;
                var receiveBuffer = new byte[ConnectionListener.ReceiveBufferSize(true)];
                datagram.CopyTo(receiveBuffer, 0);

                var trusted = new HashSet<IPAddress> { IPAddress.Loopback };
                Assert.AreEqual(SimpleProxyProtocolHeader.UnwrapResult.Proxied, SimpleProxyProtocolHeader.TryUnwrap(receiveBuffer, datagram.Length, from.Address, trusted, out var received));
                Assert.AreEqual(Client, received.ClientAddress);

                var inbound = new ClientPacket();
                Assert.IsTrue(inbound.Unpack(receiveBuffer, datagram.Length - Spp, Spp));
                Assert.IsTrue(inbound.VerifyCRC(null));

                // the session, exactly as FindOrCreateSession would build it
                var session = new Session(c2s, from, 1, NetworkManager.ServerId, received);
                Assert.AreEqual(Client, session.ClientAddress);
                Assert.AreEqual(from, session.EndPointC2S);
                Assert.IsTrue(session.ViaProxy);

                // C2S reply, twice (the second is what a retransmit does)
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var packet = ConnectRequest();
                    SendRaw(session, packet);

                    var reply = Receive(relay, out var replyFrom);
                    Assert.AreEqual(c2s.ListenerEndpoint.Port, ((IPEndPoint)replyFrom).Port, "before the S2C endpoint exists, replies leave the C2S socket");
                    Assert.AreEqual(Convert.ToHexString(headerBytes), Convert.ToHexString(reply, 0, Spp), "the reply echoes the C2S header byte for byte");

                    var unproxied = ConnectRequest();
                    var expected = new byte[512];
                    unproxied.CreateReadyToSendPacket(expected, out var expectedSize);
                    Assert.AreEqual(Convert.ToHexString(expected, 0, expectedSize), Convert.ToHexString(reply, Spp, reply.Length - Spp), "the AC packet behind the header is what an unproxied send writes");

                    // (ClientPacket cannot VerifyCRC a server ConnectRequest: its optional-header parser does not read
                    // that payload. The byte equality above already proves the checksum; check the field explicitly.)
                    var parsed = new ClientPacket();
                    Assert.IsTrue(parsed.Unpack(reply, reply.Length - Spp, Spp));
                    Assert.IsTrue(parsed.Header.HasFlag(PacketHeaderFlags.ConnectRequest));
                    Assert.AreEqual(unproxied.Header.Checksum, parsed.Header.Checksum, "the checksum is unchanged: the header is outside it");
                }

                // S2C leg: the relay's ConnectResponse arrived on the S2C listener with its own header
                Assert.IsNotNull(session.Network);
                var headerS2C = SimpleProxyProtocolHeader.Create(Client, 0, IPAddress.Loopback, 8081);
                var s2cBytes = new byte[Spp];
                headerS2C.Pack(s2cBytes);
                session.SetS2CEndpoint(from, headerS2C);

                SendRaw(session, ConnectRequest());
                var s2cReply = Receive(relay, out var s2cFrom);
                Assert.AreEqual(s2c.ListenerEndpoint.Port, ((IPEndPoint)s2cFrom).Port, "after the ConnectResponse, replies leave the S2C socket");
                Assert.AreEqual(Convert.ToHexString(s2cBytes), Convert.ToHexString(s2cReply, 0, Spp), "and carry the S2C header");
            }
            finally
            {
                ListenersField.SetValue(null, savedListeners);
                c2sSocket.Dispose();
                s2cSocket.Dispose();
            }
        }

        [TestMethod]
        public void PlainSession_ReplyHasNoHeader()
        {
            var savedListeners = ListenersField.GetValue(null);
            var (c2s, c2sSocket) = BoundListener();
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            client.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            try
            {
                ListenersField.SetValue(null, new[] { c2s });

                var session = new Session(c2s, (IPEndPoint)client.LocalEndPoint, 1, NetworkManager.ServerId);
                Assert.IsFalse(session.ViaProxy);
                Assert.AreEqual(IPAddress.Loopback, session.ClientAddress);

                SendRaw(session, ConnectRequest());
                var reply = Receive(client, out _);

                var expected = new byte[512];
                ConnectRequest().CreateReadyToSendPacket(expected, out var expectedSize);
                Assert.AreEqual(Convert.ToHexString(expected, 0, expectedSize), Convert.ToHexString(reply), "a native client's datagram is unchanged");
            }
            finally
            {
                ListenersField.SetValue(null, savedListeners);
                c2sSocket.Dispose();
            }
        }
    }
}
