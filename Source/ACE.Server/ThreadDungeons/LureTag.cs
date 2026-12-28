using System;
using System.Globalization;

namespace ACE.Server.ThreadDungeons
{
    /// <summary>
    /// The Encounter Lure a Thread Gem or fragment carries in its DungeonGemSpec, as the optional
    /// lure=&lt;kind&gt;:&lt;strength&gt;:&lt;wcid&gt; field. Pure value type, no engine references.
    ///
    ///   Kind     - null for a Wayward Lure (spelled <see cref="AnyKind"/> in the spec), otherwise one of
    ///              <see cref="ThreadEncounterLure.LureableKinds"/>. Case-sensitive lowercase. Never peddler.
    ///   Strength - "plain" or "taut" in the spec (<see cref="Taut"/> in code). Taut requires a kind.
    ///   Wcid     - the Lure item's weenie, non-zero: the item handed back when a kill switch refuses the Lure.
    ///
    /// VALID BY CONSTRUCTION: the constructor and TryParse share one rule (<see cref="IsLegal"/>), so
    /// DungeonGemSpec.Serialize can never write a lure= that TryParse would refuse.
    /// </summary>
    public sealed class LureTag : IEquatable<LureTag>
    {
        /// <summary>The spec spelling of a Wayward Lure's kind. In code, Wayward is a null <see cref="Kind"/>.</summary>
        public const string AnyKind = "any";

        private const string PlainText = "plain";
        private const string TautText = "taut";

        /// <summary>Null for Wayward; otherwise one of ThreadEncounterLure.LureableKinds.</summary>
        public string Kind { get; }
        public bool Taut { get; }

        /// <summary>The Lure item's weenie, returned to the creator when a kill switch refuses the Lure.</summary>
        public uint Wcid { get; }

        public bool IsWayward => Kind == null;

        /// <summary>Throws ArgumentException when the values break the rule in <see cref="IsLegal"/>.</summary>
        public LureTag(string kind, bool taut, uint wcid)
        {
            if (!IsLegal(kind, taut, wcid, out var error))
                throw new ArgumentException(error);

            Kind = kind;
            Taut = taut;
            Wcid = wcid;
        }

        /// <summary>
        /// The one lure rule: the kind is null (Wayward) or one of ThreadEncounterLure.LureableKinds, never
        /// peddler and never the spec spelling "any" (that is Format/TryParse's job); a Taut Lure names a
        /// kind; the wcid is non-zero.
        /// </summary>
        public static bool IsLegal(string kind, bool taut, uint wcid, out string error)
        {
            error = null;

            if (kind != null)
            {
                if (kind == PeddlerEncounterType.KindName)
                {
                    error = "lure kind 'peddler' is refused: there are no Peddler Lures";
                    return false;
                }

                if (!ThreadEncounterLure.IsLureable(kind))
                {
                    error = $"lure kind '{kind}' must be '{AnyKind}' or one of {string.Join(", ", ThreadEncounterLure.LureableKinds)}";
                    return false;
                }
            }
            else if (taut)
            {
                error = "a taut lure must name a kind, not 'any'";
                return false;
            }

            if (wcid == 0) { error = "lure wcid must be a non-zero uint"; return false; }

            return true;
        }

        /// <summary>The field VALUE, without the "lure=" key: "kind:strength:wcid", e.g. "jump:taut:1008710".</summary>
        public string Format()
            => (Kind ?? AnyKind) + ":" + (Taut ? TautText : PlainText) + ":" + Wcid.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// Parses the field value. Strict: exactly three colon-separated parts; the kind is "any" or a
        /// lureable kind (case-sensitive); the strength is exactly "plain" or "taut"; the wcid is plain decimal
        /// digits (NumberStyles.None, so no sign, whitespace or thousands separator); then <see cref="IsLegal"/>.
        /// </summary>
        public static bool TryParse(string text, out LureTag tag, out string error)
        {
            tag = null;
            error = null;

            var parts = (text ?? string.Empty).Split(':');
            if (parts.Length != 3) { error = $"lure '{text}' must be kind:strength:wcid"; return false; }

            var kind = parts[0] == AnyKind ? null : parts[0];

            bool taut;
            if (parts[1] == TautText) taut = true;
            else if (parts[1] == PlainText) taut = false;
            else { error = $"lure strength '{parts[1]}' must be {PlainText} or {TautText}"; return false; }

            if (!uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var wcid))
            { error = $"lure wcid '{parts[2]}' is not a uint"; return false; }

            if (!IsLegal(kind, taut, wcid, out error)) return false;

            tag = new LureTag(kind, taut, wcid);
            return true;
        }

        public bool Equals(LureTag other)
            => other != null && string.Equals(Kind, other.Kind, StringComparison.Ordinal) && Taut == other.Taut && Wcid == other.Wcid;

        public override bool Equals(object obj) => Equals(obj as LureTag);

        public override int GetHashCode() => HashCode.Combine(Kind, Taut, Wcid);

        public override string ToString() => Format();
    }
}
