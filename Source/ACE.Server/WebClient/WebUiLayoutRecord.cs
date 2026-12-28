using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace ACE.Server.WebUiLayout
{
    /// <summary>Validator for the stored web client UI-layout record (PropertyString WebUiLayout). Fail closed on anything unexpected.</summary>
    public static class WebUiLayoutRecord
    {
        public const int MaxWindows = 32;

        private static readonly HashSet<string> FollowKeys = new() { "to", "edge", "align", "o" };
        private static readonly HashSet<string> ScreenKeys = new() { "h", "v", "dx", "dy" };
        private static readonly HashSet<string> HValues = new() { "left", "right" };
        private static readonly HashSet<string> VValues = new() { "top", "bottom" };
        private static readonly HashSet<string> SideValues = new() { "top", "bottom", "left", "right" };

        public static bool TryValidate(string json, out string reason)
        {
            reason = null;
            if (string.IsNullOrEmpty(json)) { reason = "empty"; return false; }
            if (Encoding.UTF8.GetByteCount(json) > UiLayoutWire.MaxJsonBytes) { reason = "too large"; return false; }
            try
            {
                var options = new JsonDocumentOptions { MaxDepth = 4 };
                using var doc = JsonDocument.Parse(json, options);
                reason = Check(doc.RootElement);
                return reason == null;
            }
            catch (Exception)
            {
                reason = "not valid json";
                return false;
            }
        }

        /// <summary>TryParseSave + TryValidate, then store(json). Returns whether store was called.</summary>
        public static bool TryApplySave(ReadOnlySpan<byte> payload, Action<string> store)
        {
            if (!UiLayoutWire.TryParseSave(payload, out var json)) return false;
            if (!TryValidate(json, out _)) return false;
            store(json);
            return true;
        }

        private static string Check(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object) return "root not object";
            var seen = new HashSet<string>();
            JsonElement windows = default;
            foreach (var p in root.EnumerateObject())
            {
                if (!seen.Add(p.Name)) return "duplicate key";
                if (p.Name == "v")
                {
                    if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out var v) || v != 1) return "bad version";
                }
                else if (p.Name == "windows")
                {
                    if (p.Value.ValueKind != JsonValueKind.Object) return "windows not object";
                    windows = p.Value;
                }
                else return "unknown root key";
            }
            if (seen.Count != 2) return "missing root key";

            var ids = new HashSet<string>();
            var count = 0;
            foreach (var w in windows.EnumerateObject())
            {
                if (!ids.Add(w.Name)) return "duplicate window";
                if (++count > MaxWindows) return "too many windows";
                if (!IsId(w.Name)) return "bad window id";
                var err = CheckWindow(w.Name, w.Value);
                if (err != null) return err;
            }
            return null;
        }

        private static bool IsId(string s)
        {
            if (s.Length < 1 || s.Length > 3 || s[0] < '1' || s[0] > '9') return false;
            foreach (var c in s)
                if (c < '0' || c > '9') return false;
            return true;
        }

        private static string CheckWindow(string key, JsonElement w)
        {
            if (w.ValueKind != JsonValueKind.Object) return "window not object";
            var keys = new HashSet<string>();
            foreach (var p in w.EnumerateObject())
                if (!keys.Add(p.Name)) return "duplicate field";
            if (keys.Count == 0) return "empty window";

            var follow = keys.Contains("to");
            var allowed = follow ? FollowKeys : ScreenKeys;
            foreach (var k in keys)
                if (!allowed.Contains(k)) return "unknown window key";

            if (follow)
            {
                if (!keys.Contains("edge")) return "follow needs edge";
                foreach (var p in w.EnumerateObject())
                {
                    switch (p.Name)
                    {
                        case "to":
                            if (p.Value.ValueKind != JsonValueKind.String) return "bad to";
                            var to = p.Value.GetString();
                            if (!IsId(to) || to == key) return "bad to";
                            break;
                        case "edge":
                        case "align":
                            if (!IsEnum(p.Value, SideValues)) return "bad " + p.Name;
                            break;
                        case "o":
                            if (!IsNumberIn(p.Value, -10000, 10000)) return "bad o";
                            break;
                    }
                }
                return null;
            }

            if (!keys.Contains("h") && !keys.Contains("v")) return "screen needs h or v";
            foreach (var p in w.EnumerateObject())
            {
                switch (p.Name)
                {
                    case "h":
                        if (!IsEnum(p.Value, HValues)) return "bad h";
                        break;
                    case "v":
                        if (!IsEnum(p.Value, VValues)) return "bad v";
                        break;
                    case "dx":
                    case "dy":
                        if (!IsNumberIn(p.Value, 0, 10000)) return "bad " + p.Name;
                        break;
                }
            }
            return null;
        }

        private static bool IsEnum(JsonElement e, HashSet<string> allowed) =>
            e.ValueKind == JsonValueKind.String && allowed.Contains(e.GetString());

        private static bool IsNumberIn(JsonElement e, double min, double max)
        {
            if (e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out var d)) return false;
            return double.IsFinite(d) && d >= min && d <= max;
        }
    }
}
