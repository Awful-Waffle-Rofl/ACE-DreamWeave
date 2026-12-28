using System;
using System.Linq;
using System.Text;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Managers.Analytics;

namespace ACE.Server.Tests
{
    /// <summary>Pure parser for one dw-relay first_minute NDJSON line (web client telemetry design, section 3).</summary>
    [TestClass]
    public class WebTelemetryLineTests
    {
        private static WebTelemetryLineResult Parse(string line, out WebClientFirstMinuteRow row)
            => WebTelemetryLine.TryParse(Encoding.UTF8.GetBytes(line), out row);

        private const string FullLine =
            "{\"t\":\"2026-12-09T10:20:30.5Z\",\"outcome\":\"first_minute\",\"eid\":\"abcd1234ef\",\"ip\":\"1.2.3.4\"," +
            "\"entryIndex\":2,\"trace\":\"tr1\",\"build\":\"b123\",\"era\":\"eor\",\"exit\":\"close\",\"leftAfterMs\":59000," +
            "\"resumed\":true,\"startedHidden\":false,\"frames\":3000,\"worldFrames\":2900,\"frameMedianMs\":16,\"frameP95Ms\":33," +
            "\"frameMaxMs\":120,\"frameMeanMs\":18,\"workMedianMs\":5,\"workP95Ms\":9,\"drawCalls\":800,\"triangles\":900000," +
            "\"contextLost\":false,\"contextLossCount\":0,\"gpu\":\"nvidia\",\"gpuName\":\"RTX 3060\",\"browser\":\"chrome\"," +
            "\"browserMajor\":131,\"os\":\"windows\",\"cores\":8,\"memGb\":8,\"dpr\":1.25,\"canvasW\":1920,\"canvasH\":1080," +
            "\"zoomPct\":110,\"renderScalePct\":100,\"msaaOff\":true,\"drawDistanceSteps\":3,\"worldDrawnMs\":4000,\"landblock\":\"A9B4\"}";

        [TestMethod]
        public void MappedFields_Has38PairsInDdlOrder()
        {
            var f = WebTelemetryLine.MappedFields;
            Assert.AreEqual(38, f.Count);
            Assert.AreEqual(("t", "ts_utc"), f[0]);
            Assert.AreEqual(("eid", "eid"), f[1]);
            Assert.AreEqual(("landblock", "landblock"), f[37]);
        }

        [TestMethod]
        public void TryParse_FullLine_MapsEveryColumn()
        {
            Assert.AreEqual(WebTelemetryLineResult.Ok, Parse(FullLine, out var r));
            Assert.AreEqual(new DateTime(2026, 12, 9, 10, 20, 30, 500), r.TsUtc);
            Assert.AreEqual(DateTimeKind.Utc, r.TsUtc.Kind);
            Assert.AreEqual("abcd1234ef", r.Eid);
            Assert.AreEqual(2, r.EntryIndex);
            Assert.AreEqual("tr1", r.Trace);
            Assert.AreEqual("b123", r.Build);
            Assert.AreEqual("eor", r.Era);
            Assert.AreEqual("close", r.Exit);
            Assert.AreEqual(59000, r.LeftAfterMs);
            Assert.AreEqual(true, r.Resumed);
            Assert.AreEqual(false, r.StartedHidden);
            Assert.AreEqual(3000, r.Frames);
            Assert.AreEqual(2900, r.WorldFrames);
            Assert.AreEqual(16, r.FrameMedianMs);
            Assert.AreEqual(33, r.FrameP95Ms);
            Assert.AreEqual(120, r.FrameMaxMs);
            Assert.AreEqual(18, r.FrameMeanMs);
            Assert.AreEqual(5, r.WorkMedianMs);
            Assert.AreEqual(9, r.WorkP95Ms);
            Assert.AreEqual(800, r.DrawCalls);
            Assert.AreEqual(900000, r.Triangles);
            Assert.AreEqual(false, r.ContextLost);
            Assert.AreEqual(0, r.ContextLossCount);
            Assert.AreEqual("nvidia", r.Gpu);
            Assert.AreEqual("RTX 3060", r.GpuName);
            Assert.AreEqual("chrome", r.Browser);
            Assert.AreEqual(131, r.BrowserMajor);
            Assert.AreEqual("windows", r.Os);
            Assert.AreEqual(8, r.Cores);
            Assert.AreEqual(8m, r.MemGb);
            Assert.AreEqual(1.25m, r.Dpr);
            Assert.AreEqual(1920, r.CanvasW);
            Assert.AreEqual(1080, r.CanvasH);
            Assert.AreEqual(110, r.ZoomPct);
            Assert.AreEqual(100, r.RenderScalePct);
            Assert.AreEqual(true, r.MsaaOff);
            Assert.AreEqual(3, r.DrawDistanceSteps);
            Assert.AreEqual(4000, r.WorldDrawnMs);
            Assert.AreEqual("A9B4", r.Landblock);
            Assert.IsNull(r.ExtraJson);
        }

