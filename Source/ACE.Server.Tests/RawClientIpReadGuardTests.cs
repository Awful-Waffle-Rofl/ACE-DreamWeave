using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Two pins on how ACE.Server reads a client's IP, since Simple Proxy Protocol split it in two:
    /// <para>Pin A: <c>EndPointC2S</c> is the TRANSPORT endpoint (a trusted relay's, when proxied). Only the transport
    /// files and the displays that show both the endpoint and the client may read it. A policy that read it would judge
    /// every browser player by the relay's address.</para>
    /// <para>Pin B: <c>ClientAddress</c> is the real client address every per-IP rule reads. Anything that LIMITS by
    /// client IP must still go through IpLimitManager.HouseholdKey / HouseholdKeyCore so IP household clusters apply; a
    /// new raw read in an unlisted file fails here, and the fix is either to key through the resolver or - for a
    /// genuinely raw use (audit, logging, networking) - to add the file below on purpose.</para>
    /// </summary>
    [TestClass]
    public class RawClientIpReadGuardTests
    {
        // Pin A: the files that read the transport endpoint.
        private static readonly string[] EndPointReaders =
        {
            // Session transport and routing: sockets, the endpoint-keyed session map, retransmit and drop log lines.
            "Network/Session.cs",
            "Network/NetworkSession.cs",
            "Network/Managers/NetworkManager.cs",
            // Transport log lines (the endpoint, "client via proxy endpoint" when proxied).
            "Network/Handlers/AuthenticationHandler.cs",
            // Dual displays: C2S/S2C endpoints and ports beside the client address.
            "Command/Handlers/DeveloperCommands.cs",
            // The packet-capture dump is labelled with the transport endpoint.
            "Command/Handlers/NetCaptureCommands.cs",
        };

        // Pin B: each entry is a client-address read that is deliberately NOT a limit key, or the source of the value.
        private static readonly string[] ClientAddressReaders =
        {
            // Where ClientAddress comes from: the proxy header, the session, the mismatch gate.
            "Network/SimpleProxyProtocolHeader.cs",
            "Network/Session.cs",
            "Network/SppSessionGate.cs",
            // The resolver itself, and its admin/diagnostic readouts.
            "Managers/IpLimitManager.cs",
            "Command/Handlers/IpLimitCommands.cs",
            // The NetworkManager per-IP session cap and its counters.
            "Network/Managers/NetworkManager.cs",
            // Account bookkeeping (CreateIP / LastLoginIP).
            "Network/Handlers/AuthenticationHandler.cs",
            // Log lines beside the household key.
            "Network/Handlers/CharacterHandler.cs",
            // Audit, log and diagnostic fields.
            "Managers/Analytics/AnalyticsManager.cs",
            "Command/Handlers/DeveloperCommands.cs",
            "ThreadDungeons/ThreadPuzzleFailPolicy.cs",
            "WorldEvents/WorldEventParticipation.cs",
            // ip_Address on the reward_claim row (the key beside it is the household key).
            "WorldObjects/Managers/EmoteManager.cs",
            // The raw address world_events_ip_exempt is matched against, and the audit/log field.
            "WorldEvents/WorldEventCacheHandler.cs",
            // The Gauntlet claimant identity: the raw address world_events_ip_exempt is matched against, beside the household key.
            "AllegianceAvatar/Gauntlet/GauntletCacheHandler.cs",
            // The /64 puzzle key's address input (the cluster is checked first).
            "ThreadDungeons/ThreadPuzzleIpKey.cs",
            // The Test Your Might roster candidate: the raw address world_events_ip_exempt is matched against, beside the household key the gate itself keys on (the Weave Cache claim's pair).
            "TestYourMight/TymWorld.cs",
        };

        [TestMethod]
        public void PinA_OnlyTransportAndDualDisplayFilesReadTheEndpoint()
        {
            AssertExactReaders("EndPointC2S", EndPointReaders,
                "A new EndPointC2S read appeared in: {0}. EndPointC2S is the transport endpoint (a relay's, when proxied); a per-IP rule or display must read Session.ClientAddress (or ClientAddressText) instead.");
        }

        [TestMethod]
        public void PinB_OnlyTheListedFilesReadTheClientAddress()
        {
            AssertExactReaders("ClientAddress", ClientAddressReaders,
                "A new raw client-IP read appeared in: {0}. Anything that limits by client IP must key through IpLimitManager.HouseholdKey; add the file to ClientAddressReaders only for a genuinely raw use.");
        }

        private static void AssertExactReaders(string token, string[] allowedFiles, string unexpectedMessage)
        {
            var root = FindServerSource();

            var found = ReadersOf(root, token);
            var allowed = allowedFiles.OrderBy(f => f, StringComparer.Ordinal).ToList();

            var unexpected = found.Except(allowed).ToList();
            var vanished = allowed.Except(found).ToList();

            Assert.AreEqual(0, unexpected.Count, string.Format(unexpectedMessage, string.Join(", ", unexpected)));

            Assert.AreEqual(0, vanished.Count,
                $"These files no longer read {token}; drop them from the list so the pin stays exact: " + string.Join(", ", vanished));
        }

        /// <summary>
        /// The file-level pin cannot see a SECOND raw read inside an allowed file, which is exactly where a raw key would
        /// hide next to a legitimate log read. These three files carry a raw read beside a household key, so their
        /// occurrences are pinned exactly (non-comment lines), like NormalizeIpKey_and_IsExempt_have_no_new_call_sites.
        /// The counts moved over from EndPointC2S unchanged when the reads switched to ClientAddress.
        /// </summary>
        [TestMethod]
        public void TheKeyedSitesKeepExactlyTheirRawReads()
        {
            var root = FindServerSource();

            var expected = new Dictionary<string, int>
            {
                // ip_Address on the reward_claim request, and the same audit column on the quest stamp reward claim (ClaimQuestStampRewards).
                ["WorldObjects/Managers/EmoteManager.cs"] = 2,
                // The refusal and eviction log lines.
                ["Network/Handlers/CharacterHandler.cs"] = 2,
                // The raw address world_events_ip_exempt is matched against.
                ["WorldEvents/WorldEventCacheHandler.cs"] = 1,
            };

            foreach (var pair in expected)
            {
                var lines = File.ReadLines(Path.Combine(root, pair.Key.Replace('/', Path.DirectorySeparatorChar)))
                    .Select(l => l.Trim())
                    .Where(l => !l.StartsWith("//") && !l.StartsWith("*") && !l.StartsWith("/*"))
                    .ToList();

                Assert.AreEqual(pair.Value, lines.Count(l => l.Contains("ClientAddress")), $"{pair.Key}: a raw client-IP read was added or removed. If it is not a limit key, update the pin; if it is, key through IpLimitManager.HouseholdKey.");
                Assert.AreEqual(0, lines.Count(l => l.Contains("EndPointC2S")), $"{pair.Key}: reads the transport endpoint; a proxied player would be keyed by the relay.");
            }
        }

        private static List<string> ReadersOf(string root, string token)
        {
            var result = new List<string>();

            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                var sep = Path.DirectorySeparatorChar;
                if (file.Contains(sep + "bin" + sep) || file.Contains(sep + "obj" + sep))
                    continue;

                var hit = File.ReadLines(file)
                    .Select(l => l.Trim())
                    .Where(l => !l.StartsWith("//") && !l.StartsWith("*") && !l.StartsWith("/*"))
                    .Any(l => l.Contains(token));

                if (hit)
                    result.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
            }

            result.Sort(StringComparer.Ordinal);
            return result;
        }

        private static string FindServerSource()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "Source", "ACE.Server");
                if (Directory.Exists(candidate))
                    return candidate;

                candidate = Path.Combine(dir.FullName, "ACE.Server");
                if (Directory.Exists(Path.Combine(candidate, "ThreadDungeons")))
                    return candidate;
            }

            Assert.Fail($"Could not find Source/ACE.Server by walking up from {AppContext.BaseDirectory}");
            return null;
        }
    }
}
