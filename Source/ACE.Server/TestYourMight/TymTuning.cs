using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

using log4net;

using ACE.Server.Managers;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents;

namespace ACE.Server.TestYourMight
{
    /// <summary>
    /// Test Your Might tuning, read from Content/events/test-your-might/tuning.json. Every default here equals the shipped file.
    /// A missing key takes its default; an out-of-range value is reported as an error and keeps the previous value.
    /// </summary>
    public sealed class TymTuning
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        public const string FolderName = "test-your-might";
        public const string FileName = "tuning.json";

        public double CountdownSeconds = 30;
        public int[] CountdownMarks = { 30, 10, 5 };
        public int MinContestants = 2;
        /// <summary>
        /// How far past the event radius the zone and leave limit reach, and the band above and below the anchor the zone covers. Never less than
        /// <see cref="ThreadDungeonSpawner.ScatterMaxDropZ"/>, the height the ground probes accept: below it a point the challenges plan could stand outside the band.
        /// </summary>
        public double ZoneExtraRadius = 10;
        public double AdminRadius = 30;
        public double ZoneExpirySeconds = 900;
        public double LeaveGraceSeconds = 10;
        public double TickSeconds = 0.5;

        /// <summary>
        /// How far from the anchor Power's drudge and Defense's circle are centred, so neither sits on the Weave Cache that stands at the
        /// anchor. The eight compass points are tried in order (<see cref="TymCentre"/>); with none usable the anchor itself is used.
        /// </summary>
        public double CentreOffset = 12;

        public RewardTuning Reward = new RewardTuning();
        public PowerTuning Power = new PowerTuning();
        public JumpTuning Jump = new JumpTuning();
        public SpeedTuning Speed = new SpeedTuning();
        public DefenseTuning Defense = new DefenseTuning();

        public sealed class RewardTuning
        {
            internal RewardTuning Clone() => (RewardTuning)MemberwiseClone();

            public string Profile = "standard";
            public double FirstMultiplier = 2.0;
            public double SecondMultiplier = 1.0;
        }

        public sealed class PowerTuning
        {
            internal PowerTuning Clone() => (PowerTuning)MemberwiseClone();

            public uint Wcid = 1008950;
            public double Scale = 4.0;
            public double DurationSeconds = 60;

            /// <summary>After the window ends the contest waits for one final read before it finishes; if none lands within this many seconds it finishes anyway.</summary>
            public double FinalReadGraceSeconds = 5;

            /// <summary>How long after Start the drudge may take to enter the world. Past it the contest is called off with no winner instead of waiting out the whole window.</summary>
            public double EntrySeconds = 10;
        }

        public sealed class JumpTuning
        {
            internal JumpTuning Clone() => (JumpTuning)MemberwiseClone();

            /// <summary>One panel of the summit (Skyward Summit Panel, setup 0x02000898); <see cref="TymJumpLayout.Panels"/> tiles the summit from it.
            /// The key was <c>platformWcid</c> (1008951, one 2 m slab scaled up) until 2026-12-21, and is deliberately a new name: Content is mounted beside the
            /// server and updates on its own, so a server built before the change must not scale this 10 m panel up as it did the slab, and this one must not
            /// tile the slab. Each ignores the other's key and keeps its own default.</summary>
            public uint SummitPanelWcid = 1008953;
            public uint PadWcid = 1007961;
            public double RoundSeconds = 60;
            public int MaxRounds = 6;

            /// <summary>
            /// The summit's half side in metres: 8 is a 16 x 16 m square, tiled from four 10 m panels at scale 0.8 (<see cref="TymJumpLayout.Panels"/>; a
            /// panel is never stretched past its own size). One size for every round, big enough that the NEXT round's whole course sits over it.
            /// </summary>
            public double PlatformHalf = 8.0;

            /// <summary>
            /// The least room (metres) the next round's course needs: <c>platformHalf - summitMargin</c> is the half side of the box its pads sit in. Planning
            /// data (flat ground, 200 seeds, a 35 m leave limit): a half side of 7 with the 1.5 m margin (5.5 m of room) planned all six rounds every time,
            /// and below about 5 m eight pads at the later rounds' gaps stop fitting, so the contest would end after round 1 without a word.
            /// </summary>
            public const double MinCourseRoom = 5.0;

