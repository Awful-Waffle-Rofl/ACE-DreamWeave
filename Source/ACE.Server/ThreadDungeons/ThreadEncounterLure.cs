using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.ThreadDungeons
{
    /// <summary>
    /// Encounter Lures: the one place that says which encounter kinds a Lure may force. Pure rules, no
    /// engine references.
    ///
    /// Peddler is deliberately absent: there are no Peddler Lures (a Wayward Lure may still land a Peddler
    /// through its normal row, but nothing can force one).
    /// </summary>
    public static class ThreadEncounterLure
    {
        /// <summary>
        /// The five kinds a typed or Taut Lure may name, in a FIXED order. The order is load-bearing: the
        /// Lure resolution's uniform draws index into this list, so reordering it would change which kind a
        /// given seed picks. Spellings are each encounter type's KindName (case-sensitive lowercase).
        /// </summary>
        public static readonly IReadOnlyList<string> LureableKinds = Array.AsReadOnly(new[]
        {
            ShrineEncounterType.KindName,
            DefenseEncounterType.KindName,
            JumpEncounterType.KindName,
            GolemEncounterType.KindName,
            GambleEncounterType.KindName,
        });

        /// <summary>
        /// What a Wayward Lure is called wherever a kind's display name would otherwise go (the gem's
        /// "Lured:" line, the lost-Lure line).
        /// </summary>
        public const string WaywardLabel = "Wayward Path";

        /// <summary>
        /// The player-facing name of each lureable kind's trial. Null for anything that is not one of
        /// <see cref="LureableKinds"/> (including peddler and a null Wayward kind: use <see cref="WaywardLabel"/>).
        /// </summary>
        public static string DisplayName(string kind)
        {
            switch (kind)
            {
                case ShrineEncounterType.KindName: return "Wayfarer's Shrine";
                case DefenseEncounterType.KindName: return "Elemental Pillar";
                case JumpEncounterType.KindName: return "Skyward Trial";
                case GolemEncounterType.KindName: return "Craftwork Golem";
                case GambleEncounterType.KindName: return "Gambler's Cache";
                default: return null;
            }
        }

        // ---- player text (texts.md) ------------------------------------------------------------------------------

        /// <summary>The returned-Lure line when encounters are off, max_per_run is 0, or the dungeon is disabled.</summary>
        public const string ReturnedOffLine = "This thread holds no trials today. Your Lure is returned to you.";

        /// <summary>The returned-Lure line when a Taut or Gambler's Lure meets the encounter prize switched off.</summary>
        public const string ReturnedNoPrizeLine = "This thread pays no trial prizes today, so nothing answers your Lure. It is returned to you.";

        /// <summary>The returned-Lure line when the lured row is missing or off, or a Shrine Lure meets a global boon cap of 1.0.</summary>
        public const string ReturnedNoRowLine = "That trial does not answer in this thread today. Your Lure is returned to you.";

        /// <summary>
        /// A refused Lure whose item the creator's pack had no room for at start, or that could not be created: its price
        /// goes to the bank instead (ThreadLureRefund). {0} the notes credited.
        /// </summary>
        public const string RefundedToBankLine = "Your pack has no room for the Lure, so {0} Promissory Notes are returned to your bank instead.";

        /// <summary>The design's fixed conversion line for a Jump Lure on a run with no open sky.</summary>
        public const string ConvertedJumpLine = "The Skyward Trial finds no open sky here; another trial answers the Lure.";

        /// <summary>Any non-jump conversion. {0} the requested display name, {1} the placed one.</summary>
        public const string ConvertedLineFormat = "The {0} cannot stand in this thread; the {1} answers the Lure instead.";

        /// <summary>A fallback. {0} the requested display name, {1} the placed one.</summary>
        public const string FellBackLineFormat = "The {0} finds no room in this thread; the {1} answers the Lure instead.";

        /// <summary>
        /// A lost Lure, refunded to the bank (ThreadLureRefund). {0} the display name, or <see cref="WaywardLabel"/> for a
        /// Wayward Lure; {1} the Promissory Notes credited.
        /// </summary>
        public const string LostLineFormat = "Nothing in this thread could answer the Lure of the {0}. {1} Promissory Notes are returned to your bank.";

        /// <summary>Appended to a display name shown with its strength, for a Taut row or a Taut Lure.</summary>
        public const string TautSuffix = " (Taut)";

        /// <summary>Appended to a Converted or FellBack line when a Taut Lure lands on a plain row.</summary>
        public const string TautLostSentence = " The Lure loses its tautness.";

        /// <summary>The name a Lure's lines use: the kind's display name, <see cref="WaywardLabel"/> for Wayward, else the kind itself.</summary>
        public static string LabelFor(string kind) => kind == null ? WaywardLabel : DisplayName(kind) ?? kind;

        /// <summary>
        /// <see cref="LabelFor"/> with <see cref="TautSuffix"/> when <paramref name="taut"/>. A Wayward label (null kind)
        /// never carries it: a Wayward Lure has no strength.
        /// </summary>
        public static string LabelFor(string kind, bool taut) => LabelFor(kind) + (taut && kind != null ? TautSuffix : "");

        /// <summary>
        /// A FellBack line: the Lure's name (with its strength) and the landed row's name (with its strength), plus
        /// <see cref="TautLostSentence"/> when a Taut Lure landed on a plain row. Used at plan time and at placement.
        /// </summary>
        public static string FellBackLine(LureTag lure, Defs.ThreadEncounterTypeDef landed)
            => string.Format(FellBackLineFormat, LabelFor(lure?.Kind, lure?.Taut == true), LabelFor(landed?.Kind, landed?.Taut == true)) + TautLost(lure, landed);

        /// <summary><see cref="TautLostSentence"/> when a typed Taut Lure landed on a plain row, else empty.</summary>
        private static string TautLost(LureTag lure, Defs.ThreadEncounterTypeDef landed)
            => lure != null && lure.Taut && lure.Kind != null && landed != null && !landed.Taut ? TautLostSentence : "";

        /// <summary>
        /// The owner line for a resolved Lure slot, or null when nothing needs saying here: Picked, and Lost (a lost Lure is
        /// told by ThreadEncounterPass.LureLost, with the notes its refund actually credited; see <see cref="LostLine"/>).
        /// </summary>
        public static string OutcomeLine(LureTag lure, ThreadEncounterLureOutcome outcome)
        {
            if (lure == null || outcome == null)
                return null;

            switch (outcome.Result)
            {
                case LureResult.Converted:
                    return (lure.Kind == JumpEncounterType.KindName
                        ? ConvertedJumpLine
                        : string.Format(ConvertedLineFormat, LabelFor(lure.Kind, lure.Taut), LabelFor(outcome.Row?.Kind, outcome.Row?.Taut == true)))
                        + TautLost(lure, outcome.Row);
                case LureResult.FellBack:
                    return FellBackLine(lure, outcome.Row);
                default:
                    return null;
            }
        }

        /// <summary>The lost-Lure line: the Lure's name (<see cref="LabelFor(string)"/>) and the notes refunded to the bank.</summary>
        public static string LostLine(LureTag lure, int notes) => string.Format(LostLineFormat, LabelFor(lure?.Kind), notes);

        // ---- admission -----------------------------------------------------------------------------------------

        /// <summary>Does this Lure only make sense with the encounter prize on? A Taut Lure (one more prize) and a Gambler's Lure.</summary>
        public static bool NeedsPrize(LureTag lure) => lure != null && (lure.Taut || lure.Kind == GambleEncounterType.KindName);

        /// <summary>
        /// TryStart's decision for a gem's Lure, from the values TryStart already read. Kill switches beat a Lure, in this
        /// order: encounters off, max_per_run 0, the dungeon disabled in encounters.json, the prize off for a Lure that
        /// needs it (<see cref="NeedsPrize"/>), the typed row missing or not Enabled (Wayward: no Enabled row with weight
        /// above 0), and a Shrine Lure with the global boon cap at or below 1.0. A refused Lure carries the line the
        /// creator hears when the item comes back. No Lure: not honoured, nothing returned. Pure.
        /// </summary>
        public static LureAdmission Admit(LureTag lure, bool encountersEnabled, int maxPerRun, bool prizeEnabled, double shrineBoonCap,
            ThreadEncounterStore store, string dungeonId)
        {
            if (lure == null)
                return new LureAdmission(false, null, null);

            if (!encountersEnabled)
                return Refuse(ReturnedOffLine, "encounters are switched off");

            if (maxPerRun <= 0)
                return Refuse(ReturnedOffLine, "max_per_run is 0");

            store ??= ThreadEncounterStore.Empty;

            if (store.IsDisabledFor(dungeonId, out var disabledWhy))
                return Refuse(ReturnedOffLine, "dungeon disabled in encounters.json" + (string.IsNullOrEmpty(disabledWhy) ? "" : $" ({disabledWhy})"));

            if (NeedsPrize(lure) && !prizeEnabled)
                return Refuse(ReturnedNoPrizeLine, "the encounter prize is switched off");

            if (lure.IsWayward)
            {
                if (!store.Types.Any(t => t != null && t.Enabled && t.Weight > 0))
                    return Refuse(ReturnedNoRowLine, "no enabled row with weight above 0");
            }
            else
            {
                var row = RowFor(store.Types, lure.Kind, lure.Taut);

                if (row == null)
                    return Refuse(ReturnedNoRowLine, $"no {(lure.Taut ? "Taut" : "plain")} '{lure.Kind}' row");

                if (!row.Enabled)
                    return Refuse(ReturnedNoRowLine, $"{row.Id} is disabled");
            }

            if (lure.Kind == ShrineEncounterType.KindName && shrineBoonCap <= 1.0)
                return Refuse(ReturnedNoRowLine, "the shrine boon cap is 1.0");

            return new LureAdmission(true, null, null);
        }

        private static LureAdmission Refuse(string line, string reason) => new LureAdmission(false, line, reason);

        /// <summary>True when <paramref name="kind"/> is exactly (ordinal) one of <see cref="LureableKinds"/>.</summary>
        public static bool IsLureable(string kind)
            => kind != null && LureableKinds.Contains(kind, StringComparer.Ordinal);

        /// <summary>
        /// The first row of <paramref name="kind"/> (ordinal) whose Taut equals <paramref name="taut"/>, in
        /// <paramref name="types"/> order, or null when there is none. Enabled and weight are not consulted; that
        /// is left to the caller. Null <paramref name="types"/> or <paramref name="kind"/> is null.
        /// </summary>
        public static Defs.ThreadEncounterTypeDef RowFor(IReadOnlyList<Defs.ThreadEncounterTypeDef> types, string kind, bool taut)
        {
            if (types == null || kind == null)
                return null;

            foreach (var t in types)
            {
                if (t != null && t.Taut == taut && string.Equals(t.Kind, kind, StringComparison.Ordinal))
                    return t;
            }

            return null;
        }
    }

    /// <summary>TryStart's Lure decision: honoured, or refused with the line the creator hears and an admin reason.</summary>
    public readonly record struct LureAdmission(bool Honored, string ReturnLine, string Reason);
}
