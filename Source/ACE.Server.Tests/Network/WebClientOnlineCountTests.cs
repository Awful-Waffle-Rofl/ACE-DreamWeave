using System.Net;
using System.Net.Sockets;
using System.Reflection;

using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.Managers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Network
{
    /// <summary>
    /// Pins the counting rule behind the ace.players.online.web gauge: a session counts as a web client exactly when it
    /// arrived through the trusted proxy (ViaProxy); plain and null sessions do not.
    /// </summary>
    [TestClass]
    public class WebClientOnlineCountTests
    {
        private static readonly FieldInfo ListenersField = typeof(SocketManager).GetField("listeners", BindingFlags.Static | BindingFlags.NonPublic);

        private static ConnectionListener BoundListener(out Socket socket)
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var ep = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)socket.LocalEndPoint).Port);
            var listener = new ConnectionListener(IPAddress.Loopback, (uint)ep.Port);
            typeof(ConnectionListener).GetProperty(nameof(ConnectionListener.Socket)).SetValue(listener, socket);
            typeof(ConnectionListener).GetProperty(nameof(ConnectionListener.ListenerEndpoint)).SetValue(listener, ep);
            return listener;
        }

        [TestMethod]
        public void CountWebClients_CountsOnlyProxiedSessions()
        {
            Assert.IsNotNull(ListenersField, "SocketManager.listeners was renamed; update this test");
            var savedListeners = ListenersField.GetValue(null);
            var listener = BoundListener(out var socket);
            try
            {
                ListenersField.SetValue(null, new[] { listener, listener });
                var from = new IPEndPoint(IPAddress.Loopback, 40000);
                var header = SimpleProxyProtocolHeader.Create(IPAddress.Parse("203.0.113.7"), 0, IPAddress.Loopback, 8080);

                var web1 = new Session(listener, from, 1, NetworkManager.ServerId, header);
                var web2 = new Session(listener, from, 2, NetworkManager.ServerId, header);
                var plain = new Session(listener, from, 3, NetworkManager.ServerId);

                Assert.IsTrue(web1.ViaProxy);
                Assert.IsFalse(plain.ViaProxy);

                Assert.AreEqual(0, PlayerManager.CountWebClients(new Session[0]));
                Assert.AreEqual(0, PlayerManager.CountWebClients(new[] { plain, null }));
                Assert.AreEqual(2, PlayerManager.CountWebClients(new[] { web1, plain, null, web2 }));
            }
            finally
            {
                ListenersField.SetValue(null, savedListeners);
                socket.Dispose();
            }
        }
    }
}