            /// <summary>The summit's thickness, metres: one panel's, at the scale <see cref="PlatformHalf"/> gives it. Derived, not tunable.</summary>
            public double PlatformThickness => TymJumpLayout.PanelThickness * TymJumpLayout.PanelScale((float)PlatformHalf);

            public double PlatformGap = 1.0;

            /// <summary>Each round after the first widens both ends of the edge-to-edge gap range by this many metres.</summary>
            public double GapStepPerRound = 0.25;

            /// <summary>Each round after the first raises both ends of the per-pad rise range by this many metres (the top is capped at what the design jump reaches).</summary>
            public double RiseStepPerRound = 0.1;

            /// <summary>Each round after the first shrinks the pads by this much of their full size (scale 1.0 is the 2 x 2 m slab).</summary>
            public double PadScaleStepPerRound = 0.1;

            /// <summary>The smallest pad scale the ramp reaches.</summary>
            public double PadScaleMin = 0.6;

            /// <summary>How far inside the summit's edge every pad of the next round stays, metres.</summary>
            public double SummitMargin = 1.5;

            /// <summary>
            /// From round 2 on, a contestant this far below the round's start summit top (not yet at the new summit) is on the ground: the summit
            /// under the course catches a fall onto it, so only a fall past its edge can take a body this far down.
            /// </summary>
            public double GroundFallBelow = 2.0;

            public double RoundFormSeconds = 10;
            public int LayoutAttempts = 16;
        }

        public sealed class SpeedTuning
        {
            internal SpeedTuning Clone() => (SpeedTuning)MemberwiseClone();

            public uint MarkerWcid = 1008952;
            public uint WispWcid = 1002672;
            public int Circles = 8;
            public double PassRadius = 2.5;
            public int WispsPerCircle = 6;
            public double CircleRadius = 2.0;
            /// <summary>
            /// The preferred distance between circle centres. When the site cannot hold every circle that far apart, placement retries 2 m
            /// closer at a time down to <see cref="TymSpeedLayout.MinSpacingFloor"/> (6 m) before the contest is dropped from the draw.
            /// Typical contest radius is 60 m (every world event source's rewardRadius) and the admin default 30 m: 8 circles at 14 m fit both.
            /// </summary>
            public double MinSpacing = 14.0;
            public double MaxSlopeDeltaZ = 0.6;
            public double CapSeconds = 180;
            /// <summary>
            /// A contestant who moves farther than this between two ticks is treated as teleported (recall, portal): the swept pass segment
            /// restarts at the new position. Assumes the shipped 0.5 s tick: 10 m per tick is 20 m/s, well above any run or haste speed.
            /// Raise it if <see cref="TymTuning.TickSeconds"/> is raised.
            /// </summary>
            public double TeleportResetMetres = 10;

            /// <summary>
            /// How long after Start every circle marker must be in the world. Past it the contest is called off with no winner (and no
            /// rewards) instead of running silently to the cap.
            /// </summary>
            public double MarkerEntrySeconds = 10;

            /// <summary>
            /// Every contestant's NEXT circle marker plays <see cref="HighlightEffect"/> for that contestant alone, at once and then every
            /// this many seconds, and again the moment they pass a circle. 0 turns the highlight off.
            /// </summary>
            public double HighlightSeconds = 3;

            /// <summary>
            /// The PlayScript name (ACE.Entity.Enum.PlayScript) of the highlight. SkillUpGreen is what the World Event Hold shrine already
            /// pulses (goals.json readyEffect) to say "go here", and green stands out against the marker's purple glow. It must be listed
            /// in the stock creature effect table 0x3400002A, which the marker is given for it.
            /// </summary>
            public string HighlightEffect = "SkillUpGreen";
        }

        public sealed class DefenseTuning
        {
            internal DefenseTuning Clone() => (DefenseTuning)MemberwiseClone();

            /// <summary>The circle's base radius, used for 2 contestants or fewer. It grows with the expected contestants (<see cref="RadiusPerContestant"/>) up to <see cref="MaxRadius"/>.</summary>
            public double Radius = 8.0;

