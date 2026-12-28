using System.Net;

namespace ACE.Server.Network
{
    /// <summary>
    /// The Simple Proxy Protocol mismatch rules, as pure functions. Sessions stay keyed by the transport endpoint (a
    /// relay's endpoint, when proxied), so a packet that matches a session's endpoint must ALSO name the same client as
    /// that session, or it is dropped:
    /// <para>- a ConnectResponse whose header names a different client than the session awaiting it;</para>
    /// <para>- a session packet (routed by header Id) whose header names a different client;</para>
    /// <para>- a LoginRequest on an existing endpoint whose header names a different client.</para>
    /// Proxied-ness must match too. For a session that is not proxied, the rule reduces to the endpoint-address match
    /// every call site already made, so the plain path is unchanged.
    /// </summary>
    public static class SppSessionGate
    {
        /// <summary>
        /// True when a packet from <paramref name="packetSource"/> carrying <paramref name="packetHeader"/> (null when
        /// not proxied) belongs to a session whose client is <paramref name="sessionClient"/>.
        /// </summary>
        public static bool SameClient(IPAddress sessionClient, bool sessionViaProxy, SimpleProxyProtocolHeader packetHeader, IPEndPoint packetSource)
        {
            if (sessionViaProxy != (packetHeader != null))
                return false;

            var packetClient = packetHeader?.ClientAddress ?? packetSource?.Address;

            return sessionClient != null && sessionClient.Equals(packetClient);
        }

        public static bool SameClient(Session session, SimpleProxyProtocolHeader packetHeader, IPEndPoint packetSource)
            => session != null && SameClient(session.ClientAddress, session.ViaProxy, packetHeader, packetSource);

        /// <summary>The source for log lines: the endpoint exactly as before when not proxied, else "client via proxy endpoint".</summary>
        public static string Describe(IPEndPoint endPoint, SimpleProxyProtocolHeader proxyHeader)
            => proxyHeader == null ? endPoint?.ToString() : $"{proxyHeader.ClientAddress} via proxy {endPoint}";
    }
}
