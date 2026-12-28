using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.Sequence;
using ACE.Server.Tests.Pvp;
using ACE.Server.WorldObjects;

using RuntimeBiota = ACE.Entity.Models.Biota;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Retail closes most of its Luminance affordability checks at 1,500,000, the most Luminance a retail character
    /// could hold. Banked Luminance has no cap and counts toward the check, so a player holding more than that was
    /// told they did not have enough. Reported against Summercrown (53451); the engine tests below use the bounds of
    /// his first Luminance step and run the real EmoteManager.
    /// </summary>
    [TestClass]
    public class LuminanceCheckCeilingTests
    {
        private const long Price = 100_000;
        private const long RetailCap = 1_500_000;

        private const PropertyInt Afforded = PropertyInt.ChessRank;
        private const PropertyInt Refused = PropertyInt.ChessTotalGames;

        [ClassInitialize]
        public static void SeedStatics(TestContext context)
        {
            TestGameTables.EnsureInitialized();
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();
        }

        [TestMethod]
        [DataRow(0L, 1_500_001L, true, DisplayName = "bank one over the retail cap")]
        [DataRow(0L, 250_000_000L, true, DisplayName = "bank far over the retail cap")]
        [DataRow(1_000_000L, 1_000_000L, true, DisplayName = "available and bank only pass the cap together")]
        [DataRow(0L, 1_500_000L, true, DisplayName = "bank exactly at the retail cap")]
        [DataRow(0L, 100_000L, true, DisplayName = "bank exactly at the price")]
        [DataRow(0L, 99_999L, false, DisplayName = "bank one short of the price")]
        [DataRow(0L, 0L, false, DisplayName = "no luminance")]
        public void The_engine_check_passes_whenever_the_price_is_covered(long available, long banked, bool affordable)
        {
            var player = PlayerWith(available, banked);

            Ask(player, Price, RetailCap);

            Assert.AreEqual(affordable ? 1 : 0, player.GetProperty(Afforded) ?? 0, "TestSuccess runs");
            Assert.AreEqual(affordable ? 0 : 1, player.GetProperty(Refused) ?? 0, "TestFailure runs");
        }

        [TestMethod]
        public void Only_a_luminance_ceiling_at_or_above_the_retail_cap_is_open()
        {
            const PropertyInt64 lum = PropertyInt64.AvailableLuminance;

            Assert.IsTrue(Int64StatInquiry.InRange(lum, 2_000_000, Price, RetailCap));
            Assert.IsTrue(Int64StatInquiry.InRange(lum, 2_000_000, Price, long.MaxValue));
            Assert.IsTrue(Int64StatInquiry.InRange(lum, 2_000_000, Price, null));

            Assert.IsFalse(Int64StatInquiry.InRange(lum, 2_000_000, null, RetailCap - 1), "a lower ceiling is a real 'holds less than' test");
            Assert.IsFalse(Int64StatInquiry.InRange(PropertyInt64.QuestStampCount, 2_000_000, Price, RetailCap), "other stats keep their ceiling");
        }

        private static void Ask(Player player, long min, long max)
        {
            var check = new PropertiesEmoteAction
            {
                Type = (uint)EmoteType.InqInt64Stat,
                Message = "Lum",
                Stat = (int)PropertyInt64.AvailableLuminance,
                Min64 = min,
                Max64 = max,
            };

            var use = Emotes(EmoteCategory.Use, null, check);

            var npc = new GenericObject(new RuntimeBiota
            {
                Id = 0x7F6A0001,
                WeenieClassId = 995810,
                WeenieType = WeenieType.Generic,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Test Forgemaster" } },
                PropertiesEmote = new List<PropertiesEmote>
                {
                    use,
                    Emotes(EmoteCategory.TestSuccess, "Lum", Count(Afforded)),
                    Emotes(EmoteCategory.TestFailure, "Lum", Count(Refused)),
                },
            });

            Assert.IsTrue(npc.EmoteManager.ExecuteEmoteSet(use, player));
        }

        private static PropertiesEmote Emotes(EmoteCategory category, string quest, params PropertiesEmoteAction[] rows) =>
            new PropertiesEmote { Category = category, Quest = quest, Probability = 1, PropertiesEmoteAction = rows.ToList() };

        private static PropertiesEmoteAction Count(PropertyInt counter) =>
            new PropertiesEmoteAction { Type = (uint)EmoteType.IncrementIntStat, Stat = (int)counter };

        private static void Set(Type owner, object target, string name, object value) => PvpTemplatePlayerTests.SetField(owner, target, name, value);

        /// <summary>A player with these two pools and a session that swallows what the engine sends.</summary>
        private static Player PlayerWith(long available, long banked)
        {
            var player = PvpTemplatePlayerTests.SeededPlayer(new RuntimeBiota
            {
                WeenieType = WeenieType.Creature,
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesInt64 = new Dictionary<PropertyInt64, long>
                {
                    { PropertyInt64.AvailableLuminance, available },
                    { PropertyInt64.BankedLuminance, banked },
                },
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Banker" } },
            });

            Set(typeof(WorldObject), player, "<Sequences>k__BackingField", new SequenceManager());

            var bundles = new NetworkBundle[(int)GameMessageGroup.QueueMax];
            var locks = new object[bundles.Length];
            for (var i = 0; i < bundles.Length; i++)
            {
                locks[i] = new object();
                bundles[i] = new NetworkBundle();
            }

            var session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
            var network = (NetworkSession)RuntimeHelpers.GetUninitializedObject(typeof(NetworkSession));
            Set(typeof(NetworkSession), network, "session", session);
            Set(typeof(NetworkSession), network, "currentBundleLocks", locks);
            Set(typeof(NetworkSession), network, "currentBundles", bundles);
            Set(typeof(NetworkSession), network, "enqueueIntoBundle", new Action<GameMessage>(m => { }));
            Set(typeof(NetworkSession), network, "noteBookFailure", new Action<Exception>(e => { }));
            session.Network = network;
            Set(typeof(Session), session, "<Player>k__BackingField", player);
            Set(typeof(Player), player, "<Session>k__BackingField", session);

            return player;
        }
    }
}
