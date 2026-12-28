using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ACE.Server.Avatars.Gauntlet;

/// <summary>One character's place in a run's damage ranking.</summary>
internal readonly record struct GauntletDamageStanding(uint Guid, string Name, long Damage);

/// <summary>
/// The end-of-run damage lines: the ranking over a run's damage totals, the top dealers' line for the arena and each
/// member's own line, and the order they are sent in. Holds no state and reaches the world only through its arguments.
/// </summary>
internal static class GauntletDamageLines
{
    /// <summary>How many dealers the top line names.</summary>
    internal const int TopCount = 3;

    /// <summary>The longest name printed, so the top line stays inside one chat line whatever a character is called.</summary>
    internal const int MaxNameLength = 48;

    internal const string NoDamageLine = "You dealt no damage this run.";

    /// <summary>
    /// Every character who dealt damage, highest first; equal totals by name, then by guid. A character
    /// <paramref name="nameOf"/> cannot name keeps their place as "Unknown".
    /// </summary>
    internal static IReadOnlyList<GauntletDamageStanding> Rank(IReadOnlyDictionary<uint, long> totals, Func<uint, string> nameOf)
        => totals
            .Where(t => t.Value > 0)
            .Select(t => new GauntletDamageStanding(t.Key, PrintableName(nameOf(t.Key)), t.Value))
            .OrderByDescending(s => s.Damage)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Guid)
            .ToList();

    private static string PrintableName(string name)
    {
        if (string.IsNullOrEmpty(name))
            return "Unknown";

        return name.Length <= MaxNameLength ? name : name.Substring(0, MaxNameLength);
    }

    /// <summary>A damage total with thousands separators, the same on every host culture.</summary>
    internal static string Amount(long damage) => damage.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>"Top damage: Alice 1,234,567, Bob 900,000, Cara 12,345." over a ranking, or null when nobody dealt damage.</summary>
    internal static string TopLine(IReadOnlyList<GauntletDamageStanding> ranked)
        => ranked.Count == 0
            ? null
            : "Top damage: " + string.Join(", ", ranked.Take(TopCount).Select(s => $"{s.Name} {Amount(s.Damage)}")) + ".";

    /// <summary>One member's own line: their total and their rank among those who dealt damage.</summary>
    internal static string OwnLine(IReadOnlyList<GauntletDamageStanding> ranked, uint characterGuid)
    {
        for (var i = 0; i < ranked.Count; i++)
        {
            if (ranked[i].Guid == characterGuid)
                return $"You dealt {Amount(ranked[i].Damage)} damage this run, rank {i + 1} of {ranked.Count}.";
        }

        return NoDamageLine;
    }

    /// <summary>
    /// The top line to the arena, then for each character in <paramref name="fought"/> their own damage line and their crate
    /// line. No fault in a damage line costs anyone a crate line: the ranking and the top line are guarded together, each own
    /// line by itself, and when the ranking failed no own line is sent (it would say a dealer dealt nothing).
    /// </summary>
    internal static void Send(Func<IReadOnlyList<GauntletDamageStanding>> rank, IEnumerable<uint> fought, Action<string> tellArena,
        Action<uint, string> tell, Func<uint, string> crateLine, Action<string, Exception> warn)
    {
        IReadOnlyList<GauntletDamageStanding> ranked = null;

        try
        {
            ranked = rank();
            var top = TopLine(ranked);

            if (top != null)
                tellArena(top);
        }
        catch (Exception ex)
        {
            warn("the top damage line", ex);
        }

        foreach (var guid in fought)
        {
            if (ranked != null)
            {
                try
                {
                    tell(guid, OwnLine(ranked, guid));
                }
                catch (Exception ex)
                {
                    warn($"the damage line for 0x{guid:X8}", ex);
                }
            }

            tell(guid, crateLine(guid));
        }
    }
}
