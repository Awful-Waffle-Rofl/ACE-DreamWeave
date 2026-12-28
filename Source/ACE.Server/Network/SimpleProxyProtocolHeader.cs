using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

using log4net;

using ACE.Common;

namespace ACE.Server.Network
{
    /// <summary>
    /// A Simple Proxy Protocol (SPP) header: 38 bytes a trusted relay prepends to every UDP datagram so the server
    /// learns the real client address. Layout (network byte order), exactly as the DreamWeave web relay writes it
    /// (dreamweave-web services/ws-tcp-bridge/src/spp.ts):
    /// <c>uint16 magic 0x56EC | 16 B client address | 16 B proxy address | uint16 client port | uint16 proxy port</c>.
    /// IPv4 addresses are carried IPv4-mapped (::ffff:a.b.c.d) and are normalised to IPv4 on parse.
    /// <para>The relay always sends client port 0, so the client port is never used for anything.</para>
    /// <para>Reference: https://developers.cloudflare.com/spectrum/reference/simple-proxy-protocol-header/</para>
    /// </summary>
    public sealed class SimpleProxyProtocolHeader
    {
        public const int HeaderSize = 38;

        public const ushort Magic = 0x56EC;

        /// <summary>The real client address, IPv4-mapped addresses normalised to IPv4.</summary>
        public IPAddress ClientAddress { get; }

        /// <summary>The proxy address field, normalised like ClientAddress. Informational only.</summary>
        public IPAddress ProxyAddress { get; }

        public ushort ClientPort { get; }

        public ushort ProxyPort { get; }

        /// <summary>The 38 bytes exactly as received; replies echo these byte for byte.</summary>
        private readonly byte[] raw;

        private SimpleProxyProtocolHeader(byte[] raw, IPAddress clientAddress, IPAddress proxyAddress, ushort clientPort, ushort proxyPort)
        {
            this.raw = raw;
            ClientAddress = clientAddress;
            ProxyAddress = proxyAddress;
            ClientPort = clientPort;
            ProxyPort = proxyPort;
        }

        /// <summary>Builds a header from fields (IPv4 addresses are written IPv4-mapped), as the relay would.</summary>
        public static SimpleProxyProtocolHeader Create(IPAddress clientAddress, ushort clientPort, IPAddress proxyAddress, ushort proxyPort)
        {
            var bytes = new byte[HeaderSize];
            BinaryPrimitives.WriteUInt16BigEndian(bytes, Magic);
            WriteAddress(clientAddress, bytes.AsSpan(2, 16));
            WriteAddress(proxyAddress, bytes.AsSpan(18, 16));
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(34), clientPort);
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(36), proxyPort);

