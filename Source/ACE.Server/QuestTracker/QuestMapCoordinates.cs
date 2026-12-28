using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Server.Entity;
using ACE.Server.WorldObjects;

namespace ACE.Server.QuestTracker;

/// <summary>
/// A map coordinate pair named in a step's player-visible text (north-south then east-west, negative for S and W). Never authored in
/// JSON: <see cref="QuestGuideStep.EffectivePin"/> derives it from the text when a step has neither a pin nor an npc.
/// <see cref="Source"/> is the exact text that was parsed (for the label check); it takes part in equality, which is harmless
/// because the same step text always yields the same source.
/// </summary>
public sealed record MapLocation(double NorthSouth, double EastWest, string Source) : QuestLocation
{
    /// <summary>The pair as a player reads it on the map, for example "48.2N, 88.5W".</summary>
    public string Display => string.Format(CultureInfo.InvariantCulture, "{0:0.0}{1}, {2:0.0}{3}",
        Math.Abs(NorthSouth), NorthSouth < 0 ? "S" : "N", Math.Abs(EastWest), EastWest < 0 ? "W" : "E");
}

/// <summary>
/// Map coordinates in step text, and their conversion to a world position. The conversion is the one /tele-style commands and the
/// player pin command use (<see cref="Player.BuildMapPosition"/>: new Position(new Vector2(ew, ns))), not a new formula.
/// </summary>
public static class QuestMapCoordinates
{
    // "48.2N, 88.5W", "48.2N 88.5W", "(12.3S, 45.6E)", "12.3 S, 45.6 E", with an optional degree sign (0xB0) after either number. North-south first
    // (the order every shipped guide uses and /loc prints); the letters are upper case only so prose such as "5 s" never matches.
    // The number may not continue a longer number or word (a lookbehind on a digit, letter or dot), and each letter ends its word.
    private const string Number = @"(\d{1,3}(?:\.\d+)?)";
    private const string Degree = @"\s*\xB0?\s*";

    // The timeout only bounds a runaway match: the input is our own shipped guide text (short) and the pattern has no nested repetition.
    // It is far above what the first use of the compiled pattern on a freshly started, busy server should need; 50 ms was passed there.
    private static readonly Regex Pair = new Regex(
        @"(?<![\w.])" + Number + Degree + @"([NS])\b\s*[,;]?\s*" + Number + Degree + @"([EW])\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    // Each step's text pin (null when it has none), worked out once: a step's text never changes. Keyed by the step's reference, so it
    // takes no part in the record's equality, a "with" copy gets its own entry, and a reloaded guide's entries go with its steps.
    private static readonly ConditionalWeakTable<QuestGuideStep, TextPin> Kept = new();

    private sealed record TextPin(MapLocation Location);

    /// <summary>The coordinate pair in the text; false when there is none, or when there are two or more (the step names more than one place). Range is not checked here (see <see cref="TryPosition"/>).</summary>
    public static bool TryParse(string text, out MapLocation location) => TryParse(text, Pair, out location, out _);

    internal static bool TryParse(string text, Regex pair, out MapLocation location, out bool timedOut)
    {
        location = null;
        timedOut = false;

        if (string.IsNullOrEmpty(text))
            return false;

        Match m;

        try
        {
            // Matches is lazy: reading Count and the items runs the pattern, so they must be inside the try.
            var found = pair.Matches(text);
            m = found.Count == 1 ? found[0] : null;
        }
        catch (RegexMatchTimeoutException)
        {
            timedOut = true;
            return false;
        }

        // Exactly one pair: text that names two or more destinations has no single place to point at, and a pin on the first would be a
        // confident wrong answer, so such a step gets no text pin (an author who wants one writes a pin).
        if (m == null)
            return false;

        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ns)
            || !double.TryParse(m.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ew))
            return false;

        if (m.Groups[2].Value == "S")
            ns = -ns;

        if (m.Groups[4].Value == "W")
            ew = -ew;

        location = new MapLocation(ns, ew, m.Value);
        return true;
    }

    /// <summary><see cref="FromText"/> for a step's text, evaluated on the first read and kept. A timeout is not an answer: it gives null and keeps nothing.</summary>
    public static MapLocation ForStep(QuestGuideStep step) => ForStep(step, Pair);

    internal static MapLocation ForStep(QuestGuideStep step, Regex pair)
    {
        if (Kept.TryGetValue(step, out var kept))
            return kept.Location;

        TryParse(step.Text, pair, out var location, out var timedOut);

        if (timedOut)
            return null;

        // Two first reads at once both evaluate, and both get the one that was stored.
        return Kept.GetValue(step, _ => new TextPin(location)).Location;
    }

    /// <summary>The pin for a step's text, or null when it names no coordinates or more than one pair.</summary>
    public static MapLocation FromText(string text) => TryParse(text, out var l) ? l : null;

    /// <summary>
    /// The outdoor world position of a map location in the given instance: the same conversion as the player pin command, with Z
    /// read from the client dat (never from a landblock load). False when the pair is off the map (the conversion always yields an outdoor cell).
    /// </summary>
    public static bool TryPosition(MapLocation loc, uint instance, Func<double, double, float?> terrainZ, out Position at)
    {
        at = null;

        if (loc == null)
            return false;

        try
        {
            var p = Player.BuildMapPosition((float)loc.NorthSouth, (float)loc.EastWest, instance);

            if (p == null)
                return false;

            var global = p.ToGlobal();
            var z = terrainZ?.Invoke(global.X, global.Y) ?? 0f;

            at = new Position(p.Cell, p.PositionX, p.PositionY, z, 0f, 0f, 0f, 1f, instance);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
