using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Server.WebQuestStatus;

namespace ACE.Server.QuestTracker
{
    /// <summary>Kind byte of the S2C QuestTrackerUpdate header.</summary>
    public enum QuestTrackerKind : byte
    {
        Tracker = 0,
        Log = 1,
        Disabled = 2,

        /// <summary>v2 only: a quest the character has just begun (count 0).</summary>
        QuestStarted = 3,

        /// <summary>v2 only: the quest stamp milestone ladder (A5; the layout is in Docs/WebClient/quest-tracker-v2.md).</summary>
        Stamps = 4,

        /// <summary>v3 only: the catalog hash the server holds (a push, or "unchanged" as the answer to op CatalogRequest). Count 0.</summary>
        CatalogState = 5,

        /// <summary>v3 only: one chunk of the static guide catalog (the answer to op CatalogRequest when the client's hash is stale).</summary>
        CatalogChunk = 6,

        /// <summary>v3 only: the per-character state of every guide of the catalog (the answer to op StatusRequest).</summary>
        Status = 7,

        /// <summary>v8 only: the character's kill tasks, the whole list or the rows that changed (Docs/WebClient/quest-tracker-v8.md).</summary>
        KillTasks = 8,

        /// <summary>v9 only: a random pick the player can accept (Docs/WebClient/quest-tracker-v9.md).</summary>
        RandomOffer = 9,
    }

    /// <summary>v9 RandomOffer flags.</summary>
    [Flags]
    public enum RandomOfferFlags : byte
    {
        Exclusive = 1,
        Group = 2,

        /// <summary>Accepting it lists it as a kill task and leaves the tracked quest alone.</summary>
        KillTask = 4,

        /// <summary>This offer was sent before with its reward Pending.</summary>
        Update = 8,
    }

    /// <summary>One v9 random offer, as the wire takes it. The fields from <see cref="LevelMin"/> on are the v2 tail.</summary>
    public sealed record RandomOfferView(RandomOfferFlags Flags, ushort Recommended, ushort RecommendedMax, string QuestId, string Title,
        ushort LevelMin, ushort LevelMax, QuestKind Kind, QuestRewardBlock Reward);

    /// <summary>v8 kill task row flags.</summary>
    [Flags]
    public enum KillTaskRowFlags : byte
    {
        AnyCounter = 1,
        Directions = 2,
        NoGuide = 4,

        /// <summary>This row answers a Track or a Random: the client brings it into view.</summary>
        Asked = 8,
    }

    /// <summary>One v8 kill task row, as the wire takes it. A Gone row carries only its id.</summary>
    public sealed record KillTaskRowView(KillTaskState State, KillTaskRowFlags Flags, uint TouchedAtUnix, uint TurnedInAtUnix,
        uint AvailableAtUnix, string Id, string Title, string Npc, string Text, IReadOnlyList<KillTaskCounterView> Counters);

    public sealed record KillTaskCounterView(ushort Have, ushort Need, string Label);

    /// <summary>v2 questKind byte. Resolved by <see cref="QuestKindResolver"/>.</summary>
    public enum QuestKind : byte
    {
        Unknown = 0,
        Once = 1,
        Daily = 2,
        Repeatable = 3,
    }

    /// <summary>v2 rewardStatus byte.</summary>
    public enum QuestRewardStatus : byte
    {
        Pending = 0,
        Derived = 1,
        Unknown = 2,
    }

    /// <summary>v2 rewardFlags byte.</summary>
    [Flags]
    public enum QuestRewardFlags : byte
    {
        Random = 1,
        Varies = 2,
        Partial = 4,
    }

    /// <summary>v2 log entry flags2 byte.</summary>
    [Flags]
    public enum QuestLogFlags2 : byte
    {
        MaxSolvesReached = 1,
    }

    /// <summary>The v2 reward block of the quest block tail: a status, flag bits and at most 4 lines of at most 64 bytes each, and the <see cref="ACE.Server.QuestStatus.QuestRewardCategory"/> mask of every award (not on the wire yet).</summary>
    public sealed record QuestRewardBlock(QuestRewardStatus Status, QuestRewardFlags Flags, IReadOnlyList<string> Lines, uint Categories = 0)
    {
        public const int MaxLines = 4;
        public const int MaxLineBytes = 64;

        /// <summary>Nothing could be derived (or nothing derives it yet): the client shows "Reward not listed". Never a guess.</summary>
        public static QuestRewardBlock Unknown { get; } = new QuestRewardBlock(QuestRewardStatus.Unknown, 0, Array.Empty<string>());
    }

    /// <summary>One v2 kind 3 QuestStarted update.</summary>
    public sealed record QuestStartedView(string QuestId, string Title, ushort LevelMin, QuestKind Kind);

    /// <summary>Flags of one Stamps row.</summary>
    [Flags]
    public enum QuestStampRowFlags : byte
    {
        /// <summary>The account's high-water mark is at or above the threshold.</summary>
        Reached = 1,

        /// <summary>The rung grants a portal gem.</summary>
        Gem = 2,

        /// <summary>The rung's gem has been claimed (at Deed-Counter Watari Jun). Never set without Gem.</summary>
        GemClaimed = 4,

        /// <summary>
        /// Bits 3-4 carry the crate tier as a 2-bit VALUE: 1 low, 2 medium, 3 high, 0 no crate. They are not independent flags: High (0x18) contains
        /// the Low and Medium bits, so <c>flags.HasFlag(CrateTierLow)</c> is true on a High row. Read the tier with <see cref="QuestStampRowFlagsExtensions.CrateTier"/>.
        /// </summary>
        CrateTierLow = 0x08,
        CrateTierMedium = 0x10,
        CrateTierHigh = 0x18,

        /// <summary>The mask of the two crate tier bits.</summary>
        CrateTierMask = 0x18,

        /// <summary>The rung's crate was claimed on the account. Never set without a crate tier.</summary>
        CrateClaimed = 0x20,

        /// <summary>The rung grants a Drift Pack.</summary>
        Pack = 0x40,

        /// <summary>The rung's pack was claimed on the account. Never set without Pack.</summary>
        PackClaimed = 0x80,
    }

    /// <summary>The crate tier carried in bits 3-4 of a row's flags; the numeric values are the wire values.</summary>
    public enum QuestStampCrateTier : byte
    {
        None = 0,
        Low = 1,
        Medium = 2,
        High = 3,
    }

    public static class QuestStampRowFlagsExtensions
    {
        /// <summary>The crate tier of a row's flags (bits 3-4 as a 2-bit value). Use this, never HasFlag on the CrateTier members.</summary>
        public static QuestStampCrateTier CrateTier(this QuestStampRowFlags flags) => (QuestStampCrateTier)(((byte)flags & (byte)QuestStampRowFlags.CrateTierMask) >> 3);
    }

    /// <summary>One ladder row of a <see cref="QuestStampsView"/>.</summary>
    public sealed record QuestStampRowView(uint Threshold, QuestStampRowFlags Flags, string Label);

    /// <summary>One v2 kind 4 Stamps update: the counts, whether the milestone system is on, and every ladder row (at most 64).</summary>
    public sealed record QuestStampsView(uint OwnCount, uint AccountTotal, uint HighWater, bool Enabled, IReadOnlyList<QuestStampRowView> Rows)
    {
        public static QuestStampsView Empty { get; } = new QuestStampsView(0, 0, 0, false, Array.Empty<QuestStampRowView>());
    }

    [Flags]
    public enum QuestBlockFlags : byte
    {
        HasQuest = 1,
        Exclusive = 2,
        Complete = 4,
        Cooldown = 8,
        Attributed = 16,
        GuideMissing = 32,

