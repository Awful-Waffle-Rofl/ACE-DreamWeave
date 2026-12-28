using ACE.Entity;
using ACE.Server.Pins;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Pins
{
    [TestClass]
    public class PinTextTests
    {
        private static Position Viewer(uint cell = 0x80800001, uint instance = 0) => new Position(cell, 0, 0, 0, 0, 0, 0, 1, instance);

        private static PinRecord Pin(uint cell, float x, float y, string label = "Hub", string place = "", ushort realm = 0, bool hidden = false, float z = 0)
            => new PinRecord(PinSource.Player, "", cell, x, y, z, realm, label, place, 0, hidden, 10f);

        [TestMethod]
        public void Describe_Outdoor_KmAndBearing()
        {
            Assert.AreEqual("Pin 2 (Hub): 1.4 km NE", PinText.Describe(2, Pin(0x80800001, 1000, 1000), Viewer()));
            Assert.AreEqual("Pin 1 (Hub): 2.0 km S", PinText.Describe(1, Pin(0x80800001, 0, -2000), Viewer()));
        }

        [TestMethod]
        public void Describe_Under1000m_InMetres()
        {
            Assert.AreEqual("Pin 3 (Hub): 312 m E", PinText.Describe(3, Pin(0x80800001, 312, 0), Viewer()));
        }

        [TestMethod]
        public void Describe_Distance_IncludesHeight()
        {
            Assert.AreEqual("Pin 1 (Hub): 500 m E", PinText.Describe(1, Pin(0x80800001, 300, 0, z: 400), Viewer()));
        }

        [TestMethod]
        public void Describe_DirectlyBelow()
        {
            Assert.AreEqual("Pin 1 (Hub): 50 m below", PinText.Describe(1, Pin(0x80800001, 0, 0, z: -50), Viewer()));
            Assert.AreEqual("Pin 1 (Hub): 50 m above", PinText.Describe(1, Pin(0x80800001, 0, 0, z: 50), Viewer()));
        }

        [TestMethod]
        public void Describe_SmallHeightDifferences()
        {
            Assert.AreEqual("Pin 1 (Hub): here", PinText.Describe(1, Pin(0x80800001, 0.9f, 0), Viewer()));
            Assert.AreEqual("Pin 1 (Hub): here", PinText.Describe(1, Pin(0x80800001, 0, 0, z: -0.3f), Viewer()));
            Assert.AreEqual("Pin 1 (Hub): 2 m above", PinText.Describe(1, Pin(0x80800001, 0, 0, z: 1.6f), Viewer()));
            Assert.AreEqual("Pin 1 (Hub): 2 m below", PinText.Describe(1, Pin(0x80800001, 0, 0, z: -1.6f), Viewer()));
        }

        [TestMethod]
        public void Describe_RoundsBeforeTheKmSwitch()
        {
            Assert.AreEqual("Pin 1 (Hub): 1.0 km E", PinText.Describe(1, Pin(0x80800001, 999.7f, 0), Viewer()));
            Assert.AreEqual("Pin 1 (Hub): 999 m E", PinText.Describe(1, Pin(0x80800001, 999.2f, 0), Viewer()));
        }

        [TestMethod]
        public void Describe_NullViewer_LocationUnknown()
        {
            Assert.AreEqual("Pin 1 (Hub): location unknown", PinText.Describe(1, Pin(0x80800001, 1, 1), null));
        }

        [TestMethod]
        public void Describe_Indoor_InsidePlace()
        {
            Assert.AreEqual("Pin 3 (Ruins): inside Mite Maze", PinText.Describe(3, Pin(0x01D90105, 5, 5, "Ruins", "Mite Maze"), Viewer()));
            Assert.AreEqual("Pin 3 (Ruins): indoors (0x01D9)", PinText.Describe(3, Pin(0x01D90105, 5, 5, "Ruins"), Viewer()));
        }

        [TestMethod]
        public void Describe_OtherRealm()
        {
            Assert.AreEqual("Pin 4 (Camp): in another realm", PinText.Describe(4, Pin(0x80800001, 10, 10, "Camp", realm: 5), Viewer()));
        }

        [TestMethod]
        public void Describe_NoLabel_AndHidden()
        {
            Assert.AreEqual("Pin 5: 312 m E (hidden)", PinText.Describe(5, Pin(0x80800001, 312, 0, "", hidden: true), Viewer()));
        }

        [TestMethod]
        public void Describe_ViewerIndoors_SaysSo()
        {
            Assert.AreEqual("Pin 1 (Hub): outside", PinText.Describe(1, Pin(0x80800001, 312, 0), Viewer(0x01D90105)));
        }

        // ---- Confirm: the /pin command's success line ----

        private static PinResult Ok(int slot) => new PinResult(true, slot, null, null);

        [TestMethod]
        public void Confirm_SetHere_WithLabel()
        {
            Assert.AreEqual("Pin 1 (Hub) set: here.", PinText.Confirm(PinOp.SetHere, Ok(1), Pin(0x80800001, 0, 0), Viewer()));
        }

        [TestMethod]
        public void Confirm_SetTargetAndSetMap_SayWhereItIs()
        {
            Assert.AreEqual("Pin 2 (Ruins) set: 1.4 km NE.", PinText.Confirm(PinOp.SetMap, Ok(2), Pin(0x80800001, 1000, 1000, "Ruins"), Viewer()));
            Assert.AreEqual("Pin 4 (Ruins) set: 312 m E.", PinText.Confirm(PinOp.SetTarget, Ok(4), Pin(0x80800001, 312, 0, "Ruins"), Viewer()));
        }

        [TestMethod]
        public void Confirm_SetWithoutALabel_OmitsTheParentheses()
        {
            Assert.AreEqual("Pin 3 set: here.", PinText.Confirm(PinOp.SetHere, Ok(3), Pin(0x80800001, 0, 0, ""), Viewer()));
            Assert.AreEqual("Pin 3 set: 1.4 km NE.", PinText.Confirm(PinOp.SetMap, Ok(3), Pin(0x80800001, 1000, 1000, ""), Viewer()));
        }

        [TestMethod]
        public void Confirm_ClearHideShowRename()
        {
            Assert.AreEqual("Pin 2 cleared.", PinText.Confirm(PinOp.Clear, Ok(2), null, Viewer()));
            Assert.AreEqual("Pin 2 hidden.", PinText.Confirm(PinOp.Hide, Ok(2), Pin(0x80800001, 0, 0), Viewer()));
            Assert.AreEqual("Pin 2 shown.", PinText.Confirm(PinOp.Unhide, Ok(2), Pin(0x80800001, 0, 0), Viewer()));
            Assert.AreEqual("Pin 5 renamed to 'Camp'.", PinText.Confirm(PinOp.Rename, Ok(5), Pin(0x80800001, 0, 0, "Camp"), Viewer()));
        }

        [TestMethod]
        public void Confirm_ClearAll_PluralisesTheCount()
        {
            Assert.AreEqual("Cleared 3 pins.", PinText.Confirm(PinOp.ClearAllPlayer, new PinResult(true, 0, null, null) { Count = 3 }, null, Viewer()));
            Assert.AreEqual("Cleared 1 pin.", PinText.Confirm(PinOp.ClearAllPlayer, new PinResult(true, 0, null, null) { Count = 1 }, null, Viewer()));
        }

        [TestMethod]
        public void Confirm_AFailedResult_HasNoLine()
        {
            Assert.IsNull(PinText.Confirm(PinOp.Clear, new PinResult(false, 0, "That pin slot is empty.", null), null, Viewer()));
        }
    }
}
