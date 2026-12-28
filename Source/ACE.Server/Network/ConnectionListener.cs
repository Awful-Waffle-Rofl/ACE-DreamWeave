using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

using log4net;

using ACE.Server.Managers;
using ACE.Server.Network.Managers;

namespace ACE.Server.Network
{
    // Reference: https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.beginreceivefrom?view=net-7.0
    public class ConnectionListener
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);
        private static readonly ILog packetLog = LogManager.GetLogger(System.Reflection.Assembly.GetEntryAssembly(), "Packets");

        public Socket Socket { get; private set; }

        public IPEndPoint ListenerEndpoint { get; private set; }

        private readonly uint listeningPort;

        /// <summary>The TrustedProxyAddresses set, parsed once and shared by both listeners. Empty = SPP off.</summary>
        private readonly IReadOnlySet<IPAddress> trustedProxies;

        /// <summary>ClientPacket.MaxPacketSize, plus room for a proxy header only when a trusted proxy is configured.</summary>
        private readonly byte[] buffer;

        private readonly IPAddress listeningHost;

        public ConnectionListener(IPAddress host, uint port)
        {
            log.DebugFormat("ConnectionListener ctor, host {0} port {1}", host, port);

            listeningHost = host;
            listeningPort = port;

            trustedProxies = SimpleProxyProtocolHeader.Configured;
            buffer = new byte[ReceiveBufferSize(trustedProxies.Count > 0)];
        }

        /// <summary>The receive buffer size: 1024, or 1024 + 38 when any proxy is trusted.</summary>
        internal static int ReceiveBufferSize(bool trustConfigured)
            => ClientPacket.MaxPacketSize + (trustConfigured ? SimpleProxyProtocolHeader.HeaderSize : 0);

        public void Start()
        {
            log.DebugFormat("Starting ConnectionListener, host {0} port {1}", listeningHost, listeningPort);

            try
            {
                ListenerEndpoint = new IPEndPoint(listeningHost, (int)listeningPort);
                Socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                Socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);

                //if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                //{
                //    var sioUdpConnectionReset = -1744830452;
                //    var inValue = new byte[] { 0 };
                //    var outValue = new byte[] { 0 };
                //    Socket.IOControl(sioUdpConnectionReset, inValue, outValue);
                //}

                Socket.Bind(ListenerEndpoint);
                Listen();
            }
            catch (Exception exception)
            {
                log.FatalFormat("Network Socket has thrown: {0}", exception.Message);
            }
        }

        public void Shutdown()
        {
            log.DebugFormat("Shutting down ConnectionListener, host {0} port {1}", listeningHost, listeningPort);

            if (Socket != null && Socket.IsBound)
                Socket.Close();
        }

        private void Listen()
        {
            try
            {
                EndPoint clientEndPoint = new IPEndPoint(listeningHost, 0);
                Socket.BeginReceiveFrom(buffer, 0, buffer.Length, SocketFlags.None, ref clientEndPoint, OnDataReceive, Socket);
            }
            catch (SocketException socketException)
            {
                log.DebugFormat("ConnectionListener({2}, {3}).Listen() has thrown {0}: {1}", socketException.SocketErrorCode, socketException.Message, listeningHost, listeningPort);
                Listen();
            }
            catch (Exception exception)
            {
                log.FatalFormat("ConnectionListener({1}, {2}).Listen() has thrown: {0}", exception.Message, listeningHost, listeningPort);
            }
        }

        private void OnDataReceive(IAsyncResult result)
        {
            EndPoint clientEndPoint = null;
            int dataSize = 0;

            try
            {
                clientEndPoint = new IPEndPoint(listeningHost, 0);
                dataSize = Socket.EndReceiveFrom(result, ref clientEndPoint);

                ServerMetrics.BytesReceived.Add(dataSize);
                ServerMetrics.PacketsReceived.Add(1);
                NetworkStatistics.C2S_Bytes_Aggregate_Add(dataSize);

                IPEndPoint ipEndpoint = (IPEndPoint)clientEndPoint;

                // TO-DO: generate ban entries here based on packet rates of endPoint, IP Address, and IP Address Range

                if (packetLog.IsDebugEnabled)
                {
                    byte[] data = new byte[dataSize];
                    Buffer.BlockCopy(buffer, 0, data, 0, dataSize);

                    StringBuilder sb = new StringBuilder();
                    sb.AppendLine($"Received Packet (Len: {data.Length}) [{ipEndpoint.Address}:{ipEndpoint.Port}=>{ListenerEndpoint.Address}:{ListenerEndpoint.Port}]");
                    sb.AppendLine(data.BuildPacketString());
                    packetLog.DebugFormat("{0}", sb);
                }

                // Simple Proxy Protocol: from a trusted proxy every datagram must carry the header (dropped here, before
                // Unpack, if not); from any other address the bytes are never inspected for one.
                var verdict = SimpleProxyProtocolHeader.TryUnwrap(buffer, dataSize, ipEndpoint.Address, trustedProxies, out var proxyHeader);

                if (SimpleProxyProtocolHeader.IsAccepted(verdict))
                {
                    var offset = proxyHeader != null ? SimpleProxyProtocolHeader.HeaderSize : 0;
                    var packetSize = dataSize - offset;

                    var packet = new ClientPacket();

                    // packetSize, the AC packet without the proxy header, is what the session sees; the wire size was
                    // recorded in the metrics above.
                    if (packet.Unpack(buffer, packetSize, offset))
                        NetworkManager.ProcessPacket(this, packet, ipEndpoint, packetSize, proxyHeader);

                    packet.ReleaseBuffer();
                }
                else
                    SimpleProxyProtocolDrops.Note(verdict, ipEndpoint, dataSize);
            }
            catch (SocketException socketException)
            {
                // If we get "Connection has been forcibly closed..." error, just eat the exception and continue on
                // This gets sent when the remote host terminates the connection (on UDP? interesting...)
                // TODO: There might be more, should keep an eye out. Logged message will help here.
                if (socketException.SocketErrorCode == SocketError.MessageSize ||
                    socketException.SocketErrorCode == SocketError.NetworkReset ||
                    socketException.SocketErrorCode == SocketError.ConnectionReset)
                {
                    log.DebugFormat("ConnectionListener({3}, {4}).OnDataReceieve() has thrown {0}: {1} from client {2}", socketException.SocketErrorCode, socketException.Message, clientEndPoint != null ? clientEndPoint.ToString() : "Unknown", listeningHost, listeningPort);
                }
                else
                {
                    // NOTE: this branch used to `return;` without re-arming the listener, which left the UDP
                    // port permanently deaf. The re-arm now lives in the finally below, so control falls
                    // through here instead.
                    log.FatalFormat("ConnectionListener({3}, {4}).OnDataReceieve() has thrown {0}: {1} from client {2}", socketException.SocketErrorCode, socketException.Message, clientEndPoint != null ? clientEndPoint.ToString() : "Unknown", listeningHost, listeningPort);
                }
            }
            catch (Exception ex)
            {
                // This is an IOCP/threadpool callback: anything that escapes here (packet.Unpack,
                // NetworkManager.ProcessPacket, the packetLog block) is an unhandled exception on a pool
                // thread. One bad datagram must fail alone and be logged with the sender's identity, never
                // take the listener - or the process - down. Dropping a datagram is a non-event on UDP, so
                // this is the one intentional swallow in this pass, and even it logs at error.
                log.Error($"ConnectionListener({listeningHost}, {listeningPort}).OnDataReceive() has thrown, dropping datagram from client {(clientEndPoint != null ? clientEndPoint.ToString() : "Unknown")} (dataSize: {dataSize})", ex);
            }
            finally
            {
                // ALWAYS re-arm, exactly once per callback, whatever happened above - otherwise the port
                // goes deaf and the server silently stops accepting traffic while looking healthy.
                if (result.CompletedSynchronously)
                    Task.Run(() => Listen());
                else
                    Listen();
            }
        }
    }
}
