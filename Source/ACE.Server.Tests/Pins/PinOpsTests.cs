using System.Collections.Generic;

using ACE.Server.Pins;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Pins
{
    /// <summary>PinOps.ApplyQuestPin: a quest pin reaches the session as a PinUpdate, and the player is told about an eviction.</summary>
    [TestClass]
    public class PinOpsTests
    {
        private const uint Now = 1795000000;

        private static PinRecord Player(string label, long created) =>
            new PinRecord(PinSource.Player, "", 0xA9B40001, 1f, 2f, 3f, 0, label, "", created, false, 10f);

        private static PinRecord QuestPin(string label, uint cell = 0xA9B40022, ushort realm = 1) =>
            new PinRecord(PinSource.Quest, "Ruins", cell, 5f, 6f, 7f, realm, label, "", 900, false, 0f);

        private sealed class Rig
        {
            public readonly PinBook Book = new PinBook(_ => null, (_, _) => { });
            public readonly List<byte[]> Sent = new();
            public readonly List<string> Chat = new();
            public readonly PinFeed Feed;

            public Rig()
            {
                Feed = new PinFeed(Sent.Add, () => true, () => Now);
                Feed.Subscribe();
                Feed.Flush(() => Book.ToWire(1));
                Sent.Clear();
            }

            public void Flush() => Feed.Flush(() => Book.ToWire(1));
        }

        private static Rig FullOfPlayerPins()
        {
            var rig = new Rig();
            foreach (var (label, created) in new[] { ("a", 100L), ("b", 101L), ("c", 102L), ("d", 103L), ("e", 104L) })
                rig.Book.TrySetPlayer(Player(label, created));
            return rig;
        }

        [TestMethod]
        public void ApplyQuestPin_WhenFull_ReplacesTheOldestPlayerPin_AndTheSessionGetsASnapshot()
        {
            var rig = FullOfPlayerPins();

            var result = PinOps.ApplyQuestPin(rig.Book, rig.Feed, rig.Chat.Add, QuestPin("Ruins"), NoDungeon);
            rig.Flush();

            Assert.IsTrue(result.Ok);
            Assert.AreEqual(1, result.Slot, "the oldest player pin (a) sat in slot 1");
            Assert.AreEqual(1, rig.Sent.Count, "one PinUpdate");

            var bytes = rig.Sent[0];
            Assert.AreEqual((byte)PinUpdateKind.Snapshot, bytes[4]);
            Assert.AreEqual((ushort)5, System.BitConverter.ToUInt16(bytes, 6));

            // First entry (slot 1): u16 length at 12, then slot, flags, u32 cell, 3 floats, u16 realm.
            Assert.AreEqual((byte)1, bytes[14], "slot");
            Assert.AreEqual((byte)PinFlags.Quest, bytes[15], "flags");
            Assert.AreEqual(0xA9B40022u, System.BitConverter.ToUInt32(bytes, 16), "cell");
            Assert.AreEqual((ushort)1, System.BitConverter.ToUInt16(bytes, 32), "realm");

            CollectionAssert.AreEqual(new[] { "Pin 'a' was replaced by quest pin 'Ruins'." }, rig.Chat);
        }

        [TestMethod]
        public void ApplyQuestPin_ReplacementLine_NamesTheStoredTruncatedLabel()
        {
            var rig = FullOfPlayerPins();
            var longLabel = new string('q', 40);

            PinOps.ApplyQuestPin(rig.Book, rig.Feed, rig.Chat.Add, QuestPin(longLabel), NoDungeon);

            Assert.AreEqual("Pin 'a' was replaced by quest pin '" + new string('q', 32) + "'.", rig.Chat[0]);
        }

        [TestMethod]
        public void ApplyQuestPin_WithAFreeSlot_SendsASnapshotAndNoChat()
        {
            var rig = new Rig();

            PinOps.ApplyQuestPin(rig.Book, rig.Feed, rig.Chat.Add, QuestPin("Ruins"), NoDungeon);
            rig.Flush();

            Assert.AreEqual(1, rig.Sent.Count);
            Assert.AreEqual(0, rig.Chat.Count);
        }

        private static bool DungeonAt0102(uint lb) => lb == 0x0102;
        private static bool NoDungeon(uint lb) => false;

        [TestMethod]
        public void ApplyPlayerPin_DungeonCell_RefusedWithMessage()
        {
            var rig = new Rig();
            var inDungeon = Player("d", 100) with { CellId = 0x01020105 };

            var result = PinOps.ApplyPlayerPin(rig.Book, 0, inDungeon, DungeonAt0102);

            Assert.IsFalse(result.Ok);
            Assert.AreEqual("Pins can't be placed inside a dungeon.", result.Message);
            Assert.IsNull(rig.Book[1], "the book is unchanged");
        }

        [TestMethod]
        public void ApplyPlayerPin_PinCellInDungeon_RefusedEvenWhenThePlayerIsOutdoors()
        {
            // SetTarget on an NPC standing in a dungeon: the rule reads the PIN's cell (the NPC's), never the player's.
            var rig = new Rig();
            var npcInDungeon = Player("npc", 100) with { CellId = 0x01020105 };

            var result = PinOps.ApplyPlayerPin(rig.Book, 3, npcInDungeon, DungeonAt0102);

            Assert.IsFalse(result.Ok);
            Assert.AreEqual(PinPlaceRule.DungeonMessage, result.Message);
            Assert.IsNull(rig.Book[3]);
        }

        [TestMethod]
        public void ApplyPlayerPin_TargetSlot_Replaces()
        {
            var rig = new Rig();
            rig.Book.TrySetPlayer(Player("a", 100));
            rig.Book.TrySetPlayer(Player("b", 101));

            var result = PinOps.ApplyPlayerPin(rig.Book, 2, Player("new", 200), NoDungeon);

            Assert.IsTrue(result.Ok);
            Assert.AreEqual(2, result.Slot);
            Assert.AreEqual("b", result.Replaced.Label);
            Assert.AreEqual("new", rig.Book[2].Label);
            Assert.AreEqual("a", rig.Book[1].Label);
        }

        [TestMethod]
        public void ApplyPlayerPin_SlotZero_LowestFree()
        {
            var rig = new Rig();
            rig.Book.TrySetPlayer(Player("a", 100));

            var result = PinOps.ApplyPlayerPin(rig.Book, 0, Player("b", 101), NoDungeon);

            Assert.IsTrue(result.Ok);
            Assert.AreEqual(2, result.Slot);
        }

        [TestMethod]
        public void QuestPin_DungeonCell_Refused_NoChat()
        {
            var rig = new Rig();

            var result = PinOps.ApplyQuestPin(rig.Book, rig.Feed, rig.Chat.Add, QuestPin("Ruins", 0x01020022), DungeonAt0102);
            rig.Flush();

            Assert.IsFalse(result.Ok);
            Assert.AreEqual(0, rig.Chat.Count, "no chat");
            Assert.AreEqual(0, rig.Sent.Count, "the feed was not marked dirty");
            Assert.IsNull(rig.Book[1]);
        }

        [TestMethod]
        public void PlayerSetPlayerPin_DelegatesToPinOps_WithTheDatRule()
        {
            var file = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Pins.cs");
            var body = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.MethodBody(file, "private PinResult SetPlayerPin(");

            StringAssert.Contains(body, "PinOps.ApplyPlayerPin(");
            StringAssert.Contains(body, "PinPlaceRule.IsDungeonFromDat");
            StringAssert.Contains(ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.MethodBody(file, "public PinResult SetQuestPin("), "PinPlaceRule.IsDungeonFromDat");
        }

        [TestMethod]
        public void PlayerSetQuestPin_DelegatesToPinOps()
        {
            var body = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.MethodBody(
                ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Pins.cs"),
                "public PinResult SetQuestPin(");

            StringAssert.Contains(body, "PinOps.ApplyQuestPin(");
        }
    }
}
