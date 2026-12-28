using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using TreasureWielded = ACE.Database.Models.World.TreasureWielded;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.CombatSimulator;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fixtures for a fighting mule that wears its donor's armor and clothing for the look (owner ruling 2026-12-20): armor pieces loaded with
    /// every kind of power, seeded into the world cache for the Creature constructor to build from, a donor that wears them, and a mule built
    /// as the tourney and the live summon build one (FightingMule.Plan, then BuildOffline).
    /// </summary>
    internal sealed class CosmeticPieceKit : IDisposable
    {
        internal const uint DonorWcid = 910100;
        internal const uint Helm = 910001, Gauntlets = 910002, Breastplate = 910003, Shirt = 910004, SecondShirt = 910005,
            Cloak = 910006, Shield = 910007, Ring = 910008, NoLook = 910009, TreasureHat = 910010, RolledHat = 910011, LooseCoat = 910012, NoPriority = 910013, Leggings = 910014, Kilt = 910015;

        /// <summary>The donor's WieldedTreasureType.</summary>
        internal const uint TreasureType = 777;

        /// <summary>The armor level every powered piece is authored with: the number a leak would show.</summary>
        internal const int AuthoredAl = 300;

        /// <summary>The Shade the breastplate weenie is authored with.</summary>
        internal const float AuthoredShade = 0.3f;

        private static uint nextGuid = 0x7E6F0000;

        private readonly ConcurrentDictionary<uint, Weenie> cache;
        private readonly Dictionary<uint, (bool Had, Weenie Previous)> saved = new Dictionary<uint, (bool, Weenie)>();
        private readonly MuleWeaponKit weapon = new MuleWeaponKit();
        private readonly ConcurrentDictionary<uint, List<TreasureWielded>> treasureCache;
        private readonly (bool Had, List<TreasureWielded> Previous) savedTreasure;

        internal Dictionary<uint, Weenie> Pieces { get; } = new Dictionary<uint, Weenie>();

        internal CosmeticPieceKit()
        {
            cache = (ConcurrentDictionary<uint, Weenie>)typeof(ACE.Database.WorldDatabaseWithEntityCache)
                .GetField("weenieCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .GetValue(ACE.Database.DatabaseManager.World);

            Pieces[Helm] = Powered(Helm, "Test Helm", EquipMask.HeadWear, CoverageMask.Head);
            Pieces[Gauntlets] = Powered(Gauntlets, "Test Gauntlets", EquipMask.HandWear, CoverageMask.Hands);
            Pieces[Breastplate] = Powered(Breastplate, "Test Breastplate", EquipMask.ChestArmor,
                CoverageMask.OuterwearChest | CoverageMask.OuterwearAbdomen | CoverageMask.OuterwearUpperArms);
            Pieces[Shirt] = Plain(Shirt, "Test Shirt", EquipMask.ChestWear, CoverageMask.UnderwearChest | CoverageMask.UnderwearUpperArms | CoverageMask.UnderwearLowerArms);
            Pieces[SecondShirt] = Plain(SecondShirt, "Test Second Shirt", EquipMask.ChestWear, CoverageMask.UnderwearChest | CoverageMask.UnderwearUpperArms | CoverageMask.UnderwearLowerArms);
            Pieces[TreasureHat] = Powered(TreasureHat, "Test Treasure Hat", EquipMask.HeadWear, CoverageMask.Head);
            Pieces[RolledHat] = Powered(RolledHat, "Test Rolled Hat", EquipMask.HeadWear, CoverageMask.Head);
            Pieces[LooseCoat] = Powered(LooseCoat, "Test Loose Coat", EquipMask.ChestArmor, CoverageMask.OuterwearChest);

            // what a donor may wear that a mule must NOT: a cloak, a ring, a piece with no look, and a shield
            Pieces[Cloak] = Powered(Cloak, "Test Cloak", EquipMask.Cloak, CoverageMask.Unknown);
            Pieces[Ring] = Powered(Ring, "Test Ring", EquipMask.FingerWearLeft, CoverageMask.Unknown);
            Pieces[NoLook] = Powered(NoLook, "Test Bare Greaves", EquipMask.LowerLegArmor, CoverageMask.OuterwearLowerLegs);
            Pieces[NoLook].PropertiesDID.Remove(PropertyDataId.ClothingBase);

            // a body-slot Clothing weenie with a look whose ClothingPriority names no Underwear or Outerwear bit: the wild donor leaves it in its pack
            Pieces[NoPriority] = Powered(NoPriority, "Test Unworn Greaves", EquipMask.LowerLegArmor, CoverageMask.Unknown);

            Pieces[Leggings] = Powered(Leggings, "Test Leggings", EquipMask.UpperLegArmor, CoverageMask.OuterwearUpperLegs);
            Pieces[Kilt] = Powered(Kilt, "Test Kilt", EquipMask.UpperLegArmor, CoverageMask.OuterwearUpperLegs);

            // the donor's wielded-treasure table is read from the world cache as the live summon reads it; empty unless a test fills it
            treasureCache = (ConcurrentDictionary<uint, List<TreasureWielded>>)typeof(ACE.Database.WorldDatabaseWithEntityCache)
                .GetField("cachedWieldedTreasure", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .GetValue(ACE.Database.DatabaseManager.World);
            savedTreasure = (treasureCache.TryGetValue(TreasureType, out var previousTable), previousTable);
            treasureCache[TreasureType] = new List<TreasureWielded>();

            // a piece authored with a shade of its own: a WieldTreasure row builds with it on a wild creature
            Pieces[Breastplate].PropertiesFloat[PropertyFloat.Shade] = AuthoredShade;

            var shield = Powered(Shield, "Test Shield", EquipMask.Shield, CoverageMask.Unknown);
            shield.WeenieType = WeenieType.Generic;
            Pieces[Shield] = shield;

            foreach (var piece in Pieces.Values)
            {
                saved[piece.WeenieClassId] = (cache.TryGetValue(piece.WeenieClassId, out var previous), previous);
                cache[piece.WeenieClassId] = piece;
            }
        }

        public void Dispose()
        {
            foreach (var kvp in saved)
            {
                if (kvp.Value.Had)
                    cache[kvp.Key] = kvp.Value.Previous;
                else
                    cache.TryRemove(kvp.Key, out _);
            }

            if (savedTreasure.Had)
                treasureCache[TreasureType] = savedTreasure.Previous;
            else
                treasureCache.TryRemove(TreasureType, out _);

            weapon.Dispose();
            FightingMule.ResetSeams();
        }

        private static Weenie Base(uint wcid, string name, EquipMask slots, CoverageMask cover) => new Weenie
        {
            WeenieClassId = wcid,
            ClassName = $"t8piece{wcid}",
            WeenieType = WeenieType.Clothing,
            PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = name },
            PropertiesInt = new Dictionary<PropertyInt, int>
            {
                [PropertyInt.ValidLocations] = (int)slots,
                [PropertyInt.ClothingPriority] = (int)cover,
            },
            PropertiesDID = new Dictionary<PropertyDataId, uint> { [PropertyDataId.ClothingBase] = 0x10000A01 },
            PropertiesFloat = new Dictionary<PropertyFloat, double>(),
            PropertiesBool = new Dictionary<PropertyBool, bool>(),
        };

        /// <summary>A piece that is only a look: no armor level, no power.</summary>
        private static Weenie Plain(uint wcid, string name, EquipMask slots, CoverageMask cover) => Base(wcid, name, slots, cover);

        /// <summary>A piece loaded with every kind of power the strip has to take off.</summary>
        private static Weenie Powered(uint wcid, string name, EquipMask slots, CoverageMask cover)
        {
            var w = Base(wcid, name, slots, cover);

            foreach (var kvp in new Dictionary<PropertyInt, int>
            {
                [PropertyInt.ArmorLevel] = AuthoredAl,
                [PropertyInt.ArmorType] = (int)ArmorType.Metal,
                [PropertyInt.Value] = 5000,
                [PropertyInt.EncumbranceVal] = 400,
                [PropertyInt.ResistMagic] = 9999,
                [PropertyInt.DamageRating] = 5,
                [PropertyInt.DamageResistRating] = 6,
                [PropertyInt.CritRating] = 4,
                [PropertyInt.CritDamageRating] = 3,
                [PropertyInt.GearMaxHealth] = 9,
                [PropertyInt.GearDamage] = 3,
                [PropertyInt.ImbuedEffect] = (int)ImbuedEffectType.ArmorRending,
                [PropertyInt.EquipmentSetId] = 12,
                [PropertyInt.ItemSpellcraft] = 200,
                [PropertyInt.ItemMaxMana] = 1000,
                [PropertyInt.ItemCurMana] = 1000,
                [PropertyInt.ItemDifficulty] = 250,
                [PropertyInt.Bonded] = 0,
            })
                w.PropertiesInt[kvp.Key] = kvp.Value;

            foreach (var p in new[]
            {
                PropertyFloat.ArmorModVsSlash, PropertyFloat.ArmorModVsPierce, PropertyFloat.ArmorModVsBludgeon, PropertyFloat.ArmorModVsCold,
                PropertyFloat.ArmorModVsFire, PropertyFloat.ArmorModVsAcid, PropertyFloat.ArmorModVsElectric, PropertyFloat.ArmorModVsNether,
            })
                w.PropertiesFloat[p] = 1.6;

            w.PropertiesFloat[PropertyFloat.ManaRate] = -0.05;
            w.PropertiesBool[PropertyBool.IgnoreMagicArmor] = true;
            w.PropertiesBool[PropertyBool.IsSellable] = true;
            w.PropertiesDID[PropertyDataId.ProcSpell] = 1234;
            w.PropertiesSpellBook = new Dictionary<int, float> { [2001] = 2.0f, [2002] = 2.0f };

            // a Wield and an UnWield emote set: EmoteManager.OnWield runs the first on the wearer when the piece is worn
            w.PropertiesEmote = new List<PropertiesEmote>
            {
                new PropertiesEmote { Category = EmoteCategory.Wield, Probability = 1.0f, PropertiesEmoteAction = new List<PropertiesEmoteAction> { new PropertiesEmoteAction { Type = (uint)EmoteType.CastSpell, SpellId = 2001 } } },
                new PropertiesEmote { Category = EmoteCategory.UnWield, Probability = 1.0f, PropertiesEmoteAction = new List<PropertiesEmoteAction> { new PropertiesEmoteAction { Type = (uint)EmoteType.Say, Message = "off" } } },
            };

            return w;
        }

        private static PropertiesCreateList Row(uint wcid, DestinationType destination = DestinationType.Wield, float shade = 0, sbyte palette = 0) =>
            new PropertiesCreateList { DestinationType = destination, WeenieClassId = wcid, StackSize = -1, Palette = palette, Shade = shade, TryToBond = false };

        /// <summary>
        /// A donor creature wearing a helm, gauntlets, a breastplate and a shirt (the pieces a mule should show), plus everything it must leave
        /// behind: a cloak, a ring, a piece with no look, a shield, a Contain row, a rolled WieldTreasure row, and a second shirt.
        /// </summary>
        internal static Weenie Donor(bool withExtras = true)
        {
            var donor = new Weenie
            {
                WeenieClassId = DonorWcid,
                ClassName = "t8donor",
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = "Armored Donor" },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesDID = new Dictionary<PropertyDataId, uint> { [PropertyDataId.Setup] = 0x02000A0B, [PropertyDataId.WieldedTreasureType] = 777 },
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesBodyPart = new Dictionary<CombatBodyPart, PropertiesBodyPart>
                {
                    [CombatBodyPart.Head] = FightingMuleTestKit.Part(0, 450),
                    [CombatBodyPart.Chest] = FightingMuleTestKit.Part(0, 600),
                    [CombatBodyPart.Abdomen] = FightingMuleTestKit.Part(0, 520),
                    [CombatBodyPart.UpperArm] = FightingMuleTestKit.Part(0, 480),
                    [CombatBodyPart.LowerArm] = FightingMuleTestKit.Part(0, 470),
                    [CombatBodyPart.Hand] = FightingMuleTestKit.Part(150, 450),
                    [CombatBodyPart.UpperLeg] = FightingMuleTestKit.Part(0, 500),
                    [CombatBodyPart.LowerLeg] = FightingMuleTestKit.Part(0, 490),
                    [CombatBodyPart.Foot] = FightingMuleTestKit.Part(0, 440),
                },
                PropertiesCreateList = new List<PropertiesCreateList>
                {
                    Row(Helm, DestinationType.Wield, 0.4f, 7),
                    Row(Gauntlets),
                    Row(Breastplate, DestinationType.WieldTreasure, 0),
                    Row(Shirt),
                },
            };

            if (withExtras)
            {
                donor.PropertiesCreateList.Add(Row(Cloak));
                donor.PropertiesCreateList.Add(Row(Ring));
                donor.PropertiesCreateList.Add(Row(NoLook));
                donor.PropertiesCreateList.Add(Row(Shield));
                donor.PropertiesCreateList.Add(Row(LooseCoat, DestinationType.Contain));
                donor.PropertiesCreateList.Add(Row(RolledHat, DestinationType.WieldTreasure, 0.5f));
                donor.PropertiesCreateList.Add(Row(SecondShirt));
                donor.PropertiesCreateList.Add(Row(NoPriority));
            }

            return donor;
        }

        /// <summary>Fills the donor's wielded-treasure table in the world cache.</summary>
        internal void Table(params TreasureWielded[] rows) => treasureCache[TreasureType] = rows.ToList();

        internal static TreasureWielded Loot(uint wcid, float probability, bool setStart, uint palette = 0, float shade = 0,
            bool subSet = false, bool continues = false) => new TreasureWielded
        {
            TreasureType = TreasureType,
            WeenieClassId = wcid,
            Probability = probability,
            SetStart = setStart,
            HasSubSet = subSet,
            ContinuesPreviousSet = continues,
            PaletteId = palette,
            Shade = shade,
            StackSize = 1,
        };

        /// <summary>A donor whose whole outfit is rolled: the given create-list rows, and the table <see cref="Table"/> fills.</summary>
        internal static Weenie RollingDonor(params PropertiesCreateList[] rows)
        {
            var donor = Donor(withExtras: false);
            donor.PropertiesCreateList = rows.ToList();
            return donor;
        }

        internal static PropertiesCreateList Rolled(uint wcid, float probability, sbyte palette = 0) =>
            Row(wcid, DestinationType.WieldTreasure, probability, palette);

        internal static PropertiesCreateList Fixed(uint wcid) => Row(wcid);

        /// <summary>The world the plan reads: the base weenie, the donor, and every piece (or none of them, for the mule "master" would build).</summary>
        internal Func<uint, Weenie> World(Weenie donor, bool withPieces = true) => wcid =>
        {
            if (wcid == FightingMule.CombatMuleWcid)
                return MuleWeaponKit.BaseWeenie();

            if (wcid == donor.WeenieClassId)
                return donor;

            return withPieces && Pieces.TryGetValue(wcid, out var piece) ? piece : null;
        };

        /// <summary>
        /// The mule the tourney and the live summon build for <paramref name="donor"/>: Plan, then BuildOffline (the live summon's own stamp).
        /// <paramref name="withPieces"/> false is the mule master builds, since the donor's pieces then resolve to nothing.
        /// </summary>
        internal FightingMule Mule(Weenie donor, bool withPieces, int level = 50, bool armed = true, MuleArchetype archetype = MuleArchetype.Melee, int[] spells = null)
        {
            FightingMule.AttackCycleOf = (_, _) => 2.0;

            var plan = FightingMule.Plan(9811, new MuleFormLook(donor.WeenieClassId, "x"), true, World(donor, withPieces), _ => 1.0f, _ => archetype, (a, f) => level,
                (d, a) => armed || spells != null ? new MuleFormCombat.Loadout(null, null, spells ?? Array.Empty<int>(), armed ? MuleWeaponKit.WeaponWcid : (uint?)null) : MuleFormCombat.Loadout.None);

            return FightingMule.BuildOffline(plan, new ObjectGuid(nextGuid++), level);
        }

        internal static string Snapshot(Weenie w)
        {
            string Dump<K, V>(IDictionary<K, V> d) => d == null ? "-" : string.Join(",", d.OrderBy(k => k.Key.ToString()).Select(k => $"{k.Key}={k.Value}"));

            return string.Join("|", Dump(w.PropertiesInt), Dump(w.PropertiesFloat), Dump(w.PropertiesBool), Dump(w.PropertiesDID), Dump(w.PropertiesSpellBook), $"emotes={w.PropertiesEmote?.Count ?? 0}/{w.PropertiesEmote?.Sum(e => e.PropertiesEmoteAction.Count) ?? 0}", w.WeenieType);
        }
    }

    /// <summary>
    /// Fighting Mules: a mule wears its donor's armor and clothing for the LOOK, never the power (owner ruling 2026-12-20). Each test builds the mule
    /// the way the tourney and the live summon do (FightingMule.Plan, then the spawn stamp) from weenies in the world cache, so the pieces are the
    /// very instances WearCosmeticPieces built and wore.
    /// </summary>
    [TestClass]
    public class FightingMuleCosmeticPiecesTests
    {
        [ClassInitialize]
        public static void Init(TestContext _) => FightingMuleTestKit.EnsureReady();

        [TestCleanup]
        public void Cleanup() => FightingMule.ResetSeams();

        private static readonly CombatBodyPart[] Parts =
        {
            CombatBodyPart.Head, CombatBodyPart.Chest, CombatBodyPart.Abdomen, CombatBodyPart.UpperArm, CombatBodyPart.LowerArm,
            CombatBodyPart.Hand, CombatBodyPart.UpperLeg, CombatBodyPart.LowerLeg, CombatBodyPart.Foot,
        };

        private static readonly DamageType[] Types =
        {
            DamageType.Slash, DamageType.Pierce, DamageType.Bludgeon, DamageType.Cold, DamageType.Fire, DamageType.Acid, DamageType.Electric, DamageType.Nether,
        };

        // ---- which rows are worn pieces ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_donors_body_pieces_are_carried_in_its_own_order_and_everything_else_is_left_behind()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor();

            var rows = Worn(kit, donor, 9811);

            CollectionAssert.AreEqual(new[] { CosmeticPieceKit.Helm, CosmeticPieceKit.Gauntlets, CosmeticPieceKit.Breastplate, CosmeticPieceKit.Shirt, CosmeticPieceKit.SecondShirt },
                rows.Select(r => r.WeenieClassId).ToArray(), "helm, gauntlets, breastplate and shirts: no cloak, ring, shield, loot, rolled row or piece without a look");
            Assert.IsTrue(rows.All(r => r.DestinationType == DestinationType.Wield), "a WieldTreasure row with no roll becomes a plain Wield row");
            Assert.AreEqual((sbyte)7, rows[0].Palette, "the donor's dye rides with the piece");
            Assert.AreEqual(0.4f, rows[0].Shade, 1e-6f, "and its shade");
            Assert.AreEqual(CosmeticPieceKit.AuthoredShade, rows[2].Shade, 1e-6f, "a WieldTreasure row keeps the weenie's own Shade, as a wild creature builds it (its row Shade is a probability)");
            Assert.IsFalse(rows.Any(r => r.WeenieClassId == CosmeticPieceKit.NoPriority), "a piece with no Underwear or Outerwear priority stays in the wild donor's pack, so it is not worn");
            Assert.IsFalse(rows.Any(r => donor.PropertiesCreateList.Contains(r)), "fresh rows, never the donor's own");
        }

        [TestMethod]
        public void A_shield_is_never_a_worn_piece_even_when_it_is_authored_as_clothing()
        {
            using var kit = new CosmeticPieceKit();

            Assert.IsFalse(MuleCosmeticPieces.IsWornPiece(kit.Pieces[CosmeticPieceKit.Shield]), "a Generic shield");

            var clothingShield = kit.Pieces[CosmeticPieceKit.Shield];
            clothingShield.WeenieType = WeenieType.Clothing;

            Assert.IsFalse(MuleCosmeticPieces.IsWornPiece(clothingShield), "a shield authored as Clothing still names the Shield slot, which is not a body slot");
            Assert.IsFalse(MuleCosmeticPieces.IsWornPiece(kit.Pieces[CosmeticPieceKit.Cloak]));
            Assert.IsFalse(MuleCosmeticPieces.IsWornPiece(kit.Pieces[CosmeticPieceKit.Ring]));
            Assert.IsFalse(MuleCosmeticPieces.IsWornPiece(kit.Pieces[CosmeticPieceKit.NoLook]));
            Assert.IsFalse(MuleCosmeticPieces.IsWornPiece(kit.Pieces[CosmeticPieceKit.NoPriority]), "ClothingPriority has no Underwear or Outerwear bit");
            Assert.IsTrue(MuleCosmeticPieces.IsWornPiece(kit.Pieces[CosmeticPieceKit.Helm]));
            Assert.IsFalse(MuleCosmeticPieces.IsWornPiece(null));
        }

        [TestMethod]
        public void A_donor_with_no_list_or_no_world_wears_nothing()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor();

            Assert.AreEqual(0, MuleCosmeticPieces.WornRows(null, kit.World(donor), 1, 1, null).Count);
            Assert.AreEqual(0, MuleCosmeticPieces.WornRows(new Weenie(), kit.World(donor), 1, 1, null).Count);
            Assert.AreEqual(0, MuleCosmeticPieces.WornRows(donor, null, 1, 1, null).Count);
            Assert.AreEqual(0, MuleCosmeticPieces.WornRows(donor, kit.World(donor, withPieces: false), 1, 1, null).Count);
        }

        // ---- the rolled outfit (owner ruling 2026-12-21) -----------------------------------------------------------------------------

        private static List<PropertiesCreateList> Worn(CosmeticPieceKit kit, Weenie donor, uint account, List<TreasureWielded> table = null) =>
            MuleCosmeticPieces.WornRows(donor, kit.World(donor), account, CosmeticPieceKit.DonorWcid, _ => table);

        private static string Wcids(IEnumerable<PropertiesCreateList> rows) => string.Join(",", rows.Select(r => r.WeenieClassId));

        /// <summary>A donor that rolls its torso in the create list and its legs in its table.</summary>
        private static (Weenie Donor, List<TreasureWielded> Table) Rolling() =>
            (CosmeticPieceKit.RollingDonor(CosmeticPieceKit.Rolled(CosmeticPieceKit.Breastplate, 0.5f, 3), CosmeticPieceKit.Rolled(CosmeticPieceKit.LooseCoat, 0.5f, 4)),
             new List<TreasureWielded>
             {
                 CosmeticPieceKit.Loot(CosmeticPieceKit.Leggings, 0.5f, true, palette: 9, shade: 0.7f),
                 CosmeticPieceKit.Loot(CosmeticPieceKit.Kilt, 0.5f, false),
             });

        [TestMethod]
        public void The_outfit_seed_and_its_stream_are_fixed_for_all_time()
        {
            // computed by an independent SplitMix64 (its seed-0 output checked against the published 0xE220A8397B1DCDAF): a change here
            // changes every player's mule outfit
            Assert.AreEqual(0xDC467C40495AC24CUL, MuleCosmeticPieces.OutfitSeed(9811, 910100, 0));
            Assert.AreEqual(0xA4D630DD95961625UL, MuleCosmeticPieces.OutfitSeed(9811, 910100, 1));

            var next = MuleCosmeticPieces.UnitStream(0xDC467C40495AC24CUL);

            Assert.AreEqual(0.14403961284947053, next(), 1e-15);
            Assert.AreEqual(0.8844144323124923, next(), 1e-15);
            Assert.AreEqual(0.8342887011818404, next(), 1e-15);
        }

        [TestMethod]
        public void One_account_and_form_always_rolls_the_same_outfit_and_accounts_differ()
        {
            using var kit = new CosmeticPieceKit();
            var (donor, table) = Rolling();
            var outfits = new HashSet<string>();

            for (uint account = 1; account <= 60; account++)
            {
                var first = Worn(kit, donor, account, table);

                Assert.AreEqual(Wcids(first), Wcids(Worn(kit, donor, account, table)), $"account {account}: the same summon after summon");
                Assert.AreEqual(2, first.Count, $"account {account}: one torso piece and one leg piece, {Wcids(first)}");
                Assert.IsTrue(first.All(r => r.DestinationType == DestinationType.Wield));
                outfits.Add(Wcids(first));

                foreach (var row in first.Where(r => r.WeenieClassId == CosmeticPieceKit.Leggings))
                {
                    Assert.AreEqual((sbyte)9, row.Palette, "the table row's dye");
                    Assert.AreEqual(0.7f, row.Shade, 1e-6f, "and its shade");
                }

                foreach (var row in first.Where(r => r.WeenieClassId == CosmeticPieceKit.Breastplate))
                {
                    Assert.AreEqual((sbyte)3, row.Palette);
                    Assert.AreEqual(CosmeticPieceKit.AuthoredShade, row.Shade, 1e-6f, "a rolled create-list row's Shade is a probability: the weenie's own shade is worn");
                }
            }

            Assert.AreEqual(4, outfits.Count, "both alternatives of both sources are reached: " + string.Join(" / ", outfits));

            // the form is in the seed too
            var byForm = Enumerable.Range(1, 60).Select(f => Wcids(MuleCosmeticPieces.WornRows(donor, kit.World(donor), 9811, (uint)f, _ => table))).Distinct().Count();
            Assert.IsTrue(byForm > 1, "the form wcid changes the roll");
        }

        [TestMethod]
        public void A_rolled_piece_never_takes_the_slot_of_a_piece_already_carried_and_the_fixed_rows_do_not_change()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.RollingDonor(CosmeticPieceKit.Fixed(CosmeticPieceKit.Breastplate), CosmeticPieceKit.Fixed(CosmeticPieceKit.Helm),
                CosmeticPieceKit.Rolled(CosmeticPieceKit.LooseCoat, 1.0f));
            var table = new List<TreasureWielded>
            {
                CosmeticPieceKit.Loot(CosmeticPieceKit.RolledHat, 1.0f, true),
                CosmeticPieceKit.Loot(CosmeticPieceKit.Leggings, 1.0f, true),
                CosmeticPieceKit.Loot(CosmeticPieceKit.Kilt, 1.0f, true),
            };

            var rows = Worn(kit, donor, 9811, table);

            Assert.AreEqual(Wcids(new[] { CosmeticPieceKit.Fixed(CosmeticPieceKit.Breastplate), CosmeticPieceKit.Fixed(CosmeticPieceKit.Helm), CosmeticPieceKit.Fixed(CosmeticPieceKit.Leggings) }),
                Wcids(rows), "the coat and the hat overlap fixed pieces, the kilt overlaps the leggings rolled before it");
        }

        [TestMethod]
        public void Shields_cloaks_and_pieces_with_no_look_are_left_in_the_table()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.RollingDonor();
            var table = new List<TreasureWielded>
            {
                CosmeticPieceKit.Loot(CosmeticPieceKit.Shield, 1.0f, true),
                CosmeticPieceKit.Loot(CosmeticPieceKit.Cloak, 1.0f, true),
                CosmeticPieceKit.Loot(CosmeticPieceKit.Ring, 1.0f, true),
                CosmeticPieceKit.Loot(CosmeticPieceKit.NoLook, 1.0f, true),
                CosmeticPieceKit.Loot(CosmeticPieceKit.NoPriority, 1.0f, true),
                CosmeticPieceKit.Loot(MuleWeaponKit.WeaponWcid, 1.0f, true),
            };

            Assert.AreEqual(0, Worn(kit, donor, 9811, table).Count, "a donor whose tables hold no wearable piece stays as it is");
        }

        [TestMethod]
        public void An_outfit_with_no_body_armor_is_rolled_again_with_the_next_seed()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.RollingDonor();
            var table = new List<TreasureWielded> { CosmeticPieceKit.Loot(CosmeticPieceKit.Breastplate, 0.3f, true) };

            var dressed = Enumerable.Range(1, 200).Count(a => Worn(kit, donor, (uint)a, table).Count == 1);

            // one roll dresses about 30 percent (60 of 200); eight rolls about 94 percent
            Assert.IsTrue(dressed >= 170, $"{dressed} of 200 accounts dressed");
            Assert.IsTrue(dressed < 200, $"the retry is bounded, so some account still rolls nothing eight times over: {dressed} of 200");
        }

        [TestMethod]
        public void A_hat_alone_is_rolled_again_but_kept_when_the_donor_has_nothing_more()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.RollingDonor();

            // a hat always, a breastplate rarely: the retry finds the breastplate for far more than one roll in ten
            var hatAndRareArmor = new List<TreasureWielded>
            {
                CosmeticPieceKit.Loot(CosmeticPieceKit.RolledHat, 1.0f, true),
                CosmeticPieceKit.Loot(CosmeticPieceKit.Breastplate, 0.1f, true),
            };
            var armored = Enumerable.Range(1, 200).Count(a => Worn(kit, donor, (uint)a, hatAndRareArmor).Any(r => r.WeenieClassId == CosmeticPieceKit.Breastplate));
            Assert.IsTrue(armored >= 80, $"a hat does not end the retry: {armored} of 200 armored (one roll gives about 20, eight about 114)");

            // only a hat, half the time: kept from whichever roll first produced it
            var hatOnly = new List<TreasureWielded> { CosmeticPieceKit.Loot(CosmeticPieceKit.RolledHat, 0.5f, true) };
            var hatted = Enumerable.Range(1, 200).Count(a => Worn(kit, donor, (uint)a, hatOnly).Count == 1);
            Assert.IsTrue(hatted >= 190, $"{hatted} of 200 wear the hat");
        }

        [TestMethod]
        public void The_table_walk_reads_sets_subsets_and_continuations_as_the_engine_does()
        {
            // golden, traced by hand through the pre-extraction GenerateWieldedTreasureSets
            var table = new List<TreasureWielded>
            {
                CosmeticPieceKit.Loot(1, 0.4f, true, subSet: true),
                CosmeticPieceKit.Loot(2, 1.0f, true),
                CosmeticPieceKit.Loot(3, 0.6f, false, continues: true),
            };

            (string Wins, int Draws) Walk(params double[] script)
            {
                var wins = new List<uint>();
                var draws = 0;
                WorldObject.WalkWieldedTreasureSets(table, () => script[draws++], item => wins.Add(item.WeenieClassId));
                return (string.Join(",", wins), draws);
            }

            Assert.AreEqual(("1,2", 4), Walk(0.9, 0.2, 0.9, 0.5), "row 1 wins its set, its subset rolls, the continuation is already won");
            Assert.AreEqual(("3", 3), Walk(0.9, 0.7, 0.9), "row 1 loses: its subset is walked and skipped, row 3 takes the rest of the set");
        }

        [TestMethod]
        public void The_create_list_selection_with_an_injected_source_reads_sets_as_the_engine_does()
        {
            // golden, traced by hand through the pre-extraction CreateListSelect (no drop rate modifier)
            var list = new List<PropertiesCreateList>
            {
                CosmeticPieceKit.Fixed(1), CosmeticPieceKit.Rolled(2, 0.5f), CosmeticPieceKit.Rolled(3, 0.5f),
                CosmeticPieceKit.Rolled(4, 0.3f), CosmeticPieceKit.Rolled(5, 0.7f),
            };

            (string Picked, int Draws) Select(params double[] script)
            {
                var draws = 0;
                var picked = Creature.CreateListSelect(list, () => script[draws++]);
                return (Wcids(picked), draws);
            }

            Assert.AreEqual(("1,3,4", 2), Select(0.7, 0.1));
            Assert.AreEqual(("1,2,5", 2), Select(0.2, 0.9));
        }

        [TestMethod]
        public void The_live_plan_dresses_the_mule_in_its_accounts_roll_and_the_rolled_pieces_are_inert()
        {
            using var kit = new CosmeticPieceKit();
            var (donor, table) = Rolling();
            kit.Table(table.ToArray());

            // Plan with no treasure delegate, as the live summon calls it: the table comes from the world database cache
            var mule = kit.Mule(donor, withPieces: true);
            var expected = Worn(kit, donor, 9811, table);

            Assert.AreEqual(2, expected.Count, "the control: this account rolls two pieces");
            CollectionAssert.AreEquivalent(expected.Select(r => r.WeenieClassId).ToArray(), mule.WornPieces.Select(p => p.WeenieClassId).ToArray(), "the mule wears them");

            foreach (var piece in mule.WornPieces)
            {
                Assert.AreEqual(0, piece.GetProperty(PropertyInt.ArmorLevel) ?? 0, $"{piece.Name}: look only");
                Assert.AreEqual(0, piece.Biota.GetKnownSpellsIds(piece.BiotaDatabaseLock).Count(), $"{piece.Name}: no spells");
            }

            Assert.AreEqual(MuleWeaponKit.WeaponWcid, mule.GetEquippedMeleeWeapon(true).WeenieClassId, "what it fights with is unchanged");
        }

        // ---- the plan ----------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_summon_plan_carries_the_pieces_beside_the_weenie_and_the_default_look_carries_none()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor();
            var expected = new[] { CosmeticPieceKit.Helm, CosmeticPieceKit.Gauntlets, CosmeticPieceKit.Breastplate, CosmeticPieceKit.Shirt, CosmeticPieceKit.SecondShirt };

            foreach (var archetype in new MuleArchetype?[] { MuleArchetype.Melee, MuleArchetype.MeleeCaster, MuleArchetype.Caster, MuleArchetype.Missile, MuleArchetype.MissileCaster, null })
            {
                var plan = FightingMule.Plan(9811, new MuleFormLook(CosmeticPieceKit.DonorWcid, "x"), true, kit.World(donor), _ => 1.0f, _ => archetype, (a, f) => 1,
                    (d, a) => MuleFormCombat.Loadout.None);

                CollectionAssert.AreEqual(expected, plan.WornRows.Select(r => r.WeenieClassId).ToArray(), archetype?.ToString() ?? "cannot fight");
                Assert.AreEqual(0, plan.Shaped.PropertiesCreateList.Count, "the constructor wears every create-list row itself, so the pieces are not in the weenie");
            }

            var none = FightingMule.Plan(9811, null, true, kit.World(donor), _ => 1.0f, _ => MuleArchetype.Melee, (a, f) => 1, (d, a) => MuleFormCombat.Loadout.None);
            Assert.AreEqual(0, none.WornRows.Count, "the default look wears nothing");

            var disabled = FightingMule.Plan(9811, new MuleFormLook(CosmeticPieceKit.DonorWcid, "x"), false, kit.World(donor), _ => 1.0f, _ => MuleArchetype.Melee, (a, f) => 1,
                (d, a) => MuleFormCombat.Loadout.None);
            Assert.AreEqual(0, disabled.WornRows.Count, "with forms switched off the mule keeps the default look");

            var armed = FightingMule.Plan(9811, new MuleFormLook(CosmeticPieceKit.DonorWcid, "x"), true, kit.World(donor), _ => 1.0f, _ => MuleArchetype.Melee, (a, f) => 1,
                (d, a) => new MuleFormCombat.Loadout(null, null, Array.Empty<int>(), MuleWeaponKit.WeaponWcid));
            CollectionAssert.AreEqual(new[] { MuleWeaponKit.WeaponWcid }, armed.Shaped.PropertiesCreateList.Select(r => r.WeenieClassId).ToArray(), "the weapon row is the only create-list row, as on master");
        }

        [TestMethod]
        public void A_shield_is_never_selected_even_when_the_donor_wields_one()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor();
            var plan = FightingMule.Plan(9811, new MuleFormLook(CosmeticPieceKit.DonorWcid, "x"), true, kit.World(donor), _ => 1.0f, _ => MuleArchetype.Melee, (a, f) => 1,
                (d, a) => MuleFormCombat.Loadout.None);

            Assert.IsTrue(donor.PropertiesCreateList.Any(r => r.WeenieClassId == CosmeticPieceKit.Shield), "the control: the donor does wield a shield");
            Assert.IsFalse(plan.WornRows.Any(r => r.WeenieClassId == CosmeticPieceKit.Shield));
        }

        // ---- the live mule -----------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_mule_wears_the_donors_pieces_for_the_look_and_keeps_its_weapon_and_an_empty_pack()
        {
            using var kit = new CosmeticPieceKit();
            var mule = kit.Mule(CosmeticPieceKit.Donor(), withPieces: true);

            CollectionAssert.AreEquivalent(new[] { CosmeticPieceKit.Helm, CosmeticPieceKit.Gauntlets, CosmeticPieceKit.Breastplate, CosmeticPieceKit.Shirt },
                mule.WornPieces.Select(p => p.WeenieClassId).ToArray(), "worn: one of each slot (the second shirt found its slot taken)");
            Assert.AreEqual(0, mule.Inventory.Count, "a mule holds no pack: the shirt it did not wear was destroyed");
            Assert.AreEqual(0.4f, (float)mule.WornPieces.Single(p => p.WeenieClassId == CosmeticPieceKit.Helm).Shade.Value, 1e-6f, "the helm wears its row's shade");
            Assert.AreEqual(CosmeticPieceKit.AuthoredShade, (float)mule.WornPieces.Single(p => p.WeenieClassId == CosmeticPieceKit.Breastplate).Shade.Value, 1e-6f, "the breastplate its own");
            Assert.IsNotNull(mule.GetEquippedMeleeWeapon(true), "its weapon is still in hand");
            Assert.AreEqual(MuleWeaponKit.WeaponWcid, mule.GetEquippedMeleeWeapon(true).WeenieClassId);
            Assert.IsNull(mule.GetEquippedShield(), "no shield");
            Assert.IsFalse(mule.EquippedObjects.Values.Any(i => i.WeenieClassId == CosmeticPieceKit.Cloak || i.WeenieClassId == CosmeticPieceKit.Ring || i.WeenieClassId == CosmeticPieceKit.Shield));
        }

        [TestMethod]
        public void Every_worn_piece_keeps_its_look_and_has_no_armor_no_spell_no_rating_and_no_value()
        {
            using var kit = new CosmeticPieceKit();
            var mule = kit.Mule(CosmeticPieceKit.Donor(), withPieces: true);

            Assert.AreEqual(4, mule.WornPieces.Count);

            foreach (var piece in mule.WornPieces)
            {
                var what = piece.Name;

                // the look
                Assert.AreEqual(0x10000A01u, piece.GetProperty(PropertyDataId.ClothingBase), what);
                Assert.AreNotEqual(0, piece.GetProperty(PropertyInt.ValidLocations) ?? 0, what);
                Assert.IsNotNull(piece.ClothingPriority, what);

                // the armor
                Assert.AreEqual(0, piece.GetProperty(PropertyInt.ArmorLevel) ?? 0, $"{what}: armor level");

                foreach (var p in Enum.GetValues(typeof(PropertyFloat)).Cast<PropertyFloat>().Where(p => p.ToString().StartsWith("ArmorModVs", StringComparison.Ordinal)))
                    Assert.IsFalse(piece.GetProperty(p).HasValue, $"{what}: {p}");

                // the magic
                Assert.AreEqual(0, piece.Biota.GetKnownSpellsIds(piece.BiotaDatabaseLock).Count(), $"{what}: spells");
                Assert.IsNull(piece.GetProperty(PropertyDataId.ProcSpell), $"{what}: proc");
                Assert.IsNull(piece.GetProperty(PropertyInt.ImbuedEffect), $"{what}: imbue");
                Assert.IsNull(piece.GetProperty(PropertyInt.EquipmentSetId), $"{what}: set bonus");
                Assert.IsNull(piece.GetProperty(PropertyInt.ItemSpellcraft), $"{what}: spellcraft");
                Assert.IsNull(piece.GetProperty(PropertyInt.ItemMaxMana), $"{what}: mana");
                Assert.IsNull(piece.GetProperty(PropertyFloat.ManaRate), $"{what}: mana drain");
                Assert.IsNull(piece.GetProperty(PropertyBool.IgnoreMagicArmor), $"{what}: bypass");
                Assert.IsTrue(piece.IsEnchantable, $"{what}: ResistMagic is gone, so the appraisal marks no asterisk");
                Assert.AreEqual(0, piece.Biota.PropertiesEmote?.Count ?? 0, $"{what}: emote sets");
                Assert.IsNull(piece.EmoteManager.GetEmoteSet(EmoteCategory.Wield), $"{what}: a Wield emote would run on the mule when the piece is worn");
                Assert.IsNull(piece.EmoteManager.GetEmoteSet(EmoteCategory.UnWield), $"{what}: UnWield");

                // ratings
                foreach (var p in new[] { PropertyInt.DamageRating, PropertyInt.DamageResistRating, PropertyInt.CritRating, PropertyInt.CritDamageRating, PropertyInt.GearMaxHealth, PropertyInt.GearDamage })
                    Assert.IsNull(piece.GetProperty(p), $"{what}: {p}");

                // value, burden, leaving the mule
                Assert.AreEqual(0, piece.GetProperty(PropertyInt.Value) ?? 0, $"{what}: value");
                Assert.AreEqual(0, piece.GetProperty(PropertyInt.EncumbranceVal) ?? 0, $"{what}: burden");
                Assert.AreEqual((int)BondedStatus.Destroy, piece.GetProperty(PropertyInt.Bonded), $"{what}: bonded");
                Assert.AreEqual((int)AttunedStatus.Attuned, piece.GetProperty(PropertyInt.Attuned), $"{what}: attuned");
                Assert.AreEqual(false, piece.GetProperty(PropertyBool.IsSellable), $"{what}: sellable");
                Assert.AreEqual(DestinationType.Undef, piece.DestinationType, $"{what}: destination");
            }
        }

        [TestMethod]
        public void The_mules_own_totals_are_what_they_are_without_the_pieces()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor();

            var with = kit.Mule(donor, withPieces: true);
            var without = kit.Mule(donor, withPieces: false);

            Assert.AreEqual(0, without.WornPieces.Count, "the control: master's mule wears nothing");
            Assert.AreEqual(without.Value ?? 0, with.Value ?? 0, "the pieces add no value to the mule");
            Assert.AreEqual(without.EncumbranceVal ?? 0, with.EncumbranceVal ?? 0, "or burden");
            Assert.AreEqual(without.Health.MaxValue, with.Health.MaxValue);
            Assert.AreEqual(without.Level, with.Level);
            Assert.AreEqual(0, with.Biota.PropertiesEnchantmentRegistry?.Count ?? 0, "nothing was cast on the mule");

            foreach (var rating in new[]
            {
                PropertyInt.DamageRating, PropertyInt.DamageResistRating, PropertyInt.CritRating, PropertyInt.CritDamageRating, PropertyInt.CritResistRating,
                PropertyInt.CritDamageResistRating, PropertyInt.GearMaxHealth, PropertyInt.GearDamage,
            })
                Assert.AreEqual(without.GetEquippedItemsRatingSum(rating), with.GetEquippedItemsRatingSum(rating), rating.ToString());
        }

        // ---- parity with master: body armor per part, the defender profile the sim reads ---------------------------------------------

        private static Dictionary<(CombatBodyPart, DamageType), float> ArmorPerPart(FightingMule mule)
        {
            var result = new Dictionary<(CombatBodyPart, DamageType), float>();

            foreach (var kvp in mule.Biota.PropertiesBodyPart.Where(k => Parts.Contains(k.Key)))
            {
                var part = new Creature_BodyPart(mule, kvp);
                var layers = part.GetArmorLayers(kvp.Key);

                foreach (var type in Types)
                    result[(kvp.Key, type)] = part.GetEffectiveArmorVsType(type, layers, null, null, 1.0f);
            }

            return result;
        }

        [TestMethod]
        public void Body_armor_per_part_and_type_is_exactly_what_master_builds_at_every_level()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor();

            foreach (var level in new[] { 1, 50, 150, 300 })
            {
                var with = kit.Mule(donor, true, level);
                var without = kit.Mule(donor, false, level);

                Assert.AreEqual(4, with.WornPieces.Count, $"level {level}: the control, the pieces are worn");

                var a = ArmorPerPart(with);
                var b = ArmorPerPart(without);

                Assert.AreEqual(Parts.Length * Types.Length, a.Count);
                Assert.IsTrue(a.Values.Any(v => v > 0), "the control: the mule has body armor to compare");

                foreach (var key in b.Keys)
                    Assert.AreEqual(b[key], a[key], $"level {level} {key}");
            }
        }

        [TestMethod]
        public void A_piece_that_kept_its_armor_would_change_the_numbers_so_the_comparison_discriminates()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor();
            var without = kit.Mule(donor, false);
            var raw = kit.Mule(donor, false);

            // the powered helm as the cached weenie authors it, worn as a raw piece: what a leak looks like
            var helm = ACE.Server.Factories.WorldObjectFactory.CreateNewWorldObject(CosmeticPieceKit.Helm);
            Assert.IsTrue(raw.TryEquipObject(helm, EquipMask.HeadWear));

            var baseline = ArmorPerPart(without);
            var leaked = ArmorPerPart(raw);

            Assert.AreNotEqual(baseline[(CombatBodyPart.Head, DamageType.Slash)], leaked[(CombatBodyPart.Head, DamageType.Slash)]);
            Assert.AreEqual(baseline[(CombatBodyPart.Hand, DamageType.Slash)], leaked[(CombatBodyPart.Hand, DamageType.Slash)], "the helm covers the head only");
        }

        [TestMethod]
        public void The_defender_profile_the_tourney_reads_is_identical_with_and_without_the_pieces()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor();

            // the defender profile reads the body part table of the base weenie's wcid, which the world cache would supply live
            Creature.SetBodyPartTable(FightingMule.CombatMuleWcid, new BodyPartTable(MuleWeaponKit.BaseWeenie()));

            try
            {
                foreach (var armed in new[] { true, false })
                {
                    var with = MonsterDefenderProfile.Build(kit.Mule(donor, true, 150, armed));
                    var without = MonsterDefenderProfile.Build(kit.Mule(donor, false, 150, armed));

                    Assert.AreEqual(without.MaxHealth, with.MaxHealth);
                    Assert.AreEqual(without.Level, with.Level);
                    Assert.AreEqual(without.Stance, with.Stance);
                    Assert.IsTrue(without.EffectiveArmorLevel.Count > 0 && without.EffectiveArmorLevel.Values.Any(v => v > 0), "the control: there is armor to compare");
                    Assert.AreEqual(without.EffectiveArmorLevel.Count, with.EffectiveArmorLevel.Count);

                    foreach (var kvp in without.EffectiveArmorLevel)
                        Assert.AreEqual(kvp.Value, with.EffectiveArmorLevel[kvp.Key], $"armed={armed} {kvp.Key.BodyPart} {kvp.Key.DamageType}");

                    foreach (var kvp in without.DefenseSkills)
                        Assert.AreEqual(kvp.Value, with.DefenseSkills[kvp.Key], kvp.Key.ToString());

                    foreach (var kvp in without.Resistance)
                        Assert.AreEqual(kvp.Value, with.Resistance[kvp.Key], kvp.Key.ToString());

                    foreach (var kvp in without.Shield)
                        Assert.AreEqual(kvp.Value, with.Shield[kvp.Key], $"shield {kvp.Key}");

                    foreach (var kvp in without.DamageResistRatingMod)
                        Assert.AreEqual(kvp.Value, with.DamageResistRatingMod[kvp.Key], kvp.Key.ToString());
                }
            }
            finally
            {
                var cache = (ConcurrentDictionary<uint, BodyPartTable>)typeof(Creature)
                    .GetField("BPTableCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null);

                cache.TryRemove(FightingMule.CombatMuleWcid, out _);
            }
        }

        [TestMethod]
        public void Re_leveling_a_worn_mule_keeps_the_pieces_inert_and_the_numbers_master_s()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor();
            var with = kit.Mule(donor, true, 20);
            var without = kit.Mule(donor, false, 20);
            var worn = with.WornPieces.Select(p => p.Guid.Full).OrderBy(g => g).ToArray();

            // both mules take the same re-level path, so the comparison isolates the pieces from whatever a re-level does to a mule's own armor
            foreach (var level in new[] { 75, 300, 5 })
            {
                with.ApplyLevel(level);
                without.ApplyLevel(level);

                CollectionAssert.AreEqual(worn, with.WornPieces.Select(p => p.Guid.Full).OrderBy(g => g).ToArray(), $"level {level}: the same pieces are still worn");
                Assert.IsTrue(with.WornPieces.All(p => (p.GetProperty(PropertyInt.ArmorLevel) ?? 0) == 0), $"level {level}");

                var a = ArmorPerPart(with);
                var b = ArmorPerPart(without);

                foreach (var key in b.Keys)
                    Assert.AreEqual(b[key], a[key], $"level {level} {key}");
            }
        }

        [TestMethod]
        public void A_mule_leveled_step_by_step_from_1_to_300_equals_a_fresh_mule_at_every_level()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor();
            var mule = kit.Mule(donor, true, 1);
            var drifted = new List<string>();
            var worst = (Gap: 0.0, Description: "none");
            var worstLevel = 0;
            var kinds = new SortedSet<string>(StringComparer.Ordinal);

            for (var level = 2; level <= 300; level++)
            {
                mule.ApplyLevel(level);

                var fresh = FightingMuleStampFingerprint.Of(kit.Mule(donor, true, level));
                var releveled = FightingMuleStampFingerprint.Of(mule);
                var differences = FightingMuleStampFingerprint.Differences(fresh, releveled, 3);

                if (differences.Count == 0)
                    continue;

                drifted.Add($"level {level}: {string.Join("; ", differences)}");

                // which KINDS of value drifted (the part, skill or attribute name folded out), so a restamp that compounds something else shows up by name
                kinds.UnionWith(FightingMuleStampFingerprint.DifferingKinds(fresh, releveled));

                var gap = FightingMuleStampFingerprint.WorstGap(fresh, releveled);

                if (gap.Gap > worst.Gap)
                {
                    worst = gap;
                    worstLevel = level;
                }
            }

            Assert.AreEqual(0, drifted.Count, $"{drifted.Count} of 299 steps differ from a fresh mule; worst gap {worst.Gap} at level {worstLevel} ({worst.Description}); drifted kinds: {string.Join(", ", kinds)}; first: {drifted.FirstOrDefault()}");
        }

        [TestMethod]
        public void A_caster_and_a_melee_caster_leveled_step_by_step_equal_a_fresh_mule_at_every_level()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor();
            var spells = new[] { (int)SpellId.FlameBolt3, (int)SpellId.FrostBolt3, (int)SpellId.AcidStream3 };

            foreach (var archetype in new[] { MuleArchetype.Caster, MuleArchetype.MeleeCaster })
            {
                var mule = kit.Mule(donor, true, 1, archetype == MuleArchetype.MeleeCaster, archetype, spells);
                Assert.IsTrue(mule.Biota.PropertiesSpellBook?.Count > 0, $"{archetype}: the control, the mule has a spell book to restamp");

                foreach (var level in Enumerable.Range(2, 299))
                {
                    mule.ApplyLevel(level);

                    var fresh = FightingMuleStampFingerprint.Of(kit.Mule(donor, true, level, archetype == MuleArchetype.MeleeCaster, archetype, spells));
                    var releveled = FightingMuleStampFingerprint.Of(mule);

                    Assert.AreEqual(0, FightingMuleStampFingerprint.Differences(fresh, releveled).Count,
                        $"{archetype} level {level}: worst gap {FightingMuleStampFingerprint.WorstGap(fresh, releveled)}; {string.Join("; ", FightingMuleStampFingerprint.Differences(fresh, releveled, 3))}");
                }
            }
        }

        [TestMethod]
        public void A_donor_with_several_damaging_parts_keeps_every_part_s_damage_equal_to_a_fresh_mule_at_every_level()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor();

            // damage is scaled by each part's share of the donor's largest, like armor: the one damaging part of the default donor is always its own maximum and cannot drift
            donor.PropertiesBodyPart[CombatBodyPart.Foot] = FightingMuleTestKit.Part(97, 440);
            donor.PropertiesBodyPart[CombatBodyPart.Chest] = FightingMuleTestKit.Part(41, 600);
            donor.PropertiesBodyPart[CombatBodyPart.Head] = FightingMuleTestKit.Part(13, 450);

            var mule = kit.Mule(donor, true, 1);
            var drifted = new List<string>();
            var kinds = new SortedSet<string>(StringComparer.Ordinal);

            for (var level = 2; level <= 300; level++)
            {
                mule.ApplyLevel(level);

                var fresh = FightingMuleStampFingerprint.Of(kit.Mule(donor, true, level));
                var releveled = FightingMuleStampFingerprint.Of(mule);
                var differences = FightingMuleStampFingerprint.Differences(fresh, releveled, 3);

                if (differences.Count == 0)
                    continue;

                drifted.Add($"level {level}: {string.Join("; ", differences)}");
                kinds.UnionWith(FightingMuleStampFingerprint.DifferingKinds(fresh, releveled));
            }

            Assert.AreEqual(0, drifted.Count, $"{drifted.Count} of 299 steps differ from a fresh mule; drifted kinds: {string.Join(", ", kinds)}; first: {drifted.FirstOrDefault()}");
            Assert.IsTrue(mule.Biota.PropertiesBodyPart.Values.Count(p => p.DVal > 0) >= 3, "the control: several parts carry damage, so there is damage to compare");
        }

        [TestMethod]
        public void A_body_part_table_read_before_a_re_level_is_unchanged_after_it()
        {
            using var kit = new CosmeticPieceKit();
            var mule = kit.Mule(CosmeticPieceKit.Donor(), true, 20);

            var before = mule.Biota.PropertiesBodyPart;
            var parts = before.Values.ToList();
            string Snapshot(IEnumerable<PropertiesBodyPart> p) => string.Join("|", p.Select(x => $"{x.DVal}/{x.BaseArmor}/{x.DVar:R}"));
            var snapshot = Snapshot(parts);

            mule.ApplyLevel(200);

            Assert.AreNotSame(before, mule.Biota.PropertiesBodyPart, "a restamp publishes a new table");
            Assert.AreEqual(snapshot, Snapshot(parts), "the table (and every part) a reader already holds is never written after it was published");
            Assert.AreEqual(snapshot, Snapshot(before.Values), "the held table still has the same parts");
            Assert.AreNotEqual(snapshot, Snapshot(mule.Biota.PropertiesBodyPart.Values), "control: the new table carries the level 200 numbers");
        }

        [TestMethod]
        public void A_mule_leveled_from_20_to_75_equals_a_fresh_75_and_back_down_equals_a_fresh_20_whether_or_not_it_wears_pieces()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor();

            foreach (var withPieces in new[] { true, false })
            {
                var mule = kit.Mule(donor, withPieces, 20);

                foreach (var level in new[] { 75, 20, 300, 75, 1, 150 })
                {
                    mule.ApplyLevel(level);

                    var fresh = FightingMuleStampFingerprint.Of(kit.Mule(donor, withPieces, level));
                    var releveled = FightingMuleStampFingerprint.Of(mule);

                    Assert.AreEqual(0, FightingMuleStampFingerprint.Differences(fresh, releveled).Count,
                        $"pieces={withPieces} level {level}: {string.Join("; ", FightingMuleStampFingerprint.Differences(fresh, releveled))}");
                }
            }
        }

        // ---- the cached weenies, instances, drops ------------------------------------------------------------------------------------

        [TestMethod]
        public void The_cached_piece_weenies_the_donor_and_the_base_are_never_written_and_each_mule_wears_its_own_instances()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor();
            var before = kit.Pieces.ToDictionary(k => k.Key, k => CosmeticPieceKit.Snapshot(k.Value));
            var donorBefore = donor.PropertiesCreateList.Select(r => (r.WeenieClassId, r.DestinationType, r.Shade, r.Palette)).ToArray();

            var first = kit.Mule(donor, true);
            var second = kit.Mule(donor, true);

            foreach (var kvp in kit.Pieces)
                Assert.AreEqual(before[kvp.Key], CosmeticPieceKit.Snapshot(kvp.Value), $"cached weenie {kvp.Key}");

            Assert.AreEqual(AuthoredAlOf(kit, CosmeticPieceKit.Helm), CosmeticPieceKit.AuthoredAl, "the control: the cached helm still has its armor");
            CollectionAssert.AreEqual(donorBefore, donor.PropertiesCreateList.Select(r => (r.WeenieClassId, r.DestinationType, r.Shade, r.Palette)).ToArray());

            var a = first.WornPieces.Select(p => p.Guid.Full).ToHashSet();
            var b = second.WornPieces.Select(p => p.Guid.Full).ToHashSet();

            Assert.AreEqual(4, a.Count);
            Assert.IsFalse(a.Overlaps(b), "each mule wears its own objects");
        }

        private static int AuthoredAlOf(CosmeticPieceKit kit, uint wcid) => kit.Pieces[wcid].PropertiesInt[PropertyInt.ArmorLevel];

        [TestMethod]
        public void A_piece_whose_slot_is_taken_is_destroyed_and_never_left_in_a_pack()
        {
            using var kit = new CosmeticPieceKit();
            var donor = CosmeticPieceKit.Donor(withExtras: false);
            donor.PropertiesCreateList.Add(new PropertiesCreateList { DestinationType = DestinationType.Wield, WeenieClassId = CosmeticPieceKit.SecondShirt, StackSize = -1 });

            var mule = kit.Mule(donor, true);

            Assert.AreEqual(4, mule.WornPieces.Count, "one shirt is worn");
            Assert.AreEqual(0, mule.Inventory.Count, "the other is not kept");
        }

        [TestMethod]
        public void No_worn_piece_can_reach_a_corpse_or_the_ground()
        {
            using var kit = new CosmeticPieceKit();
            var mule = kit.Mule(CosmeticPieceKit.Donor(), true);

            Assert.IsTrue(mule.NoCorpse);
            Assert.AreEqual(4, mule.WornPieces.Count);

            // the selection Creature.GenerateTreasure makes (the real function, WieldedTreasureToDrop), under either setting of creatures_drop_createlist_wield
            foreach (var dropFlags in new[] { DestinationType.WieldTreasure, DestinationType.Treasure })
                Assert.AreEqual(0, Creature.WieldedTreasureToDrop(mule, dropFlags).Count(i => i is Clothing), dropFlags.ToString());

            Assert.IsTrue(mule.WornPieces.All(p => p.Bonded == BondedStatus.Destroy && p.DestinationType == DestinationType.Undef));

            // each half of the guard is load-bearing alone: a piece that kept either one is selected anyway
            var helm = mule.WornPieces.First(p => p.WeenieClassId == CosmeticPieceKit.Helm);

            try
            {
                helm.DestinationType = DestinationType.WieldTreasure;
                Assert.AreEqual(0, Creature.WieldedTreasureToDrop(mule, DestinationType.WieldTreasure).Count, "Bonded Destroy alone keeps it off the corpse");

                helm.SetProperty(PropertyInt.Bonded, 0);
                CollectionAssert.AreEqual(new[] { helm }, Creature.WieldedTreasureToDrop(mule, DestinationType.WieldTreasure), "the control: wielded treasure that is not Bonded Destroy IS dropped");

                helm.DestinationType = DestinationType.Undef;
                Assert.AreEqual(0, Creature.WieldedTreasureToDrop(mule, DestinationType.WieldTreasure).Count, "no destination alone keeps it off the corpse");
            }
            finally
            {
                helm.SetProperty(PropertyInt.Bonded, (int)BondedStatus.Destroy);
                helm.DestinationType = DestinationType.Undef;
            }

            var death = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Death.cs");
            Assert.IsTrue(Regex.IsMatch(PooledLootSourceText.MethodBody(death, "private List<WorldObject> GenerateTreasure(DamageHistoryInfo killer, Corpse corpse)"),
                @"foreach \(var item in WieldedTreasureToDrop\(this, dropFlags\)\)"), "GenerateTreasure still moves exactly what that function selects");
        }

        [TestMethod]
        public void Destroying_the_mule_destroys_every_piece_it_wears()
        {
            using var kit = new CosmeticPieceKit();
            var mule = kit.Mule(CosmeticPieceKit.Donor(), true);
            var pieces = mule.WornPieces;

            Assert.AreEqual(4, pieces.Count);
            Assert.IsTrue(pieces.All(p => !p.IsDestroyed), "the control: not destroyed while worn");

            mule.Destroy();

            Assert.IsTrue(pieces.All(p => p.IsDestroyed), "a piece does not outlive the mule that wore it");
        }

        // ---- the wiring --------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_spawn_stamp_wears_the_plans_pieces_and_the_live_summon_hands_them_over()
        {
            var fm = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs");

            Assert.IsTrue(Regex.IsMatch(fm, @"WearCosmeticPieces\(wornRows\);\s*[\s\S]{0,1500}ApplyLevel\(level\);"), "the stamp wears the pieces before the level stamp");
            Assert.IsTrue(Regex.IsMatch(fm, @"mule\.StampForCombat\(plan\.Archetype,\s*plan\.LookWcid,\s*level \?\? plan\.Level,\s*null,\s*plan\.WornRows\)"), "the offline build (the tourney) wears them too");
            Assert.IsTrue(Regex.IsMatch(fm, @"mule\.InitAsCombatMule\(owner,\s*archetype,\s*formWcid,\s*level,\s*wornRows\)"), "the live spawn passes them on");
            Assert.IsTrue(Regex.IsMatch(fm, @"WornRows\s*=\s*MuleCosmeticPieces\.WornRows\(donor,\s*id\s*=>\s*getWeenie\(id\),\s*accountId,\s*lookWcid,"), "the plan reads the donor's pieces through its own world, seeded by account and look");

            var player = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_FightingMule.cs");
            Assert.IsTrue(Regex.IsMatch(player, @"FightingMule\.Spawn\(this,\s*plan\.Shaped,\s*plan\.Archetype,\s*plan\.LookWcid,\s*plan\.Level,\s*plan\.WornRows\)"), "the live summon names the plan's pieces");

            var pieces = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule_CosmeticPieces.cs");
            Assert.IsTrue(Regex.IsMatch(pieces, @"NeutralizeCosmeticPiece\(piece\);[\s\S]{0,300}TryEquipObject\(piece,\s*slots\)"), "each piece is made inert BEFORE it is worn");
        }
    }
}