            /// <summary>The largest <see cref="MaxRadius"/> the tuning file may set (the 192 m landblock and the protected zone cap the circle far below it; this only rejects typos).</summary>
            public const double MaxRadiusCeiling = 40.0;

            /// <summary>The largest <see cref="RadiusPerContestant"/> the tuning file may set.</summary>
            public const double RadiusPerContestantCeiling = 10.0;

            /// <summary>Metres the circle grows per expected contestant beyond 2 (see <see cref="TymDefenseRules.EffectiveRadius"/>). 0 keeps the circle at <see cref="Radius"/>.</summary>
            public double RadiusPerContestant = 1.0;

            /// <summary>The largest the circle may grow; must be at least <see cref="Radius"/> (a lower value in the file is a tuning error). Code still never shrinks the circle under the base.</summary>
            public double MaxRadius = 14.0;
            public double OutsideGraceSeconds = 2.0;
            public double EnterSeconds = 10.0;

            /// <summary>How long after Start the circle's wisps and first enemies may take to enter the world. Past it the contest is called off with no winner.</summary>
            public double FormSeconds = 10.0;

            /// <summary>
            /// A player who dies in the contest respawns on a ring this many metres outside the circle (so outside the enemies' tether, which reaches
            /// radius + 2): the ring points are planned and probed before the contest starts, never at death.
            /// </summary>
            public double RespawnRingOffset = 8.0;

            /// <summary>
            /// A creature of this wcid stands in for a player when a respawn point is probed: the human male setup (a player's own body), with no create
            /// list, so building and destroying it twelve times a plan makes no equipment. 224 is the retail "Rogue"; it is only ever built, never
            /// entered into the world.
            /// </summary>
            public uint RespawnProbeWcid = 224;
            public double CapSeconds = 300;
            public uint WispWcid = 1002672;
            public uint[] EnemyWcids = { 1000307, 1000308 };
            public int BaseEnemies = 2;
            public int EnemiesPerContestant = 1;

            /// <summary>
            /// The most contest enemies alive in the circle at once, however many contestants there are. Each wave spawns up to
            /// <see cref="EnemiesPerContestant"/> per contestant standing (plus <see cref="BaseEnemies"/>) but never more than the free slots; an
            /// enemy that dies or is destroyed frees its slot, so later waves refill the circle up to this number.
            /// </summary>
            public int MaxEnemies = 12;
            public double IntervalSeconds = 10;
            public double RampRate = 1.4;
            public int RatingPerTier = 8;
        }

        public static TymTuning Defaults { get; } = new TymTuning();

        private static readonly object reloadLock = new object();
        private static volatile TymTuning current = Defaults.Clone();

        /// <summary>
        /// The live tuning: the last loaded file, else a private copy of <see cref="Defaults"/> (never the shared Defaults instance).
        /// Snapshot Current once per contest run and treat it as read-only; a Reload swaps the instance, it never edits it.
        /// </summary>
        public static TymTuning Current => current;

        /// <summary>Test seam: sets (or with null resets to a fresh copy of Defaults) the live tuning. Restore in finally.</summary>
        internal static void SetCurrentForTest(TymTuning value) => current = value ?? Defaults.Clone();

        private TymTuning Clone()
        {
            var c = (TymTuning)MemberwiseClone();
            c.CountdownMarks = (int[])CountdownMarks.Clone();
            c.Reward = Reward.Clone();
            c.Power = Power.Clone();
            c.Jump = Jump.Clone();
            c.Speed = Speed.Clone();
            c.Defense = Defense.Clone();
            c.Defense.EnemyWcids = (uint[])Defense.EnemyWcids.Clone();
            return c;
        }

        /// <summary>Parses text over <see cref="Defaults"/>. Null (with an error) only when the text is not a JSON object.</summary>
        public static TymTuning Parse(string json, out List<string> errors) => Parse(json, null, out errors);

        /// <summary>
        /// A missing key takes its default; a bad value adds an error and takes the value from <paramref name="previous"/> (the
        /// defaults when null). Errors begin with the field path ("jump.maxRounds: ...").
        /// </summary>
        internal static TymTuning Parse(string json, TymTuning previous, out List<string> errors)
        {
            var result = ParseOverDefaults(json, out errors);

            if (result != null && previous != null)
                foreach (var err in errors)
                    CopyField(result, previous, err.Substring(0, Math.Max(0, err.IndexOf(':'))));

            return result;
        }

