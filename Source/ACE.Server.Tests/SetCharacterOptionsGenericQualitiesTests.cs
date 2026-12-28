using System;
using System.IO;
using System.Text;

using ACE.Server.Network.GameAction.Actions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// SetCharacterOptions (0x01A1): the GenericQualitiesData block sits directly in front of the
    /// GameplayOptions blob, which the handler reads as "everything that is left". If the skip over the
    /// block lands anywhere but the first trailing byte, the stored window layout is corrupted.
    ///
    /// The payloads below are built by hand from the retail client's pack code, never with the
    /// production reader: GenericQualitiesData::Pack @ 006b78f0 (header bits int 1, bool 2, float 4, string 8),
    /// PackableHashTable&lt;ulong,long&gt;::Pack @ 005692b0 (u32 sizeInfo, then u32 key + i32 value; the bool table's
    /// vtable points at the same function), PackableHashTable&lt;ulong,double&gt;::Pack @ 00590320 (u32 key + f64
    /// value), PackableHashTable&lt;ulong,PStringBase&lt;char&gt;&gt;::Pack @ 005915e0 and PStringBase&lt;char&gt;::Pack @ 004fc6f0
    /// (u16 length + chars, padded so the string is a multiple of 4 bytes).
    /// </summary>
    [TestClass]
    public class SetCharacterOptionsGenericQualitiesTests
    {
        private static readonly byte[] Gameplay = { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04, 0x05 };

        private static void U32(BinaryWriter w, uint v) => w.Write(v);

        // sizeInfo = bucketCount << 16 | entryCount
        private static void SizeInfo(BinaryWriter w, uint buckets, uint count) => w.Write((buckets << 16) | count);

        private static void PString(BinaryWriter w, string s)
        {
            w.Write((ushort)s.Length);
            w.Write(Encoding.ASCII.GetBytes(s));
            int used = 2 + s.Length;
            for (int i = 0; i < (4 - used % 4) % 4; i++)
                w.Write((byte)0);
        }

        private static void IntTable(BinaryWriter w)
        {
            SizeInfo(w, 16, 2);
            U32(w, 0x11); w.Write(-5);
            U32(w, 0x12); w.Write(7);
        }

        private static void BoolTable(BinaryWriter w)
        {
            SizeInfo(w, 8, 1);
            U32(w, 0x21); w.Write(1);
        }

        private static void FloatTable(BinaryWriter w)
        {
            SizeInfo(w, 8, 2);
            U32(w, 0x31); w.Write(0.25d);
            U32(w, 0x32); w.Write(-1234.5d);
        }

        private static void StringTable(BinaryWriter w)
        {
            SizeInfo(w, 8, 3);
            U32(w, 1); PString(w, "abc");   // 2 + 3 = 5 bytes, pad 3
            U32(w, 2); PString(w, "ab");    // 2 + 2 = 4 bytes, no pad
            U32(w, 3); PString(w, "");      // 2 bytes, pad 2
        }

        private static BinaryReader Build(uint header, Action<BinaryWriter> body)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(header);
            body(w);
            w.Write(Gameplay);
            w.Flush();
            ms.Position = 0;
            return new BinaryReader(ms);
        }

        private static byte[] Tail(BinaryReader r)
        {
            int left = (int)(r.BaseStream.Length - r.BaseStream.Position);
            return r.ReadBytes(left);
        }

        [TestMethod]
        public void All_four_tables_are_skipped_and_the_gameplay_options_survive()
        {
            var r = Build(0xF, w => { IntTable(w); BoolTable(w); FloatTable(w); StringTable(w); });

            GameActionSetCharacterOptions.SkipGenericQualitiesData(r);

            CollectionAssert.AreEqual(Gameplay, Tail(r));
        }

        [TestMethod]
        public void String_table_only_which_is_what_the_retail_client_packs_for_the_timestamp_format()
        {
            // PlayerModule::SetTimeStampFormat @ 005d4800 stores the format as string key 1 of a
            // GenericQualitiesData, so the retail pack of that block is header 8 + one string entry.
            var r = Build(0x8, w => { SizeInfo(w, 8, 1); U32(w, 1); PString(w, "[%H:%M:%S] "); });

            GameActionSetCharacterOptions.SkipGenericQualitiesData(r);

            CollectionAssert.AreEqual(Gameplay, Tail(r));
        }

        [TestMethod]
        public void Float_table_only_consumes_twelve_bytes_per_entry()
        {
            var r = Build(0x4, FloatTable);

            GameActionSetCharacterOptions.SkipGenericQualitiesData(r);

            CollectionAssert.AreEqual(Gameplay, Tail(r));
        }

        [TestMethod]
        public void Int_and_bool_tables_only()
        {
            var r = Build(0x3, w => { IntTable(w); BoolTable(w); });

            GameActionSetCharacterOptions.SkipGenericQualitiesData(r);

            CollectionAssert.AreEqual(Gameplay, Tail(r));
        }

        [TestMethod]
        public void Empty_header_consumes_only_the_header()
        {
            var r = Build(0x0, w => { });

            GameActionSetCharacterOptions.SkipGenericQualitiesData(r);

            CollectionAssert.AreEqual(Gameplay, Tail(r));
        }

        [TestMethod]
        public void A_count_larger_than_the_payload_throws_instead_of_running_past_the_end()
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(0x4u);
            SizeInfo(w, 8, 0xFFFF);
            w.Write(new byte[16]);
            w.Flush();
            ms.Position = 0;

            Assert.ThrowsExactly<EndOfStreamException>(() => GameActionSetCharacterOptions.SkipGenericQualitiesData(new BinaryReader(ms)));
        }
    }
}
