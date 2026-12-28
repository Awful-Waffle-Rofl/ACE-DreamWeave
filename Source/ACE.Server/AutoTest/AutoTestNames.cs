using System.Collections.Generic;
using System.Linq;

using ACE.Server.QuestTracker;

namespace ACE.Server.AutoTest
{
    /// <summary>The <c>name=</c> key of the /test replies that name a weenie (goto npc, goto step, give, spawn, kill). Pure.</summary>
    internal static class AutoTestNames
    {
        /// <summary>The pairs, then <c>name=&lt;display name&gt;</c> last (a key added to a reply goes at the end); unchanged when the weenie has no name.</summary>
        public static (string, string)[] WithName(IEnumerable<(string, string)> pairs, string name)
        {
            var list = pairs.ToList();

            if (!string.IsNullOrEmpty(name))
                list.Add(("name", name));

            return list.ToArray();
        }

        /// <summary>
        /// The wcid a step's Quest Pin resolves to when it points at a placed weenie (the effective pin is a <c>{wcid}</c> location: an authored
        /// by-wcid pin, or the step's npc with no authored pin), else 0. An authored absolute or set-relative pin names no object.
        /// </summary>
        public static uint PinnedWcid(QuestGuideStep step)
            => step?.EffectivePin is ByWcidLocation w && w.Wcid > 0 ? (uint)w.Wcid : 0u;
    }
}
