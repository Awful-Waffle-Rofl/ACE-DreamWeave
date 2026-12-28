using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;

namespace ACE.Server.QuestTracker.Portals
{
    /// <summary>Pin mode. The values equal the quest-tracker-v1 wire values, so the wire layer can cast.</summary>
    public enum QuestPinMode
    {
        Beam = 1,
        IndoorMarker = 2,
        Unreachable = 3,
    }

    /// <summary>Pin flags. The bits equal the quest-tracker-v1 wire bits.</summary>
    [Flags]
    public enum QuestPinFlags
    {
        None = 0,
        Gated = 1,
        RouteWaypoint = 2,
        OtherRealm = 4,
    }

    /// <summary>
    /// What the Quest Pin should show. A small result of this layer only: the wire DTOs belong to the wire layer, which
    /// maps one to the other.
    /// </summary>
    public sealed class QuestPinResult
    {
        public QuestPinResult(QuestPinMode mode, uint cellId, float x, float y, float z, ushort realmId, string label,
            QuestPinFlags flags, UnreachableReason reason = UnreachableReason.None, int hops = 0, PortalEdge waypoint = null)
        {
            Mode = mode;
            CellId = cellId;
            X = x;
            Y = y;
            Z = z;
            RealmId = realmId;
            Label = label ?? "";
            Flags = flags;
            Reason = reason;
            Hops = hops;
            Waypoint = waypoint;
        }

        public QuestPinMode Mode { get; }
        public uint CellId { get; }
        public float X { get; }
        public float Y { get; }
        public float Z { get; }
        public ushort RealmId { get; }

        /// <summary>Empty for a direct pin: the caller labels it with the step. Set for a route portal or an X.</summary>
        public string Label { get; }

        public QuestPinFlags Flags { get; }

        /// <summary>None unless <see cref="Mode"/> is Unreachable.</summary>
        public UnreachableReason Reason { get; }

        /// <summary>Portal hops from the player's space to the target; 0 for a direct pin or an X.</summary>
        public int Hops { get; }

        /// <summary>Always null now: a pin sits on its target, never on a route portal. Kept so the feed's previous-waypoint plumbing compiles.</summary>
        public PortalEdge Waypoint { get; }

        public bool IsRouteWaypoint => (Flags & QuestPinFlags.RouteWaypoint) != 0;

        /// <summary>Always false now: the resolver no longer waits on the portal graph. Kept for the planner's callers.</summary>
        public bool IsPending => Reason == UnreachableReason.GraphPending;
    }

    /// <summary>
    /// Turns (target position, player position) into a pin. The pin is always at the target, in the target's space: a Beam
    /// outdoors, an IndoorMarker in a dungeon, whether or not the player is in that space. The way there is Nav's job (the
    /// portal graph is no longer consulted here), so a pin never carries RouteWaypoint and never names a route portal.
    /// Still answered as an X: a target in another realm (OtherRealm) or in another instance of the player's realm (NoRoute).
    ///
    /// REALM: the target position carries the realm the target lives in (Position.Instance, realm in the high bits). A guide
    /// target built with instance 0 is a realm 0 target, and a player in another realm gets OtherRealm for it.
    ///
    /// LABELS: the caller's own label, clamped to <see cref="MaxLabelBytes"/> UTF-8 bytes (the wire limit).
    /// </summary>
    public sealed class QuestPinResolver
    {
        public const string NotReachableLabel = "Not reachable from here";
        public const string GemOrRecallLabel = "Use a portal gem or recall";
        public const string OtherRealmLabel = "In another realm";
        public const string PendingLabel = "Working out the route";

        /// <summary>The wire label limit, in UTF-8 bytes.</summary>
        public const int MaxLabelBytes = 64;

        /// <summary>The production resolver. The graph arguments are accepted but never consulted (see the class summary).</summary>
        public static QuestPinResolver Shared { get; } = new QuestPinResolver(() => PortalGraphService.Instance.Graph,
            graphFailed: () => PortalGraphService.Instance.LastBuildFailed);

        /// <summary>The production dungeon-shape rule, read from the cell dat (cached per landblock). A position is classified with PinPlaceRule.IsDungeonCell over it.</summary>
        public static Func<ushort, bool> DatDungeonRule { get; } = ACE.Server.Pins.PinPlaceRule.IsDungeonFromDat;

        private readonly Func<PortalGraph> graphProvider;
        private readonly RouteCache cache;
        private readonly Func<bool> graphFailed;