        [TestMethod]
        public void TryParse_LightModeLine_AbsentFieldsNull()
        {
            Assert.AreEqual(WebTelemetryLineResult.Ok,
                Parse("{\"eid\":\"abcd1234\",\"outcome\":\"first_minute\",\"t\":\"2026-12-09T10:20:30Z\",\"frameMedianMs\":16}", out var r));
            Assert.AreEqual(16, r.FrameMedianMs);
            Assert.IsNull(r.EntryIndex); Assert.IsNull(r.Trace); Assert.IsNull(r.Build); Assert.IsNull(r.Era); Assert.IsNull(r.Exit);
            Assert.IsNull(r.LeftAfterMs); Assert.IsNull(r.Resumed); Assert.IsNull(r.StartedHidden); Assert.IsNull(r.Frames);
            Assert.IsNull(r.WorldFrames); Assert.IsNull(r.FrameP95Ms); Assert.IsNull(r.FrameMaxMs); Assert.IsNull(r.FrameMeanMs);
            Assert.IsNull(r.WorkMedianMs); Assert.IsNull(r.WorkP95Ms); Assert.IsNull(r.DrawCalls); Assert.IsNull(r.Triangles);
            Assert.IsNull(r.ContextLost); Assert.IsNull(r.ContextLossCount); Assert.IsNull(r.Gpu); Assert.IsNull(r.GpuName);
            Assert.IsNull(r.Browser); Assert.IsNull(r.BrowserMajor); Assert.IsNull(r.Os); Assert.IsNull(r.Cores);
            Assert.IsNull(r.MemGb); Assert.IsNull(r.Dpr); Assert.IsNull(r.CanvasW); Assert.IsNull(r.CanvasH);
            Assert.IsNull(r.ZoomPct); Assert.IsNull(r.RenderScalePct); Assert.IsNull(r.MsaaOff); Assert.IsNull(r.DrawDistanceSteps);
            Assert.IsNull(r.WorldDrawnMs); Assert.IsNull(r.Landblock);
            Assert.IsNull(r.ExtraJson);
        }

