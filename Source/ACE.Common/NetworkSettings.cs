
namespace ACE.Common
{
    public class NetworkSettings
    {
        /// <summary>
        /// IP Address for World to listen on. 
        /// </summary>
        /// <remarks>
        /// In just about all cases, you will not need to change this setting from the default. Special networking conditions, or multiple network adapters would possibly be examples of times where you might need to change this.
        /// </remarks>
        public string Host { get; set; } = "0.0.0.0";

        /// <summary>
        /// Port for World to listen on. This also opens the next port up, 9001, for server to client communications. When changed, it will open the port specified and +1 of that port.
        /// </summary>
        /// <remarks>
        /// For firewalls, you would need to include opening both udp ports (9000 and 9001) for communications to work correctly.
        /// </remarks>
        public uint Port { get; set; } = 9000;

        /// <summary>
        /// Increasing this setting will allow more Accounts to connect with this server.
        /// </summary>
        /// <remarks>
        /// WARNING: Must be greater then 0 to allow users to connect.
        /// </remarks>
        public uint MaximumAllowedSessions { get; set; } = 128;

        /// <summary>
        /// The amount of seconds until an active session will be declared dead/inactive. Default value is 60 (for 1 minute).
        /// </summary>
        public uint DefaultSessionTimeout { get; set; } = 60;

        /// <summary>
        /// This setting will allow or restrict sessions based on the IPAddress connecting to the server.
        /// </summary>
        /// <remarks>
        /// </remarks>
        public int MaximumAllowedSessionsPerIPAddress { get; set; } = -1;

        /// <summary>
        /// Will allow the given IP addresses to have unlimited sessions - recommend only use this for Admins
        /// </summary>
        /// <remarks>
        /// </remarks>
        public string[] AllowUnlimitedSessionsFromIPAddresses { get; set; } = { };

        /// <summary>
        /// IP addresses of trusted UDP relays (for example the DreamWeave web-client relay) that prepend a 38-byte
        /// Simple Proxy Protocol header to every datagram, naming the real client address.
        /// </summary>
        /// <remarks>
        /// Every datagram from a listed address, on both listeners, must start with a valid header or it is dropped.
        /// The header's client address becomes the session's ClientAddress, which every per-IP rule reads (session cap,
        /// AllowUnlimitedSessionsFromIPAddresses, account IPs, IP limit households, reward and puzzle keys). Replies to a
        /// proxied session echo the header back. Datagrams from any other address are never parsed for a header.
        /// Empty (the default) leaves the network path byte-identical to a server without this setting. Restart-only.
        /// Reference: https://developers.cloudflare.com/spectrum/reference/simple-proxy-protocol-header/
        /// </remarks>
        public string[] TrustedProxyAddresses { get; set; } = { };
    }
}
