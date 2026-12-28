using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Physics;
using ACE.Server.Physics.Util;
using ACE.Server.PuzzleGates;
using ACE.Server.TestYourMight;
using ACE.Server.TestYourMight.Challenges;
using ACE.Server.WorldObjects;

using PhysicsPosition = ACE.Server.Physics.Common.Position;
using Position = ACE.Entity.Position;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>
    /// 2026-12-21 (player reports): players fell through the Test Your Might summit, mostly when they came in from the side. It was one 2 m slab at
    /// scale 8, and a solid object is registered only in the 24 m land cells its UNSCALED box touches (the client and this server's physics port agree),
    /// so the part of it past a cell line was drawn but not solid. These tests drop, throw and walk a real player body on the panels the contest now
    /// spawns, over cell lines, on the real models; the old slab is the control, so they can see the bug. Skips (Inconclusive) without dats.
    /// </summary>
    [TestClass]
    public class TymSummitSolidityTests
    {
        private const uint Landblock = 0x1039;
        private const uint PanelWcid = 1008953;
        private const uint PanelSetup = 0x02000898;
        private const uint NeverDrawnPanelSetup = 0x02000C2D;   // 1008953 until 2026-12-25: the same collision, never drawn
        private const uint PadSetup = 0x02000DB3;               // 1007961, the course's pads
        private const float ContestReach = 70f;                 // the leave limit (event radius 60 m plus zoneExtraRadius 10 m), on the ground plane: a yardstick, not a bound on every viewer
        private const uint OldSlabSetup = 0x02000DB3;      // 1008951, spawned at scale 8 until 2026-12-21
        private const int SlabPhysicsState = 24;
        private const uint HumanSetup = 0x02000001;
        private const float BodyRadius = 0.48f;
        private const float Half = 8f;
        private const float Top = 80f;
        private const float Step = 1f / 30;                // the client's shortest physics step (CPhysics::UseTime @ 00509950)

        /// <summary>Landblock-local summit centres: inside one cell; over one cell line; over a corner of four cells, twice, off centre.</summary>
        private static readonly Vector2[] Centres = { new Vector2(132f, 132f), new Vector2(140f, 132f), new Vector2(138f, 138f), new Vector2(146.3f, 125.7f) };

        private static readonly object initLock = new object();
        private static bool initialized;
        private static string skipReason;
        private static uint nextGuid = 0x7F0F7001;
        private static CellDatDatabase ownCellDat;
        private static bool cellDatSwapped;
        private static CellDatDatabase previousCellDat;
        private static readonly System.Reflection.PropertyInfo cellDatProperty = typeof(DatManager).GetProperty(nameof(DatManager.CellDat));

        [TestMethod]
        public void PanelWeenie_IsTheUnstretchedSolidPanel_TheTuningSpawns()
        {
            Assert.AreEqual(PanelWcid, TymTuning.Defaults.Jump.SummitPanelWcid);

            var sql = ThreadDungeons.PooledLootSourceText.Read("Content/sql/weenies/1008953 Skyward Summit Panel.sql");
            StringAssert.Matches(sql, new Regex(@"\(\s*1008953\s*,\s*1\s*,\s*0x02000898\s*\)"), "Setup: the 10 m floor panel TymJumpLayout.PanelHalf describes, and the one the client draws");
            StringAssert.Matches(sql, new Regex(@"\(\s*1008953\s*,\s*93\s*,\s*24\s*\)"), "PhysicsState 24, the fixture's");
            StringAssert.Matches(sql, new Regex(@"\(\s*1008953\s*,\s*13\s*,\s*False\s*\)"), "not Ethereal, or nothing collides with it");
            Assert.IsFalse(sql.Contains("weenie_properties_float"), "no DefaultScale (float 39): the contest sets the scale, never above 1");
        }

        /// <summary>Content is mounted beside the server and updates on its own, so the old key must neither reach a new server nor be handed to an old one.</summary>
        [TestMethod]
        public void TheOldPlatformWcidKey_IsIgnored_AndNoLongerShipped()
        {
            var t = TymTuning.Parse("{\"jump\":{\"platformWcid\":1008951}}", out var errors);
            Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
            Assert.AreEqual(PanelWcid, t.Jump.SummitPanelWcid, "a tuning file from before the change must not make this server tile the 2 m slab");

            var shipped = ThreadDungeons.PooledLootSourceText.ReadRaw("Content/events/test-your-might/tuning.json");
            StringAssert.Contains(shipped, "\"summitPanelWcid\": 1008953");
            Assert.IsFalse(shipped.Contains("\"platformWcid\""), "an older server reading this file must keep its own default, not scale the 10 m panel by 8");
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void PanelModel_HasTheSizeTheLayoutAssumes_WithItsOriginOnTheTopFace()
        {
            RequireDats();

            var setup = DatManager.PortalDat.ReadFromDat<SetupModel>(PanelSetup);
            var model = DatManager.PortalDat.ReadFromDat<GfxObj>(setup.Parts.Single());
            var corners = model.PhysicsPolygons.Values.SelectMany(p => p.VertexIds).Select(v => model.VertexArray.Vertices[(ushort)v].Origin).ToList();

            Assert.AreEqual(-TymJumpLayout.PanelHalf, corners.Min(v => v.X), 1e-3f);
            Assert.AreEqual(TymJumpLayout.PanelHalf, corners.Max(v => v.X), 1e-3f);
            Assert.AreEqual(-TymJumpLayout.PanelHalf, corners.Min(v => v.Y), 1e-3f);
            Assert.AreEqual(TymJumpLayout.PanelHalf, corners.Max(v => v.Y), 1e-3f);
            Assert.AreEqual(0f, corners.Max(v => v.Z), 1e-3f, "the origin is the top face");
            Assert.AreEqual(-TymJumpLayout.PanelThickness, corners.Min(v => v.Z), 1e-3f);
        }

        /// <summary>
        /// 2026-12-24 (prod): the summit was solid but invisible, and 24 contestants found no way on from the top pad. Every other test here reads collision
        /// only, so none of them could see it.
        /// </summary>
        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void PanelAndPadModels_AreDrawnByTheClient_OutToTheLeaveLimit()
        {
            RequireDats();

            Assert.AreEqual(0f, DrawnOutTo(NeverDrawnPanelSetup), "control: the panel used until 2026-12-25 is never drawn");

            // The client divides the distance by the object's scale before it reads the table (CPhysicsPart::UpdateViewerDistance @ 0050e030).
            var panel = DrawnOutTo(PanelSetup) * TymJumpLayout.PanelScale(Half);
            Assert.IsTrue(panel >= ContestReach, $"the summit panel is drawn out to {panel:0.#} m");

            var pad = DrawnOutTo(PadSetup) * (float)TymTuning.Defaults.Jump.PadScaleMin;
            Assert.IsTrue(pad >= ContestReach, $"the smallest pad is drawn out to {pad:0.#} m");
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void Summit_IsSolidOverItsWholeSquare_AcrossCellLines_WhereTheOldStretchedSlabWasNot()
        {
            RequireDats();

            foreach (var centre in Centres)
            {
                var panels = SpawnPanels(centre);

                try
                {
                    Assert.AreEqual(0, DropsThatFellThrough(centre, out var dropped, out var worstRest), $"summit at {centre}: a body dropped on it fell through");
                    Assert.IsTrue(dropped >= 180, $"summit at {centre}: the control: {dropped} bodies were dropped");
                    Assert.IsTrue(worstRest < 0.05f, $"summit at {centre}: a body rests {worstRest:0.00} m off the top face");
                    Assert.AreEqual(0, SideEntries(centre, TymJumpLayout.PanelThickness * TymJumpLayout.PanelScale(Half), out var thrown), $"summit at {centre}: a body thrown at its side got inside");
                    Assert.IsTrue(thrown >= 400, $"summit at {centre}: the control: {thrown} bodies were thrown");
                    WalkAcross(centre);
                }
                finally
                {
                    panels.ForEach(Remove);
                }
            }

            // Control: the slab this replaced, over a cell line, on the same drops and throws.
            var over = Centres[1];
            var old = Spawn(OldSlabSetup, new Vector3(over.X, over.Y, Top - 3.2f), 8f);

            try
            {
                Assert.IsTrue(DropsThatFellThrough(over, out _, out _) > 0, "control: bodies fall through the old stretched slab past the cell line");
                Assert.IsTrue(SideEntries(over, 3.2f, out _) > 0, "control: bodies enter the old stretched slab from the side");
            }
            finally
            {
                Remove(old);
            }
        }

        /// <summary>
        /// How far away the client still draws a one-part setup at scale 1, at its lowest detail setting; 0 = never. A model's degrade table lists what to draw by
        /// distance, and a level with model id 0 draws nothing (GfxObjDegradeInfo::get_degrade @ 0051e4b0, CPhysicsPart::Draw @ 0050d7a0). A level ends
        /// between its MinDist and its MaxDist, by the detail setting. No table, or no empty level: drawn at any distance.
        /// </summary>
        private static float DrawnOutTo(uint setupId)
        {
            var model = DatManager.PortalDat.ReadFromDat<GfxObj>(DatManager.PortalDat.ReadFromDat<SetupModel>(setupId).Parts.Single());
            Assert.IsTrue(model.Polygons.Count > 0, $"setup 0x{setupId:X8} has nothing to draw");

            if (model.DIDDegrade == 0)
                return float.MaxValue;

            var levels = DatManager.PortalDat.ReadFromDat<GfxObjDegradeInfo>(model.DIDDegrade).Degrades;
            var empty = levels.FindIndex(l => l.Id == 0);

            return empty < 0 ? float.MaxValue : empty == 0 ? 0f : levels[empty - 1].MinDist;
        }

        // ================= the three measurements =================

        private static int DropsThatFellThrough(Vector2 centre, out int dropped, out float worstRest)
        {
            var fell = 0;
            dropped = 0;
            worstRest = 0f;

            for (var i = 0; i < 14; i++)
            {
                for (var j = 0; j < 14; j++)
                {
                    var at = new Vector3(centre.X - Half + 0.2f + i * (2f * Half - 0.4f) / 13f, centre.Y - Half + 0.2f + j * (2f * Half - 0.4f) / 13f, Top + 2f);
                    var body = SpawnBody(at);
                    dropped++;
                    Fly(body, new Vector3(0f, 0f, -0.1f), 1.2f, null, () => Grounded(body));
                    var z = Origin(body).Z - Top;

                    if (!Grounded(body) || z < -0.5f)
                        fell++;
                    else
                        worstRest = Math.Max(worstRest, Math.Abs(z));

                    Remove(body);
                }
            }

            return fell;
        }

        /// <summary>Bodies thrown at all four sides, at heights from head-just-under the slab to feet-just-under its top.</summary>
        private static int SideEntries(Vector2 centre, float thickness, out int thrown)
        {
            var entered = 0;
            thrown = 0;
            var c = new Vector3(centre.X, centre.Y, Top - thickness);

            foreach (var dir in new[] { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY })
            {
                foreach (var speed in new[] { 4f, 10f })
                {
                    for (var a = 0; a < 9; a++)
                    {
                        for (var h = 0; h < 6; h++)
                        {
                            const float approach = 0.2f;
                            var along = new Vector3(dir.Y, dir.X, 0f) * ((-1f + a / 4f) * (Half - 0.05f));
                            var feet = -1.6f + h / 5f * (thickness + 1.4f);
                            var body = SpawnBody(c + dir * (Half + BodyRadius + 0.02f + speed * approach) + along + new Vector3(0f, 0f, feet + 4.9f * approach * approach));
                            var inside = false;
                            thrown++;

                            Fly(body, dir * -speed, 0.7f, p =>
                            {
                                var rel = p - c;
                                var past = Half - Vector3.Dot(rel, dir);
                                var overlap = Math.Min(rel.Z + 1.83f, thickness) - Math.Max(rel.Z, 0f);

                                if (past > 0.05f && past < 2f * Half && rel.Z < thickness - 0.05f && overlap > 0.05f)
                                    inside = true;
                            });

                            if (inside)
                                entered++;

                            Remove(body);
                        }
                    }
                }
            }

            return entered;
        }

        /// <summary>Straight runs across the seams between the panels: the body keeps its footing and is never held up.</summary>
        private static void WalkAcross(Vector2 centre)
        {
            for (var k = 0; k < 8; k++)
            {
                var angle = k * Math.PI / 8 + 0.1;
                var step = new Vector3((float)Math.Cos(angle), (float)Math.Sin(angle), 0f) * 0.2f;
                var body = SpawnBody(new Vector3(centre.X, centre.Y, Top + 0.3f) - step * 30f);
                Fly(body, new Vector3(0f, 0f, -0.1f), 1f, null, () => Grounded(body));

                for (var i = 0; i < 60; i++)
                {
                    var target = Origin(body) + step;
                    WithClientPhysics(() =>
                    {
                        var o = body.PhysicsObj;
                        var to = new PhysicsPosition(o.Position);
                        to.Frame.Origin = target;
                        var transition = o.transition(o.Position, to, false);
                        Assert.IsNotNull(transition?.SpherePath.CurCell, $"summit at {centre}, run {k} step {i}: no transition");
                        o.SetPositionInternal(transition);
                    });

                    var now = Origin(body);
                    Assert.IsTrue(Grounded(body), $"summit at {centre}, run {k} step {i}: lost its footing at {now}");
                    Assert.IsTrue(Vector3.Distance(now, target) < 0.05f, $"summit at {centre}, run {k} step {i}: held up at {now} on the way to {target}");
                }

                Remove(body);
            }
        }

        // ================= bodies =================

        /// <summary>The contest's own panels at the contest's own scale, spawned one beside the other; each must land where it was put.</summary>
        private static List<GenericObject> SpawnPanels(Vector2 centre)
        {
            var summit = new Summit(centre.X, centre.Y, Top, Top - 0.12f, Half);
            var made = new List<GenericObject>();

            foreach (var (x, y) in TymJumpLayout.Panels(summit))
            {
                var at = new Vector3(x, y, summit.Top);
                var panel = Spawn(PanelSetup, at, TymJumpLayout.PanelScale(summit.Half));
                made.Add(panel);
                Assert.IsTrue(JumpChallenge.LandedAt(panel, At(at)), $"summit at {centre}: the panel put at {at} landed at {panel.Location.Pos}, so the contest would be called off");
            }

            return made;
        }

        private static GenericObject Spawn(uint setup, Vector3 at, float scale)
        {
            var wo = Make(setup, SlabPhysicsState, at, gravity: false);
            wo.ObjScale = scale;
            WithClientPhysics(() =>
            {
                wo.InitPhysicsObj();
                Assert.IsTrue(wo.AddPhysicsObj(), $"setup 0x{setup:X8} enters at {at}");
            });
            return wo;
        }

        private static GenericObject SpawnBody(Vector3 at)
        {
            var wo = Make(HumanSetup, (int)PuzzleWalkProbe.PlayerBodyState, at, gravity: true);
            WithClientPhysics(() =>
            {
                wo.InitPhysicsObj();
                Assert.IsTrue(wo.AddPhysicsObj(), $"the body enters at {at}");
            });
            wo.PhysicsObj.State = PuzzleWalkProbe.PlayerBodyState;
            return wo;
        }

        private static GenericObject Make(uint setup, int state, Vector3 at, bool gravity)
            => new GenericObject(new Weenie
            {
                WeenieClassId = PanelWcid,
                ClassName = "tymsummitsoliditytest",
                WeenieType = WeenieType.Generic,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Skyward Summit" } },
                PropertiesDID = new Dictionary<PropertyDataId, uint> { { PropertyDataId.Setup, setup } },
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.PhysicsState, state } },
                PropertiesBool = new Dictionary<PropertyBool, bool>
                {
                    { PropertyBool.Stuck, true }, { PropertyBool.ReportCollisions, true }, { PropertyBool.Ethereal, false }, { PropertyBool.GravityStatus, gravity },
                },
            }, new ObjectGuid(nextGuid++)) { Location = At(at) };

        private static Position At(Vector3 at)
        {
            var p = new Position(Landblock << 16 | 0x0001, at.X, at.Y, at.Z, 0f, 0f, 0f, 1f, 0);
            p.SetLandCell();
            return p;
        }

        private static void Remove(WorldObject wo) => WithClientPhysics(() => wo.PhysicsObj?.DestroyObject());

        private static Vector3 Origin(WorldObject body) => body.PhysicsObj.Position.Frame.Origin;

        private static bool Grounded(WorldObject body) => body.PhysicsObj.TransientState.HasFlag(TransientStateFlags.OnWalkable);

        private static void Fly(WorldObject body, Vector3 velocity, float seconds, Action<Vector3> each, Func<bool> stop = null)
            => WithClientPhysics(() =>
            {
                var o = body.PhysicsObj;
                o.set_active(true);
                o.set_velocity(velocity, false);
                o.TransientState &= ~(TransientStateFlags.Contact | TransientStateFlags.OnWalkable);
                o.calc_acceleration();

                for (var t = 0f; t < seconds; t += Step)
                {
                    o.set_active(true);
                    o.UpdateObjectInternal(Step, 0);
                    each?.Invoke(Origin(body));

                    if (stop != null && stop())
                        break;
                }
            });

        /// <summary>Slabs and bodies must share one mode: server mode takes its cells from LandblockManager, client mode from LScape's own, so across modes they never meet.</summary>
        private static void WithClientPhysics(Action body)
        {
            var engine = PhysicsEngine.Instance;
            var was = engine.Server;
            engine.Server = false;

            try
            {
                body();
            }
            finally
            {
                engine.Server = was;
            }
        }

        // ================= dat handling (as MatronPlatformStaticTests) =================

        private static void RequireDats()
        {
            lock (initLock)
            {
                if (!initialized)
                {
                    initialized = true;
                    skipReason = InitializeDats();
                }
            }

            if (skipReason != null)
                Assert.Inconclusive(skipReason);

            previousCellDat = DatManager.CellDat;
            cellDatProperty.SetValue(null, ownCellDat);
            cellDatSwapped = true;
        }

        [TestCleanup]
        public void RestoreGlobalState()
        {
            if (!cellDatSwapped)
                return;

            try
            {
                WithClientPhysics(() =>
                {
                    ACE.Server.Physics.Common.LScape.unload_landblock(Landblock << 16 | 0xFFFF, 0);
                    AdjustCell.TryRemove((ushort)Landblock, 0);
                });
            }
            finally
            {
                cellDatProperty.SetValue(null, previousCellDat);
                previousCellDat = null;
                cellDatSwapped = false;
            }
        }

        private static string InitializeDats()
        {
            if (PhysicsEngine.Instance == null)
            {
                var engine = new PhysicsEngine(new ACE.Server.Physics.Common.ObjectMaint(), new ACE.Server.Physics.Common.SmartBox());
                engine.Server = true;
            }

            var candidates = new List<string>();

            var fromEnv = System.Environment.GetEnvironmentVariable("ACE_DAT_PATH");
            if (!string.IsNullOrWhiteSpace(fromEnv))
                candidates.Add(fromEnv);

            candidates.Add(@"C:\ACE\Dats\");
            candidates.Add(@"C:\Turbine\Asheron's Call\");

            var datDir = candidates.FirstOrDefault(c => File.Exists(Path.Combine(c, "client_portal.dat")) && File.Exists(Path.Combine(c, "client_cell_1.dat")));

            if (datDir == null)
                return $"Skipped: client_portal.dat + client_cell_1.dat not found in any of [{string.Join(", ", candidates)}]. Set ACE_DAT_PATH to a directory containing the client .dat files.";

            try
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

                if (DatManager.PortalDat == null)
                    DatManager.Initialize(datDir, true, false);

                ownCellDat = new CellDatDatabase(Path.Combine(datDir, "client_cell_1.dat"), true);
            }
            catch (Exception ex)
            {
                return $"Skipped: loading the dats from {datDir} failed: {ex.Message}";
            }

            if (DatManager.PortalDat == null || ownCellDat == null)
                return $"Skipped: {datDir} did not produce both a PortalDat and a CellDat.";

            return null;
        }
    }
}
