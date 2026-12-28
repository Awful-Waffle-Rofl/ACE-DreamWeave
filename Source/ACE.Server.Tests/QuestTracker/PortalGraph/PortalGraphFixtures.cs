using System;
using System.Collections.Generic;

using ACE.Entity;
using ACE.Server.QuestTracker.Portals;

namespace ACE.Server.Tests.QuestTracker.Portals
{
    /// <summary>
    /// Hand-built fixture world. Dungeons are the landblocks 0x0100 (A) to 0x0600 (F); everything else is outdoor.
    /// </summary>
    internal static class Fx
    {
        public const ushort A = 0x0100, B = 0x0200, C = 0x0300, D = 0x0400, E = 0x0500, F = 0x0600;
        public const ushort Holtburg = 0xA9B4, Shoushi = 0x8C04;

        public static readonly HashSet<ushort> Dungeons = new() { A, B, C, D, E, F, 0x0700, 0x0800 };

        public static bool IsDungeon(ushort lb) => Dungeons.Contains(lb);

        public static uint OutCell(ushort lb) => ((uint)lb << 16) | 0x0021;
        public static uint InCell(ushort lb) => ((uint)lb << 16) | 0x0105;

        /// <summary>An edge placed in <paramref name="srcLb"/>, going to <paramref name="destLb"/>.</summary>
        public static PortalEdge Edge(ushort srcLb, ushort destLb, string name = "Portal", int minLevel = 0, int maxLevel = 0,
            bool quest = false, ushort realm = 0, float x = 10f, float y = 20f, float z = 0f, uint wcid = 1000,
            PortalEdgeSource source = PortalEdgeSource.Placed, int? destRealm = null, bool ephemeral = false,
            float destX = 0f, float destY = 0f)
        {
            var cell = IsDungeon(srcLb) ? InCell(srcLb) : OutCell(srcLb);
            var destCell = IsDungeon(destLb) ? InCell(destLb) : OutCell(destLb);
            return new PortalEdge(cell, x, y, z, destLb, destCell, wcid, name, minLevel, maxLevel, quest, realm, source, destRealm, ephemeral, destX, destY, 0f);
        }

        public static PortalGraph Graph(params PortalEdge[] edges) => PortalGraph.Build(edges, Array.Empty<UnplacedPortal>());

        public static PortalGraph GraphWithUnplaced(IEnumerable<PortalEdge> edges, params UnplacedPortal[] unplaced) => PortalGraph.Build(edges, unplaced);

        public static RouteSearchResult Find(PortalGraph g, ushort target, SpaceKey from, ushort realm = 0) =>
            RouteFinder.Find(g, target, realm, from, IsDungeon);

        public static SpaceKey Out => SpaceKey.ForOutdoor(0);
        public static SpaceKey In(ushort lb) => SpaceKey.ForDungeon(lb, 0);

        public static Position Pos(uint cell, float x = 5f, float y = 5f, float z = 0f, ushort realm = 0, uint instanceOverride = uint.MaxValue)
        {
            var instance = instanceOverride != uint.MaxValue ? instanceOverride : Position.InstanceIDFromVars(realm, 0, false);
            return new Position(cell, x, y, z, 0f, 0f, 0f, 1f, instance);
        }
    }
}
