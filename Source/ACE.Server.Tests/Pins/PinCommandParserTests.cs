using ACE.Server.Pins;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Pins
{
    [TestClass]
    public class PinCommandParserTests
    {
        private static PinCommand Ok(params string[] args)
        {
            Assert.IsTrue(PinCommandParser.TryParse(args, out var cmd, out var error), error);
            return cmd;
        }

        private static string Bad(params string[] args)
        {
            Assert.IsFalse(PinCommandParser.TryParse(args, out _, out var error));
            Assert.IsFalse(string.IsNullOrEmpty(error));
            return error;
        }

        [TestMethod]
        public void Parse_EveryForm()
        {
            Assert.IsTrue(Ok("list").IsList);

            var here = Ok("here", "Camp").Request;
            Assert.AreEqual(PinOp.SetHere, here.Op);
            Assert.AreEqual("Camp", here.Label);
            Assert.AreEqual("", Ok("here").Request.Label);

            var target = Ok("target", "Boss").Request;
            Assert.AreEqual(PinOp.SetTarget, target.Op);
            Assert.AreEqual("Boss", target.Label);

            var map = Ok("42.1N", "33.6E", "Hub").Request;
            Assert.AreEqual(PinOp.SetMap, map.Op);
            Assert.AreEqual(42.1f, map.NorthSouth, 0.001f);
            Assert.AreEqual(33.6f, map.EastWest, 0.001f);
            Assert.AreEqual("Hub", map.Label);

            var sw = Ok("10S", "20.5W").Request;
            Assert.AreEqual(-10f, sw.NorthSouth, 0.001f);
            Assert.AreEqual(-20.5f, sw.EastWest, 0.001f);

            var swapped = Ok("33.6e", "42.1n").Request;
            Assert.AreEqual(42.1f, swapped.NorthSouth, 0.001f);
            Assert.AreEqual(33.6f, swapped.EastWest, 0.001f);

            var clear = Ok("clear", "3").Request;
            Assert.AreEqual(PinOp.Clear, clear.Op);
            Assert.AreEqual(3, clear.Slot);
            Assert.AreEqual(PinOp.ClearAllPlayer, Ok("clear", "all").Request.Op);

            Assert.AreEqual(PinOp.Hide, Ok("hide", "2").Request.Op);
            Assert.AreEqual(PinOp.Unhide, Ok("show", "2").Request.Op);
            Assert.AreEqual(2, Ok("show", "2").Request.Slot);

            var rename = Ok("rename", "4", "New", "name").Request;
            Assert.AreEqual(PinOp.Rename, rename.Op);
            Assert.AreEqual(4, rename.Slot);
            Assert.AreEqual("New name", rename.Label);
        }

        [TestMethod]
        public void Parse_LabelWithSpaces_IsJoined()
        {
            Assert.AreEqual("Old Mill Road", Ok("here", "Old", "Mill", "Road").Request.Label);
            Assert.AreEqual("Big Hub", Ok("1.0N", "2.0E", "Big", "Hub").Request.Label);
        }

        [TestMethod]
        public void Parse_OffMapCoords_IsRefused()
        {
            Bad("150N", "10E");
            Bad("10N", "120E");
            Bad("110N", "0E");
            Assert.AreEqual(PinCommandParser.OffMapMessage, Bad("110N,", "0E"));
            Bad("101.95N", "10E");
            Bad("NaNN", "10E");
        }

        [TestMethod]
        public void Parse_BadSlot_IsRefused()
        {
            Bad("clear", "0");
            Bad("clear", "6");
            Bad("hide", "x");
            Bad("show");
            Bad("rename", "9", "Label");
            Bad("rename", "2");
        }

        [TestMethod]
        public void Parse_CommaBetweenCoordinates()
        {
            Assert.AreEqual("Hub", Ok("42.1N,", "33.6E", "Hub").Request.Label);
            Assert.AreEqual(33.6f, Ok("42.1N,", "33.6E", "Hub").Request.EastWest, 0.001f);
            Assert.AreEqual("Hub", Ok("42.1N,33.6E", "Hub").Request.Label);
            Assert.AreEqual(42.1f, Ok("42.1N,33.6E", "Hub").Request.NorthSouth, 0.001f);
            Assert.AreEqual("", Ok("42.1N,", "33.6E").Request.Label);
            Assert.AreEqual("a, b", Ok("here", "a,", "b").Request.Label);
            Assert.AreEqual("a, b", Ok("1N", "2E", "a,", "b").Request.Label);
        }

        [TestMethod]
        public void Parse_SignedOrGarbageCoordinates_AreRefused()
        {
            Bad("-5N", "3E");
            Bad("+5N", "3E");
            Bad("N", "E");
            Bad("", "");
            Bad("1N", "");
        }

        [TestMethod]
        public void Parse_UnknownOrEmpty_IsRefused()
        {
            Bad();
            Bad("bogus");
            Bad("42.1N");
            Bad("42.1N", "10N");
        }
    }
}
