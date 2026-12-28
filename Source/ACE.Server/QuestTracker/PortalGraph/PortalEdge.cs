using System;

namespace ACE.Server.QuestTracker.Portals
{
    /// <summary>Where a graph edge comes from. Only <see cref="Placed"/> is a portal a player can see in the world.</summary>
    public enum PortalEdgeSource
    {
        /// <summary>A portal weenie placed by a landblock_instance (or landblock_instance_realm) row.</summary>
        Placed = 0,

        /// <summary>A portal weenie spawned by a placed generator.</summary>
        Generator = 1,

        /// <summary>A placed NPC whose emote carries a TeleportTarget action.</summary>
        NpcEmote = 2,
    }

    /// <summary>
    /// One directed way from a placement (the source cell and x/y/z) to a destination landblock and cell. Immutable.
    /// An edge is one-way: the reverse trip exists only if its own edge does.
    /// </summary>
    public sealed class PortalEdge
    {
        public PortalEdge(uint cellId, float x, float y, float z, ushort destLandblock, uint destCell, uint wcid, string name,
            int minLevel, int maxLevel, bool questGated, ushort realm, PortalEdgeSource source = PortalEdgeSource.Placed,
            int? destRealm = null, bool ephemeral = false, float destX = 0f, float destY = 0f, float destZ = 0f, ushort? realmKeyLandblock = null, string questName = null)
        {
            CellId = cellId;
            X = x;
            Y = y;
            Z = z;
            DestLandblock = destLandblock;
            DestCell = destCell;
            Wcid = wcid;
            Name = name ?? "";
            MinLevel = minLevel;
            MaxLevel = maxLevel;
            QuestGated = questGated;
            Realm = realm;
            Source = source;
            DestRealm = destRealm;
            Ephemeral = ephemeral;
            DestX = destX;
            DestY = destY;
            DestZ = destZ;
            RealmKeyLandblock = realmKeyLandblock ?? (ushort)(cellId >> 16);
            QuestName = string.IsNullOrWhiteSpace(questName) ? null : questName;
        }

        /// <summary>Full cell id (landblock in the top 16 bits) of the placement the player walks to.</summary>
        public uint CellId { get; }
        public float X { get; }
        public float Y { get; }
        public float Z { get; }

        /// <summary>The landblock the placement sits in (<see cref="CellId"/> &gt;&gt; 16).</summary>
        public ushort SourceLandblock => (ushort)(CellId >> 16);

        /// <summary>
        /// The landblock of the landblock_instance row that owns this edge, which is what realm strip rules and overlays
        /// are keyed on. For a placed portal that is <see cref="SourceLandblock"/>. A generator-spawned portal follows its
        /// GENERATOR: the server strips or keeps the generator's own row, so a Specific spawn cell in another landblock
        /// does not change which landblock's rules apply.
        /// </summary>
        public ushort RealmKeyLandblock { get; }

        public ushort DestLandblock { get; }
        public uint DestCell { get; }

        /// <summary>The portal weenie (or, for <see cref="PortalEdgeSource.NpcEmote"/>, the NPC weenie).</summary>
        public uint Wcid { get; }
        public string Name { get; }

        /// <summary>Weenie MinLevel (PropertyInt 86); 0 = none.</summary>
        public int MinLevel { get; }

        /// <summary>Weenie MaxLevel (PropertyInt 87); 0 = none.</summary>
        public int MaxLevel { get; }

        /// <summary>The weenie carries a QuestRestriction (PropertyString 37), or the emote is guarded by a quest.</summary>
        public bool QuestGated { get; }

        /// <summary>
        /// The QuestRestriction text itself, when the edge came from a portal weenie that has one: the quest name the
        /// server checks with HasQuest and CanSolve (Portal.CheckUseRequirements). Null for an NPC emote edge, or when the
        /// source rows carried only the gated flag. The nav planner uses it to price a gate the character has passed as open.
        /// </summary>
        public string QuestName { get; }

        /// <summary>0 = the base world; otherwise the realm whose landblock_instance_realm row placed this.</summary>
        public ushort Realm { get; }

        public PortalEdgeSource Source { get; }

        /// <summary>The weenie's PortalRealm (PropertyInt 9022): the portal lands the player in that realm's default instance. Null = the player's own realm.</summary>
        public int? DestRealm { get; }

        /// <summary>The weenie's PortalInstancing (PropertyInt 9021) is 1: each use lands in a fresh private copy, which no quest target can be in.</summary>
        public bool Ephemeral { get; }

        /// <summary>Destination position within <see cref="DestCell"/>; used to rank exits by how close they land to an outdoor target.</summary>
        public float DestX { get; }
        public float DestY { get; }
        public float DestZ { get; }

        /// <summary>True when a player searching in <paramref name="realm"/> can use this edge to stay in that realm's shared world.</summary>
        public bool UsableIn(ushort realm) => !Ephemeral && (!DestRealm.HasValue || DestRealm.Value == realm);

        public bool Gated => MinLevel > 0 || MaxLevel > 0 || QuestGated;

        public override string ToString() =>
            $"{Name} [{Wcid}] 0x{CellId:X8} -> 0x{DestLandblock:X4}{(Gated ? " (gated)" : "")}";
    }

    /// <summary>
    /// A portal weenie with a destination but no placement anywhere: reachable only by gem, recall or spell. Used for
    /// the "Use a portal gem or recall" fallback.
    /// </summary>
    public sealed class UnplacedPortal
    {
        public UnplacedPortal(uint wcid, string name, ushort destLandblock)
        {
            Wcid = wcid;
            Name = name ?? "";
            DestLandblock = destLandblock;
        }

        public uint Wcid { get; }
        public string Name { get; }
        public ushort DestLandblock { get; }
    }
}