        private static void CopyField(TymTuning to, TymTuning from, string path)
        {
            if (path.Length == 0)
                return;

            object toOwner = to, fromOwner = from;
            var parts = path.Split('.');

            for (var i = 0; i < parts.Length; i++)
            {
                var f = toOwner.GetType().GetField(parts[i], BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

                if (f == null)
                    return;

                if (i < parts.Length - 1)
                {
                    toOwner = f.GetValue(toOwner);
                    fromOwner = f.GetValue(fromOwner);
                    continue;
                }

                var v = f.GetValue(fromOwner);
                var clone = v?.GetType().GetMethod("Clone", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                f.SetValue(toOwner, clone != null ? clone.Invoke(v, null) : v);
            }
        }

        private static TymTuning ParseOverDefaults(string json, out List<string> errors)
        {
            var baseline = Defaults;

            errors = new List<string>();

            JsonDocument doc;

            try
            {
                doc = JsonDocument.Parse(json ?? "", new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            }
            catch (JsonException ex)
            {
                errors.Add($"tuning: not valid JSON ({ex.Message})");
                return null;
            }

            using (doc)
            {
                var root = doc.RootElement;

                if (root.ValueKind != JsonValueKind.Object)
                {
                    errors.Add("tuning: the root must be an object");
                    return null;
                }

                var t = baseline.Clone();
                var e = errors;

                Num(root, "", "countdownSeconds", 0, false, e, ref t.CountdownSeconds);
                Ints(root, "", "countdownMarks", e, ref t.CountdownMarks);
                Int(root, "", "minContestants", 1, int.MaxValue, e, ref t.MinContestants);
                Num(root, "", "zoneExtraRadius", ThreadDungeonSpawner.ScatterMaxDropZ, true, e, ref t.ZoneExtraRadius);
                Num(root, "", "adminRadius", 0, false, e, ref t.AdminRadius);
                Num(root, "", "zoneExpirySeconds", 0, false, e, ref t.ZoneExpirySeconds);
                Num(root, "", "leaveGraceSeconds", 0, false, e, ref t.LeaveGraceSeconds);
                Num(root, "", "tickSeconds", 0, false, e, ref t.TickSeconds);
                Num(root, "", "centreOffset", 0, false, e, ref t.CentreOffset);

                if (Section(root, "reward", e, out var r))
                {
                    Str(r, "reward.", "profile", e, ref t.Reward.Profile);
                    Mult(r, "reward.", "firstMultiplier", e, ref t.Reward.FirstMultiplier);
                    Mult(r, "reward.", "secondMultiplier", e, ref t.Reward.SecondMultiplier);
                }

                if (Section(root, "power", e, out var p))
                {
                    Wcid(p, "power.", "wcid", e, ref t.Power.Wcid);
                    Num(p, "power.", "scale", 0, false, e, ref t.Power.Scale);
                    Num(p, "power.", "durationSeconds", 0, false, e, ref t.Power.DurationSeconds);
                    Num(p, "power.", "finalReadGraceSeconds", 0, false, e, ref t.Power.FinalReadGraceSeconds);
                    Num(p, "power.", "entrySeconds", 0, false, e, ref t.Power.EntrySeconds);
                }

                if (Section(root, "jump", e, out var j))
                {
                    Wcid(j, "jump.", "summitPanelWcid", e, ref t.Jump.SummitPanelWcid);
                    Wcid(j, "jump.", "padWcid", e, ref t.Jump.PadWcid);
                    Num(j, "jump.", "roundSeconds", 0, false, e, ref t.Jump.RoundSeconds);
                    Int(j, "jump.", "maxRounds", 1, 6, e, ref t.Jump.MaxRounds);
                    Num(j, "jump.", "platformHalf", 0, false, e, ref t.Jump.PlatformHalf);
                    Num(j, "jump.", "gapStepPerRound", 0, true, e, ref t.Jump.GapStepPerRound);
                    Num(j, "jump.", "riseStepPerRound", 0, true, e, ref t.Jump.RiseStepPerRound);
                    Num(j, "jump.", "padScaleStepPerRound", 0, true, e, ref t.Jump.PadScaleStepPerRound);
                    Num(j, "jump.", "padScaleMin", 0, false, e, ref t.Jump.PadScaleMin, 1.0);
                    Num(j, "jump.", "summitMargin", 0, true, e, ref t.Jump.SummitMargin);
                    Num(j, "jump.", "groundFallBelow", 0, false, e, ref t.Jump.GroundFallBelow);

                    // The next round's course floats over this summit, inside its footprint less the margin: with no room for it every round after the
                    // first fails to plan. Reported like any bad value; the field falls back to the previous value (or the default) the same way.
                    if (t.Jump.PlatformHalf - t.Jump.SummitMargin < JumpTuning.MinCourseRoom)
                    {
                        e.Add($"jump.platformHalf: must be at least jump.summitMargin + {JumpTuning.MinCourseRoom} (the next round's course needs room), got {t.Jump.PlatformHalf} with a margin of {t.Jump.SummitMargin}");
                        t.Jump.PlatformHalf = baseline.Jump.PlatformHalf;

                        if (t.Jump.PlatformHalf - t.Jump.SummitMargin < JumpTuning.MinCourseRoom)
                            t.Jump.SummitMargin = baseline.Jump.SummitMargin;
                    }
                    // Above the top-pad xy margin (JumpEncounterType.TopPadXyMargin): a gap inside it would let a point on the level
                    // top pad read as being on the summit beside it.
                    Num(j, "jump.", "platformGap", Math.Round(JumpEncounterType.TopPadXyMargin, 2), false, e, ref t.Jump.PlatformGap);
                    Num(j, "jump.", "roundFormSeconds", 0, false, e, ref t.Jump.RoundFormSeconds);
                    Int(j, "jump.", "layoutAttempts", 1, int.MaxValue, e, ref t.Jump.LayoutAttempts);
                }

                if (Section(root, "speed", e, out var s))
                {
                    Wcid(s, "speed.", "markerWcid", e, ref t.Speed.MarkerWcid);
                    Wcid(s, "speed.", "wispWcid", e, ref t.Speed.WispWcid);
                    Int(s, "speed.", "circles", 1, int.MaxValue, e, ref t.Speed.Circles);
                    Num(s, "speed.", "passRadius", 0, false, e, ref t.Speed.PassRadius);
                    // At most the layout's ring samples: only those points are probed, so a wisp is never placed anywhere else.
                    Int(s, "speed.", "wispsPerCircle", 0, TymSpeedLayout.RingSampleCount, e, ref t.Speed.WispsPerCircle);
                    Num(s, "speed.", "circleRadius", 0, false, e, ref t.Speed.CircleRadius);
                    Num(s, "speed.", "minSpacing", 0, false, e, ref t.Speed.MinSpacing);
                    Num(s, "speed.", "maxSlopeDeltaZ", 0, false, e, ref t.Speed.MaxSlopeDeltaZ);
                    Num(s, "speed.", "capSeconds", 0, false, e, ref t.Speed.CapSeconds);
                    Num(s, "speed.", "teleportResetMetres", 0, false, e, ref t.Speed.TeleportResetMetres);
                    Num(s, "speed.", "markerEntrySeconds", 0, false, e, ref t.Speed.MarkerEntrySeconds);
                    Num(s, "speed.", "highlightSeconds", 0, true, e, ref t.Speed.HighlightSeconds);
                    Str(s, "speed.", "highlightEffect", e, ref t.Speed.HighlightEffect);

                    // A PlayScript name (or "none"); anything else would silently never show, so it is refused here and the previous value kept.
                    if (!WorldEventHooks.TryParseEffectName(t.Speed.HighlightEffect, out _))
                    {
                        e.Add($"speed.highlightEffect: \"{t.Speed.HighlightEffect}\" is not a PlayScript name or \"none\"");
                        t.Speed.HighlightEffect = baseline.Speed.HighlightEffect;
                    }
                }

                if (Section(root, "defense", e, out var d))
                {
                    Num(d, "defense.", "radius", 0, false, e, ref t.Defense.Radius);
                    Num(d, "defense.", "radiusPerContestant", 0, true, e, ref t.Defense.RadiusPerContestant, DefenseTuning.RadiusPerContestantCeiling);
                    Num(d, "defense.", "maxRadius", 0, false, e, ref t.Defense.MaxRadius, DefenseTuning.MaxRadiusCeiling);
                    Num(d, "defense.", "outsideGraceSeconds", 0, false, e, ref t.Defense.OutsideGraceSeconds);
                    Num(d, "defense.", "enterSeconds", 0, false, e, ref t.Defense.EnterSeconds);
                    Num(d, "defense.", "formSeconds", 0, false, e, ref t.Defense.FormSeconds);
                    Num(d, "defense.", "respawnRingOffset", Challenges.DefenseChallenge.EnemyTetherMargin, false, e, ref t.Defense.RespawnRingOffset);
                    Wcid(d, "defense.", "respawnProbeWcid", e, ref t.Defense.RespawnProbeWcid);
                    Num(d, "defense.", "capSeconds", 0, false, e, ref t.Defense.CapSeconds);
                    Wcid(d, "defense.", "wispWcid", e, ref t.Defense.WispWcid);
                    Wcids(d, "defense.", "enemyWcids", e, ref t.Defense.EnemyWcids);
                    Int(d, "defense.", "baseEnemies", 0, int.MaxValue, e, ref t.Defense.BaseEnemies);
                    Int(d, "defense.", "enemiesPerContestant", 0, int.MaxValue, e, ref t.Defense.EnemiesPerContestant);
                    Int(d, "defense.", "maxEnemies", 1, int.MaxValue, e, ref t.Defense.MaxEnemies);
                    Num(d, "defense.", "intervalSeconds", 0, false, e, ref t.Defense.IntervalSeconds);
                    Num(d, "defense.", "rampRate", 0, false, e, ref t.Defense.RampRate);
                    Int(d, "defense.", "ratingPerTier", 0, int.MaxValue, e, ref t.Defense.RatingPerTier);

                    // The circle only grows when maxRadius is above the base; below it the setting means nothing. Reported like any bad value, and
                    // the field falls back to the previous value (or the default) the same way.
                    if (t.Defense.MaxRadius < t.Defense.Radius)
                    {
                        e.Add($"defense.maxRadius: must be >= defense.radius ({t.Defense.Radius})");
                        t.Defense.MaxRadius = baseline.Defense.MaxRadius;
                    }
                }

                return t;
            }
        }

        // ---- field readers: a missing key leaves the field; a bad value adds an error and leaves the field ----

        private static bool Section(JsonElement root, string name, List<string> errors, out JsonElement section)
        {
            section = default;

            if (!root.TryGetProperty(name, out section))
                return false;

            if (section.ValueKind == JsonValueKind.Object)
                return true;

            errors.Add($"{name}: must be an object");
            return false;
        }

        private static void Num(JsonElement o, string prefix, string key, double min, bool minInclusive, List<string> errors, ref double field, double max = double.PositiveInfinity)
        {
            if (!o.TryGetProperty(key, out var el))
                return;

            if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out var v) || double.IsNaN(v) || double.IsInfinity(v) || (minInclusive ? v < min : v <= min) || v > max)
            {
                errors.Add($"{prefix}{key}: must be a number {(minInclusive ? ">=" : ">")} {min}{(double.IsPositiveInfinity(max) ? "" : $" and <= {max}")}");
                return;
            }

            field = v;
        }

        private static void Mult(JsonElement o, string prefix, string key, List<string> errors, ref double field)
        {
            if (!o.TryGetProperty(key, out var el))
                return;

            if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out var v) || !(v > 0 && v <= 2))
            {
                errors.Add($"{prefix}{key}: must be a number in (0, 2]");
                return;
            }