        /// <summary>The guide's complete condition is manual and it is not complete yet: the client may offer "Mark complete" (request op Done).</summary>
        ManualFinish = 64,

        /// <summary>v5 only: the tracked guide is seasonal and its event is not On right now (raw <c>QuestSeason.Closed</c>, NOT the out-of-season rule: an in-progress run carries it, which is what lets the HUD say "out of season"). Never set on a v1-v4 block.</summary>
        SeasonClosed = 128,
    }

    /// <summary>Guide tier byte: 0 none, 1 A curated, 2 B imported, 3 C stub.</summary>
    public enum QuestTier : byte
    {
        None = 0,
        A = 1,
        B = 2,
        C = 3,
    }

    public enum QuestStepState : byte
    {
        Todo = 0,
        Current = 1,
        Done = 2,
        Hidden = 3,
    }

    [Flags]
    public enum QuestStepFlags : byte
    {
        Counter = 1,
        Optional = 2,
        Manual = 4,
        Npc = 8,

        /// <summary>Request op MarkStep would succeed on this step right now (the player may tick it by hand). Never set on a Hidden step.</summary>
        Markable = 16,

        /// <summary>The step is done because of a player mark (and nothing of its own), so the client may offer UnmarkStep; on a Guided step the mark is a skip and the step is NOT done. Never set on a Hidden step.</summary>
        Marked = 32,

        /// <summary>The step's condition is a quest stamp (or holds a stamp leaf) that would still pay this character a quest stamp (QuestStamps.WouldPay). Never set on a Done or Hidden step. The client draws an icon only.</summary>
        EarnsStamp = 64,

        /// <summary>The step is a GUIDED optional step the character has not done: it is the current step in its turn and a MarkStep request SKIPS it (Marked, not Done) instead of finishing it. Never set on a Done or Hidden step.</summary>
        Guided = 128,
    }

    public enum QuestPinMode : byte
    {
        Beam = 1,
        IndoorMarker = 2,
        Unreachable = 3,
    }

    [Flags]
    public enum QuestPinFlags : byte
    {
        Gated = 1,
        RouteWaypoint = 2,
        OtherRealm = 4,
    }

    [Flags]
    public enum QuestLogFlags : byte
    {
        Primary = 1,
        Started = 2,
        Complete = 4,
        Cooldown = 8,
        Exclusive = 16,
        Eligible = 32,
    }

    /// <summary>The op byte of a C2S QuestTrackerRequest.</summary>
    public enum QuestTrackerOp : byte
    {
        Track = 1,
        Untrack = 2,
        Random = 3,
        Log = 4,
        Done = 5,

        /// <summary>Tick a markable step by hand: <c>page</c> is the zero-based step index, <c>questId</c> the tracked guide id.</summary>
        MarkStep = 6,

        /// <summary>Remove the player's own mark from a step: same fields as MarkStep.</summary>
        UnmarkStep = 7,

        /// <summary>v2: the whole catalog in one Log reply (page 0 of 1, at most 256 entries). A client sends it only after receiving a v2 header.</summary>
        List = 8,

        /// <summary>v3: the client's cached catalog hash follows the 10 request bytes (u64). Answered with CatalogState (unchanged) or the CatalogChunks.</summary>
        CatalogRequest = 9,

        /// <summary>v3: the hash of the catalog the client holds follows the 10 request bytes (u64). Answered with Status, or CatalogState when the hash is stale.</summary>
        StatusRequest = 10,

        /// <summary>
        /// v7: the Random pick limited by the client's filter: <c>questId</c> is the search text and a u32 reward category mask follows the 10
        /// request bytes (absent or short: 0). Answered with a Tracker update, as Random is. Carries no catalog hash.
        /// </summary>
        RandomFiltered = 11,

        /// <summary>
        /// v10: put the pin and route on one part of the current step: <c>questId</c> is the tracked guide id, <c>page</c> is
        /// <c>stepIndex | ((partIndex + 1) &lt;&lt; 8)</c>, as for a sub-step MarkStep. Answered with a Tracker update, accepted or not, and never in chat.
        /// </summary>
        ChoosePart = 12,
    }

    /// <summary>One step of the primary quest. <see cref="Have"/>/<see cref="Need"/> are sent only with the Counter flag, <see cref="NpcWcid"/> only with Npc; a Hidden step sends empty text.</summary>
    public sealed record QuestTrackerStepView(QuestStepState State, QuestStepFlags Flags, ushort Have, ushort Need, uint NpcWcid, string Text);

    /// <summary>The pin the tracker wants drawn. The position is landblock-local metres, as in pins-v1.</summary>
    public sealed record QuestTrackerPinView(QuestPinMode Mode, QuestPinFlags Flags, uint CellId, float X, float Y, float Z, ushort RealmId, string Label, string Place);

    /// <summary>
    /// v6: the sub-steps of the tracked guide's current wrapped step (a step bound to another guide's steps). <see cref="ParentStep"/> is the wrapper step's index in the
    /// header's steps, <see cref="CurrentSub"/> the current sub-step's index in <see cref="Steps"/> (<see cref="NoCurrentSub"/> when there is none), <see cref="InnerQuestId"/> and
    /// <see cref="InnerTitle"/> the inner guide's real id and title. Sent only from v6. A step with parts uses the same block, with the guide's own id and the title
    /// "In any order". <see cref="AnyOrder"/> (the block holds the parts of one step) and <see cref="PlaceMask"/> (bit i: sub-step i is not done, not Hidden and has a
    /// place) are written from v10 only.
    /// </summary>
    public sealed record QuestTrackerSubStepsView(byte ParentStep, byte CurrentSub, string InnerQuestId, string InnerTitle, IReadOnlyList<QuestTrackerStepView> Steps,
        bool AnyOrder = false, uint PlaceMask = 0)
    {
        public const byte NoCurrentSub = 0xFF;
    }

    /// <summary>The quest block, its steps and its optional pin. <see cref="Empty"/> is the no-quest state.</summary>
    public sealed record QuestTrackerView(
        QuestBlockFlags Flags,
        QuestTier Tier,
        byte CurrentStep,
        uint AvailableAtUnix,
        string QuestId,
        string Title,
        string WikiUrl,
        string Attribution,
        IReadOnlyList<QuestTrackerStepView> Steps,
        QuestTrackerPinView Pin,
        ushort LevelMin = 0,
        ushort LevelMax = 0,
        QuestKind Kind = QuestKind.Unknown,
        QuestRewardBlock Reward = null,
        QuestTrackerSubStepsView SubSteps = null)
    {
        public const byte NoCurrentStep = 0xFF;

        public static QuestTrackerView Empty { get; } = new QuestTrackerView(0, QuestTier.None, NoCurrentStep, 0, "", "", "", "", Array.Empty<QuestTrackerStepView>(), null);
    }

    public sealed record QuestLogEntryView(QuestLogFlags Flags, QuestTier Tier, ushort LevelMin, ushort LevelMax, uint AvailableAtUnix, string QuestId, string Title,
        QuestKind Kind = QuestKind.Unknown, QuestLogFlags2 Flags2 = 0);

    /// <summary>One page of the quest log (the reply to op 4).</summary>
    public sealed record QuestLogPageView(ushort Page, ushort Pages, IReadOnlyList<QuestLogEntryView> Entries)
    {
        public static QuestLogPageView Empty { get; } = new QuestLogPageView(0, 0, Array.Empty<QuestLogEntryView>());
    }

