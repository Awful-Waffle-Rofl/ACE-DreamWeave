using System.Globalization;
using System.Text;

namespace ACE.Server.QuestTracker.Portals.Nav
{
    /// <summary>Step label and line text for Nav routes. Vectors are shared with the web client (Docs/WebClient/nav-route-v1.md).</summary>
    public static class NavStepText
    {
        /// <summary>Wire cap on a step label, in UTF-8 bytes.</summary>
        public const int MaxLabelBytes = 64;

        private const string LockedSuffix = " (quest-gated)";

        /// <summary>The label for one step. The name is cut first so any suffix survives; the total is at most 64 bytes.</summary>
        public static string Label(NavStepKind kind, NavStepFlags flags, string name)
        {
            name ??= "";
            switch (kind)
            {
                case NavStepKind.Recall:
                    // name is the recall's own text, e.g. "/dn Drift Network".
                    return Build("Recall: ", name, "");
                case NavStepKind.Portal:
                    return Build("Take ", name, (flags & NavStepFlags.Locked) != 0 ? LockedSuffix : "");
                case NavStepKind.Talk:
                    return Build("Talk to ", name, "");
                case NavStepKind.Gem:
                    return Build("Use ", name, "");
                default:
                    return Build((flags & NavStepFlags.Indoor) != 0 ? "Find " : "Walk to ", name, "");
            }
        }

        /// <summary>One display line: "{index+1}/{total} {label}" plus " ({distance})" when distance is at least 1 m.</summary>
        public static string Line(int index, int total, string label, float distance)
        {
            var sb = new StringBuilder();
            sb.Append((index + 1).ToString(CultureInfo.InvariantCulture)).Append('/').Append(total.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(label);
            if (distance >= 1f)
                sb.Append(" (").Append(FormatDistance(distance)).Append(')');
            return sb.ToString();
        }

        /// <summary>Whole metres under 1000 m, otherwise kilometres to one decimal. Halves round away from zero.</summary>
        public static string FormatDistance(float meters)
        {
            var m = (double)meters;
            var whole = System.Math.Round(m, System.MidpointRounding.AwayFromZero);
            if (whole < 1000)
                return whole.ToString("0", CultureInfo.InvariantCulture) + " m";

            var tenths = (long)System.Math.Round(m / 100.0, System.MidpointRounding.AwayFromZero);
            return (tenths / 10).ToString(CultureInfo.InvariantCulture) + "." + (tenths % 10).ToString(CultureInfo.InvariantCulture) + " km";
        }

        private static string Build(string prefix, string name, string suffix)
        {
            var room = MaxLabelBytes - Encoding.UTF8.GetByteCount(prefix) - Encoding.UTF8.GetByteCount(suffix);
            return prefix + QuestPinResolver.ClampUtf8(name, System.Math.Max(0, room)) + suffix;
        }
    }
}
