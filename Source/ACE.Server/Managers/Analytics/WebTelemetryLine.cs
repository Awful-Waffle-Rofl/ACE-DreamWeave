using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ACE.Server.Managers.Analytics
{
    /// <summary>One parsed first_minute event, one field per <c>web_client_first_minute</c> column (id excluded).</summary>
    internal sealed class WebClientFirstMinuteRow
    {
        public DateTime TsUtc; public string Eid; public int? EntryIndex;
        public string Trace, Build, Era, Exit;
        public int? LeftAfterMs; public bool? Resumed, StartedHidden;
        public int? Frames, WorldFrames, FrameMedianMs, FrameP95Ms, FrameMaxMs, FrameMeanMs,
            WorkMedianMs, WorkP95Ms, DrawCalls, Triangles;
        public bool? ContextLost; public int? ContextLossCount;
        public string Gpu, GpuName, Browser;
        public int? BrowserMajor;
        public string Os;
        public int? Cores;
        public decimal? MemGb, Dpr;
        public int? CanvasW, CanvasH, ZoomPct, RenderScalePct;
        public bool? MsaaOff;
        public int? DrawDistanceSteps, WorldDrawnMs;
        public string Landblock;
        public string ExtraJson;
    }

    internal enum WebTelemetryLineResult { Ok, Malformed, MissingEid, WrongOutcome }

    /// <summary>
    /// Pure parser for one NDJSON line written by dw-relay (web client telemetry design, section 3). A wrong type or
    /// out-of-range value nulls that field and keeps the row; only the line-level checks reject.
    /// </summary>
    internal static class WebTelemetryLine
    {
        internal const int MaxLineBytes = 16384;
        internal const int MaxExtraChars = 8192;

        /// <summary>JSON key to column, in DDL order. The store's INSERT column list must equal the second items.</summary>
        internal static readonly IReadOnlyList<(string JsonKey, string Column)> MappedFields = new (string, string)[]
        {
            ("t", "ts_utc"), ("eid", "eid"), ("entryIndex", "entry_index"), ("trace", "trace"), ("build", "build"),
            ("era", "era"), ("exit", "exit"), ("leftAfterMs", "left_after_ms"), ("resumed", "resumed"),
            ("startedHidden", "started_hidden"), ("frames", "frames"), ("worldFrames", "world_frames"),
            ("frameMedianMs", "frame_median_ms"), ("frameP95Ms", "frame_p95_ms"), ("frameMaxMs", "frame_max_ms"),
            ("frameMeanMs", "frame_mean_ms"), ("workMedianMs", "work_median_ms"), ("workP95Ms", "work_p95_ms"),
            ("drawCalls", "draw_calls"), ("triangles", "triangles"), ("contextLost", "context_lost"),
            ("contextLossCount", "context_loss_count"), ("gpu", "gpu"), ("gpuName", "gpu_name"), ("browser", "browser"),
            ("browserMajor", "browser_major"), ("os", "os"), ("cores", "cores"), ("memGb", "mem_gb"), ("dpr", "dpr"),
            ("canvasW", "canvas_w"), ("canvasH", "canvas_h"), ("zoomPct", "zoom_pct"), ("renderScalePct", "render_scale_pct"),
            ("msaaOff", "msaa_off"), ("drawDistanceSteps", "draw_distance_steps"), ("worldDrawnMs", "world_drawn_ms"),
            ("landblock", "landblock"),
        };

        private static readonly Regex EidPattern = new Regex("^[a-z0-9]{8,32}\\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // K alone also accepts a zone-less value (as local time), so the zone suffix is demanded separately.
        private static readonly Regex ZoneSuffix = new Regex("(Z|[+-][0-9]{2}:[0-9]{2})\\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly string[] TimeFormats = { "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK" };

        // GetString throws InvalidOperationException on a lone-surrogate escape; treat that as unusable.
        private static string SafeGetString(JsonElement el)
        {
            try { return el.GetString(); }
            catch (InvalidOperationException) { return null; }
        }

        private static readonly HashSet<string> NotExtra = BuildNotExtra();

        private static HashSet<string> BuildNotExtra()
        {
            var set = new HashSet<string>(StringComparer.Ordinal) { "t", "outcome", "ip" };
            foreach (var (key, _) in MappedFields)
                set.Add(key);
            return set;
        }

        internal static WebTelemetryLineResult TryParse(ReadOnlySpan<byte> utf8Line, out WebClientFirstMinuteRow row)
        {
            row = null;
            if (utf8Line.Length > MaxLineBytes)
                return WebTelemetryLineResult.Malformed;

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(utf8Line.ToArray());
            }
            catch (JsonException)
            {
                return WebTelemetryLineResult.Malformed;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return WebTelemetryLineResult.Malformed;

                if (!root.TryGetProperty("outcome", out var outcome) || outcome.ValueKind != JsonValueKind.String
                    || SafeGetString(outcome) != "first_minute")
                    return WebTelemetryLineResult.WrongOutcome;

                string eid = null;
                if (root.TryGetProperty("eid", out var eidEl) && eidEl.ValueKind == JsonValueKind.String)
                    eid = SafeGetString(eidEl);
                if (eid == null || !EidPattern.IsMatch(eid))
                    return WebTelemetryLineResult.MissingEid;

                if (!root.TryGetProperty("t", out var tEl) || tEl.ValueKind != JsonValueKind.String
                    || !ZoneSuffix.IsMatch(SafeGetString(tEl) ?? "")
                    || !DateTimeOffset.TryParseExact(SafeGetString(tEl) ?? "", TimeFormats, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var ts)
                    || ts.UtcDateTime.Year < 1000)
                    return WebTelemetryLineResult.Malformed;

                var r = new WebClientFirstMinuteRow
                {
                    TsUtc = DateTime.SpecifyKind(ts.UtcDateTime, DateTimeKind.Utc),
                    Eid = eid,
                    EntryIndex = Int(root, "entryIndex", 1, int.MaxValue),
                    Trace = Str(root, "trace", 32),
                    Build = Str(root, "build", 64),
                    Era = Str(root, "era", 32),
                    Exit = Str(root, "exit", 16),
                    LeftAfterMs = Int(root, "leftAfterMs", 0, uint.MaxValue),
                    Resumed = Bool(root, "resumed"),
                    StartedHidden = Bool(root, "startedHidden"),
                    Frames = Int(root, "frames", 0, uint.MaxValue),
                    WorldFrames = Int(root, "worldFrames", 0, uint.MaxValue),
                    FrameMedianMs = Int(root, "frameMedianMs", 0, uint.MaxValue),
                    FrameP95Ms = Int(root, "frameP95Ms", 0, uint.MaxValue),
                    FrameMaxMs = Int(root, "frameMaxMs", 0, uint.MaxValue),
                    FrameMeanMs = Int(root, "frameMeanMs", 0, uint.MaxValue),
                    WorkMedianMs = Int(root, "workMedianMs", 0, uint.MaxValue),
                    WorkP95Ms = Int(root, "workP95Ms", 0, uint.MaxValue),
                    DrawCalls = Int(root, "drawCalls", 0, uint.MaxValue),
                    Triangles = Int(root, "triangles", 0, uint.MaxValue),
                    ContextLost = Bool(root, "contextLost"),
                    ContextLossCount = Int(root, "contextLossCount", 0, uint.MaxValue),
                    Gpu = Str(root, "gpu", 16),
                    GpuName = Str(root, "gpuName", 96),
                    Browser = Str(root, "browser", 16),
                    BrowserMajor = Int(root, "browserMajor", 0, ushort.MaxValue),
                    Os = Str(root, "os", 16),
                    Cores = Int(root, "cores", 0, ushort.MaxValue),
                    MemGb = Dec(root, "memGb", 64m),
                    Dpr = Dec(root, "dpr", 8m),
                    CanvasW = Int(root, "canvasW", 0, ushort.MaxValue),
                    CanvasH = Int(root, "canvasH", 0, ushort.MaxValue),
                    ZoomPct = Int(root, "zoomPct", 25, 500),
                    RenderScalePct = Int(root, "renderScalePct", 0, byte.MaxValue),
                    MsaaOff = Bool(root, "msaaOff"),
                    DrawDistanceSteps = Int(root, "drawDistanceSteps", 0, byte.MaxValue),
                    WorldDrawnMs = Int(root, "worldDrawnMs", 0, uint.MaxValue),
                    Landblock = Str(root, "landblock", 4),
                    ExtraJson = Extra(root),
                };
                row = r;
                return WebTelemetryLineResult.Ok;
            }
        }

        // An integer JSON Number within [min, max]; the INT UNSIGNED columns map to int?, so values past int.MaxValue are null.
        private static int? Int(JsonElement root, string key, long min, long max)
        {
            if (!root.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.Number)
                return null;
            if (!el.TryGetInt64(out var v))
            {
                // 1.0 style integers: accept only exactly-integral doubles.
                if (!el.TryGetDouble(out var d) || d != Math.Floor(d) || double.IsInfinity(d) || Math.Abs(d) > 1e15)
                    return null;
                v = (long)d;
            }
            if (v < min || v > max || v > int.MaxValue)
                return null;
            return (int)v;
        }

        private static string Str(JsonElement root, string key, int maxLen)
        {
            if (!root.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.String)
                return null;
            var s = SafeGetString(el);
            if (string.IsNullOrEmpty(s) || s.Length > maxLen)
                return null;
            foreach (var c in s)
                if (c < 0x20 || c > 0x7E)
                    return null;
            return s;
        }

        private static bool? Bool(JsonElement root, string key)
        {
            if (!root.TryGetProperty(key, out var el))
                return null;
            return el.ValueKind == JsonValueKind.True ? true : el.ValueKind == JsonValueKind.False ? false : (bool?)null;
        }

        private static decimal? Dec(JsonElement root, string key, decimal max)
        {
            if (!root.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.Number)
                return null;
            if (!el.TryGetDouble(out var d) || double.IsNaN(d) || double.IsInfinity(d) || d < 0 || d > (double)max)
                return null;
            var m = Math.Round((decimal)d, 2, MidpointRounding.AwayFromZero);
            return m > max ? (decimal?)null : m;
        }

        private static string Extra(JsonElement root)
        {
            try
            {
                return ExtraCore(root);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        private static string ExtraCore(JsonElement root)
        {
            using var ms = new MemoryStream();
            var any = false;
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                foreach (var p in root.EnumerateObject())
                {
                    if (NotExtra.Contains(p.Name))
                        continue;
                    any = true;
                    w.WritePropertyName(p.Name);
                    p.Value.WriteTo(w);
                }
                w.WriteEndObject();
            }
            if (!any)
                return null;
            var s = Encoding.UTF8.GetString(ms.ToArray());
            return s.Length > MaxExtraChars ? null : s;
        }
    }
}
