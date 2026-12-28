using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.WorldEvents.Defs;

namespace ACE.Server.WorldEvents
{
    /// <summary>
    /// The "--element" pin (pure): an admin fixes the element of a run. A source with hazard.styleElements hosts it through the
    /// decor style whose element matches (styleElements are index-aligned with decorStyles); a source with a fixed hazard.element
    /// hosts only that element; any other source has no element concept and refuses the pin.
    /// </summary>
    public static class WorldEventElementPin
    {
        /// <summary>The words the flag accepts, for usage and error text.</summary>
        public static readonly IReadOnlyList<string> Words = new[] { "fire", "acid", "frost", "lightning", "earth" };

        /// <summary>
        /// Normalizes the flag value: null/blank = no pin (true, null); an element word = (true, lowercase word); else false with
        /// <paramref name="error"/>.
        /// </summary>
        public static bool TryNormalize(string raw, out string normalized, out string error)
        {
            normalized = null;
            error = null;

            if (string.IsNullOrWhiteSpace(raw))
                return true;

            if (!WorldEventHazardElements.TryParse(raw, out var element))
            {
                error = $"element must be one of {string.Join(", ", Words)}";
                return false;
            }

            normalized = element.ToString().ToLowerInvariant();
            return true;
        }

        /// <summary>The elements <paramref name="source"/> can host under a pin, in authored order (empty = no element concept).</summary>
        public static IReadOnlyList<string> HostedElements(SourceThemeDef source)
        {
            var hazard = source?.Hazard;

            if (hazard == null)
                return Array.Empty<string>();

            if (WorldEventHazardElements.TryParse(hazard.Element, out var fixedElement))
                return new[] { fixedElement.ToString().ToLowerInvariant() };

            var styles = hazard.StyleElements;
            var hasStyles = source.DecorStyles != null && source.DecorStyles.Count > 0;

            if (styles == null || !hasStyles)
                return Array.Empty<string>();

            var result = new List<string>();

            for (var i = 0; i < styles.Count && i < source.DecorStyles.Count; i++)
            {
                if (WorldEventHazardElements.TryParse(styles[i], out var e))
                {
                    var word = e.ToString().ToLowerInvariant();

                    if (!result.Contains(word))
                        result.Add(word);
                }
            }

            return result;
        }

        /// <summary>
        /// The refusal for pinning <paramref name="element"/> (a normalized word) on <paramref name="source"/>, or null when the
        /// source hosts it. A null/blank element is never refused.
        /// </summary>
        public static string Refusal(SourceThemeDef source, string element)
        {
            if (string.IsNullOrWhiteSpace(element))
                return null;

            var hosted = HostedElements(source);
            var id = source?.Id ?? "(none)";

            if (hosted.Count == 0)
                return $"source '{id}' has no element, so --element {element} cannot be applied to it";

            if (hosted.Contains(element, StringComparer.OrdinalIgnoreCase))
                return null;

            return $"source '{id}' cannot host element '{element}' (valid for it: {string.Join(", ", hosted)})";
        }

        /// <summary>True when <paramref name="source"/> hosts the pin (or there is none).</summary>
        public static bool Hosts(SourceThemeDef source, string element) => Refusal(source, element) == null;

        /// <summary>
        /// The decor style index for a pinned element: a uniform pick (via <paramref name="rng"/>) among the styles whose element is
        /// <paramref name="element"/>, or -1 when none match or there is no pin. Pure given rng.
        /// </summary>
        public static int PickStyleIndex(IReadOnlyList<string> styleElements, int styleCount, string element, Random rng)
        {
            if (string.IsNullOrWhiteSpace(element) || styleElements == null || styleCount <= 0)
                return -1;

            var matches = new List<int>();

            for (var i = 0; i < styleElements.Count && i < styleCount; i++)
            {
                if (WorldEventHazardElements.TryParse(styleElements[i], out var e)
                    && string.Equals(e.ToString(), element, StringComparison.OrdinalIgnoreCase))
                    matches.Add(i);
            }

            if (matches.Count == 0)
                return -1;

            return matches.Count == 1 || rng == null ? matches[0] : matches[rng.Next(matches.Count)];
        }
    }
}
