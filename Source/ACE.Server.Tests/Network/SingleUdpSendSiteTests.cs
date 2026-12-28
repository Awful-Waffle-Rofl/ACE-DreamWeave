using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Network
{
    /// <summary>
    /// NetworkSession.SendPacketRaw is the one place a datagram leaves ACE.Server, and the one place a proxied session's
    /// Simple Proxy Protocol header is put in front of it. A second raw send would skip the header and the relay would
    /// drop that reply (spp_missing), so this pins exactly one socket send in ACE.Server/Network, inside SendPacketRaw,
    /// and no socket sends anywhere else in ACE.Server. Comments are stripped before matching.
    /// </summary>
    [TestClass]
    public class SingleUdpSendSiteTests
    {
        // any socket-level send: SendTo, SendToAsync, BeginSendTo, Send, SendAsync on a Socket/UdpClient
        private static readonly Regex SocketSend = new Regex(@"\.(SendTo|SendToAsync|BeginSendTo|SendPacketsAsync)\s*\(");

        private static string ServerRoot()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "Source", "ACE.Server");
                if (Directory.Exists(Path.Combine(candidate, "Network")))
                    return candidate;
            }

            Assert.Fail($"Could not find Source/ACE.Server by walking up from {AppContext.BaseDirectory}");
            return null;
        }

        private static IEnumerable<(string Rel, string Code)> CodeFiles(string subdir)
        {
            var root = ServerRoot();
            var sep = Path.DirectorySeparatorChar;

            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, subdir), "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains(sep + "bin" + sep) || file.Contains(sep + "obj" + sep))
                    continue;

                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                yield return (rel, PooledLootSourceText.StripComments(File.ReadAllText(file).Replace("\r\n", "\n")));
            }
        }

        [TestMethod]
        public void Network_HasExactlyOneSocketSend_InSendPacketRaw()
        {
            var hits = CodeFiles("Network")
                .SelectMany(f => SocketSend.Matches(f.Code).Select(m => f.Rel + ": " + m.Value))
                .ToList();

            Assert.AreEqual(1, hits.Count, "socket sends in ACE.Server/Network: " + string.Join("; ", hits));
            Assert.AreEqual("Network/NetworkSession.cs: .SendTo(", hits[0]);

            var source = PooledLootSourceText.Read("Source/ACE.Server/Network/NetworkSession.cs");
            var body = PooledLootSourceText.MethodBody(source, "private void SendPacketRaw(ServerPacket packet)");

            StringAssert.Contains(body, "socket.SendTo(buffer, datagramSize, SocketFlags.None, endPoint);");
            Assert.IsTrue(body.IndexOf("proxyHeader?.Pack(buffer);", StringComparison.Ordinal) < body.IndexOf("packet.CreateReadyToSendPacket(buffer, out var size, start);", StringComparison.Ordinal),
                "the header is packed at 0, then the AC packet at start");
            StringAssert.Contains(body, "var datagramSize = start + size;");
            StringAssert.Contains(body, "var start = proxyHeader is null ? 0 : SimpleProxyProtocolHeader.HeaderSize;");
            StringAssert.Contains(body, "ArrayPool<byte>.Shared.Rent((int)(start + PacketHeader.HeaderSize");
        }

        [TestMethod]
        public void NoOtherServerCodeSendsOnASocket()
        {
            var hits = CodeFiles(".")
                .Where(f => !f.Rel.StartsWith("Network/", StringComparison.Ordinal))
                .Where(f => Regex.IsMatch(f.Code, @"\bSocketFlags\b|\bnew\s+UdpClient\b|\bnew\s+Socket\s*\("))
                .Select(f => f.Rel)
                .ToList();

            Assert.AreEqual(0, hits.Count, "raw socket use outside ACE.Server/Network would bypass the proxy header: " + string.Join(", ", hits));
        }

        [TestMethod]
        public void RetransmitsGoBackThroughSendPacketRaw()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/Network/NetworkSession.cs");
            var body = PooledLootSourceText.MethodBody(source, "private bool Retransmit(uint sequence)");

            StringAssert.Contains(body, "SendPacketRaw(cachedPacket);");
        }
    }
}
