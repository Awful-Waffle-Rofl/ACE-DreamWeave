using System;
using System.Globalization;

namespace ACE.Server.TestYourMight
{
    /// <summary>Wording helpers shared by the four challenges, so every Start line formats a duration the same way.</summary>
    internal static class TymText
    {
        /// <summary>
        /// A duration as whole seconds, culture-invariant ("45", never "45.0" or "45,0"). Rounds halves away from zero, and a positive
        /// duration never reads "0".
        /// </summary>
        internal static string Seconds(double seconds)
        {
            var whole = (int)Math.Round(seconds, MidpointRounding.AwayFromZero);

            if (seconds > 0 && whole < 1)
                whole = 1;

            return whole.ToString(CultureInfo.InvariantCulture);
        }
    }
}