    /// <summary>
    /// <see cref="CatalogHash"/> is the u64 after the 10 request bytes of a CatalogRequest or StatusRequest (0 when absent: nothing held).
    /// <see cref="RewardMask"/> is the u32 there of a RandomFiltered (0 when absent: any reward).
    /// </summary>
    public readonly record struct QuestTrackerRequest(QuestTrackerOp Op, ushort Page, string QuestId, ulong CatalogHash = 0, uint RewardMask = 0);

    /// <summary>v3 catalog entry flags byte.</summary>
    [Flags]
    public enum QuestCatalogFlags : byte
    {
        /// <summary>DreamWeave-only guide.</summary>
        Exclusive = 1,

        /// <summary>The guide has a cooldown stamp: it can be repeated.</summary>
        HasCooldown = 2,

        /// <summary>The guide's repeat block has a resetOn stamp.</summary>
        HasReset = 4,
    }

    /// <summary>v5 catalog entry seasonKind byte: whether the guide is seasonal and whether the wire carries its window.</summary>
    public enum QuestSeasonKind : byte
    {
        /// <summary>An all-year guide.</summary>
        None = 0,

        /// <summary>Seasonal (it carries a <c>season</c>), with no window to show.</summary>
        Seasonal = 1,

        /// <summary>Seasonal with a window: u32 windowStartUnix and u32 windowEndUnix follow.</summary>
        SeasonalWindow = 2,
    }

    /// <summary>
    /// One entry of the static catalog: the character-independent fields of a guide and its reward block. <paramref name="RequiresGuides"/> (the guide's
    /// <c>requiresGuides</c>) is written only by a v4 or later entry (a v3 entry never carries it). <paramref name="SeasonKind"/> and the window (the guide's
    /// <c>season</c> and its stopgap generator's 143/144) are written only by a v5 entry; the event name is never sent. <paramref name="LevelRecMax"/>
    /// (the guide's <c>level.recommendedMax</c>, 0 when it has none) is written only by a v9 entry.
    /// </summary>
    public sealed record QuestCatalogEntryView(QuestCatalogFlags Flags, QuestTier Tier, ushort LevelMin, ushort LevelRec, ushort LevelMax, uint GiverWcid,
        string QuestId, string Title, string GiverName, QuestRewardBlock Reward, IReadOnlyList<string> RequiresGuides = null,
        QuestSeasonKind SeasonKind = QuestSeasonKind.None, uint WindowStartUnix = 0, uint WindowEndUnix = 0, ushort LevelRecMax = 0);

    /// <summary>v3 status record flags byte.</summary>
    [Flags]
    public enum QuestStatusFlags : byte
    {
        Primary = 1,
        Started = 2,
        Complete = 4,
        Cooldown = 8,
        Eligible = 16,
        MaxSolvesReached = 32,

        /// <summary>v4 only: the guide is Locked (<c>QuestPrerequisites.IsLocked</c>) and not Complete; the client never recomputes it. Never set on a v1-v3 record.</summary>
        Locked = 64,

        /// <summary>v5 only: the guide is seasonal, its event is not On and the character is not partway through it (<c>QuestSeason.OutOfSeason</c>), and the record is not Complete. The client never recomputes it. Never set on a v1-v4 record.</summary>
        OutOfSeason = 128,
    }

    /// <summary>v3 status group (bits 2-3 of kindGroup), as the dw-web quest list groups an entry.</summary>
    public enum QuestStatusGroup : byte
    {
        InProgress = 0,
        NotStarted = 1,
        CompleteRepeatable = 2,
        Complete = 3,
    }

    /// <summary>One status record: the per-character state of the guide at the same catalog position.</summary>
    public readonly record struct QuestStatusRecordView(QuestStatusFlags Flags, QuestKind Kind, QuestStatusGroup Group, uint AvailableAtUnix);

    /// <summary>
    /// Pure byte-level encoder and parser for the DreamWeave quest tracker feed, contracts v1 to v9 (Docs/WebClient/quest-tracker-v1.md to quest-tracker-v9.md).
    /// Little-endian, no padding; a string is a u16 byte length then UTF-8, cut on a code point boundary. Nothing here
    /// touches a session, a catalog or a portal graph: the views are the boundary.
    /// </summary>
    public static class QuestTrackerWire
    {
        /// <summary>The v1 header version, and what every v1 session is sent.</summary>
        public const uint Version = 1;

        /// <summary>The highest version this server speaks; a Subscribe's version is clamped to it.</summary>
        public const uint MaxVersion = 10;

        /// <summary>The v3 header version: what the catalog encoders write unless a caller asks for a later one.</summary>
        public const uint V3 = 3;

        /// <summary>v4: catalog entries gain the requiresGuides tail and status flags gain the Locked bit.</summary>
        public const uint V4 = 4;

        /// <summary>The most requiresGuides ids a v4 catalog entry carries.</summary>
        public const int MaxRequiresGuides = 4;

        /// <summary>v5: catalog entries gain the season tail, status flags gain OutOfSeason (bit 7) and the quest block flags gain SeasonClosed (bit 7).</summary>
        public const uint V5 = 5;

        /// <summary>v6: the tracker update gains the sub-steps block after the pin block. Everything else (the catalog, its hash and chunks, the status records) is the v5 bytes.</summary>
        public const uint V6 = 6;

        /// <summary>v7: adds the request op RandomFiltered. Every server-to-client body is the v6 bytes apart from the header version.</summary>
        public const uint V7 = 7;

        /// <summary>v8: kind 8 KillTasks (Docs/WebClient/quest-tracker-v8.md). Every other server-to-client body is the v7 bytes apart from the header version.</summary>
        public const uint V8 = 8;

        /// <summary>v9: kind 9 RandomOffer, and a Random sends it; catalog entries end with recommendedMax, so the catalog hash and chunk plan are its own
        /// (Docs/WebClient/quest-tracker-v9.md). Every other server-to-client body is the v8 bytes apart from the header version.</summary>
        public const uint V9 = 9;

        /// <summary>v10: adds the request op ChoosePart, and the sub-steps block gains its flags byte and placeMask (Docs/WebClient/quest-tracker-v10.md). Every other server-to-client body is the v9 bytes apart from the header version.</summary>
        public const uint V10 = 10;

        /// <summary>Bit 0 of a v10 sub-steps block's flags byte: the block holds the parts of one step, in any order.</summary>
        public const byte SubStepsAnyOrder = 1;

        public const int MaxKillTaskRows = 256, MaxKillTaskCounters = 8, MaxCounterLabelBytes = 48;
        public const int MaxKillTaskNpcBytes = 64;

        /// <summary>The most bytes one kind 8 message takes; a longer list or change is split.</summary>
        public const int MaxKillTaskMessageBytes = MaxChunkBytes;

        public const int MaxKillTaskParts = 255;