            TryParse(bytes, out var header);
            return header;
        }

        /// <summary>
        /// Reads a header from the start of <paramref name="buffer"/>: length and magic only, no address policy (see
        /// <see cref="TryUnwrap"/> for that).
        /// </summary>
        public static bool TryParse(ReadOnlySpan<byte> buffer, out SimpleProxyProtocolHeader header)
        {
            header = null;

            if (buffer.Length < HeaderSize || BinaryPrimitives.ReadUInt16BigEndian(buffer) != Magic)
                return false;

            var raw = buffer.Slice(0, HeaderSize).ToArray();

            header = new SimpleProxyProtocolHeader(raw,
                Normalize(new IPAddress(buffer.Slice(2, 16))),
                Normalize(new IPAddress(buffer.Slice(18, 16))),
                BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(34)),
                BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(36)));

            return true;
        }

        /// <summary>Writes the header, byte for byte as received, at the start of <paramref name="buffer"/>.</summary>
        public void Pack(Span<byte> buffer)
        {
            raw.CopyTo(buffer);
        }

        /// <summary>IPv4-mapped IPv6 becomes IPv4, so a proxied player and a native client from one home share a household.</summary>
        public static IPAddress Normalize(IPAddress address)
        {
            return address != null && address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        }

        private static void WriteAddress(IPAddress address, Span<byte> destination)
        {
            if (address.AddressFamily == AddressFamily.InterNetwork)
                address = address.MapToIPv6();

            if (!address.TryWriteBytes(destination, out var written) || written != 16)
                throw new ArgumentException($"Cannot write {address} as a 16-byte address", nameof(address));
        }

        public enum UnwrapResult
        {
            /// <summary>The source is not a trusted proxy: the datagram is a plain AC packet and was not inspected.</summary>
            NotProxied,
            /// <summary>The source is a trusted proxy and the datagram carries a valid header.</summary>
            Proxied,
            /// <summary>Trusted source, but shorter than a header plus an AC packet header, or no magic.</summary>
            DropMissingHeader,
            /// <summary>Trusted source, valid header, but the client address is unspecified, multicast, broadcast, or loopback from a non-loopback proxy.</summary>
            DropInvalidClient,
            /// <summary>Trusted source, valid header, but the AC packet behind it is larger than ClientPacket.MaxPacketSize.</summary>
            DropTooLarge,
            /// <summary>Untrusted source, larger than ClientPacket.MaxPacketSize: only reachable when trust enlarged the receive buffer, and dropped so the plain path keeps its old size limit.</summary>
            DropOversizeNotProxied,
        }

        /// <summary>True for the verdicts whose datagram goes on to ClientPacket.Unpack.</summary>
        public static bool IsAccepted(UnwrapResult result) => result == UnwrapResult.NotProxied || result == UnwrapResult.Proxied;

        /// <summary>
        /// Decides what a received datagram is. Pure: no logging, no metrics.
        /// <para>From an address NOT in <paramref name="trusted"/> the bytes are never parsed for a header (0x56EC can
        /// be the low half of a real sequence number); the only check is the size a 1024-byte buffer used to impose,
        /// which matters only when the buffer was enlarged because trust is configured.</para>
        /// <para>From a trusted address EVERY datagram must carry a valid header: length at least
        /// HeaderSize + PacketHeader.HeaderSize, the magic, and a usable client address. A loopback client is accepted
        /// only when the proxy itself (the UDP source, the one fact the network vouches for) is loopback - local dev.</para>
        /// </summary>
        public static UnwrapResult TryUnwrap(byte[] buffer, int dataSize, IPAddress source, IReadOnlySet<IPAddress> trusted, out SimpleProxyProtocolHeader header)
        {
            header = null;

            if (trusted == null || trusted.Count == 0 || source == null || !trusted.Contains(Normalize(source)))
                return dataSize <= ClientPacket.MaxPacketSize ? UnwrapResult.NotProxied : UnwrapResult.DropOversizeNotProxied;

            if (dataSize < HeaderSize + PacketHeader.HeaderSize || !TryParse(buffer.AsSpan(0, dataSize), out var parsed))
                return UnwrapResult.DropMissingHeader;

            if (!IsUsableClient(parsed.ClientAddress, Normalize(source)))
                return UnwrapResult.DropInvalidClient;

            // Defence in depth: unreachable from ConnectionListener, whose buffer (1024 + 38 when trust is configured)
            // cannot deliver more, but TryUnwrap takes any buffer and a caller with a larger one must not get an AC
            // packet past ClientPacket.MaxPacketSize.
            if (dataSize - HeaderSize > ClientPacket.MaxPacketSize)
                return UnwrapResult.DropTooLarge;

            header = parsed;
            return UnwrapResult.Proxied;
        }

        internal static bool IsUsableClient(IPAddress client, IPAddress proxySource)
        {
            if (client == null)
                return false;

            if (client.Equals(IPAddress.Any) || client.Equals(IPAddress.IPv6Any) || client.Equals(IPAddress.None))
                return false;

            if (client.AddressFamily == AddressFamily.InterNetwork)
            {
                var first = client.GetAddressBytes()[0];
                if (first >= 224 && first <= 239)
                    return false;
            }
            else if (client.IsIPv6Multicast)
                return false;

            if (IPAddress.IsLoopback(client) && !(proxySource != null && IPAddress.IsLoopback(proxySource)))
                return false;

            return true;
        }

        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>
        /// Parses the TrustedProxyAddresses setting once. Invalid entries are logged at Error and ignored; IPv4-mapped
        /// entries are normalised to IPv4. Null or empty gives an empty set (SPP off).
        /// </summary>
        public static HashSet<IPAddress> ParseTrustedProxyAddresses(IEnumerable<string> entries)
        {
            var result = new HashSet<IPAddress>();

            if (entries == null)
                return result;

            foreach (var entry in entries)
            {
                if (!string.IsNullOrWhiteSpace(entry) && IPAddress.TryParse(entry.Trim(), out var address))
                    result.Add(Normalize(address));
                else
                    log.Error($"Server.Network.TrustedProxyAddresses: ignoring invalid entry \"{entry}\".");
            }

            return result;
        }

        private static HashSet<IPAddress> configured;

        /// <summary>The TrustedProxyAddresses set, parsed once and shared by both listeners.</summary>
        public static IReadOnlySet<IPAddress> Configured
        {
            get
            {
                var set = Volatile.Read(ref configured);
                if (set == null)
                {
                    set = ParseTrustedProxyAddresses(ConfigManager.Config?.Server?.Network?.TrustedProxyAddresses);
                    set = Interlocked.CompareExchange(ref configured, set, null) ?? set;

                    if (set.Count > 0)
                        log.Info($"Simple Proxy Protocol: trusting {set.Count} relay address(es): {string.Join(", ", set)}. Every datagram from them must carry the header.");
                }
                return set;
            }
        }

        public override string ToString()
        {
            return $"{ClientAddress} via proxy {ProxyAddress}:{ProxyPort}";
        }
    }

    /// <summary>
    /// Counts and logs datagrams ConnectionListener drops for SimpleProxyProtocolHeader.TryUnwrap. A trusted-source drop
    /// is a misconfigured relay or a spoof, so it is counted in ServerMetrics.SppDatagramsDropped and logged at Warn,
    /// at most once per <see cref="WarnInterval"/> with the number suppressed since. The relay drops any reply without
    /// the header, so no reply is possible: the client simply times out.
    /// </summary>
    public static class SimpleProxyProtocolDrops
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public static readonly TimeSpan WarnInterval = TimeSpan.FromSeconds(10);

        private static long lastWarnTicks;
        private static long suppressed;

        public static string ReasonTag(SimpleProxyProtocolHeader.UnwrapResult result) => result switch
        {
            SimpleProxyProtocolHeader.UnwrapResult.DropMissingHeader => "missing_header",
            SimpleProxyProtocolHeader.UnwrapResult.DropInvalidClient => "invalid_client",
            SimpleProxyProtocolHeader.UnwrapResult.DropTooLarge => "too_large",
            SimpleProxyProtocolHeader.UnwrapResult.DropOversizeNotProxied => "oversize_not_proxied",
            _ => "none",
        };

        /// <summary>True when a Warn may be written now (the rate limiter), given the current time in ticks. Internal for tests.</summary>
        internal static bool TryTakeWarnSlot(long nowTicks, out long suppressedSince)
        {
            suppressedSince = 0;
            var last = Interlocked.Read(ref lastWarnTicks);
            if (last != 0 && nowTicks - last < WarnInterval.Ticks)
            {
                Interlocked.Increment(ref suppressed);
                return false;
            }

            if (Interlocked.CompareExchange(ref lastWarnTicks, nowTicks, last) != last)
            {
                Interlocked.Increment(ref suppressed);
                return false;
            }

            suppressedSince = Interlocked.Exchange(ref suppressed, 0);
            return true;
        }

        internal static void ResetForTests()
        {
            Interlocked.Exchange(ref lastWarnTicks, 0);
            Interlocked.Exchange(ref suppressed, 0);
        }

        public static void Note(SimpleProxyProtocolHeader.UnwrapResult result, IPEndPoint source, int dataSize)
        {
            if (result == SimpleProxyProtocolHeader.UnwrapResult.DropOversizeNotProxied)
            {
                // not a proxy problem: the same datagram used to overflow the 1024-byte buffer
                log.DebugFormat("Datagram (Len: {0}) from {1} dropped: larger than {2} bytes.", dataSize, source, ClientPacket.MaxPacketSize);
                return;
            }

            ACE.Server.Managers.ServerMetrics.SppDatagramsDropped.Add(1, new KeyValuePair<string, object>("reason", ReasonTag(result)));

            if (TryTakeWarnSlot(DateTime.UtcNow.Ticks, out var suppressedSince))
                log.Warn($"Simple Proxy Protocol: dropped a datagram (Len: {dataSize}) from trusted proxy {source}: {ReasonTag(result)}." +
                    (suppressedSince > 0 ? $" {suppressedSince} more drop(s) were not logged in the last {WarnInterval.TotalSeconds:0}s." : ""));
        }
    }
}