        /// <param name="graphProvider">Retained for the constructor shape; never called.</param>
        /// <param name="cache">Retained for the constructor shape; unused.</param>
        /// <param name="graphFailed">Retained for the constructor shape; never called.</param>
        public QuestPinResolver(Func<PortalGraph> graphProvider, RouteCache cache = null, Func<bool> graphFailed = null)
        {
            this.graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
            this.cache = cache ?? RouteCache.Shared;
            this.graphFailed = graphFailed ?? (() => false);
        }

        /// <param name="targetLabel">The label of a direct (same-space) pin, set by the caller.</param>
        /// <param name="stepText">Unused: only a route portal's label carried the step.</param>
        /// <param name="previousWaypoint">Unused: there is no route portal to keep.</param>
        public QuestPinResult Resolve(Position target, Position player, Func<ushort, bool> isDungeon, string targetLabel = null,
            string stepText = null, PortalEdge previousWaypoint = null)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (player == null) throw new ArgumentNullException(nameof(player));
            if (isDungeon == null) throw new ArgumentNullException(nameof(isDungeon));

            var targetRealm = target.RealmID;
            var targetSpace = SpaceKey.Of(target.Cell, target.Instance, isDungeon);
            var playerSpace = SpaceKey.Of(player.Cell, player.Instance, isDungeon);

            if (playerSpace == targetSpace)
                return Direct(target, targetSpace, ClampLabel(targetLabel));

            if (player.RealmID != targetRealm)
                return Unreachable(target, UnreachableReason.OtherRealm, OtherRealmLabel, QuestPinFlags.OtherRealm);

            // Same realm, different instance: an ephemeral or numbered instance Nav cannot route into either.
            if (player.Instance != target.Instance)
                return Unreachable(target, UnreachableReason.NoRoute, NotReachableLabel, QuestPinFlags.None);

            // Different space, same realm and instance: the pin goes on the target itself, in the target's space (Beam outdoors,
            // IndoorMarker in a dungeon). The route there is Nav's job, so no graph call and no RouteWaypoint.
            return Direct(target, targetSpace, ClampLabel(targetLabel));
        }

        private static QuestPinResult Direct(Position target, SpaceKey space, string label) =>
            new QuestPinResult(space.Outdoor ? QuestPinMode.Beam : QuestPinMode.IndoorMarker,
                target.Cell, target.PositionX, target.PositionY, target.PositionZ, target.RealmID, label, QuestPinFlags.None);

        private static QuestPinResult Unreachable(Position target, UnreachableReason reason, string label, QuestPinFlags flags) =>
            new QuestPinResult(QuestPinMode.Unreachable, target.Cell, target.PositionX, target.PositionY, target.PositionZ,
                target.RealmID, label, flags, reason);

        /// <summary>Cuts a label to <see cref="MaxLabelBytes"/> UTF-8 bytes on a code-point boundary.</summary>
        public static string ClampLabel(string label) => label == null ? null : ClampUtf8(label, MaxLabelBytes);

        /// <summary>
        /// A label of at most <see cref="MaxLabelBytes"/> UTF-8 bytes: text that fits is returned as is; longer text is cut back to
        /// a word boundary (code-point safe) and ends in "...", the whole thing within the cap.
        /// </summary>
        public static string ClampLabelAtWord(string text)
        {
            if (string.IsNullOrEmpty(text) || System.Text.Encoding.UTF8.GetByteCount(text) <= MaxLabelBytes)
                return text ?? "";

            const string Ellipsis = "...";
            var cut = ClampUtf8(text, MaxLabelBytes - Ellipsis.Length);

            // Mid-word unless the cut fell exactly before a space: back up to the last space, when there is one.
            if (cut.Length < text.Length && !char.IsWhiteSpace(text[cut.Length]))
            {
                var space = cut.LastIndexOf(' ');

                if (space > 0)
                    cut = cut.Substring(0, space);
            }

            return cut.TrimEnd(' ', ',', ';', ':', '.') + Ellipsis;
        }

        /// <summary>Longest prefix of <paramref name="text"/> that fits <paramref name="maxBytes"/> UTF-8 bytes, never splitting a code point.</summary>
        public static string ClampUtf8(string text, int maxBytes)
        {
            if (string.IsNullOrEmpty(text))
                return text ?? "";

            var used = 0;
            var end = 0;
            while (end < text.Length)
            {
                var len = char.IsHighSurrogate(text[end]) && end + 1 < text.Length && char.IsLowSurrogate(text[end + 1]) ? 2 : 1;
                var bytes = System.Text.Encoding.UTF8.GetByteCount(text.AsSpan(end, len));
                if (used + bytes > maxBytes)
                    break;
                used += bytes;
                end += len;
            }

            return text.Substring(0, end);
        }
    }
}
