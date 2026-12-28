using System.Collections.Generic;
using System.Linq;

using ACE.Server.Pins;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Pins
{
    [TestClass]
    public class PinBookTests
    {
        private sealed class Store
        {
            public readonly Dictionary<int, string> Data = new();
            public readonly List<(int Slot, string Value)> Saves = new();

            public PinBook Open() => new PinBook(i => Data.TryGetValue(i, out var v) ? v : null, (i, v) =>
            {
                Saves.Add((i, v));
                if (v == null) Data.Remove(i); else Data[i] = v;
            });
        }

        private static PinRecord Player(string label = "p", long created = 100, float radius = 10f, float x = 10f, uint cell = 0xA9B40001, ushort realm = 1) =>
            new PinRecord(PinSource.Player, "", cell, x, 20f, 30f, realm, label, "Holtburg", created, false, radius);

        private static PinRecord Quest(string key, long created = 100, string label = "q") =>
            new PinRecord(PinSource.Quest, key, 0xA9B40001, 1f, 2f, 3f, 1, label, "Somewhere", created, false, 0f);

        [TestMethod]
        public void TrySetPlayerAt_EmptySlot_PutsItThere()
        {
            var book = new Store().Open();
            book.TrySetPlayer(Player("a"));
            book.TrySetPlayer(Player("b"));
            var r = book.TrySetPlayerAt(4, Player("t"));
            Assert.IsTrue(r.Ok);
            Assert.AreEqual(4, r.Slot);
            Assert.AreEqual("t", book[4].Label);
            Assert.IsNull(book[3]);
        }

        [TestMethod]
        public void TrySetPlayerAt_PlayerPinSlot_ReplacesInPlace_UnhidesAndRearms()
        {
            var book = new Store().Open();
            book.TrySetPlayer(Player("a"));
            book.TrySetPlayer(Player("old", radius: 10f, x: 10f));
            Assert.IsTrue(book.SetHidden(2, true).Ok);
            book.ClearArrived(_ => 50f); // arm both: the owner is far away

            var r = book.TrySetPlayerAt(2, Player("new", radius: 10f, x: 99f) with { Hidden = true });
            Assert.IsTrue(r.Ok);
            Assert.AreEqual(2, r.Slot);
            Assert.AreEqual("old", r.Replaced.Label);
            Assert.AreEqual("new", book[2].Label);
            Assert.IsFalse(book[2].Hidden);

            // the move disarmed it: standing within the radius straight away must not clear it
            Assert.AreEqual(0, book.ClearArrived(rec => rec.X == 99f ? 5f : (float?)null).Count);
            Assert.IsNotNull(book[2]);
        }

        [TestMethod]
        public void TrySetPlayerAt_QuestSlot_Refused()
        {
            var store = new Store();
            var book = store.Open();
            book.TrySetPlayer(Player("a"));
            book.TrySetPlayer(Player("b"));
            book.SetQuest(Quest("k1"));
            var saves = store.Saves.Count;

            var r = book.TrySetPlayerAt(3, Player("t"));
            Assert.IsFalse(r.Ok);
            Assert.AreEqual("Pin 3 is a quest pin.", r.Message);
            Assert.AreEqual("q", book[3].Label);
            Assert.AreEqual(PinSource.Quest, book[3].Source);
            Assert.AreEqual(saves, store.Saves.Count);
        }

        [TestMethod]
        public void TrySetPlayerAt_SlotZero_IsLowestFree()
        {
            var book = new Store().Open();
            book.TrySetPlayer(Player("a"));
            var r = book.TrySetPlayerAt(0, Player("t"));
            Assert.IsTrue(r.Ok);
            Assert.AreEqual(2, r.Slot);
        }

        [TestMethod]
        [DataRow(6)]
        [DataRow(255)]
        [DataRow(-1)]
        public void TrySetPlayerAt_SlotOutOfRange_Refused(int slot)
        {
            var store = new Store();
            var book = store.Open();
            var r = book.TrySetPlayerAt(slot, Player("t"));
            Assert.IsFalse(r.Ok);
            Assert.AreEqual(PinBook.BadSlotMessage, r.Message);
            Assert.AreEqual(0, store.Saves.Count);
        }

        [TestMethod]
        public void PlayerPins_FillLowestFreeSlot()
        {
            var book = new Store().Open();
            Assert.AreEqual(1, book.TrySetPlayer(Player("a")).Slot);
            Assert.AreEqual(2, book.TrySetPlayer(Player("b")).Slot);
            Assert.AreEqual(3, book.TrySetPlayer(Player("c")).Slot);
            Assert.IsTrue(book.Clear(2).Ok);
            Assert.AreEqual(2, book.TrySetPlayer(Player("d")).Slot);
            Assert.AreEqual("d", book[2].Label);
        }

        [TestMethod]
        public void PlayerPin_WhenFull_IsRefused()
        {
            var store = new Store();
            var book = store.Open();
            for (var i = 0; i < 5; i++) Assert.IsTrue(book.TrySetPlayer(Player()).Ok);
            var saves = store.Saves.Count;

            var r = book.TrySetPlayer(Player("x"));

            Assert.IsFalse(r.Ok);
            Assert.AreEqual("All 5 pins are in use - clear one first.", r.Message);
            Assert.AreEqual(saves, store.Saves.Count);
        }

        [TestMethod]
        public void QuestPin_WhenFull_ReplacesOldestPlayerPin()
        {
            var book = new Store().Open();
            book.SetQuest(Quest("qa", created: 1));
            book.TrySetPlayer(Player("p2", created: 50));
            book.TrySetPlayer(Player("p3", created: 20));
            book.TrySetPlayer(Player("p4", created: 30));
            book.TrySetPlayer(Player("p5", created: 40));

            var r = book.SetQuest(Quest("qb", created: 500));

            Assert.IsTrue(r.Ok);
            Assert.AreEqual(3, r.Slot);
            Assert.AreEqual("p3", r.Replaced.Label);
            Assert.AreEqual("qb", book[3].SourceKey);
        }

        [TestMethod]
        public void QuestPin_AllQuest_ReplacesOldestQuestPin()
        {
            var book = new Store().Open();
            book.SetQuest(Quest("q1", created: 50));
            book.SetQuest(Quest("q2", created: 10));
            book.SetQuest(Quest("q3", created: 10));
            book.SetQuest(Quest("q4", created: 60));
            book.SetQuest(Quest("q5", created: 70));

            var r = book.SetQuest(Quest("q6", created: 500));

            Assert.AreEqual(2, r.Slot, "oldest tie goes to the lower slot");
            Assert.AreEqual("q2", r.Replaced.SourceKey);
            Assert.AreEqual("q6", book[2].SourceKey);
        }

        [TestMethod]
        public void QuestPin_SameKey_UpdatesInPlace_KeepsHiddenAndCreated()
        {
            var book = new Store().Open();
            book.SetQuest(Quest("qa", created: 11));
            book.SetQuest(Quest("qb", created: 12));
            book.SetHidden(2, true);

            var r = book.SetQuest(Quest("qb", created: 999, label: "moved") with { X = 77f });

            Assert.AreEqual(2, r.Slot);
            Assert.IsNull(r.Replaced);
            Assert.AreEqual(12, book[2].CreatedUnix);
            Assert.IsTrue(book[2].Hidden);
            Assert.AreEqual("moved", book[2].Label);
            Assert.AreEqual(77f, book[2].X);
            Assert.IsNull(book[3]);
        }

        [TestMethod]
        public void Player_CannotClearOrRenameQuestPin()
        {
            var book = new Store().Open();
            book.SetQuest(Quest("qa"));

            var c = book.Clear(1);
            var n = book.Rename(1, "mine");

            Assert.IsFalse(c.Ok);
            Assert.AreEqual("That pin belongs to a quest - you can hide it.", c.Message);
            Assert.IsFalse(n.Ok);
            Assert.AreEqual("That pin belongs to a quest - you can hide it.", n.Message);
            Assert.AreEqual("q", book[1].Label);
            Assert.IsTrue(book.SetHidden(1, true).Ok);
        }

        [TestMethod]
        public void ClearBySource_ClearsOnlyThatKey()
        {
            var book = new Store().Open();
            book.SetQuest(Quest("qa"));
            book.SetQuest(Quest("qb"));
            book.TrySetPlayer(Player());

            Assert.AreEqual(1, book.ClearBySource("qa"));

            Assert.IsNull(book[1]);
            Assert.AreEqual("qb", book[2].SourceKey);
            Assert.IsNotNull(book[3]);
            Assert.AreEqual(0, book.ClearBySource("qa"));
        }

        [TestMethod]
        public void ClearAllPlayer_LeavesQuestPins()
        {
            var book = new Store().Open();
            book.TrySetPlayer(Player());
            book.SetQuest(Quest("qa"));
            book.TrySetPlayer(Player());

            Assert.AreEqual(2, book.ClearAllPlayer());

            Assert.IsNull(book[1]);
            Assert.IsNotNull(book[2]);
            Assert.IsNull(book[3]);
        }

        [TestMethod]
        public void ClearArrived_PlayerPinWithin10m_Clears_QuestPinStays()
        {
            var book = new Store().Open();
            book.TrySetPlayer(Player("near", x: 1f));     // slot 1, within
            book.TrySetPlayer(Player("far", x: 2f));      // slot 2, too far
            book.SetQuest(Quest("qa") with { AutoClearRadius = 10f }); // slot 3, quest with a radius
            book.TrySetPlayer(Player("noclear", radius: 0f, x: 1f)); // slot 4, radius 0
            book.TrySetPlayer(Player("incomparable", x: 3f)); // slot 5, null distance

            book.ClearArrived(_ => null); // arm every pin: the owner has been away

            var cleared = book.ClearArrived(r => r.Source == PinSource.Quest ? 0f : r.X == 1f ? 5f : r.X == 2f ? 10.5f : (float?)null);

            CollectionAssert.AreEqual(new[] { 1 }, cleared.ToArray());
            Assert.IsNull(book[1]);
            Assert.IsNotNull(book[2]);
            Assert.IsNotNull(book[3]);
            Assert.IsNotNull(book[4]);
            Assert.IsNotNull(book[5]);
        }

        [TestMethod]
        public void Record_RoundTrips_WithPipeInLabel()
        {
            var r = new PinRecord(PinSource.Quest, "k|ey%x", 0xA9B40101, 1.5f, -2.25f, 3.125f, 7, "a|b%7Cc", "Pl|ace", 1795000000, true, 12.5f);

            var s = r.Encode();

            Assert.IsTrue(s.StartsWith("p1|"));
            Assert.AreEqual(12, s.Count(c => c == '|'));
            Assert.IsTrue(PinRecord.TryDecode(s, out var back));
            Assert.AreEqual(r, back);
        }

        [TestMethod]
        public void Load_BadRecord_LeavesSlotEmpty()
        {
            var good = Player("ok").Encode();
            var store = new Store();
            store.Data[1] = "garbage";
            store.Data[2] = good;
            store.Data[3] = "p1|9|k|1|1|1|1|1|l|p|1|0|0";
            store.Data[4] = "";

            var book = store.Open();

            Assert.IsNull(book[1]);
            Assert.AreEqual("ok", book[2].Label);
            Assert.IsNull(book[3]);
            Assert.IsNull(book[4]);
            Assert.IsNull(book[5]);
            Assert.AreEqual(0, store.Saves.Count, "loading never saves");
        }

        [TestMethod]
        public void Save_CalledOnlyForChangedSlots()
        {
            var store = new Store();
            var book = store.Open();
            book.TrySetPlayer(Player("a"));
            book.SetQuest(Quest("qa"));
            store.Saves.Clear();

            book.SetQuest(Quest("qa"));              // identical, no change
            book.SetHidden(2, false);                // already visible
            book.ClearArrived(_ => null);
            book.ClearBySource("nope");
            Assert.AreEqual(0, store.Saves.Count);

            book.SetHidden(2, true);
            book.Clear(1);
            CollectionAssert.AreEqual(new[] { 2, 1 }, store.Saves.Select(s => s.Slot).ToArray());
            Assert.IsNotNull(store.Saves[0].Value);
            Assert.IsNull(store.Saves[1].Value);
        }

        [TestMethod]
        public void ClearArrived_PinAtYourFeet_ClearsOnlyAfterYouLeaveAndReturn()
        {
            var book = new Store().Open();
            book.TrySetPlayer(Player(radius: 10f));

            Assert.AreEqual(0, book.ClearArrived(_ => 0f).Count, "set at your feet: not armed, kept");
            Assert.IsNotNull(book[1]);
            Assert.AreEqual(0, book.ClearArrived(_ => 50f).Count, "you walked away: armed, kept");
            Assert.IsNotNull(book[1]);
            CollectionAssert.AreEqual(new[] { 1 }, book.ClearArrived(_ => 5f).ToArray(), "you came back: cleared");
            Assert.IsNull(book[1]);
        }

        [TestMethod]
        public void ClearArrived_ArmsOnlyPastRadiusPlusFiveMetres_OrWhenNotComparable()
        {
            var book = new Store().Open();
            book.TrySetPlayer(Player(radius: 10f));

            Assert.AreEqual(0, book.ClearArrived(_ => 15f).Count, "15 m is not past radius + 5, so it does not arm");
            Assert.AreEqual(0, book.ClearArrived(_ => 5f).Count, "still unarmed");

            Assert.AreEqual(0, book.ClearArrived(_ => null).Count, "not comparable arms it");
            CollectionAssert.AreEqual(new[] { 1 }, book.ClearArrived(_ => 5f).ToArray());
        }

        [TestMethod]
        public void ClearArrived_ArmingIsRuntimeOnly_AFreshBookAndAReplacedPinStartUnarmed()
        {
            var store = new Store();
            var book = store.Open();
            book.TrySetPlayer(Player(radius: 10f));
            book.ClearArrived(_ => 50f);

            book.Clear(1);
            book.TrySetPlayer(Player(radius: 10f)); // emptied then filled: a new pin, unarmed
            Assert.AreEqual(0, book.ClearArrived(_ => 5f).Count);

            book.ClearArrived(_ => 50f);
            var reloaded = store.Open(); // a relog: nothing persisted
            Assert.AreEqual(0, reloaded.ClearArrived(_ => 5f).Count);
        }

        [TestMethod]
        public void ClearArrived_HidingOrRenamingAnArmedPin_DoesNotDisarmIt()
        {
            var book = new Store().Open();
            book.TrySetPlayer(Player(radius: 10f));
            book.ClearArrived(_ => 50f); // armed

            book.SetHidden(1, true);
            book.Rename(1, "renamed");

            CollectionAssert.AreEqual(new[] { 1 }, book.ClearArrived(_ => 5f).ToArray());
        }

        [TestMethod]
        public void ClearArrived_ARadiusChange_DisarmsThePin()
        {
            var store = new Store();
            var book = store.Open();
            book.TrySetPlayer(Player(radius: 10f));
            book.ClearArrived(_ => 50f);

            // The only way a pin's radius changes is a reload of a different record; Put sees it as a position/radius change.
            var field = typeof(PinBook).GetMethod("Put", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            field.Invoke(book, new object[] { 1, book[1] with { AutoClearRadius = 20f } });

            Assert.AreEqual(0, book.ClearArrived(_ => 5f).Count);
        }

        [TestMethod]
        public void ClearBySource_IgnoresCase()
        {
            var book = new Store().Open();
            book.SetQuest(Quest("MiteMaze"));

            Assert.AreEqual(1, book.ClearBySource("mitemaze"));
            Assert.IsNull(book[1]);
        }

        [TestMethod]
        public void SetQuest_SameKeyDifferentCase_UpdatesInPlace()
        {
            var book = new Store().Open();
            book.SetQuest(Quest("MiteMaze", label: "old"));

            var r = book.SetQuest(Quest("MITEMAZE", label: "new"));

            Assert.AreEqual(1, r.Slot);
            Assert.IsNull(book[2], "no second slot");
            Assert.AreEqual("new", book[1].Label);
        }

        [TestMethod]
        public void ClearArrived_DistanceExactlyAtRadius_Clears()
        {
            var book = new Store().Open();
            book.TrySetPlayer(Player(radius: 10f));
            book.ClearArrived(_ => 50f);

            CollectionAssert.AreEqual(new[] { 1 }, book.ClearArrived(_ => 10f).ToArray());
            Assert.IsNull(book[1]);
        }

        [TestMethod]
        public void SetQuest_WhenFull_SavesExactlyTheEvictedSlot()
        {
            var store = new Store();
            var book = store.Open();
            for (var i = 0; i < 5; i++) book.TrySetPlayer(Player("p" + i, created: 100 + i));
            store.Saves.Clear();

            var q = Quest("qz", created: 900);
            var r = book.SetQuest(q);

            Assert.AreEqual(1, r.Slot);
            Assert.AreEqual(1, store.Saves.Count);
            Assert.AreEqual(1, store.Saves[0].Slot);
            Assert.AreEqual(q.Encode(), store.Saves[0].Value);
        }

        [TestMethod]
        public void LabelAndPlace_AreTruncatedToWireLimits()
        {
            var book = new Store().Open();
            book.TrySetPlayer(Player(new string('a', 40)) with { Place = new string('b', 60) });
            book.Rename(1, new string('c', 50));

            Assert.AreEqual(32, book[1].Label.Length);
            Assert.AreEqual(48, book[1].Place.Length);
        }

        [TestMethod]
        public void LabelAndPlace_MultibyteTruncatesOnCharacterBoundary()
        {
            var book = new Store().Open();
            book.TrySetPlayer(Player(new string('\u00e9', 20)));
            book.SetQuest(Quest("qa") with { Place = new string('\u00e9', 30) });

            Assert.AreEqual(16, book[1].Label.Length);
            Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(book[1].Label) <= 32);
            Assert.AreEqual(24, book[2].Place.Length);
            Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(book[2].Place) <= 48);
            Assert.IsFalse(book[1].Label.Contains('\uFFFD') || book[2].Place.Contains('\uFFFD'));
        }

        [TestMethod]
        public void Load_OversizedRecord_IsClamped()
        {
            var store = new Store();
            store.Data[1] = Player(new string('a', 100)).Encode().Replace("|Holtburg|", "|" + new string('b', 100) + "|");

            var book = store.Open();

            Assert.AreEqual(32, book[1].Label.Length);
            Assert.AreEqual(48, book[1].Place.Length);
            Assert.AreEqual(32, book.ToWire(1)[0].Label.Length);
        }

        [TestMethod]
        public void Decode_NonFiniteNumbers_AreRejected()
        {
            var good = Player().Encode();
            Assert.IsTrue(PinRecord.TryDecode(good, out _));
            foreach (var bad in new[] { "NaN", "Infinity", "-Infinity" })
            {
                var f = good.Split('|');
                f[4] = bad;
                Assert.IsFalse(PinRecord.TryDecode(string.Join("|", f), out _), bad);
                f = good.Split('|');
                f[12] = bad;
                Assert.IsFalse(PinRecord.TryDecode(string.Join("|", f), out _), bad);
            }
        }

        [TestMethod]
        public void ToWire_FlagsOtherRealmAndIndoor()
        {
            var book = new Store().Open();
            book.TrySetPlayer(Player("out", cell: 0xA9B40001, realm: 1));
            book.TrySetPlayer(Player("in", cell: 0xA9B40105, realm: 1));
            book.TrySetPlayer(Player("far", cell: 0xA9B400FF, realm: 2));
            book.SetQuest(Quest("qa"));
            book.SetHidden(4, true);
            book.Clear(2);

            var wire = book.ToWire(1);

            CollectionAssert.AreEqual(new byte[] { 1, 3, 4 }, wire.Select(w => w.Slot).ToArray());
            Assert.AreEqual((PinFlags)0, wire[0].Flags);
            Assert.AreEqual(PinFlags.OtherRealm, wire[1].Flags);
            Assert.AreEqual(PinFlags.Quest | PinFlags.Hidden, wire[2].Flags);

            var indoor = new Store().Open();
            indoor.TrySetPlayer(Player(cell: 0xA9B40100));
            Assert.AreEqual(PinFlags.Indoor, indoor.ToWire(1)[0].Flags);
            Assert.AreEqual(PinFlags.Indoor | PinFlags.OtherRealm, indoor.ToWire(9)[0].Flags);
        }
    }
}
