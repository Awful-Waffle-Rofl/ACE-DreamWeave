using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.Tests.QuestTracker.Portals;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>A character for the tracker evaluator: stamps with solves and last-completed times, item counts, a level and cooldowns.</summary>
    internal class FakeTrackerFacts : IQuestTrackerFacts
    {
        private readonly Dictionary<string, (int Solves, long Last)> rows = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long?> nextSolve = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> maxed = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<uint, long> items = new();

        public long NowUnix { get; set; } = 1_000_000;
        public int Level { get; set; } = 10;
        public bool InFellowship { get; set; }
        public bool IsMule { get; set; }
        public bool IsPvpTemplate { get; set; }

        /// <summary>Every stamp name asked about, for the "only the guide's stamps are read" checks.</summary>
        public List<string> HasQuestCalls { get; } = new();

        public FakeTrackerFacts Stamp(string name, int solves = 1, long? last = null)
        {
            rows[name] = (solves, last ?? NowUnix);
            return this;
        }

        public FakeTrackerFacts Erase(string name)
        {
            rows.Remove(name);
            return this;
        }

        public FakeTrackerFacts Items(uint wcid, long count)
        {
            items[wcid] = count;
            return this;
        }

        /// <summary>The world quest exists and can be solved at <paramref name="atUnix"/> (0 or in the past: now).</summary>
        public FakeTrackerFacts WorldQuest(string name, long atUnix = 0)
        {
            nextSolve[name] = atUnix;
            return this;
        }

        public FakeTrackerFacts MaxedOut(string name)
        {
            maxed.Add(name);
            nextSolve[name] = null;
            return this;
        }

        private readonly HashSet<string> payable = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The quest names a stamp would still pay for (the QuestStampWouldPay answer).</summary>
        public FakeTrackerFacts Pays(params string[] names)
        {
            foreach (var n in names)
                payable.Add(n);

            return this;
        }

        /// <summary>The player-wide half (stamps on, not a mule or PvP template). Default true.</summary>
        public bool StampsActive { get; set; } = true;

        /// <summary>How many times the evaluator asked each half, for the "only the feed and /quest next pay for the icon" checks.</summary>
        public int ActiveCalls { get; private set; }
        public int WouldPayCalls { get; private set; }

        public bool QuestStampsActive
        {
            get { ActiveCalls++; return StampsActive; }
        }

        public virtual bool QuestStampWouldPay(string questName)
        {
            WouldPayCalls++;
            return payable.Contains(questName);
        }

        public virtual long CountItems(uint wcid) => items.TryGetValue(wcid, out var n) ? n : 0;

        public virtual bool HasQuest(string questName)
        {
            HasQuestCalls.Add(questName);
            return rows.ContainsKey(questName);
        }

        public virtual int GetQuestSolves(string questName) => rows.TryGetValue(questName, out var r) ? r.Solves : 0;
        public virtual long GetQuestLastSolvedUnix(string questName) => rows.TryGetValue(questName, out var r) ? r.Last : 0;
        public bool IsMaxSolves(string questName) => maxed.Contains(questName);
        public long? GetNextSolveUnix(string questName) => nextSolve.TryGetValue(questName, out var n) ? n : null;
        private readonly Dictionary<string, (int MaxSolves, int MinDelta)> worldRows = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The world quest row as the non-blocking cache would return it (MaxSolves -1 = no limit). No row: both reads are null.</summary>
        public FakeTrackerFacts WorldRow(string name, int maxSolves, int minDelta)
        {
            worldRows[name] = (maxSolves, minDelta);
            return this;
        }

        public int? GetMaxSolves(string questName) => worldRows.TryGetValue(questName, out var r) ? r.MaxSolves : null;
        public int? GetRawMinDelta(string questName) => worldRows.TryGetValue(questName, out var r) ? r.MinDelta : null;
        private readonly HashSet<string> activeEvents = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Names the world events that are On (the IsEventActive answer); an event never named reads closed, like an unknown event in production.</summary>
        public FakeTrackerFacts EventOn(params string[] names)
        {
            foreach (var n in names)
                activeEvents.Add(n);

            return this;
        }

        public FakeTrackerFacts EventOff(params string[] names)
        {
            foreach (var n in names)
                activeEvents.Remove(n);

            return this;
        }

        public virtual bool IsEventActive(string eventName) => eventName != null && activeEvents.Contains(eventName);

        /// <summary>The player's chosen part, as Player.QuestPartChoice holds it; <see cref="FeedRig"/> writes it from op ChoosePart.</summary>
        public QuestPartChoice Choice { get; set; }

        public string ChosenPart(string guideId, string stepId) => Choice is { } c && c.GuideId == guideId && c.StepId == stepId ? c.PartId : null;

        public int? GetIntStat(PropertyInt property) => null;
        public long? GetInt64Stat(PropertyInt64 property) => null;
        public double? GetFloatStat(PropertyFloat property) => null;
        public bool? GetBoolStat(PropertyBool property) => null;
        public string GetStringStat(PropertyString property) => null;
        public long? GetAttribute(PropertyAttribute attribute, bool raw) => null;
        public long? GetVital(PropertyAttribute2nd vital, bool raw) => null;
        public long? GetSkill(Skill skill, bool raw) => null;
        public SkillAdvancementClass? GetSkillAdvancement(Skill skill) => null;
    }

    /// <summary>Hand-built guides. They skip the lint on purpose, so a test can hold a guide the lint would refuse (40 steps).</summary>
    internal static class Gd
    {
        public static StampCondition Stamp(string name, int? min = null) => new(name, min);
        public static StampCountCondition Count(string name, int need) => new(name, need);
        public static HasItemCondition Item(int wcid, int count = 1) => new(wcid, count);
        public static AllOfCondition All(params QuestCondition[] c) => new(c);
        public static AnyOfCondition Any(params QuestCondition[] c) => new(c);
        public static ManualCondition Manual() => new();
        public static KillCondition KillDet(int need, params int[] wcids) => new(wcids, need);
        public static EnterCondition EnterDet(string set) => new(set);
        public static HandInCondition HandInDet(int[] items, int[] npcs) => new(items, npcs);
        public static TalkCondition TalkDet(params int[] npcs) => new(npcs);
        public static AllStepsCondition AllSteps() => new();

        public static QuestGuideStep Step(string id, QuestCondition done, bool optional = false, int? npc = null, QuestLocation pin = null, params QuestLocation[] via)
            => new(id, "Step " + id, done, npc, pin, via, optional);

        /// <summary>An optional step with the guide's <c>guided</c> field set (null = unset: the runtime default decides).</summary>
        public static QuestGuideStep Side(string id, QuestCondition done, bool? guided = true, int? npc = null)
            => new(id, "Step " + id, done, npc, null, Array.Empty<QuestLocation>(), true, Guided: guided);

        /// <summary>A required step the guide flags bypassable (markable by hand).</summary>
        public static QuestGuideStep Bypass(string id, QuestCondition done, int? npc = null)
            => new(id, "Step " + id, done, npc, null, Array.Empty<QuestLocation>(), false, Bypassable: true);

        public static QuestGuide Guide(string id, IReadOnlyList<QuestGuideStep> steps, QuestCondition complete = null, QuestGuideTier tier = QuestGuideTier.A,
            bool exclusive = false, string resetOn = null, string cooldownStamp = null, QuestGuideSpoilers spoilers = QuestGuideSpoilers.All,
            string title = null, string wiki = "https://wiki.example/" , int? levelMin = 1, int? levelMax = null, IReadOnlyList<QuestCondition> requires = null,
            Dictionary<string, IReadOnlyList<ushort>> sets = null, string attribution = null, QuestGuideGiver giver = null, int? levelRec = null, string untrackOnLeave = null, int realm = 0, QuestGuideNext next = null, QuestGuideRewards rewards = null, IReadOnlyList<string> requiresGuides = null, QuestGuideSeason season = null, string kind = null,
            int? levelRecMax = null, bool needsGroup = false, bool offeredByRandom = true, bool? killTask = null)
            => new(1, id, title ?? ("Title of " + id), tier, exclusive, new QuestGuideLevel(levelMin, levelRec, levelMax, levelRecMax), giver,
                new QuestGuideRepeat(resetOn, cooldownStamp, kind), requires, spoilers, wiki,
                new QuestGuideSource(attribution == null ? "curated" : "fandom", null, null, null, null, attribution),
                sets, steps, complete ?? Stamp(id + "Done"), untrackOnLeave, realm, next, rewards, requiresGuides, season, needsGroup, offeredByRandom, killTask);

        /// <summary>The Training Academy shape (the real guide is Content/quest-guides/TrainingAcademy.json, draft PR #2528): ten steps, an optional
        /// shortcut, an allOf, two manual steps, and a hive step whose item is handed in at the next step.</summary>
        public static QuestGuide Academy(QuestGuideSpoilers spoilers = QuestGuideSpoilers.All, QuestCondition complete = null, string untrackOnLeave = null, int? levelRec = null)
        {
            var sets = new Dictionary<string, IReadOnlyList<ushort>>
            {
                ["academy"] = new ushort[] { 0x7202, 0x7203, 0x7204, 0x7302 },
            };

            QuestLocation At(ushort cell) => new RelativeLocation("academy", cell, 1, 2, 3);

            return Guide("TrainingAcademy", new[]
            {
                Step("greet", Stamp("CallingStoneGiven"), npc: 30991, pin: At(0x01AD)),
                Step("exit-token", Stamp("AcademeyExitTokenGiven"), optional: true, pin: At(0x01B0)),
                Step("armor", All(Stamp("CapAcademyPickup"), Stamp("LeggingsAcademyPickUp"), Stamp("GauntletsAcademyPickUp")), npc: 29322, pin: At(0x01B6)),
                Step("wasps", Stamp("WaspWingDone"), npc: 30995, pin: At(0x01F4)),
                Step("bellows", Stamp("BellowsNewbieTurnedIn"), npc: 30996, pin: At(0x01F6)),
                Step("training", Stamp("AcademyTokenGiven"), npc: 29320, pin: At(0x023A)),
                Step("courtyard", Manual(), pin: At(0x0273)),
                Step("hive", Item(29336), npc: 29331, pin: At(0x0100), via: new[] { At(0x0331) }),
                Step("sentry", Stamp("SentryTaskComplete"), pin: At(0x02C2)),
                Step("exit", Manual(), pin: At(0x0169)),
            }, complete: complete ?? Stamp("SentryTaskComplete"), spoilers: spoilers, sets: sets, title: "Training Academy", levelMax: 15,
                giver: new QuestGuideGiver(30991, "Society Greeter"), untrackOnLeave: untrackOnLeave, levelRec: levelRec);
        }

        public static QuestGuideCatalog Catalog(params QuestGuide[] guides) => QuestGuideCatalog.FromGuides(guides);

        /// <summary>A guide of <paramref name="n"/> manual steps, ids s0..s(n-1): over the wire's 32.</summary>
        public static QuestGuide Oversized(int n)
            => Guide("Oversized", Enumerable.Range(0, n).Select(i => Step("s" + i, Manual())).ToArray());
    }

    /// <summary>A tracker feed wired to fakes. The pin planner reads a fixture portal graph; the clock, kill switch, primary and position are the test's.</summary>
    internal sealed class FeedRig
    {
        public readonly List<byte[]> Sent = new();
        public readonly FakeTrackerFacts Facts;
        public long Ms = 10_000;

        /// <summary>The server's unix clock (headers, and which season windows the catalog carries).</summary>
        public uint ServerNow = QuestTrackerWireTests.Now;
        public bool Enabled = true;
        public string Primary;
        public Position Where;
        public QuestGuideCatalog Catalog = QuestGuideCatalog.Empty;
        public int Epoch;

        /// <summary>The event-state epoch (EventManager.StateEpoch in production): bump it to say a world event started or stopped.</summary>
        public int SeasonEpoch;

        /// <summary>Read the real EventManager.StateEpoch instead of <see cref="SeasonEpoch"/> (the runtime wiring); fixed when the rig is built.</summary>
        public readonly bool LiveSeasonEpoch;
        public PortalGraph Graph;
        public bool GraphFailed;
        public bool WarmReady = true;

        /// <summary>The random picker's draw, fixed; null draws at random, as the server does.</summary>
        public double? Draw;

        /// <summary>v8: the kill task names the feed is given (none by default), and whether guide chaining is on.</summary>
        public IKillTaskNames Names;
        public bool Chain = true;

        /// <summary>Where the feed's background work goes; null runs it at once.</summary>
        public Action<Action> Background;
        public readonly List<string> Warmed = new();

        /// <summary>The derived-row writes the feed asked for (step marks). They are also applied to <see cref="Facts"/>, as Player.ApplyQuestTrackerDetectorWrites applies them to the registry.</summary>
        public readonly List<DetectorWrite> Writes = new();

        /// <summary>What the feed's kind 4 builder returns, and the signature it compares. The feed sends no kind 4 unless the rig was built with <c>stamps: true</c>.</summary>
        public QuestStampsView StampsView = QuestStampsView.Empty;
        public object StampsSig;

        /// <summary>Times the feed asked for the kind 4 view.</summary>
        public int StampsBuilds;

        /// <summary>Makes the kind 4 builder throw (a transient failure reading the account).</summary>
        public bool ThrowOnStampsBuild;
        /// <summary>Replaces the v6 sub-steps view before it is encoded (see <see cref="QuestTrackerFeedEnvironment.SubStepsHook"/>).</summary>
        public Func<QuestTrackerSubStepsView, QuestTrackerSubStepsView> SubStepsHook;
        public int PlansRequested;
        public readonly QuestTrackerFeed Feed;

        /// <summary>The planner the feed is wired to, so a test can ask it what nav would answer.</summary>
        public readonly QuestPinPlanner Planner;

        public FeedRig(Position where = null, PortalGraph graph = null, FakePlacements placements = null, FakeTrackerFacts facts = null, Action<string> say = null, bool stamps = false, IQuestRewardSource rewards = null, bool liveSeasonEpoch = false, IWcidPlacements giverPlacements = null, Func<ushort, bool> dungeon = null)
        {
            LiveSeasonEpoch = liveSeasonEpoch;
            Facts = facts ?? new FakeTrackerFacts();
            Where = where ?? Fx.Pos(Fx.OutCell(Fx.Holtburg));
            Graph = graph;

            var resolver = new QuestPinResolver(() => Graph, new RouteCache(), () => GraphFailed);
            var planner = new QuestPinPlanner(resolver, dungeon ?? Fx.IsDungeon, placements);
            Planner = planner;

            Feed = new QuestTrackerFeed(new QuestTrackerFeedEnvironment
            {
                Facts = Facts,
                ReadPrimary = () => Primary,
                WritePrimary = v => Primary = v,
                Location = () => Where,
                Send = b => Sent.Add(b),
                Enabled = () => Enabled,
                Catalog = () => Catalog,
                Pins = planner,
                Placements = giverPlacements,
                NowMs = () => Ms,
                NowUnix = () => ServerNow,
                EnsureWorldQuests = names =>
                {
                    Warmed.AddRange(names);
                    return WarmReady;
                },
                ReloadEpoch = () => Epoch,
                KillTaskNameSource = _ => Names ?? KillTaskNames.None,
                ChainEnabled = () => Chain,
                RunBackground = work => { if (Background == null) work(); else Background(work); },
                Rng = () => Draw ?? ACE.Common.ThreadSafeRandom.Next(0.0f, 1.0f),
                SeasonEpoch = () => LiveSeasonEpoch ? ACE.Server.Managers.EventManager.StateEpoch : SeasonEpoch,
                Say = say,
                Stamps = stamps ? () => { StampsBuilds++; return ThrowOnStampsBuild ? throw new InvalidOperationException("stamps build failed") : StampsView; } : null,
                StampsSignature = () => StampsSig,
                Rewards = rewards ?? UnknownQuestRewardSource.Instance,
                SubStepsHook = v => SubStepsHook == null ? v : SubStepsHook(v),
                ChoosePart = c => Facts.Choice = c,
                ApplyWrites = writes =>
                {
                    foreach (var w in writes)
                    {
                        Writes.Add(w);

                        if (w.EraseFirst)
                            Facts.Erase(w.Stamp);

                        if (w.Update)
                            Facts.Stamp(w.Stamp, 1, Facts.NowUnix);
                    }
                },
            });
        }

        public byte[] Last => Sent[Sent.Count - 1];

        public string LastHex => Convert.ToHexString(Last).ToLowerInvariant();

        public void Tick(long advanceMs = 0)
        {
            Ms += advanceMs;
            Feed.Flush();
        }

        /// <summary>The last Tracker update, decoded far enough for assertions.</summary>
        public Decoded Decode(int index = -1) => Decoded.Parse(index < 0 ? Last : Sent[index]);
    }

    internal sealed class FakePlacements : IWcidPlacements
    {
        public readonly Dictionary<uint, List<WcidPlacement>> Map = new();
        public readonly HashSet<uint> Loading = new();

        /// <summary>The grouped loads asked for, and whether they fail.</summary>
        public readonly List<List<uint>> Primed = new();
        public bool PrimeFails;

        public void Prime(IReadOnlyCollection<uint> wcids)
        {
            Primed.Add(wcids.ToList());

            if (PrimeFails)
                throw new InvalidOperationException("the grouped placement query failed");
        }

        /// <summary>Every wcid asked about.</summary>
        public readonly HashSet<uint> Asked = new();

        /// <summary>Wcids whose placements are the event-only fallback (every place hangs under an event that is off).</summary>
        public readonly HashSet<uint> EventOnly = new();

        public bool TryGet(uint wcid, out IReadOnlyList<WcidPlacement> placements, out bool eventOnly)
        {
            var found = TryGet(wcid, out placements);
            eventOnly = found && EventOnly.Contains(wcid);
            return found;
        }

        public bool TryGet(uint wcid, out IReadOnlyList<WcidPlacement> placements)
        {
            Asked.Add(wcid);

            if (Loading.Contains(wcid))
            {
                placements = null;
                return false;
            }

            placements = Map.TryGetValue(wcid, out var l) ? l : new List<WcidPlacement>();
            return true;
        }
    }

    /// <summary>A minimal reader of a v1 Tracker update body: header, quest block, steps, pin. Independent of the encoder under test.</summary>
    internal sealed class Decoded
    {
        public byte Kind;
        public int Count;
        public QuestBlockFlags Flags;
        public byte Tier;
        public byte Current;
        public uint AvailableAt;
        public string QuestId, Title, Wiki, Attribution;
        public List<(QuestStepState State, QuestStepFlags Flags, ushort Have, ushort Need, uint Npc, string Text)> Steps = new();
        public bool HasPin;
        public ACE.Server.QuestTracker.QuestPinMode PinMode;
        public ACE.Server.QuestTracker.QuestPinFlags PinFlags;
        public uint PinCell;
        public float PinX, PinY, PinZ;
        public ushort PinRealm;
        public string PinLabel, PinPlace;

        public static Decoded Parse(byte[] b)
        {
            var d = new Decoded { Kind = b[4], Count = BitConverter.ToUInt16(b, 6) };

            if (d.Kind != 0)
                return d;

            var p = 12;
            string Str(ref int q)
            {
                var n = BitConverter.ToUInt16(b, q);
                var s = System.Text.Encoding.UTF8.GetString(b, q + 2, n);
                q += 2 + n;
                return s;
            }

            var qlen = BitConverter.ToUInt16(b, p);
            var q0 = p + 2;
            d.Flags = (QuestBlockFlags)b[q0];
            d.Tier = b[q0 + 1];
            d.Current = b[q0 + 2];
            d.AvailableAt = BitConverter.ToUInt32(b, q0 + 4);
            var q = q0 + 8;
            d.QuestId = Str(ref q);
            d.Title = Str(ref q);
            d.Wiki = Str(ref q);
            d.Attribution = Str(ref q);
            p = q0 + qlen;

            for (var i = 0; i < d.Count; i++)
            {
                var elen = BitConverter.ToUInt16(b, p);
                var e0 = p + 2;
                var state = (QuestStepState)b[e0];
                var flags = (QuestStepFlags)b[e0 + 1];
                var r = e0 + 2;
                ushort have = 0, need = 0;
                uint npc = 0;

                if ((flags & QuestStepFlags.Counter) != 0)
                {
                    have = BitConverter.ToUInt16(b, r);
                    need = BitConverter.ToUInt16(b, r + 2);
                    r += 4;
                }

                if ((flags & QuestStepFlags.Npc) != 0)
                {
                    npc = BitConverter.ToUInt32(b, r);
                    r += 4;
                }

                d.Steps.Add((state, flags, have, need, npc, Str(ref r)));
                p = e0 + elen;
            }

            var plen = BitConverter.ToUInt16(b, p);

            if (plen > 0)
            {
                var r0 = p + 2;
                d.HasPin = true;
                d.PinMode = (ACE.Server.QuestTracker.QuestPinMode)b[r0];
                d.PinFlags = (ACE.Server.QuestTracker.QuestPinFlags)b[r0 + 1];
                d.PinCell = BitConverter.ToUInt32(b, r0 + 2);
                d.PinX = BitConverter.ToSingle(b, r0 + 6);
                d.PinY = BitConverter.ToSingle(b, r0 + 10);
                d.PinZ = BitConverter.ToSingle(b, r0 + 14);
                d.PinRealm = BitConverter.ToUInt16(b, r0 + 18);
                var s = r0 + 20;
                d.PinLabel = Str(ref s);
                d.PinPlace = Str(ref s);
            }

            return d;
        }

        public IEnumerable<QuestStepState> States => Steps.Select(s => s.State);
    }
}
