using System.Collections.Concurrent;

using ACE.Server.Realms;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Parses a landblock-list setting once and again only when its raw string changes. The mule's lifetime check reads three of these
    /// lists once a second per mule, and <see cref="LandblockRealmList.Parse"/> logs a warning per malformed entry, so one bad token in a
    /// setting would otherwise write one warning per active mule per second. The parsed list is immutable, so sharing it between threads
    /// is safe, and a changed setting is seen on the next read (the key is the raw string itself).
    /// </summary>
    internal static class ParsedLandblockListCache
    {
        private sealed class Entry
        {
            public string Raw;
            public LandblockRealmList Parsed;
        }

        private static readonly ConcurrentDictionary<string, Entry> entries = new ConcurrentDictionary<string, Entry>();

        /// <summary>How many times a list was actually parsed (not served from the cache). For tests.</summary>
        internal static int ParseCount;

        internal static LandblockRealmList Get(string configKey, string raw, bool bareMatchesEphemeral)
        {
            raw ??= string.Empty;

            if (entries.TryGetValue(configKey, out var cached) && cached.Raw == raw)
                return cached.Parsed;

            var parsed = LandblockRealmList.Parse(raw, configKey, bareMatchesEphemeral);

            System.Threading.Interlocked.Increment(ref ParseCount);

            entries[configKey] = new Entry { Raw = raw, Parsed = parsed };

            return parsed;
        }
    }
}