        [TestMethod]
        public void TryParse_DropsIp_ExtraIsValidJsonOfUnmappedKeysOnly()
        {
            Assert.AreEqual(WebTelemetryLineResult.Ok, Parse(
                "{\"t\":\"2026-12-09T10:20:30Z\",\"outcome\":\"first_minute\",\"eid\":\"abcd1234\",\"ip\":\"1.2.3.4\",\"server\":\"x\",\"phaseMs\":{\"render\":3.1}}", out var r));
            Assert.IsNotNull(r.ExtraJson);
            using var doc = JsonDocument.Parse(r.ExtraJson);
            CollectionAssert.AreEqual(new[] { "server", "phaseMs" }, doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
            Assert.IsFalse(r.ExtraJson.Contains("\"ip\""));
            Assert.IsFalse(r.ExtraJson.Contains("1.2.3.4"));
        }

        [TestMethod]
        public void TryParse_OversizeExtra_IsNull()
        {
            var line = "{\"t\":\"2026-12-09T10:20:30Z\",\"outcome\":\"first_minute\",\"eid\":\"abcd1234\",\"blob\":\"" + new string('a', 9000) + "\"}";
            Assert.AreEqual(WebTelemetryLineResult.Ok, Parse(line, out var r));
            Assert.IsNull(r.ExtraJson);
        }

        [TestMethod]
        public void TryParse_Rejections()
        {
            Assert.AreEqual(WebTelemetryLineResult.WrongOutcome,
                Parse("{\"t\":\"2026-12-09T10:20:30Z\",\"outcome\":\"world_left\",\"eid\":\"abcd1234\"}", out _));
            Assert.AreEqual(WebTelemetryLineResult.MissingEid,
                Parse("{\"t\":\"2026-12-09T10:20:30Z\",\"outcome\":\"first_minute\"}", out _));
            Assert.AreEqual(WebTelemetryLineResult.MissingEid,
                Parse("{\"t\":\"2026-12-09T10:20:30Z\",\"outcome\":\"first_minute\",\"eid\":\"ABC\"}", out _));
            Assert.AreEqual(WebTelemetryLineResult.Malformed,
                Parse("{\"t\":\"yesterday\",\"outcome\":\"first_minute\",\"eid\":\"abcd1234\"}", out _));
            Assert.AreEqual(WebTelemetryLineResult.Malformed,
                Parse("{\"outcome\":\"first_minute\",\"eid\":\"abcd1234\"}", out _));
            Assert.AreEqual(WebTelemetryLineResult.MissingEid,
                Parse("{\"t\":\"2026-12-09T10:20:30Z\",\"outcome\":\"first_minute\",\"eid\":\"abcd1234\\n\"}", out _));
            Assert.AreEqual(WebTelemetryLineResult.MissingEid,
                Parse("{\"t\":\"2026-12-09T10:20:30Z\",\"outcome\":\"first_minute\",\"eid\":\"" + new string('a', 32) + "\\n\"}", out _));
            foreach (var bad in new[] { "2026-12-09", "2026-12-09T10:20:30", "10:20", "Dec 9 2026", "0001-01-01T00:00:00Z" })
                Assert.AreEqual(WebTelemetryLineResult.Malformed,
                    Parse("{\"t\":\"" + bad + "\",\"outcome\":\"first_minute\",\"eid\":\"abcd1234\"}", out _), bad);
            Assert.AreEqual(WebTelemetryLineResult.Malformed, Parse("[1]", out _));
            Assert.AreEqual(WebTelemetryLineResult.Malformed, Parse("{", out _));
            Assert.AreEqual(WebTelemetryLineResult.Malformed, Parse(new string(' ', 16385), out _));
        }

        [TestMethod]
        public void TryParse_OutOfRange_NullsFieldKeepsRow()
        {
            var line = "{\"t\":\"2026-12-09T10:20:30Z\",\"outcome\":\"first_minute\",\"eid\":\"abcd1234\"," +
                "\"zoomPct\":20,\"entryIndex\":0,\"cores\":-1,\"gpuName\":\"" + new string('g', 97) + "\",\"frames\":1.5,\"browser\":7}";
            Assert.AreEqual(WebTelemetryLineResult.Ok, Parse(line, out var r));
            Assert.IsNull(r.ZoomPct); Assert.IsNull(r.EntryIndex); Assert.IsNull(r.Cores);
            Assert.IsNull(r.GpuName); Assert.IsNull(r.Frames); Assert.IsNull(r.Browser);
            Assert.AreEqual(WebTelemetryLineResult.Ok, Parse(
                "{\"t\":\"2026-12-09T10:20:30Z\",\"outcome\":\"first_minute\",\"eid\":\"abcd1234\",\"zoomPct\":501}", out r));
            Assert.IsNull(r.ZoomPct);
        }

        [TestMethod]
        public void TryParse_StringsAndDecimals_Rules()
        {
            Assert.AreEqual(WebTelemetryLineResult.Ok, Parse(
                "{\"t\":\"2026-12-09T10:20:30Z\",\"outcome\":\"first_minute\",\"eid\":\"abcd1234\",\"trace\":\"\",\"era\":\"caf\\u00e9\",\"memGb\":65,\"dpr\":1.256,\"renderScalePct\":256}", out var r));
            Assert.IsNull(r.Trace);      // empty
            Assert.IsNull(r.Era);        // non-ASCII
            Assert.IsNull(r.MemGb);      // out of range
            Assert.AreEqual(1.26m, r.Dpr);
            Assert.IsNull(r.RenderScalePct);
        }

        [TestMethod]
        public void TryParse_LoneSurrogateEscape_DoesNotThrow()
        {
            Assert.AreEqual(WebTelemetryLineResult.Ok, Parse(
                "{\"t\":\"2026-12-09T10:20:30Z\",\"outcome\":\"first_minute\",\"eid\":\"abcd1234\",\"trace\":\"\\ud800\"}", out var r));
            Assert.IsNull(r.Trace);
            Assert.AreEqual(WebTelemetryLineResult.Ok, Parse(
                "{\"t\":\"2026-12-09T10:20:30Z\",\"outcome\":\"first_minute\",\"eid\":\"abcd1234\",\"zzz\":\"\\ud800\"}", out r));
            Assert.IsNull(r.ExtraJson);
            Assert.AreEqual(WebTelemetryLineResult.Malformed, Parse(
                "{\"t\":\"\\ud800\",\"outcome\":\"first_minute\",\"eid\":\"abcd1234\"}", out _));
        }

        [TestMethod]
        public void TryParse_OffsetTimestamp_ConvertedToUtc()
        {
            Assert.AreEqual(WebTelemetryLineResult.Ok, Parse(
                "{\"t\":\"2026-12-09T12:00:00+02:00\",\"outcome\":\"first_minute\",\"eid\":\"abcd1234\"}", out var r));
            Assert.AreEqual(new DateTime(2026, 12, 9, 10, 0, 0), r.TsUtc);
            Assert.AreEqual(DateTimeKind.Utc, r.TsUtc.Kind);
        }
    }
}