        /// <summary>One kill task row: its u16 length and the bytes after it. Strings over their cap are cut on a code point.</summary>
        public static byte[] EncodeKillTaskRow(KillTaskRowView row)
        {
            if (row == null)
                throw new ArgumentException("A kill task row is null.");

            CheckBits((byte)row.Flags, 0x0F, "Kill task flags");

            if (row.State > KillTaskState.ReadyAgain)
                throw new ArgumentException($"Kill task state {(byte)row.State} is outside 0..6.");

            var counters = row.Counters ?? Array.Empty<KillTaskCounterView>();

            if (counters.Count > MaxKillTaskCounters)
                throw new ArgumentException($"A kill task row carries at most {MaxKillTaskCounters} counters, not {counters.Count}.");

            var id = Str(row.Id, MaxQuestIdBytes);
            var title = Str(row.Title, MaxTitleBytes);
            var npc = Str(row.Npc, MaxKillTaskNpcBytes);
            var text = Str(row.Text, MaxStepTextBytes);
            var labels = counters.Select(c => Str(c.Label, MaxCounterLabelBytes)).ToArray();
            var length = 1 + 1 + 4 + 4 + 4 + 1 + 1 + 2 + id.Length + 2 + title.Length + 2 + npc.Length + 2 + text.Length + labels.Sum(l => 2 + 2 + 2 + l.Length);

            var b = new byte[2 + length];
            BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)length);
            b[2] = (byte)row.State;
            b[3] = (byte)row.Flags;
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), row.TouchedAtUnix);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), row.TurnedInAtUnix);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), row.AvailableAtUnix);
            b[16] = (byte)counters.Count;
            var p = 18;
            PutStr(b, ref p, id);
            PutStr(b, ref p, title);
            PutStr(b, ref p, npc);
            PutStr(b, ref p, text);

            for (var i = 0; i < counters.Count; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p), counters[i].Have);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 2), counters[i].Need);
                p += 4;
                PutStr(b, ref p, labels[i]);
            }

            return b;
        }

        /// <summary>A full list, in as many messages as it takes (always at least one).</summary>
        public static IReadOnlyList<byte[]> EncodeKillTaskList(uint serverNowUnix, IReadOnlyList<KillTaskRowView> rows, uint version = V8)
            => PackKillTasks(serverNowUnix, rows.Select(EncodeKillTaskRow).ToList(), version, list: true);

        /// <summary>One change message. Refuses rows that do not fit one; <see cref="EncodeKillTaskChanges"/> splits them.</summary>
        public static byte[] EncodeKillTaskChange(uint serverNowUnix, IReadOnlyList<KillTaskRowView> rows, uint version = V8)
        {
            var messages = EncodeKillTaskChanges(serverNowUnix, rows, version);

            return messages.Count == 1
                ? messages[0]
                : throw new ArgumentException($"{rows.Count} changed rows do not fit one message ({messages.Count} are needed).");
        }

        /// <summary>The changed rows, in as many change messages as they take. No rows: one empty change.</summary>
        public static IReadOnlyList<byte[]> EncodeKillTaskChanges(uint serverNowUnix, IReadOnlyList<KillTaskRowView> rows, uint version = V8)
            => PackKillTasks(serverNowUnix, rows.Select(EncodeKillTaskRow).ToList(), version, list: false);

        /// <summary>Rows already encoded, split by the row and byte caps. A list numbers its messages; a change writes 0, 0.</summary>
        internal static IReadOnlyList<byte[]> PackKillTasks(uint serverNowUnix, IReadOnlyList<byte[]> rows, uint version, bool list)
        {
            if (version < V8)
                throw new ArgumentException("This message exists only from version 8.", nameof(version));

            var spans = new List<(int Start, int Count, int Bytes)>();
            int start = 0, count = 0, bytes = 0;

            for (var i = 0; i < rows.Count; i++)
            {
                if (count > 0 && (count == MaxKillTaskRows || HeaderLength + 2 + bytes + rows[i].Length > MaxKillTaskMessageBytes))
                {
                    spans.Add((start, count, bytes));
                    start = i;
                    count = 0;
                    bytes = 0;
                }

                count++;
                bytes += rows[i].Length;
            }

            spans.Add((start, count, bytes));

            // More than a u8 of parts can number is far past anything a character can hold; the tail is left out rather than mis-numbered.
            var parts = list ? Math.Min(spans.Count, MaxKillTaskParts) : spans.Count;
            var messages = new List<byte[]>(parts);

            for (var part = 0; part < parts; part++)
            {
                var span = spans[part];
                var message = new byte[HeaderLength + 2 + span.Bytes];
                WriteHeaderTo(message, QuestTrackerKind.KillTasks, (ushort)span.Count, serverNowUnix, version);
                message[HeaderLength] = list ? (byte)part : (byte)0;
                message[HeaderLength + 1] = list ? (byte)parts : (byte)0;
                var p = HeaderLength + 2;

                for (var i = span.Start; i < span.Start + span.Count; i++)
                {
                    Array.Copy(rows[i], 0, message, p, rows[i].Length);
                    p += rows[i].Length;
                }

                messages.Add(message);
            }

            return messages;
        }

        /// <summary>The most sub-steps a v6 sub-steps block carries.</summary>
        public const int MaxSubSteps = 32;

        /// <summary>The version a session is answered in: <c>min(client, 9)</c>, never below 1.</summary>
        public static uint Negotiate(uint clientVersion) => Math.Clamp(clientVersion, Version, MaxVersion);
        public const int HeaderLength = 12;
        public const int MaxSteps = 32;
        public const int MaxLogEntries = 256;
        public const int MaxQuestIdBytes = 48;
        public const int MaxTitleBytes = 64;
        public const int MaxWikiUrlBytes = 200;
        public const int MaxAttributionBytes = 96;
        public const int MaxStepTextBytes = 160;
        public const int MaxPinLabelBytes = 64;
        public const int MaxPinPlaceBytes = 48;

        /// <summary>The most ladder rows a kind 4 Stamps update carries.</summary>
        public const int MaxStampRows = 64;
        public const int MaxStampLabelBytes = 64;
        public const int SubscribeMinLength = 8;

        /// <summary>
        /// The most bytes one CatalogChunk or Status message may have (header included): 40 transport fragments of 448 data bytes
        /// (<c>PacketFragment.MaxFragmentDataSize</c>), about the size of the largest message the feed already sent (the v2 op List reply).
        /// </summary>
        public const int MaxChunkBytes = 40 * 448;

        /// <summary>Bytes after the header of a CatalogChunk before its entries: u64 hash, u16 index, u16 count, u16 total.</summary>
        public const int CatalogChunkFixed = 8 + 2 + 2 + 2;

        /// <summary>Bytes after the header of a Status message before its records: u64 hash, u16 firstIndex, u16 total, u8 recordLength.</summary>
        public const int StatusFixed = 8 + 2 + 2 + 1;

        /// <summary>Bytes of one v3 status record.</summary>
        public const int StatusRecordBytes = 6;

        public const int MaxGiverNameBytes = 64;
        public const int RequestMinLength = 10;

        public static byte[] EncodeTracker(uint serverNowUnix, QuestTrackerView view, uint version = Version)
        {
            view ??= QuestTrackerView.Empty;
            var steps = view.Steps ?? Array.Empty<QuestTrackerStepView>();

            if (steps.Count > MaxSteps)
                throw new ArgumentException($"A tracker update holds at most {MaxSteps} steps, got {steps.Count}.", nameof(view));

            using var ms = new System.IO.MemoryStream();
            WriteHeader(ms, QuestTrackerKind.Tracker, (ushort)steps.Count, serverNowUnix, version);

            WriteEntry(ms, EncodeQuestBlock(view, version));

            foreach (var step in steps)
                WriteEntry(ms, EncodeStep(step));

            if (view.Pin == null)
                WriteU16(ms, 0);
            else
                WriteEntry(ms, EncodePin(view.Pin));

            // v6 only: the sub-steps block. A v1-v5 session never sees it, whatever the view holds.
            if (version >= V6)
            {
                if (view.SubSteps == null)
                    WriteU16(ms, 0);
                else
                    WriteEntry(ms, EncodeSubSteps(view.SubSteps, steps.Count, version));
            }

            return ms.ToArray();
        }

        public static byte[] EncodeLog(uint serverNowUnix, QuestLogPageView page, uint version = Version)
        {
            page ??= QuestLogPageView.Empty;
            var entries = page.Entries ?? Array.Empty<QuestLogEntryView>();

            if (entries.Count > MaxLogEntries)
                throw new ArgumentException($"A log page holds at most {MaxLogEntries} entries, got {entries.Count}.", nameof(page));

            using var ms = new System.IO.MemoryStream();
            WriteHeader(ms, QuestTrackerKind.Log, (ushort)entries.Count, serverNowUnix, version);
            WriteU16(ms, page.Page);
            WriteU16(ms, page.Pages);

            foreach (var e in entries)
                WriteEntry(ms, EncodeLogEntry(e, version));

            return ms.ToArray();
        }

        /// <summary>v3 kind 5 CatalogState: the header (count 0), u64 catalogHash, u16 guideCount, u8 flags (bit0 RewardsPending).</summary>
        public static byte[] EncodeCatalogState(uint serverNowUnix, ulong catalogHash, ushort guideCount, bool rewardsPending, uint version = V3)
        {
            CheckV3(version);

            var b = new byte[HeaderLength + 8 + 2 + 1];
            WriteHeaderTo(b, QuestTrackerKind.CatalogState, 0, serverNowUnix, version);
            BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(HeaderLength), catalogHash);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(HeaderLength + 8), guideCount);
            b[HeaderLength + 10] = (byte)(rewardsPending ? 1 : 0);
            return b;
        }

        /// <summary>
        /// One catalog entry as sent: the u16 entry length then the body (flags, tier, levels, giver wcid, id, title, giver name, reward tail). The bytes
        /// the catalog hash covers, and what <see cref="EncodeCatalogChunk"/> writes. <paramref name="version"/> 4 or more appends the requiresGuides tail
        /// (u8 count, then that many id strings of at most <see cref="MaxQuestIdBytes"/> bytes) after the reward lines, and 5 or more then the season tail (u8 seasonKind, and for kind 2 u32 windowStartUnix, u32 windowEndUnix), and 9 or more then u16 recommendedMax; any version below 4 writes exactly the v3 bytes.
        /// </summary>
        public static byte[] EncodeCatalogEntry(QuestCatalogEntryView e, uint version = V3)
        {
            if (e == null)
                throw new ArgumentException("A catalog entry is null.");

            CheckBits((byte)e.Flags, 0x07, "Catalog entry flags");

            if (e.Tier < QuestTier.A || e.Tier > QuestTier.C)
                throw new ArgumentException($"Catalog tier {(byte)e.Tier} is outside 1..3.");

            var reward = e.Reward ?? QuestRewardBlock.Unknown;
            CheckBits((byte)reward.Flags, 0x07, "Reward flags");

            if (reward.Status > QuestRewardStatus.Unknown)
                throw new ArgumentException($"Reward status {(byte)reward.Status} is outside 0..2.");

            var id = Str(e.QuestId, MaxQuestIdBytes);
            var title = Str(e.Title, MaxTitleBytes);
            var giver = Str(e.GiverName, MaxGiverNameBytes);
            var lines = (reward.Lines ?? Array.Empty<string>()).Take(QuestRewardBlock.MaxLines).Select(l => Str(l, QuestRewardBlock.MaxLineBytes)).ToArray();

            var requires = version >= V4
                ? (e.RequiresGuides ?? Array.Empty<string>()).Take(MaxRequiresGuides).Select(r => Str(r, MaxQuestIdBytes)).ToArray()
                : Array.Empty<byte[]>();

            // Checked only for v5: the v3 and v4 encodings never read the season, so a bad view can never change a frozen byte.
            if (version >= V5 && e.SeasonKind > QuestSeasonKind.SeasonalWindow)
                throw new ArgumentException($"Season kind {(byte)e.SeasonKind} is outside 0..2.");

            if (version >= V5 && e.SeasonKind == QuestSeasonKind.SeasonalWindow && !(e.WindowStartUnix > 0 && e.WindowStartUnix < e.WindowEndUnix))
                throw new ArgumentException($"A seasonal window must satisfy 0 < start < end, got {e.WindowStartUnix}..{e.WindowEndUnix}.");

            // v5 season tail: u8 seasonKind, then for kind 2 u32 windowStartUnix and u32 windowEndUnix.
            var seasonTail = version >= V5 ? (e.SeasonKind == QuestSeasonKind.SeasonalWindow ? 1 + 4 + 4 : 1) : 0;

            var body = 1 + 1 + 2 + 2 + 2 + 4 + 2 + id.Length + 2 + title.Length + 2 + giver.Length + 1 + 1 + 4 + 1 + lines.Sum(l => 2 + l.Length)
                + (version >= V4 ? 1 + requires.Sum(r => 2 + r.Length) : 0) + seasonTail + (version >= V9 ? 2 : 0);
            var b = new byte[2 + body];
            BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)body);
            b[2] = (byte)e.Flags;
            b[3] = (byte)e.Tier;
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), e.LevelMin);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6), e.LevelRec);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8), e.LevelMax);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(10), e.GiverWcid);
            var p = 14;
            PutStr(b, ref p, id);
            PutStr(b, ref p, title);
            PutStr(b, ref p, giver);
            b[p] = (byte)reward.Status;
            b[p + 1] = (byte)reward.Flags;
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p + 2), reward.Categories);
            b[p + 6] = (byte)lines.Length;
            p += 7;

            foreach (var line in lines)
                PutStr(b, ref p, line);

            if (version >= V4)
            {
                b[p++] = (byte)requires.Length;

                foreach (var r in requires)
                    PutStr(b, ref p, r);
            }

            if (version >= V5)
            {
                b[p++] = (byte)e.SeasonKind;

                if (e.SeasonKind == QuestSeasonKind.SeasonalWindow)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p), e.WindowStartUnix);
                    BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p + 4), e.WindowEndUnix);
                    p += 8;
                }
            }

            if (version >= V9)
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p), e.LevelRecMax);

            return b;
        }

        /// <summary>
        /// The catalog hash: the first 8 bytes of the SHA-256 of every encoded entry (<see cref="EncodeCatalogEntry"/>, length prefix included) in order,
        /// as a u64 whose little-endian bytes are the digest's first 8 bytes. An all-zero result becomes 1, so 0 can mean "nothing held".
        /// </summary>
        public static ulong CatalogHash(IReadOnlyList<byte[]> encodedEntries)
        {
            using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);

            foreach (var e in encodedEntries)
                sha.AppendData(e);

            Span<byte> digest = stackalloc byte[32];
            sha.GetHashAndReset(digest);

            var h = BinaryPrimitives.ReadUInt64LittleEndian(digest);
            return h == 0 ? 1UL : h;
        }

        /// <summary>
        /// Cuts the encoded entries into chunks, greedily and in order: an entry joins the current chunk while the whole message (header, fixed fields, entries)
        /// stays within <see cref="MaxChunkBytes"/>. Returns the [start, count) range of each chunk; an empty catalog is one empty chunk. An entry larger than a
        /// chunk can hold gets a chunk of its own (cannot happen with the field limits: an entry is under 600 bytes).
        /// </summary>
        public static IReadOnlyList<(int Start, int Count)> PlanChunks(IReadOnlyList<byte[]> encodedEntries, int maxBytes = MaxChunkBytes)
        {
            var chunks = new List<(int, int)>();
            var start = 0;
            var size = HeaderLength + CatalogChunkFixed;

            for (var i = 0; i < encodedEntries.Count; i++)
            {
                if (i > start && size + encodedEntries[i].Length > maxBytes)
                {
                    chunks.Add((start, i - start));
                    start = i;
                    size = HeaderLength + CatalogChunkFixed;
                }

                size += encodedEntries[i].Length;
            }

            chunks.Add((start, encodedEntries.Count - start));
            return chunks;
        }

        /// <summary>v3 kind 6 CatalogChunk: the header (count = entries), u64 catalogHash, u16 chunkIndex, u16 chunkCount, u16 totalGuides, then the encoded entries.</summary>
        public static byte[] EncodeCatalogChunk(uint serverNowUnix, ulong catalogHash, ushort chunkIndex, ushort chunkCount, ushort totalGuides, IReadOnlyList<byte[]> encodedEntries, int start, int count, uint version = V3)
        {
            CheckV3(version);

            var size = HeaderLength + CatalogChunkFixed;

            for (var i = start; i < start + count; i++)
                size += encodedEntries[i].Length;

            var b = new byte[size];
            WriteHeaderTo(b, QuestTrackerKind.CatalogChunk, (ushort)count, serverNowUnix, version);
            BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(HeaderLength), catalogHash);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(HeaderLength + 8), chunkIndex);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(HeaderLength + 10), chunkCount);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(HeaderLength + 12), totalGuides);
            var p = HeaderLength + CatalogChunkFixed;

            for (var i = start; i < start + count; i++)
            {
                Array.Copy(encodedEntries[i], 0, b, p, encodedEntries[i].Length);
                p += encodedEntries[i].Length;
            }

            return b;
        }

        /// <summary>
        /// v3 kind 7 Status: the header (count = records), u64 catalogHash, u16 firstIndex, u16 total, u8 recordLength (6), then per record u8 flags,
        /// u8 kindGroup (bits 0-1 kind, bits 2-3 group) and u32 availableAtUnix. Only <paramref name="count"/> records from <paramref name="start"/> are written.
        /// </summary>
        public static byte[] EncodeStatus(uint serverNowUnix, ulong catalogHash, ushort total, IReadOnlyList<QuestStatusRecordView> records, int start, int count, uint version = V3)
        {
            CheckV3(version);

            var b = new byte[HeaderLength + StatusFixed + count * StatusRecordBytes];
            WriteHeaderTo(b, QuestTrackerKind.Status, (ushort)count, serverNowUnix, version);
            BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(HeaderLength), catalogHash);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(HeaderLength + 8), (ushort)start);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(HeaderLength + 10), total);
            b[HeaderLength + 12] = StatusRecordBytes;
            var p = HeaderLength + StatusFixed;

            for (var i = start; i < start + count; i++)
            {
                var r = records[i];
                CheckBits((byte)r.Flags, version >= V5 ? (byte)0xFF : version >= V4 ? (byte)0x7F : (byte)0x3F, "Status flags");
                CheckKind(r.Kind);

                if (r.Group > QuestStatusGroup.Complete)
                    throw new ArgumentException($"Status group {(byte)r.Group} is outside 0..3.");

                b[p] = (byte)r.Flags;
                b[p + 1] = (byte)((byte)r.Kind | ((byte)r.Group << 2));
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p + 2), r.AvailableAtUnix);
                p += StatusRecordBytes;
            }

            return b;
        }

        /// <summary>How many status records fit one message within <see cref="MaxChunkBytes"/>.</summary>
        public static int StatusRecordsPerMessage => (MaxChunkBytes - HeaderLength - StatusFixed) / StatusRecordBytes;

        private static void CheckV3(uint version)
        {
            if (version < 3)
                throw new ArgumentException("This message exists only in version 3.", nameof(version));
        }

        private static void WriteHeaderTo(byte[] dest, QuestTrackerKind kind, ushort count, uint serverNowUnix, uint version)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dest, version);
            dest[4] = (byte)kind;
            dest[5] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(dest.AsSpan(6), count);
            BinaryPrimitives.WriteUInt32LittleEndian(dest.AsSpan(8), serverNowUnix);
        }

        /// <summary>The Disabled update: count 0, so the client clears its tracker.</summary>
        public static byte[] EncodeDisabled(uint serverNowUnix, uint version = Version)
        {
            using var ms = new System.IO.MemoryStream();
            WriteHeader(ms, QuestTrackerKind.Disabled, 0, serverNowUnix, version);
            return ms.ToArray();
        }

        /// <summary>
        /// v2 kind 3 QuestStarted: the header (count 0), then a u16 body length, then questId (u16 length + at most 48 bytes), title (at most 64),
        /// u16 levelMin and u8 questKind. The length counts the bytes after itself, so a reader skips fields a later change appends. Sent to v2
        /// sessions only; the caller never asks for it on a v1 session.
        /// </summary>
        public static byte[] EncodeQuestStarted(uint serverNowUnix, QuestStartedView view, uint version = 2)
        {
            if (view == null)
                throw new ArgumentNullException(nameof(view));

            if (version < 2)
                throw new ArgumentException("QuestStarted exists only in version 2.", nameof(version));

            CheckKind(view.Kind);

            var id = Str(view.QuestId, MaxQuestIdBytes);
            var title = Str(view.Title, MaxTitleBytes);

            var body = new byte[2 + id.Length + 2 + title.Length + 2 + 1];
            var p = 0;
            PutStr(body, ref p, id);
            PutStr(body, ref p, title);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(p), view.LevelMin);
            body[p + 2] = (byte)view.Kind;

            using var ms = new System.IO.MemoryStream();
            WriteHeader(ms, QuestTrackerKind.QuestStarted, 0, serverNowUnix, version);
            WriteEntry(ms, body);
            return ms.ToArray();
        }

        /// <summary>
        /// v2 kind 4 Stamps: the header (count = rows), then u32 ownCount, u32 accountTotal, u32 highWater, u8 flags (bit0 Enabled), then per row
        /// a u16 rowLength (the bytes after it), u32 threshold, u8 flags (Reached, Gem, GemClaimed) and a label (u16 length + at most 64 bytes).
        /// Sent to v2 sessions only; the caller never asks for it on a v1 session. More than 64 rows throws: the caller caps the ladder.
        /// </summary>
        public static byte[] EncodeStamps(uint serverNowUnix, QuestStampsView view, uint version = 2)
        {
            view ??= QuestStampsView.Empty;

            if (version < 2)
                throw new ArgumentException("Stamps exists only in version 2.", nameof(version));

            var rows = view.Rows ?? Array.Empty<QuestStampRowView>();

            if (rows.Count > MaxStampRows)
                throw new ArgumentException($"A stamps update holds at most {MaxStampRows} rows, got {rows.Count}.", nameof(view));

            using var ms = new System.IO.MemoryStream();
            WriteHeader(ms, QuestTrackerKind.Stamps, (ushort)rows.Count, serverNowUnix, version);

            Span<byte> head = stackalloc byte[13];
            BinaryPrimitives.WriteUInt32LittleEndian(head, view.OwnCount);
            BinaryPrimitives.WriteUInt32LittleEndian(head.Slice(4), view.AccountTotal);
            BinaryPrimitives.WriteUInt32LittleEndian(head.Slice(8), view.HighWater);
            head[12] = (byte)(view.Enabled ? 1 : 0);
            ms.Write(head);

            foreach (var row in rows)
            {
                if (row == null)
                    throw new ArgumentException("A stamps row is null.", nameof(view));

                CheckBits((byte)row.Flags, 0xFF, "Stamp row flags");

                if ((row.Flags & QuestStampRowFlags.GemClaimed) != 0 && (row.Flags & QuestStampRowFlags.Gem) == 0)
                    throw new ArgumentException("A stamp row cannot have its gem claimed without a gem.", nameof(view));

                if ((row.Flags & QuestStampRowFlags.CrateClaimed) != 0 && row.Flags.CrateTier() == QuestStampCrateTier.None)
                    throw new ArgumentException("A stamp row cannot have its crate claimed without a crate.", nameof(view));

                if ((row.Flags & QuestStampRowFlags.PackClaimed) != 0 && (row.Flags & QuestStampRowFlags.Pack) == 0)
                    throw new ArgumentException("A stamp row cannot have its pack claimed without a pack.", nameof(view));

                var label = Str(row.Label, MaxStampLabelBytes);
                var b = new byte[4 + 1 + 2 + label.Length];
                BinaryPrimitives.WriteUInt32LittleEndian(b, row.Threshold);
                b[4] = (byte)row.Flags;
                var p = 5;
                PutStr(b, ref p, label);
                WriteEntry(ms, b);
            }

            return ms.ToArray();
        }

        /// <summary>
        /// v9 kind 9 RandomOffer: the header (count 1), then a u16 block length, then u8 flags, u16 recommended, u16 recommendedMax, questId,
        /// title and the v2 tail. The length counts the bytes after itself, so a reader skips fields a later version appends.
        /// </summary>
        public static byte[] EncodeRandomOffer(uint serverNowUnix, RandomOfferView view, uint version = V9)
        {
            if (view == null)
                throw new ArgumentNullException(nameof(view));

            if (version < V9)
                throw new ArgumentException("This message exists only from version 9.", nameof(version));

            CheckBits((byte)view.Flags, 0x0F, "Random offer flags");

            var id = Str(view.QuestId, MaxQuestIdBytes);
            var title = Str(view.Title, MaxTitleBytes);
            var tail = EncodeRewardTail(view.LevelMin, view.LevelMax, view.Kind, view.Reward ?? QuestRewardBlock.Unknown);

            var body = new byte[1 + 2 + 2 + 2 + id.Length + 2 + title.Length + tail.Length];
            body[0] = (byte)view.Flags;
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(1), view.Recommended);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(3), view.RecommendedMax);
            var p = 5;
            PutStr(body, ref p, id);
            PutStr(body, ref p, title);
            Array.Copy(tail, 0, body, p, tail.Length);

            using var ms = new System.IO.MemoryStream();
            WriteHeader(ms, QuestTrackerKind.RandomOffer, 1, serverNowUnix, version);
            WriteEntry(ms, body);
            return ms.ToArray();
        }

        /// <summary>The v2 tail: u16 levelMin, u16 levelMax, u8 questKind, u8 rewardStatus, u8 rewardFlags, u8 lineCount, then the lines.</summary>
        private static byte[] EncodeRewardTail(ushort levelMin, ushort levelMax, QuestKind kind, QuestRewardBlock reward)
        {
            CheckKind(kind);
            CheckBits((byte)reward.Flags, 0x07, "Reward flags");

            if (reward.Status > QuestRewardStatus.Unknown)
                throw new ArgumentException($"Reward status {(byte)reward.Status} is outside 0..2.");

            var lines = (reward.Lines ?? Array.Empty<string>()).Take(QuestRewardBlock.MaxLines).Select(l => Str(l, QuestRewardBlock.MaxLineBytes)).ToArray();

            var b = new byte[2 + 2 + 1 + 1 + 1 + 1 + lines.Sum(l => 2 + l.Length)];
            BinaryPrimitives.WriteUInt16LittleEndian(b, levelMin);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), levelMax);
            b[4] = (byte)kind;
            b[5] = (byte)reward.Status;
            b[6] = (byte)reward.Flags;
            b[7] = (byte)lines.Length;
            var p = 8;

            foreach (var line in lines)
                PutStr(b, ref p, line);

            return b;
        }

        private static void CheckKind(QuestKind kind)
        {
            if (kind > QuestKind.Repeatable)
                throw new ArgumentException($"Quest kind {(byte)kind} is outside 0..3.");
        }

        private static void WriteHeader(System.IO.Stream s, QuestTrackerKind kind, ushort count, uint serverNowUnix, uint version)
        {
            Span<byte> buf = stackalloc byte[HeaderLength];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, version);
            buf[4] = (byte)kind;
            buf[5] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(6), count);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(8), serverNowUnix);
            s.Write(buf);
        }

        private static void WriteU16(System.IO.Stream s, ushort v)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(b, v);
            s.Write(b);
        }

        /// <summary>A u16 length then the body. Every block and entry is written this way, so a v1 reader can skip an unknown tail.</summary>
        private static void WriteEntry(System.IO.Stream s, byte[] body)
        {
            if (body.Length > ushort.MaxValue)
                throw new InvalidOperationException("An entry is longer than a u16 length can carry.");

            WriteU16(s, (ushort)body.Length);
            s.Write(body, 0, body.Length);
        }

        private static void CheckBits(byte value, byte defined, string what)
        {
            if ((value & ~defined) != 0)
                throw new ArgumentException($"{what} {value:X2} sets bits outside the v1 definition {defined:X2}.");
        }

        private static void CheckTier(QuestTier tier)
        {
            if (tier > QuestTier.C)
                throw new ArgumentException($"Tier {(byte)tier} is outside 0..3.");
        }

        private static byte[] Str(string s, int maxBytes) => QuestStatusWire.TruncateUtf8(s ?? "", maxBytes);

        private static void PutStr(byte[] dest, ref int p, byte[] str)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dest.AsSpan(p), (ushort)str.Length);
            Array.Copy(str, 0, dest, p + 2, str.Length);
            p += 2 + str.Length;
        }

        private static byte[] EncodeQuestBlock(QuestTrackerView v, uint version)
        {
            CheckBits((byte)v.Flags, version >= V5 ? (byte)0xFF : (byte)0x7F, "Quest block flags");
            CheckTier(v.Tier);

            var id = Str(v.QuestId, MaxQuestIdBytes);
            var title = Str(v.Title, MaxTitleBytes);
            var wiki = Str(v.WikiUrl, MaxWikiUrlBytes);
            var attribution = Str(v.Attribution, MaxAttributionBytes);

            // v2 tail; a v1 block has none.
            var tail = version >= 2 ? EncodeRewardTail(v.LevelMin, v.LevelMax, v.Kind, v.Reward ?? QuestRewardBlock.Unknown) : Array.Empty<byte>();

            var b = new byte[1 + 1 + 1 + 1 + 4 + 8 + id.Length + title.Length + wiki.Length + attribution.Length + tail.Length];
            b[0] = (byte)v.Flags;
            b[1] = (byte)v.Tier;
            b[2] = v.CurrentStep;
            b[3] = 0;
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), v.AvailableAtUnix);
            var p = 8;
            PutStr(b, ref p, id);
            PutStr(b, ref p, title);
            PutStr(b, ref p, wiki);
            PutStr(b, ref p, attribution);
            Array.Copy(tail, 0, b, p, tail.Length);

            return b;
        }

        private static byte[] EncodeStep(QuestTrackerStepView s)
        {
            if (s == null)
                throw new ArgumentException("A step is null.");

            if (s.State > QuestStepState.Hidden)
                throw new ArgumentException($"Step state {(byte)s.State} is outside 0..3.");

            // Every bit of the step flags byte is defined (bit7 is Guided), so there is no undefined bit to refuse.
            // A Hidden step reveals nothing: no text, and the Counter, Npc, Markable, Marked, EarnsStamp and Guided flags and their fields are dropped.
            var hidden = s.State == QuestStepState.Hidden;
            var flags = hidden ? s.Flags & ~(QuestStepFlags.Counter | QuestStepFlags.Npc | QuestStepFlags.Markable | QuestStepFlags.Marked | QuestStepFlags.EarnsStamp | QuestStepFlags.Guided) : s.Flags;
            var text = hidden ? Array.Empty<byte>() : Str(s.Text, MaxStepTextBytes);
            var counter = (flags & QuestStepFlags.Counter) != 0;
            var npc = (flags & QuestStepFlags.Npc) != 0;

            var b = new byte[2 + (counter ? 4 : 0) + (npc ? 4 : 0) + 2 + text.Length];
            b[0] = (byte)s.State;
            b[1] = (byte)flags;
            var p = 2;

            if (counter)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p), s.Have);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p + 2), s.Need);
                p += 4;
            }

            if (npc)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p), s.NpcWcid);
                p += 4;
            }

            PutStr(b, ref p, text);
            return b;
        }

        /// <summary>
        /// v6 sub-steps body: u8 parentStep, u8 currentSub, u8 subCount, u8 reserved 0, str innerQuestId, str innerTitle, then subCount length-prefixed steps in the EncodeStep
        /// layout. From v10 the reserved byte is <c>flags</c> and a u32 <c>placeMask</c> follows the last step, inside subLen.
        /// </summary>
        private static byte[] EncodeSubSteps(QuestTrackerSubStepsView sub, int headerStepCount, uint version)
        {
            var steps = sub.Steps ?? Array.Empty<QuestTrackerStepView>();

            if (steps.Count < 1 || steps.Count > MaxSubSteps)
                throw new ArgumentException($"A sub-steps block holds 1 to {MaxSubSteps} steps, got {steps.Count}.", nameof(sub));

            if (sub.ParentStep >= headerStepCount)
                throw new ArgumentException($"Sub-steps parent step {sub.ParentStep} is outside the {headerStepCount} header steps.", nameof(sub));

            if (sub.CurrentSub != QuestTrackerSubStepsView.NoCurrentSub && sub.CurrentSub >= steps.Count)
                throw new ArgumentException($"Current sub-step {sub.CurrentSub} is outside the {steps.Count} sub-steps.", nameof(sub));

            var v10 = version >= V10;

            if (v10 && steps.Count < 32 && sub.PlaceMask >> steps.Count != 0)
                throw new ArgumentException($"The place mask 0x{sub.PlaceMask:X} names a sub-step past the {steps.Count} sent.", nameof(sub));

            var id = Str(sub.InnerQuestId, MaxQuestIdBytes);
            var title = Str(sub.InnerTitle, MaxTitleBytes);
            var encoded = steps.Select(EncodeStep).ToArray();

            var b = new byte[4 + 2 + id.Length + 2 + title.Length + encoded.Sum(e => 2 + e.Length) + (v10 ? 4 : 0)];
            b[0] = sub.ParentStep;
            b[1] = sub.CurrentSub;
            b[2] = (byte)steps.Count;
            b[3] = v10 && sub.AnyOrder ? SubStepsAnyOrder : (byte)0;
            var p = 4;
            PutStr(b, ref p, id);
            PutStr(b, ref p, title);

            foreach (var e in encoded)
                PutStr(b, ref p, e);

            if (v10)
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p), sub.PlaceMask);

            return b;
        }

        private static byte[] EncodePin(QuestTrackerPinView pin)
        {
            if (pin.Mode < QuestPinMode.Beam || pin.Mode > QuestPinMode.Unreachable)
                throw new ArgumentException($"Pin mode {(byte)pin.Mode} is outside 1..3.");

            CheckBits((byte)pin.Flags, 0x07, "Pin flags");

            var label = Str(pin.Label, MaxPinLabelBytes);
            var place = Str(pin.Place, MaxPinPlaceBytes);

            var b = new byte[1 + 1 + 4 + 12 + 2 + 2 + label.Length + 2 + place.Length];
            b[0] = (byte)pin.Mode;
            b[1] = (byte)pin.Flags;
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(2), pin.CellId);
            BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(6), pin.X);
            BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(10), pin.Y);
            BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(14), pin.Z);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(18), pin.RealmId);
            var p = 20;
            PutStr(b, ref p, label);
            PutStr(b, ref p, place);
            return b;
        }

        private static byte[] EncodeLogEntry(QuestLogEntryView e, uint version)
        {
            if (e == null)
                throw new ArgumentException("A log entry is null.");

            CheckBits((byte)e.Flags, 0x3F, "Log flags");
            CheckTier(e.Tier);

            var id = Str(e.QuestId, MaxQuestIdBytes);
            var title = Str(e.Title, MaxTitleBytes);

            var v2 = version >= 2;

            if (v2)
            {
                CheckKind(e.Kind);
                CheckBits((byte)e.Flags2, 0x01, "Log flags2");
            }

            var b = new byte[1 + 1 + 2 + 2 + 4 + 2 + id.Length + 2 + title.Length + (v2 ? 2 : 0)];
            b[0] = (byte)e.Flags;
            b[1] = (byte)e.Tier;
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), e.LevelMin);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), e.LevelMax);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(6), e.AvailableAtUnix);
            var p = 10;
            PutStr(b, ref p, id);
            PutStr(b, ref p, title);

            if (v2)
            {
                b[p] = (byte)e.Kind;
                b[p + 1] = (byte)e.Flags2;
            }

            return b;
        }

        /// <summary>
        /// Parses the body of a QuestTrackerSubscribe: u32 version, u32 flags. A payload under 8 bytes or version 0
        /// returns false; trailing bytes are ignored; never throws.
        /// </summary>
        public static bool TryParseSubscribe(ReadOnlySpan<byte> payload, out uint version, out uint flags)
        {
            version = 0;
            flags = 0;

            if (payload.Length < SubscribeMinLength)
                return false;

            var v = BinaryPrimitives.ReadUInt32LittleEndian(payload);

            if (v == 0)
                return false;

            version = v;
            flags = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4));
            return true;
        }

        /// <summary>
        /// Parses the body of a QuestTrackerRequest. A payload under 10 bytes, a version other than 1, an op outside 1..12,
        /// a questId length running past the end, or a questId that is not valid UTF-8 returns false; never throws. A
        /// questId over 48 bytes is cut to 48 on a code point boundary. Trailing bytes are ignored.
        /// </summary>
        public static bool TryParseRequest(ReadOnlySpan<byte> payload, out QuestTrackerRequest request)
        {
            request = default;

            if (payload.Length < RequestMinLength)
                return false;

            if (BinaryPrimitives.ReadUInt32LittleEndian(payload) != Version)
                return false;

            var op = payload[4];

            if (op < (byte)QuestTrackerOp.Track || op > (byte)QuestTrackerOp.ChoosePart)
                return false;

            var page = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(6));
            var idLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(8));

            if (payload.Length < RequestMinLength + idLen)
                return false;

            string id;

            try
            {
                id = new UTF8Encoding(false, true).GetString(payload.Slice(RequestMinLength, idLen));
            }
            catch (ArgumentException)
            {
                return false;
            }

            id = Encoding.UTF8.GetString(QuestStatusWire.TruncateUtf8(id, MaxQuestIdBytes));

            // The v3 ops carry the client's catalog hash after the questId; absent or short bytes read as 0 (nothing held).
            ulong hash = 0;

            if (op == (byte)QuestTrackerOp.CatalogRequest || op == (byte)QuestTrackerOp.StatusRequest)
            {
                var tail = payload.Slice(RequestMinLength + idLen);

                if (tail.Length >= 8)
                    hash = BinaryPrimitives.ReadUInt64LittleEndian(tail);
            }

            // The v7 op carries the reward category mask there instead; absent or short bytes read as 0 (any reward).
            uint rewardMask = 0;

            if (op == (byte)QuestTrackerOp.RandomFiltered)
            {
                var tail = payload.Slice(RequestMinLength + idLen);

                if (tail.Length >= 4)
                    rewardMask = BinaryPrimitives.ReadUInt32LittleEndian(tail);
            }

            request = new QuestTrackerRequest((QuestTrackerOp)op, page, id, hash, rewardMask);
            return true;
        }
    }
}