            field = v;
        }

        private static void Int(JsonElement o, string prefix, string key, int min, int max, List<string> errors, ref int field)
        {
            if (!o.TryGetProperty(key, out var el))
                return;

            if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var v) || v < min || v > max)
            {
                errors.Add($"{prefix}{key}: must be a whole number in {min}..{(max == int.MaxValue ? "max" : max.ToString())}");
                return;
            }

            field = v;
        }

        private static void Wcid(JsonElement o, string prefix, string key, List<string> errors, ref uint field)
        {
            if (!o.TryGetProperty(key, out var el))
                return;

            if (el.ValueKind != JsonValueKind.Number || !el.TryGetUInt32(out var v) || v == 0)
            {
                errors.Add($"{prefix}{key}: must be a positive whole number");
                return;
            }

            field = v;
        }

        private static void Str(JsonElement o, string prefix, string key, List<string> errors, ref string field)
        {
            if (!o.TryGetProperty(key, out var el))
                return;

            if (el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()))
            {
                errors.Add($"{prefix}{key}: must be a non-empty string");
                return;
            }

            field = el.GetString();
        }

        private static void Ints(JsonElement o, string prefix, string key, List<string> errors, ref int[] field)
        {
            if (!o.TryGetProperty(key, out var el))
                return;

            var list = new List<int>();
            var ok = el.ValueKind == JsonValueKind.Array;

            if (ok)
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var v) && v > 0)
                        list.Add(v);
                    else
                        ok = false;
                }

            if (!ok)
            {
                errors.Add($"{prefix}{key}: must be an array of positive whole numbers");
                return;
            }

            field = list.ToArray();
        }

        private static void Wcids(JsonElement o, string prefix, string key, List<string> errors, ref uint[] field)
        {
            if (!o.TryGetProperty(key, out var el))
                return;

            var list = new List<uint>();
            var ok = el.ValueKind == JsonValueKind.Array;

            if (ok)
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Number && item.TryGetUInt32(out var v) && v > 0)
                        list.Add(v);
                    else
                        ok = false;
                }

            if (!ok || list.Count == 0)
            {
                errors.Add($"{prefix}{key}: must be a non-empty array of positive whole numbers");
                return;
            }

            field = list.ToArray();
        }

        // ---- load ----

        /// <summary>Reads one folder's tuning.json over <paramref name="baseline"/>. Null with an error when missing or not JSON.</summary>
        private static TymTuning Load(string folder, TymTuning previous, out List<string> errors)
        {
            var path = Path.Combine(folder, FileName);

            if (!File.Exists(path))
            {
                errors = new List<string> { $"tuning: {path} not found" };
                return null;
            }

            return Parse(File.ReadAllText(path), previous, out errors);
        }

        /// <summary>
        /// Re-reads Content/events/test-your-might/tuning.json. A parseable file replaces the live tuning (a missing key takes its
        /// default, a bad value keeps the previous value and is reported); a missing or unparseable one is logged and the previous
        /// tuning stays live. Never throws. Returns the number of errors.
        /// </summary>
        public static int Reload(out List<string> errors)
        {
            string folder = null;

            try
            {
                var contentFolder = PropertyManager.GetString("content_folder").Item;
                var exeFolder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                folder = WorldEventAxisStore.ResolveFolder(null, contentFolder, exeFolder, new[] { "events", FolderName }, Directory.Exists, out _);
            }
            catch (Exception ex)
            {
                var err = $"tuning: folder lookup threw ({ex.Message})";
                log.Warn($"[TESTYOURMIGHT] {err}");
                errors = new List<string> { err };
                return 1;
            }

            return ReloadFrom(folder, out errors);
        }

        /// <summary>Loads tuning.json from <paramref name="folder"/> (null = none found). Same keep-previous rules as <see cref="Reload"/>.</summary>
        internal static int ReloadFrom(string folder, out List<string> errors)
        {
            lock (reloadLock)
            {
                TymTuning fresh = null;

                try
                {
                    if (folder == null)
                        errors = new List<string> { "tuning: no events/test-your-might folder found" };
                    else
                        fresh = Load(folder, Current, out errors);
                }
                catch (Exception ex)
                {
                    errors = new List<string> { $"tuning: load threw ({ex.Message})" };
                    fresh = null;
                }

                foreach (var err in errors)
                    log.Warn($"[TESTYOURMIGHT] {err}");

                if (fresh != null)
                    current = fresh;

                return errors.Count;
            }
        }
    }
}
