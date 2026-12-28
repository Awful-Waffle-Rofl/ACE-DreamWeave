using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database;
using ACE.Database.Adapter;
using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages;
using ACE.Server.Tests.Pvp;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Managers;

using Weenie = ACE.Entity.Models.Weenie;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Mule's Gem of Knowledge (wcid 1009355): the pure decision, a use through the real Gem.UseGem path, and the two reward
    /// paths building the shipped weenie. The level store's database, curve and cap are replaced through its seams, so nothing
    /// touches MySQL, a dat file or a landblock. Seeds mule_xp_multiplier and restores it.
    /// </summary>
    [TestClass]
    public class MuleXpGemTests
    {
        private const uint Account = 9811;
        private const uint Lugian = 1003151;
        private const uint GemWcid = 1009355;
        private const long Amount = 50_000_000;

        private const int Floor = 10;
        private const ulong FloorXp = 90_000_000;

        // level L needs (L-1) x 10,000,000 XP: the gem is worth five levels, and no dat file is needed
        private static ulong Curve(int level) => level < 1 ? 0UL : (ulong)(level - 1) * 10_000_000UL;

        private static uint nextGuid = 0x7F9E0000;

        private Func<uint, (bool, List<AccountMuleLevel>)> oldLoad;
        private Func<AccountMuleLevel, bool> oldSave;
        private Func<int, ulong> oldTotalFor;
        private Func<int> oldCeiling;
        private Func<uint, int> oldCharacterLevel;
        private Action<Action> oldSchedule;
        private double oldMultiplier;

        private readonly List<string> chat = new List<string>();

        /// <summary>Every row the store saved. Schedule runs inline, so an award that gained a level is here, whatever its form.</summary>
        private readonly List<AccountMuleLevel> saves = new List<AccountMuleLevel>();

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            TestGameTables.EnsureInitialized();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            oldLoad = MuleLevelStore.LoadSource;
            oldSave = MuleLevelStore.SaveSource;
            oldTotalFor = MuleLevelStore.TotalFor;
            oldCeiling = MuleLevelStore.Ceiling;
            oldCharacterLevel = MuleLevelStore.AccountCharacterMaxLevel;
            oldSchedule = MuleLevelStore.Schedule;
            oldMultiplier = PropertyManager.GetDouble(MuleXpRate.Key).Item;

            MuleLevelStore.ResetForTests();
            MuleLevelStore.LoadSource = _ => (true, new List<AccountMuleLevel>());
            MuleLevelStore.SaveSource = row => { saves.Add(row); return true; };
            MuleLevelStore.Schedule = work => work();
            MuleLevelStore.TotalFor = Curve;
            MuleLevelStore.Ceiling = () => 300;
            MuleLevelStore.AccountCharacterMaxLevel = _ => 100;

            chat.Clear();
            saves.Clear();

            FightingMule.EnterWorldSeam = m => false;
            Player.MuleOnMuleThread = (mule, action) => action();
            Player.MulePlayScript = (mule, script) => { };
            Player.MuleRefreshVaultCaps = account => { };
            Player.MuleChatSeam = (player, text) => chat.Add(text);
        }

        [TestCleanup]
        public void Cleanup()
        {
            MuleLevelStore.LoadSource = oldLoad;
            MuleLevelStore.SaveSource = oldSave;
            MuleLevelStore.TotalFor = oldTotalFor;
            MuleLevelStore.Ceiling = oldCeiling;
            MuleLevelStore.AccountCharacterMaxLevel = oldCharacterLevel;
            MuleLevelStore.Schedule = oldSchedule;
            MuleLevelStore.ResetForTests();
            PropertyManager.ModifyDouble(MuleXpRate.Key, oldMultiplier);

            Player.ResetMuleXpSeams();
            FightingMule.ResetSeams();
        }

        // ================= the pure decision =================

        private static MuleXpGemDecision Decide(long amount = Amount, bool live = true, bool read = true, int level = Floor, ulong total = FloorXp, int cap = 100)
            => MuleXpGem.Decide(amount, live, read, new MuleLevelSnapshot(level, total, 0, 0), cap, Curve);

        [TestMethod]
        public void Decide_refuses_each_case_that_would_eat_the_gem_for_nothing()
        {
            Assert.AreEqual(MuleXpGemRefusal.NoExperience, Decide(amount: 0).Refusal);
            Assert.AreEqual(MuleXpGemRefusal.NoExperience, Decide(amount: -1).Refusal);
            Assert.AreEqual(MuleXpGemRefusal.NoMule, Decide(live: false).Refusal);
            Assert.AreEqual(MuleXpGemRefusal.ProgressUnavailable, Decide(read: false).Refusal);
            Assert.AreEqual(MuleXpGemRefusal.AtLimit, Decide(level: 100, total: Curve(100), cap: 100).Refusal);
            Assert.AreEqual(MuleXpGemRefusal.AtLimit, Decide(cap: Floor).Refusal);
        }

        [TestMethod]
        public void Decide_states_the_full_amount_or_what_the_limit_leaves()
        {
            Assert.AreEqual(new MuleXpGemDecision(MuleXpGemRefusal.None, 50_000_000), Decide());
            Assert.AreEqual(new MuleXpGemDecision(MuleXpGemRefusal.None, 20_000_000), Decide(cap: 12), "level 12 needs 110,000,000");
            Assert.AreEqual(new MuleXpGemDecision(MuleXpGemRefusal.None, 1), Decide(level: 99, total: Curve(100) - 1, cap: 100));
        }

        [TestMethod]
        public void Messages_are_the_ruled_text()
        {
            Assert.AreEqual("Your mule gains 50,000,000 experience.", MuleXpGem.SuccessText(50_000_000));
            Assert.AreEqual("Summon your fighting mule first. The gem has no effect without it.", MuleXpGem.RefusalText(MuleXpGemRefusal.NoMule));
            Assert.AreEqual("Your mule is at its level limit, so the gem would be wasted. Raise your best character's level to raise the limit.",
                MuleXpGem.RefusalText(MuleXpGemRefusal.AtLimit));
            Assert.AreEqual("Your mule's progress is unavailable right now. Try again in a moment.", MuleXpGem.RefusalText(MuleXpGemRefusal.ProgressUnavailable));
        }

        // ================= a use through Gem.UseGem =================

        [TestMethod]
        public void A_use_takes_one_gem_and_pays_the_live_mule_exactly_the_amount()
        {
            var (player, mule, gem) = Rig(stack: 3);

            gem.UseGem(player);

            Assert.AreEqual(2, gem.StackSize);
            Assert.IsTrue(player.Inventory.ContainsKey(gem.Guid));

            var after = MuleLevelStore.Get(Account, Lugian);
            Assert.AreEqual(FloorXp + 50_000_000, after.TotalXp);
            Assert.AreEqual(15, after.Level);
            Assert.AreEqual(15, mule.MuleLevel, "the live mule is restamped");
            Assert.AreEqual(0u, after.MonsterKills, "a gem is not a kill");
            Assert.AreEqual(0u, after.DuelKills);
            CollectionAssert.AreEqual(new[] { "Your mule has reached level 15.", "Your mule gains 50,000,000 experience." }, chat);
        }

        [TestMethod]
        public void The_last_gem_of_a_stack_leaves_the_pack()
        {
            var (player, _, gem) = Rig(stack: 1);

            gem.UseGem(player);

            Assert.IsFalse(player.Inventory.ContainsKey(gem.Guid));
            Assert.AreEqual(FloorXp + 50_000_000, MuleLevelStore.Get(Account, Lugian).TotalXp);
        }

        [TestMethod]
        public void The_mule_xp_multiplier_never_scales_the_gem()
        {
            PropertyManager.ModifyDouble(MuleXpRate.Key, 5.0);
            Assert.AreEqual(5.0, PropertyManager.GetDouble(MuleXpRate.Key).Item, "fixture: the multiplier is live");

            var (player, _, gem) = Rig(stack: 2);

            gem.UseGem(player);

            Assert.AreEqual(FloorXp + 50_000_000, MuleLevelStore.Get(Account, Lugian).TotalXp);
        }

        [TestMethod]
        public void A_use_the_limit_cuts_short_spends_the_gem_and_states_the_real_gain()
        {
            MuleLevelStore.AccountCharacterMaxLevel = _ => 12;
            var (player, _, gem) = Rig(stack: 3);

            gem.UseGem(player);

            Assert.AreEqual(2, gem.StackSize);
            var after = MuleLevelStore.Get(Account, Lugian);
            Assert.AreEqual(12, after.Level);
            Assert.AreEqual(Curve(12), after.TotalXp);
            CollectionAssert.Contains(chat, "Your mule gains 20,000,000 experience.");
        }

        [TestMethod]
        public void The_award_uses_the_cap_the_check_used()
        {
            // the limit reads 100 once and then drops to the floor, as a cap cache expiring between the check and the award would
            var reads = 0;
            MuleLevelStore.AccountCharacterMaxLevel = _ => ++reads == 1 ? 100 : Floor;
            var (player, _, gem) = Rig(stack: 3);

            gem.UseGem(player);

            Assert.AreEqual(2, gem.StackSize);
            MuleLevelStore.AccountCharacterMaxLevel = _ => 100;
            Assert.AreEqual(FloorXp + 50_000_000, MuleLevelStore.Get(Account, Lugian).TotalXp, "a spent gem pays");
        }

        [DataTestMethod]
        [DataRow("none")]
        [DataRow("dead")]
        [DataRow("destroyed")]
        public void A_use_with_no_live_mule_keeps_the_gem(string state)
        {
            var (player, mule, gem) = Rig(stack: 3);

            if (state == "none")
                player.CombatMule = null;
            else if (state == "dead")
                mule.Health.Current = 0;
            else
                PvpTemplatePlayerTests.SetField(typeof(WorldObject), mule, "<IsDestroyed>k__BackingField", true);

            gem.UseGem(player);

            AssertRefused(gem, 3, MuleXpGem.NoMuleText);
        }

        [TestMethod]
        public void A_use_at_the_level_limit_keeps_the_gem()
        {
            MuleLevelStore.AccountCharacterMaxLevel = _ => Floor;
            var (player, _, gem) = Rig(stack: 3);

            gem.UseGem(player);

            AssertRefused(gem, 3, MuleXpGem.AtLimitText);
        }

        [TestMethod]
        public void A_use_while_progress_cannot_be_read_keeps_the_gem()
        {
            MuleLevelStore.LoadSource = _ => (false, null);
            var (player, _, gem) = Rig(stack: 3);

            gem.UseGem(player);

            // the store cannot be read at all, so make it readable and fresh before looking
            MuleLevelStore.LoadSource = _ => (true, new List<AccountMuleLevel>());
            MuleLevelStore.ResetForTests();
            AssertRefused(gem, 3, MuleXpGem.ProgressUnavailableText);
        }

        [TestMethod]
        public void A_gem_holding_no_experience_is_refused_and_kept()
        {
            var (player, _, gem) = Rig(stack: 3);
            gem.SetProperty(PropertyInt64.MuleXpGemAmount, 0);

            gem.UseGem(player);

            AssertRefused(gem, 3, MuleXpGem.NoExperienceText);
        }

        [DataTestMethod]
        [DataRow(3)]
        [DataRow(1)]
        public void A_failed_consume_pays_nothing_and_says_nothing(int stack)
        {
            var (player, _, gem) = Rig(stack);
            Assert.IsTrue(player.Inventory.Remove(gem.Guid), "fixture: the gem is not in the pack, so the consume fails");

            player.UseMuleXpGem(gem);

            Assert.AreEqual(FloorXp, MuleLevelStore.Get(Account, Lugian).TotalXp, "no XP is paid");
            Assert.AreEqual(0, saves.Count);
            CollectionAssert.AreEqual(Array.Empty<string>(), chat, "no success line");
        }

        /// <summary>A refused use spends nothing, says why and pays no XP, read from the store as the use left it.</summary>
        private void AssertRefused(Gem gem, int stack, string text)
        {
            Assert.AreEqual(stack, gem.StackSize, "no gem is spent");
            CollectionAssert.AreEqual(new[] { text }, chat);
            Assert.AreEqual(FloorXp, MuleLevelStore.Get(Account, Lugian).TotalXp, "and no XP is paid");
            Assert.AreEqual(0, saves.Count, "to any form");
        }

        // ================= the shipped item and the reward paths =================

        [TestMethod]
        public void The_shipped_weenie_is_a_stacking_use_from_pack_gem_holding_50_million()
        {
            var weenie = ShippedWeenie();

            Assert.AreEqual(WeenieType.Gem, weenie.WeenieType);
            Assert.AreEqual(Amount, weenie.PropertiesInt64[PropertyInt64.MuleXpGemAmount]);
            Assert.AreEqual("Mule's Gem of Knowledge", weenie.PropertiesString[PropertyString.Name]);
            Assert.AreEqual("Summon your fighting mule, then use this gem to grant it 50,000,000 experience.", weenie.PropertiesString[PropertyString.Use]);
            StringAssert.Contains(weenie.PropertiesString[PropertyString.LongDesc], "which is the level of your best character, and never below " + MuleLevelStore.MinLevel);
            Assert.AreEqual(100, weenie.PropertiesInt[PropertyInt.MaxStackSize]);
            Assert.AreEqual(1, weenie.PropertiesInt[PropertyInt.StackSize]);
            Assert.AreEqual(weenie.PropertiesInt[PropertyInt.EncumbranceVal], weenie.PropertiesInt[PropertyInt.StackUnitEncumbrance]);
            Assert.AreEqual(weenie.PropertiesInt[PropertyInt.Value], weenie.PropertiesInt[PropertyInt.StackUnitValue]);
            Assert.AreEqual((int)Usable.Contained, weenie.PropertiesInt[PropertyInt.ItemUseable]);
            Assert.IsFalse(weenie.PropertiesBool[PropertyBool.IsSellable]);
            Assert.IsFalse(weenie.PropertiesInt.ContainsKey(PropertyInt.Attuned));
            Assert.IsFalse(weenie.PropertiesInt.ContainsKey(PropertyInt.Bonded));
            Assert.AreEqual(0x06005B0Cu, weenie.PropertiesDID[PropertyDataId.IconUnderlay]);
        }

        [TestMethod]
        public void The_thread_prize_delivers_this_gem()
        {
            SeedShippedWeenie();
            var previous = ThreadEncounterPrize.CreateObject;

            try
            {
                ThreadEncounterPrize.CreateObject = FromWeenie;

                var entry = ShippedPrizeEntry("mule_xp_gem");
                Assert.AreEqual(5.0, entry.Weight);
                var pick = ThreadEncounterPrize.Roll(new[] { entry }, w => w == GemWcid, new Random(1));
                var built = ThreadEncounterPrize.BuildObjects(pick, 0);

                Assert.AreEqual(1, built.Count);
                AssertIsTheGem(built[0].Item);
            }
            finally
            {
                ThreadEncounterPrize.CreateObject = previous;
            }
        }

        [DataTestMethod]
        [DataRow("standard")]
        [DataRow("christmas")]
        public void The_event_crate_delivers_this_gem(string profile)
        {
            SeedShippedWeenie();

            var entry = ShippedStore().Rewards[profile].Pool.Single(e => e.Wcid == GemWcid);
            Assert.AreEqual(1, entry.Qty);
            Assert.AreEqual(4.0, entry.Weight);
            Assert.AreEqual("chance", entry.Scale);

            var row = WorldEventRewardRoller.Roll(new[] { entry }, 1.0, new Random(1)).Single();
            var built = WorldEventRewardCrate.BuildRowObjects(row, FromWeenie, null, 100, new Random(1));

            Assert.IsNull(built.Failure);
            Assert.AreEqual(1, built.Objects.Count);
            AssertIsTheGem(built.Objects[0]);
        }

        [TestMethod]
        public void No_Gauntlet_or_quest_stamp_crate_pays_the_gem()
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(RepoPath("Content", "events", "axes", "rewards.json")),
                new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });

            // the whole profile, so a pool, a bundle or a bonus pick group naming the wcid all count
            var holding = doc.RootElement.GetProperty("rewards").EnumerateArray()
                .ToDictionary(r => r.GetProperty("id").GetString(), r => Regex.IsMatch(r.GetRawText(), @"\b1009355\b"));

            var excluded = holding.Keys.Where(id => id.StartsWith("gauntlet_", StringComparison.Ordinal) || id.StartsWith("stamp_crate_", StringComparison.Ordinal)).ToList();

            Assert.AreEqual(10, excluded.Count, "seven Gauntlet tiers and three quest stamp crates");
            CollectionAssert.AreEqual(Array.Empty<string>(), excluded.Where(id => holding[id]).ToArray());
            CollectionAssert.AreEquivalent(new[] { "standard", "christmas" }, holding.Where(kv => kv.Value).Select(kv => kv.Key).ToArray(), "control: the match finds the gem");
        }

        [TestMethod]
        public void The_vault_can_keep_it_as_a_count_and_a_stored_biota_keeps_the_amount()
        {
            SeedShippedWeenie();
            var item = FromWeenie(GemWcid);

            // pristine (IsPristine's own diff against a second instance; IsPristine itself needs a live guid pool): the vault keeps a
            // count by wcid and rebuilds the gem from the weenie, amount included
            var reference = FromWeenie(GemWcid);
            CollectionAssert.AreEqual(Array.Empty<string>(), VaultCollapse.Diff(item.Biota, reference.Biota, true).ToArray());
            AssertIsTheGem(reference);

            // not pristine: the biota is stored, and the shard round trip keeps the int64
            var back = BiotaConverter.ConvertToEntityBiota(BiotaConverter.ConvertFromEntityBiota(item.Biota));
            Assert.AreEqual(Amount, back.PropertiesInt64[PropertyInt64.MuleXpGemAmount]);

            // control: the diff does look at the int64
            item.SetProperty(PropertyInt64.MuleXpGemAmount, 1);
            Assert.AreNotEqual(0, VaultCollapse.Diff(item.Biota, reference.Biota, true).Count);
        }

        private static void AssertIsTheGem(WorldObject wo)
        {
            Assert.IsInstanceOfType(wo, typeof(Gem));
            Assert.AreEqual(GemWcid, wo.WeenieClassId);
            Assert.AreEqual(Amount, wo.GetProperty(PropertyInt64.MuleXpGemAmount));
            Assert.IsTrue(MuleXpGem.IsGem(wo));
        }

        // ================= fixtures =================

        private (Player, FightingMule, Gem) Rig(int stack)
        {
            var player = FightingMuleTestKit.BarePlayer(Account, "Ann");
            Set(typeof(Container), player, "<Inventory>k__BackingField", new Dictionary<ObjectGuid, WorldObject>());
            Set(typeof(Creature), player, "<EquippedObjects>k__BackingField", new Dictionary<ObjectGuid, WorldObject>());
            Set(typeof(WorldObject), player, "<Sequences>k__BackingField", new ACE.Server.Network.Sequence.SequenceManager());
            player.EnchantmentManager = new EnchantmentManagerWithCaching(player);
            Connect(player);

            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Melee, null, null, Array.Empty<int>());
            var mule = new FightingMule(shaped, new ObjectGuid(nextGuid++));
            mule.InitAsCombatMule(player, MuleArchetype.Melee, Lugian, MuleLevelStore.MinLevel);
            player.CombatMule = mule;

            var gem = (Gem)FromWeenie(ShippedWeenie());
            gem.SetStackSize(stack);
            player.Inventory[gem.Guid] = gem;

            return (player, mule, gem);
        }

        private static void Connect(Player player)
        {
            var bundles = new NetworkBundle[(int)GameMessageGroup.QueueMax];
            var locks = new object[bundles.Length];

            for (var i = 0; i < bundles.Length; i++)
            {
                locks[i] = new object();
                bundles[i] = new NetworkBundle();
            }

            // IsPlussed also makes Player.Name skip a ConfigManager.Config read, which is null in a test once a Session is attached
            Set(typeof(Player), player, "<Character>k__BackingField", new ACE.Database.Models.Shard.Character { IsPlussed = true });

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
        }

        private static void Set(Type owner, object target, string name, object value) => PvpTemplatePlayerTests.SetField(owner, target, name, value);

        private static WorldObject FromWeenie(uint wcid) => FromWeenie(DatabaseManager.World.GetCachedWeenie(wcid));

        private static WorldObject FromWeenie(Weenie weenie) => WorldObjectFactory.CreateWorldObject(weenie, new ObjectGuid(nextGuid++));

        private static void SeedShippedWeenie()
        {
            var field = typeof(WorldDatabaseWithEntityCache).GetField("weenieCache", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, "WorldDatabaseWithEntityCache.weenieCache was not found by reflection - has it been renamed?");

            ((ConcurrentDictionary<uint, Weenie>)field.GetValue(DatabaseManager.World))[GemWcid] = ShippedWeenie();
        }

        private static string RepoPath(params string[] parts)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());

                if (File.Exists(candidate) || Directory.Exists(candidate))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail($"Could not find {string.Join("/", parts)} by walking up from {AppContext.BaseDirectory}");
            return null;
        }

        private static WorldEventAxisStore ShippedStore()
        {
            var dir = RepoPath("Content", "events", "axes");

            string Read(string name) => File.ReadAllText(Path.Combine(dir, name));

            return WorldEventAxisStore.Parse(Read("sources.json"), Read("families.json"), Read("goals.json"), Read("rewards.json"), Read("anchors.json"), Read("bosses.json"));
        }

        private static ThreadEncounterPrizeEntry ShippedPrizeEntry(string id)
        {
            var path = RepoPath("Content", "dungeons", "dynamic", "encounters.json");
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path),
                new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var diagnostics = new List<string>();
            var table = ThreadEncounterPrizeTable.Parse(doc.RootElement.GetProperty("prize"), "encounters.json", diagnostics);

            Assert.AreEqual(0, diagnostics.Count, string.Join("\n", diagnostics));
            return table.Entries.Single(e => e.Id == id);
        }

        /// <summary>The shipped SQL file, read into the runtime weenie shape (int, int64, bool, string and data id rows).</summary>
        private static Weenie ShippedWeenie()
        {
            var sql = File.ReadAllText(RepoPath("Content", "sql", "weenies", "1009355 Mule's Gem of Knowledge.sql"));

            IEnumerable<(int Type, string Value)> Rows(string table)
            {
                var block = Regex.Match(sql, @"INSERT INTO `" + table + @"` \([^)]*\)\s*VALUES(.*?);\s*(\n|$)", RegexOptions.Singleline);
                Assert.IsTrue(block.Success, $"no {table} block");

                return Regex.Matches(block.Groups[1].Value, @"\(1009355,\s*(\d+),\s*('(?:[^']|'')*'|[^,)\s]+)\)")
                    .Select(m => (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Value));
            }

            long Number(string v) => v.StartsWith("0x", StringComparison.Ordinal)
                ? long.Parse(v.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : long.Parse(v, CultureInfo.InvariantCulture);

            var type = Regex.Match(sql, @"VALUES \(1009355, '[^']+', (\d+),");
            Assert.IsTrue(type.Success, "no weenie row");

            return new Weenie
            {
                WeenieClassId = GemWcid,
                ClassName = "ace1009355-mulesgemofknowledge",
                WeenieType = (WeenieType)int.Parse(type.Groups[1].Value, CultureInfo.InvariantCulture),
                PropertiesInt = Rows("weenie_properties_int").ToDictionary(r => (PropertyInt)r.Type, r => (int)Number(r.Value)),
                PropertiesInt64 = Rows("weenie_properties_int64").ToDictionary(r => (PropertyInt64)r.Type, r => Number(r.Value)),
                PropertiesBool = Rows("weenie_properties_bool").ToDictionary(r => (PropertyBool)r.Type, r => r.Value == "True"),
                PropertiesString = Rows("weenie_properties_string").ToDictionary(r => (PropertyString)r.Type, r => r.Value.Substring(1, r.Value.Length - 2).Replace("''", "'")),
                PropertiesDID = Rows("weenie_properties_d_i_d").ToDictionary(r => (PropertyDataId)r.Type, r => (uint)Number(r.Value)),
            };
        }
    }
}
