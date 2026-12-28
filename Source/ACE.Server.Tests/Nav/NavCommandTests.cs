using System;
using System.Linq;

using ACE.Server.Command.Handlers;
using ACE.Server.Pins;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Nav
{
    [TestClass]
    public class NavCommandTests
    {
        [TestMethod]
        public void Navto_parses_quest_off_and_slots()
        {
            Assert.IsTrue(NavCommands.TryParse(new[] { "quest" }, out var q, out _));
            Assert.AreEqual(new NavToRequest(false, 0), q);

            Assert.IsTrue(NavCommands.TryParse(new[] { "QUEST" }, out q, out _));
            Assert.AreEqual(new NavToRequest(false, 0), q);

            for (var slot = 1; slot <= 5; slot++)
            {
                Assert.IsTrue(NavCommands.TryParse(new[] { slot.ToString() }, out var s, out _));
                Assert.AreEqual(new NavToRequest(false, (byte)slot), s);
            }

            Assert.IsTrue(NavCommands.TryParse(new[] { "off" }, out var off, out _));
            Assert.IsTrue(off.Stop);
            Assert.IsTrue(NavCommands.TryParse(new[] { "stop" }, out off, out _));
            Assert.IsTrue(off.Stop);
        }

        [TestMethod]
        public void Navto_off_says_there_is_nothing_to_stop_and_a_slot_asks_for_a_route()
        {
            // the real Apply the handler uses
            var asked = new System.Collections.Generic.List<byte>();
            var nothing = 0;

            Assert.IsTrue(NavCommands.TryParse(new[] { "2" }, out var start, out _));
            NavCommands.Apply(start, asked.Add, () => nothing++);
            CollectionAssert.AreEqual(new byte[] { 2 }, asked);
            Assert.AreEqual(0, nothing);

            Assert.IsTrue(NavCommands.TryParse(new[] { "off" }, out var off, out _));
            NavCommands.Apply(off, asked.Add, () => nothing++);
            Assert.AreEqual(1, asked.Count, "off asks for nothing");
            Assert.AreEqual(1, nothing);
            StringAssert.StartsWith(NavRequests.NothingToStopText, "There is nothing to stop");

            var player = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Nav.cs");
            StringAssert.Contains(player, "public void NavNothingToStop() => SendMessage(NavRequests.NothingToStopText, ChatMessageType.Broadcast);");
            StringAssert.Contains(PooledLootSourceText.Read("Source/ACE.Server/Command/Handlers/NavCommands.cs"), "Apply(request, player.NavAskChat, player.NavNothingToStop)");
        }

        [TestMethod]
        public void Navto_is_rate_gated_like_the_web_request()
        {
            var gate = new PinRequestGate();
            const long t0 = 1_000_000_000;
            var passed = 0;
            string refusal = null;

            for (var i = 0; i < 20; i++)
            {
                if (NavCommands.TryAccept(new[] { "2" }, gate, t0, out _, out var error))
                    passed++;
                else
                    refusal = error;
            }

            Assert.AreEqual(PinRequestGate.Limit, passed, "20 /navto in one instant pass the web limit");
            Assert.AreEqual(NavCommands.TooFastText, refusal);

            // a line that does not parse never spends the gate and gets the usage text
            Assert.IsFalse(NavCommands.TryAccept(new[] { "9" }, new PinRequestGate(), t0, out _, out var usage));
            Assert.AreEqual(NavCommands.Usage, usage);

            // two seconds on, the gate has rolled
            Assert.IsTrue(NavCommands.TryAccept(new[] { "quest" }, gate, t0 + TimeSpan.FromSeconds(2).Ticks, out _, out _));
        }

        [TestMethod]
        public void Bad_arg_usage_text()
        {
            foreach (var bad in new[] { new string[0], new[] { "0" }, new[] { "6" }, new[] { "12" }, new[] { "-1" }, new[] { "pin" }, new[] { "" }, new[] { "1", "2" } })
            {
                Assert.IsFalse(NavCommands.TryParse(bad, out _, out var error), string.Join(" ", bad));
                Assert.AreEqual(NavCommands.Usage, error);
            }

            Assert.IsFalse(NavCommands.TryParse(null, out _, out _));
            StringAssert.StartsWith(NavCommands.Usage, "Usage: /navto <1-5 | quest | off>");
        }

        [TestMethod]
        public void Navto_has_a_classification_row_beside_its_neighbours()
        {
            var tsv = PooledLootSourceText.Read("Source/ACE.Server/command-classification.tsv");

            StringAssert.Contains(tsv, "\nnavto\tACE.Server.Command.Handlers.NavCommands.HandleNavTo\tin_game_character\trequires_world\tcaptured\t-\t\n");
        }
    }
}
