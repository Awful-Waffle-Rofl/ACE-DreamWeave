using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.DatLoader.Entity;
using ACE.DatLoader.FileTypes;
using ACE.Server.CombatSimulator;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Factories.Tables;
using ACE.Server.ThreadDungeons;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, debuff-only hybrids (owner ruling 2026-12-20: "the hybrid casters ... cast imperil/vulnerability for their given attack
    /// element"): a donor that swings or shoots and casts only an elemental Vulnerability or an Imperil-class spell is a MeleeCaster or
    /// MissileCaster. Classification and the 5 percent cut over the debuffs, the book (the Vulnerability of the element it STRIKES with, the
    /// Imperil, the donor's own chances, the level's tier), and the tourney sim (a Vulnerability and an Imperil on PHYSICAL hits, expiry, the
    /// selector's skip).
    /// </summary>
    [TestClass]
    public class MuleDebuffHybridTests
    {
        private const uint DonorWcid = 99101;
        private const uint DonorMotion = 0x09000F11;
        private const uint DonorCombat = 0x30000F11;
        private const uint BowWcid = 41101;
        private const uint SlashSword = 41102;
        private const uint FireSword = 41103;
        private const uint ThrustSword = 41104;
        private const uint HarmlessSword = 41105;

        private const int Weakness = 3001;
        private const int Buff = 3002;
        private const int FireBolt = 3003;

        private static readonly int FireVuln = (int)SpellLevelProgression.FireVulnerabilityOther[5];
        private static readonly int ColdVuln = (int)SpellLevelProgression.ColdVulnerabilityOther[2];
        private static readonly int BladeVuln = (int)SpellLevelProgression.BladeVulnerabilityOther[4];
        private static readonly int Imperil = (int)SpellLevelProgression.ImperilOther[6];
        private static readonly int ImperilLow = (int)SpellLevelProgression.ImperilOther[1];

        private static readonly uint ReadyKey = (uint)MotionCommand.Ready & 0xFFFFFF;

        private Func<uint, Weenie> oldWeenieOf;
        private Func<int, bool> oldOffensive;
        private Func<int, MonsterSpellShape?> oldShape;
        private Func<int, int> oldTierOf;
        private Func<MotionTable, MotionStance, MotionCommand, IReadOnlyList<uint>> oldHooks;
        private Func<Weenie, IReadOnlyList<(double Weight, uint? Part)>> oldSwings;

        [TestInitialize]
        public void Setup()
        {
            oldWeenieOf = MuleFormCombat.WeenieOf;
            oldOffensive = MuleFormCombat.IsOffensiveSpell;
            oldShape = MuleFormCombat.DebuffShapeOf;
            oldTierOf = MuleFormCombat.TierOfSpell;
            oldHooks = MuleFormCombat.AttackHookPartsOf;
            oldSwings = MuleFormCombat.BodySwingsOf;
            MuleFormCombat.BodySwingsOf = _ => null;

            MuleFormCombat.WeenieOf = wcid => Items.TryGetValue(wcid, out var w) ? w : null;
            MuleFormCombat.IsOffensiveSpell = id => id == FireBolt;
            MuleFormCombat.TierOfSpell = id => id == FireBolt ? 1 : DungeonSpellTier.TierOf(id);
            MuleFormCombat.DebuffShapeOf = ShapeOf;

            // no world database: no spell prices a damage bolt, and nothing counts as an unreadable fact
            MuleCasterBook.DamageFactsOf = _ => null;
        }

        [TestCleanup]
        public void Cleanup()
        {
            MuleFormCombat.WeenieOf = oldWeenieOf;
            MuleFormCombat.IsOffensiveSpell = oldOffensive;
            MuleFormCombat.DebuffShapeOf = oldShape;
            MuleFormCombat.TierOfSpell = oldTierOf;
            MuleFormCombat.AttackHookPartsOf = oldHooks;
            MuleFormCombat.BodySwingsOf = oldSwings;
            MuleCasterBook.ResetSeams();
            MuleCasterBook.ResetFactsUnavailable();
        }

        /// <summary>The shapes the live seam reads off a spell row: a Vulnerability of its ladder's element, an Imperil, a Weakness (an attribute debuff), and nothing for a buff.</summary>
        private static MonsterSpellShape? ShapeOf(int id)
        {
            if (MuleCasterBook.IsVulnerability(id, out var element))
                return new MonsterSpellShape(DamageType.Undef, element, 2.5f, false);

            if (MuleCasterBook.IsImperil(id))
                return new MonsterSpellShape(DamageType.Undef, DamageType.Undef, 0.0f, true);

            if (id == Weakness)
                return new MonsterSpellShape(DamageType.Undef, DamageType.Undef, 0.0f, false, true);

            return null;
        }

        // ---- fakes --------------------------------------------------------------------------------------------------------------

        private static Weenie Item(WeenieType type, CombatStyle style = CombatStyle.Undef, DamageType damageType = DamageType.Undef, AttackType attack = AttackType.Undef) => new Weenie
        {
            WeenieType = type,
            PropertiesInt = new Dictionary<PropertyInt, int>
            {
                [PropertyInt.DefaultCombatStyle] = (int)style,
                [PropertyInt.DamageType] = (int)damageType,
                [PropertyInt.AttackType] = (int)attack,
            },
        };

        private static Weenie Sword(DamageType damageType, AttackType attack = AttackType.Undef)
        {
            var sword = Item(WeenieType.MeleeWeapon, CombatStyle.OneHanded, damageType, attack);
            sword.PropertiesInt[PropertyInt.Damage] = 20;
            sword.PropertiesInt[PropertyInt.ValidLocations] = (int)EquipMask.MeleeWeapon;
            return sword;
        }

        private static readonly Dictionary<uint, Weenie> Items = new Dictionary<uint, Weenie>
        {
            [BowWcid] = Item(WeenieType.MissileLauncher, CombatStyle.Bow),
            [SlashSword] = Sword(DamageType.Slash | DamageType.Pierce, AttackType.Slash | AttackType.Thrust),
            [FireSword] = Sword(DamageType.Fire),
            [ThrustSword] = Sword(DamageType.Slash | DamageType.Pierce, AttackType.Thrust | AttackType.DoubleThrust),
            [HarmlessSword] = Item(WeenieType.MeleeWeapon, CombatStyle.OneHanded, DamageType.Slash),

            // the fixed launcher and ammunition a missile mule is handed: every retail ammunition is Pierce
            [306] = Item(WeenieType.MissileLauncher, CombatStyle.Bow),
            [300] = Item(WeenieType.Ammunition, damageType: DamageType.Pierce),

            // an ammunition that is not Pierce: only a book that reads the FIXED ammo it is handed, and not a second mapping of the launcher, names its element
            [302] = Item(WeenieType.Ammunition, damageType: DamageType.Fire),
        };

        private static Weenie Donor(params (int Spell, float Raw)[] book) => new Weenie
        {
            WeenieClassId = DonorWcid,
            WeenieType = WeenieType.Creature,
            PropertiesDID = new Dictionary<PropertyDataId, uint> { [PropertyDataId.MotionTable] = DonorMotion, [PropertyDataId.CombatTable] = DonorCombat },
            PropertiesCreateList = new List<PropertiesCreateList>(),
            PropertiesSpellBook = book.ToDictionary(b => b.Spell, b => b.Raw),
        };

        private static MotionTable MotionWith(params MotionStance[] stances)
        {
            var table = new MotionTable();

            foreach (var stance in stances)
                table.Links[(uint)stance << 16 | ReadyKey] = new Dictionary<uint, MotionData>();

            return table;
        }

        private static CombatManeuverTable CombatWith(params MotionStance[] stances)
        {
            var table = new CombatManeuverTable { Stances = new Dictionary<MotionStance, CombatManeuverTable.AttackHeights>() };

            foreach (var stance in stances)
                table.Stances[stance] = new CombatManeuverTable.AttackHeights();

            return table;
        }

        private static readonly MotionTable HandMotion = MotionWith(MotionStance.HandCombat, MotionStance.SwordCombat);
        private static readonly CombatManeuverTable HandCombat = CombatWith(MotionStance.HandCombat, MotionStance.SwordCombat);

        private static IDictionary<CombatBodyPart, PropertiesBodyPart> Body(DamageType type = DamageType.Bludgeon, int dval = 40) =>
            new Dictionary<CombatBodyPart, PropertiesBodyPart> { [CombatBodyPart.Head] = new PropertiesBodyPart { DType = type, DVal = dval, DVar = 0.4f } };

        private static MuleArchetype? Classify(Weenie donor) =>
            MuleFormCombat.Classify(donor, id => id == DonorMotion ? HandMotion : null, id => id == DonorCombat ? HandCombat : null, _ => Array.Empty<uint>());

        private static PropertiesCreateList Wield(uint wcid) => new PropertiesCreateList { WeenieClassId = wcid, DestinationType = DestinationType.Wield };

        // 2.10 is the monster encoding of a 10 percent roll
        private static Weenie HittingDonor(params (int Spell, float Raw)[] book)
        {
            var donor = Donor(book);
            donor.PropertiesBodyPart = Body();
            return donor;
        }

        // ---- classification -----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_donor_that_hits_and_casts_only_a_vulnerability_is_a_MeleeCaster_and_one_that_shoots_is_a_MissileCaster()
        {
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(HittingDonor((FireVuln, 2.10f))), "a hitting body part");

            var armed = Donor((FireVuln, 2.10f));
            armed.PropertiesBodyPart = Body(dval: 0);
            armed.PropertiesCreateList.Add(Wield(SlashSword));
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(armed), "a usable melee weapon with a harmless body");

            var archer = Donor((FireVuln, 2.10f));
            archer.PropertiesCreateList.Add(Wield(BowWcid));
            Assert.AreEqual(MuleArchetype.MissileCaster, Classify(archer), "a launcher, and it beats a melee body");

            archer.PropertiesBodyPart = Body();
            Assert.AreEqual(MuleArchetype.MissileCaster, Classify(archer));
        }

        [TestMethod]
        public void A_donor_that_casts_only_an_imperil_is_a_hybrid_too_and_an_attribute_debuff_or_a_buff_is_not_a_debuff()
        {
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(HittingDonor((Imperil, 2.10f))));

            var archer = Donor((Imperil, 2.10f));
            archer.PropertiesCreateList.Add(Wield(BowWcid));
            Assert.AreEqual(MuleArchetype.MissileCaster, Classify(archer));

            // controls: a Weakness (an attribute debuff) and a buff are no Vulnerability and no Imperil
            Assert.AreEqual(MuleArchetype.Melee, Classify(HittingDonor((Weakness, 2.50f))), "Weakness");
            Assert.AreEqual(MuleArchetype.Melee, Classify(HittingDonor((Buff, 2.50f))), "a buff");

            var weakArcher = Donor((Weakness, 2.50f));
            weakArcher.PropertiesCreateList.Add(Wield(BowWcid));
            Assert.AreEqual(MuleArchetype.Missile, Classify(weakArcher));
        }

        [TestMethod]
        public void A_debuff_donor_with_no_physical_attack_or_that_never_swings_is_not_a_hybrid()
        {
            // a stance and nothing that hits (the damage hybrids' own test): the improvised Melee fighter it is today
            Assert.AreEqual(MuleArchetype.Melee, Classify(Donor((FireVuln, 2.50f))));

            var harmless = Donor((FireVuln, 2.50f));
            harmless.PropertiesBodyPart = Body(dval: 0);
            harmless.PropertiesCreateList.Add(Wield(HarmlessSword));
            Assert.AreEqual(MuleArchetype.Melee, Classify(harmless), "a sword that does no damage");

            var castOnly = HittingDonor((FireVuln, 2.50f));
            castOnly.PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.AiCastOnly] = true };
            Assert.AreEqual(MuleArchetype.Melee, Classify(castOnly), "a cast-only donor never swings");
        }

        [TestMethod]
        public void The_cut_is_five_percent_over_the_debuffs_the_mule_will_cast()
        {
            var melee = HittingDonor((FireVuln, 2.049f));
            Assert.AreEqual(MuleArchetype.Melee, Classify(melee), "4.9 percent: the Vulnerability is dropped, it fights as the Melee fighter it is the rest of the time");

            melee.PropertiesSpellBook[FireVuln] = 2.05f;
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(melee), "exactly 5 percent is in (the float slack, as for a damage hybrid)");

            // the total is the union over both classes: two 3 percent debuffs fire 5.9 percent of the time
            var both = HittingDonor((FireVuln, 2.03f), (Imperil, 2.03f));
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(both));

            var archer = Donor((Imperil, 2.03f));
            archer.PropertiesCreateList.Add(Wield(BowWcid));
            Assert.AreEqual(MuleArchetype.Missile, Classify(archer), "3 percent: a plain archer");

            archer.PropertiesSpellBook[Imperil] = 2.06f;
            Assert.AreEqual(MuleArchetype.MissileCaster, Classify(archer));

            // a Vulnerability of ANOTHER element still counts: the mule casts the one matching its attack, at the donor's chance
            var mismatched = HittingDonor((ColdVuln, 2.20f));
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(mismatched));
        }

        [TestMethod]
        public void A_vulnerability_with_no_ladder_for_the_element_it_strikes_with_casts_nothing_unless_an_imperil_backs_it()
        {
            // a Nether body has no Vulnerability ladder
            var nether = Donor((FireVuln, 2.50f));
            nether.PropertiesBodyPart = Body(DamageType.Nether);
            Assert.AreEqual(MuleArchetype.Melee, Classify(nether), "no entry the mule can cast");

            var backed = Donor((FireVuln, 2.04f), (Imperil, 2.03f));
            backed.PropertiesBodyPart = Body(DamageType.Nether);
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(backed), "the Imperil carries the Vulnerability's chance too: 1 - 0.96 x 0.97 = 6.9 percent");
        }

        [TestMethod]
        public void A_donor_with_a_damaging_spell_keeps_the_damage_hybrid_rules_whatever_debuffs_it_carries()
        {
            // 1.5 percent of fire bolt, and a 40 percent Vulnerability: the damage rule decides (the bolt is below the cut), as it did before
            var donor = HittingDonor((FireBolt, 1.5f), (FireVuln, 2.40f));
            Assert.AreEqual(MuleArchetype.Melee, Classify(donor));

            donor.PropertiesSpellBook[FireBolt] = 2.30f;
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(donor));

            // and its book is the damage hybrid's (no debuff-only book is built for it)
            var shaped = FightingMuleWeenie.Shape(Base(), donor, MuleArchetype.MeleeCaster, null, null, MuleFormCombat.OffensiveSpells(donor));
            Assert.IsTrue(shaped.PropertiesSpellBook.ContainsKey(FireBolt));
        }

        // ---- the book -----------------------------------------------------------------------------------------------------------

        private static Weenie Base() => new Weenie
        {
            WeenieClassId = 1003160,
            WeenieType = WeenieType.Creature,
            PropertiesBodyPart = Body(),
        };

        private static IDictionary<int, float> BookOf(Weenie donor, MuleArchetype archetype, uint? launcher = null, uint? weapon = null) =>
            FightingMuleWeenie.Shape(Base(), donor, archetype, launcher, launcher.HasValue ? 300u : (uint?)null, Array.Empty<int>(), weapon).PropertiesSpellBook;

        private static IEnumerable<DamageType> VulnElements(IDictionary<int, float> book) =>
            book.Keys.Where(k => MuleCasterBook.IsVulnerability(k, out _)).Select(k => { MuleCasterBook.IsVulnerability(k, out var e); return e; }).ToList();

        [TestMethod]
        public void The_book_carries_the_vulnerability_of_the_weapons_element_not_the_donors()
        {
            // the donor knows Fire Vulnerability; it strikes with a Slash sword, so the mule casts Blade Vulnerability, at the donor's chance
            var armed = Donor((FireVuln, 2.20f));
            armed.PropertiesBodyPart = Body(DamageType.Bludgeon);
            var book = BookOf(armed, MuleArchetype.MeleeCaster, weapon: SlashSword);

            CollectionAssert.AreEqual(new[] { DamageType.Slash }, VulnElements(book).ToArray(), "Slash|Pierce reads as Slash for a monster swing");
            Assert.AreEqual(0.20, MuleSpellBook.ChanceOf(book.Single().Value), 1e-6, "the donor's own chance");

            var fire = BookOf(Donor((ColdVuln, 2.20f)), MuleArchetype.MeleeCaster, weapon: FireSword);
            CollectionAssert.AreEqual(new[] { DamageType.Fire }, VulnElements(fire).ToArray());

            // a sword that only thrusts strikes Pierce
            var thrust = BookOf(Donor((FireVuln, 2.20f)), MuleArchetype.MeleeCaster, weapon: ThrustSword);
            CollectionAssert.AreEqual(new[] { DamageType.Pierce }, VulnElements(thrust).ToArray());
        }

        [TestMethod]
        public void With_no_weapon_the_book_follows_the_body_parts_most_common_type_and_a_launcher_strikes_Pierce()
        {
            var body = Donor((FireVuln, 2.20f));
            body.PropertiesBodyPart = new Dictionary<CombatBodyPart, PropertiesBodyPart>
            {
                [CombatBodyPart.Head] = new PropertiesBodyPart { DType = DamageType.Pierce, DVal = 10 },
                [CombatBodyPart.Chest] = new PropertiesBodyPart { DType = DamageType.Pierce, DVal = 10 },
                [CombatBodyPart.UpperArm] = new PropertiesBodyPart { DType = DamageType.Bludgeon, DVal = 90 },
                [CombatBodyPart.Breath] = new PropertiesBodyPart { DType = DamageType.Fire, DVal = 90 },
                [CombatBodyPart.UpperLeg] = new PropertiesBodyPart { DType = DamageType.Cold, DVal = 0 },
            };

            CollectionAssert.AreEqual(new[] { DamageType.Pierce }, VulnElements(BookOf(body, MuleArchetype.MeleeCaster)).ToArray(), "two parts against one: the swing draws a part uniformly, not by damage; Breath and a zero part do not count");

            var archer = Donor((ColdVuln, 2.20f));
            CollectionAssert.AreEqual(new[] { DamageType.Pierce }, VulnElements(BookOf(archer, MuleArchetype.MissileCaster, launcher: 306)).ToArray());
        }

        // ---- the weaponless element follows the attack hooks (Monster_Melee.GetAttackPart) ---------------------------------------

        private static IDictionary<CombatBodyPart, PropertiesBodyPart> HookedBody(DamageType headType, int headDval = 10) => new Dictionary<CombatBodyPart, PropertiesBodyPart>
        {
            [CombatBodyPart.Head] = new PropertiesBodyPart { DType = headType, DVal = headDval },
            [CombatBodyPart.Chest] = new PropertiesBodyPart { DType = DamageType.Bludgeon, DVal = 10 },
            [CombatBodyPart.UpperArm] = new PropertiesBodyPart { DType = DamageType.Bludgeon, DVal = 10 },
            [CombatBodyPart.UpperLeg] = new PropertiesBodyPart { DType = DamageType.Bludgeon, DVal = 10 },
        };

        private const MotionCommand HighPunch = MotionCommand.AttackHigh1;
        private const MotionCommand LowKick = MotionCommand.AttackLow1;

        /// <summary>A combat table with a High, a Medium and a Low height: a Punch (the High and Medium motion) and a Kick (the Low one).</summary>
        private static CombatManeuverTable PunchAndKick()
        {
            var table = CombatWith(MotionStance.HandCombat);
            var heights = table.Stances[MotionStance.HandCombat];

            CombatManeuverTable.AttackTypes Types(AttackType type, MotionCommand command)
            {
                var types = new CombatManeuverTable.AttackTypes();
                types.Table[type] = new List<MotionCommand> { command };
                return types;
            }

            heights.Table[AttackHeight.High] = Types(AttackType.Punch, HighPunch);
            heights.Table[AttackHeight.Medium] = Types(AttackType.Punch, HighPunch);
            heights.Table[AttackHeight.Low] = Types(AttackType.Kick, LowKick);

            return table;
        }

        [TestMethod]
        public void A_swing_bound_to_a_hooked_part_strikes_that_parts_element_and_the_uniform_draw_is_the_fallback()
        {
            var body = HookedBody(DamageType.Pierce);
            var head = (uint)CombatBodyPart.Head;

            Assert.AreEqual(DamageType.Bludgeon, MuleFormCombat.MeleeElement(null, body), "no swings read: three parts of four are Bludgeon");
            Assert.AreEqual(DamageType.Pierce, MuleFormCombat.MeleeElement(null, body, new[] { (1.0, (uint?)head) }), "every hit is hooked to the Pierce head");

            // 0.4 hooked to the head, 0.6 with no hook (the uniform draw: a quarter Pierce): Pierce 0.4 + 0.15 = 0.55 against Bludgeon 0.45
            Assert.AreEqual(DamageType.Pierce, MuleFormCombat.MeleeElement(null, body, new[] { (0.4, (uint?)head), (0.6, (uint?)null) }));

            // 0.2 hooked to the head: Pierce 0.2 + 0.2 = 0.4 against Bludgeon 0.6
            Assert.AreEqual(DamageType.Bludgeon, MuleFormCombat.MeleeElement(null, body, new[] { (0.2, (uint?)head), (0.8, (uint?)null) }));

            // a hook that names a part the body lacks falls back to the uniform draw, as GetAttackPart does when its filter finds nothing
            Assert.AreEqual(DamageType.Bludgeon, MuleFormCombat.MeleeElement(null, body, new[] { (1.0, (uint?)((uint)CombatBodyPart.UpperLeg + 90u)) }));

            // the hooked part wins even with no damage value (GetAttackPart filters by the hook alone), and Breath is never in the uniform draw
            Assert.AreEqual(DamageType.Pierce, MuleFormCombat.MeleeElement(null, HookedBody(DamageType.Pierce, headDval: 0), new[] { (1.0, (uint?)head) }));
            Assert.AreEqual(DamageType.Bludgeon, MuleFormCombat.MeleeElement(null, HookedBody(DamageType.Pierce, headDval: 0)), "an unhooked draw skips the zero part");

            // a weapon decides the element before any hook is read
            Assert.AreEqual(DamageType.Fire, MuleFormCombat.MeleeElement(FireSword, body, new[] { (1.0, (uint?)head) }));
        }

        [TestMethod]
        public void The_swings_are_the_combat_tables_heights_and_maneuvers_with_a_hit_for_every_attack_hook_all_naming_the_first_hooks_part()
        {
            // the High and Medium punch hook the head and then the chest (two hits); the kick has no hook
            MuleFormCombat.AttackHookPartsOf = (_, stance, command) =>
                command == HighPunch ? new uint[] { (uint)CombatBodyPart.Head, (uint)CombatBodyPart.Chest } : new uint[0];

            var donor = HittingDonor((FireVuln, 2.20f));
            var swings = MuleFormCombat.BodySwings(donor, id => id == DonorMotion ? HandMotion : null, id => id == DonorCombat ? PunchAndKick() : null);

            Assert.IsNotNull(swings);
            Assert.AreEqual(5, swings.Count, "High and Medium: two hits each; Low: one hit with no hook");
            Assert.AreEqual(5.0 / 3.0, swings.Sum(w => w.Weight), 1e-9, "a hit per hook: the High and Medium swings count twice");
            Assert.AreEqual(4, swings.Count(w => w.Part == (uint)CombatBodyPart.Head), "every strike of a swing resolves its part from the FIRST hook (Monster_Melee.MeleeAttack: attackFrames[0])");
            Assert.AreEqual(0, swings.Count(w => w.Part == (uint)CombatBodyPart.Chest), "the second hook's part is never drawn");
            Assert.AreEqual(1, swings.Count(w => !w.Part.HasValue), "the kick has no hook: one hit with no part");

            // and the element follows it: head Pierce, the other parts Bludgeon. Counting each hook's own part would split the punch hits between the
            // Pierce head and the Bludgeon chest and the uniform Bludgeon kick would tip it to Bludgeon; the first hook alone makes Pierce the majority
            var body = HookedBody(DamageType.Pierce);
            Assert.AreEqual(DamageType.Pierce, MuleFormCombat.MeleeElement(null, body, swings));

            // no combat or motion table to read: nothing to weight, the caller falls back to the uniform draw
            Assert.IsNull(MuleFormCombat.BodySwings(donor, _ => null, _ => null));
        }

        [TestMethod]
        public void A_weaponless_bodys_hits_split_by_type_as_the_hooks_draw_them_and_the_element_is_the_heaviest()
        {
            var body = HookedBody(DamageType.Pierce);
            var head = (uint)CombatBodyPart.Head;

            // 0.5 of the hits are hooked to the Pierce head, 0.5 draw uniformly among the four parts (one Pierce, three Bludgeon)
            var shares = MuleFormCombat.BodyTypeShares(new[] { (0.5, (uint?)head), (0.5, (uint?)null) }, body);

            Assert.AreEqual(2, shares.Count);
            Assert.AreEqual(0.5 + 0.125, shares[DamageType.Pierce].Weight, 1e-9);
            Assert.AreEqual(0.375, shares[DamageType.Bludgeon].Weight, 1e-9);
            Assert.AreEqual(1.0, shares.Values.Sum(v => v.Weight), 1e-9, "every hit lands on exactly one type");
            Assert.AreEqual(2, shares[DamageType.Pierce].Parts.Count, "the head, once for each way it is drawn");
            Assert.AreEqual(3, shares[DamageType.Bludgeon].Parts.Count);
            Assert.AreEqual(DamageType.Pierce, MuleFormCombat.MeleeElement(null, body, new[] { (0.5, (uint?)head), (0.5, (uint?)null) }), "the book names the heaviest type");

            // a part of two types counts half of each
            var twin = new Dictionary<CombatBodyPart, PropertiesBodyPart> { [CombatBodyPart.Head] = new PropertiesBodyPart { DType = DamageType.Slash | DamageType.Bludgeon, DVal = 10 } };
            var split = MuleFormCombat.BodyTypeShares(null, twin);

            Assert.AreEqual(0.5, split[DamageType.Slash].Weight, 1e-9);
            Assert.AreEqual(0.5, split[DamageType.Bludgeon].Weight, 1e-9);

            // a body of one type has one share: the sim keeps its single melee mode
            Assert.AreEqual(1, MuleFormCombat.BodyTypeShares(null, Body()).Count);
        }

        [TestMethod]
        public void A_hooked_part_decides_whether_a_body_attack_donor_is_a_hybrid_at_all_and_which_vulnerability_its_book_holds()
        {
            MuleFormCombat.AttackHookPartsOf = (_, stance, command) =>
                command == HighPunch ? new uint[] { (uint)CombatBodyPart.Head } : new uint[0];

            // Nether has no Vulnerability ladder. The head is the Nether part and every High and Medium swing is hooked to it; the other three
            // parts are Bludgeon, so a uniform draw would name Bludgeon (a ladder: a hybrid) and the hooks name Nether (no ladder, no Imperil: not one)
            Weenie Donor10() { var d = Donor((FireVuln, 2.10f)); d.PropertiesBodyPart = HookedBody(DamageType.Nether); return d; }

            Assert.AreEqual(MuleArchetype.Melee,
                MuleFormCombat.Classify(Donor10(), id => id == DonorMotion ? HandMotion : null, id => id == DonorCombat ? PunchAndKick() : null, _ => Array.Empty<uint>()),
                "most hits are the Nether head");

            MuleFormCombat.AttackHookPartsOf = (_, stance, command) => new uint[0];

            Assert.AreEqual(MuleArchetype.MeleeCaster,
                MuleFormCombat.Classify(Donor10(), id => id == DonorMotion ? HandMotion : null, id => id == DonorCombat ? PunchAndKick() : null, _ => Array.Empty<uint>()),
                "with no hook the draw is uniform and three parts of four are Bludgeon");

            // and the book, built from the swings the live seam reads
            MuleFormCombat.BodySwingsOf = _ => new[] { (1.0, (uint?)(uint)CombatBodyPart.Head) };

            var piercer = Donor((FireVuln, 2.10f), (Imperil, 2.10f));
            piercer.PropertiesBodyPart = HookedBody(DamageType.Pierce);
            var book = FightingMuleWeenie.Shape(Base(), piercer, MuleArchetype.MeleeCaster, null, null, Array.Empty<int>()).PropertiesSpellBook;

            CollectionAssert.AreEqual(new[] { DamageType.Pierce }, VulnElements(book).ToArray(), "the book holds the Vulnerability of the hooked part's element");
        }

        [TestMethod]
        public void A_missile_book_reads_the_fixed_ammo_it_is_handed_and_does_not_map_the_launcher_again()
        {
            var archer = Donor((ColdVuln, 2.20f));
            var book = FightingMuleWeenie.Shape(Base(), archer, MuleArchetype.MissileCaster, 306, 302, Array.Empty<int>()).PropertiesSpellBook;

            CollectionAssert.AreEqual(new[] { DamageType.Fire }, VulnElements(book).ToArray(), "the fixed ammo is Fire here");
            Assert.AreEqual(DamageType.Pierce, MuleFormCombat.MissileElementOf(306, 300));
            Assert.AreEqual(DamageType.Pierce, MuleFormCombat.MissileElementOf(306, null), "a thrown weapon with no ammo reads the launcher row, which names no type: Pierce");
        }

        [TestMethod]
        public void The_imperil_is_in_the_book_only_when_the_donor_carried_an_imperil_class_spell()
        {
            var withImperil = BookOf(HittingDonor((FireVuln, 2.10f), (Imperil, 2.10f)), MuleArchetype.MeleeCaster);

            Assert.AreEqual(2, withImperil.Count);
            Assert.IsTrue(MuleCasterBook.IsVulnerability(withImperil.Keys.First(), out _), "the Vulnerability first, as the book orders it");
            Assert.IsTrue(MuleCasterBook.IsImperil(withImperil.Keys.Last()));

            var vulnOnly = BookOf(HittingDonor((FireVuln, 2.10f)), MuleArchetype.MeleeCaster);
            Assert.IsFalse(vulnOnly.Keys.Any(MuleCasterBook.IsImperil), "no Imperil without one in the donor's book");

            var imperilOnly = BookOf(HittingDonor((Imperil, 2.10f)), MuleArchetype.MeleeCaster);
            Assert.AreEqual(1, imperilOnly.Count);
            Assert.IsTrue(MuleCasterBook.IsImperil(imperilOnly.Keys.Single()));
        }

        [TestMethod]
        public void The_book_keeps_the_donors_whole_debuff_chance_so_the_physical_share_does_not_move()
        {
            var cases = new (string Label, Weenie Donor, DamageType Body)[]
            {
                ("vulnerability and imperil", HittingDonor((FireVuln, 2.10f), (Imperil, 2.15f)), DamageType.Bludgeon),
                ("a vulnerability of another element, twice", HittingDonor((FireVuln, 2.10f), (ColdVuln, 2.08f)), DamageType.Bludgeon),
                ("an imperil only, two rungs", HittingDonor((Imperil, 2.06f), (ImperilLow, 2.07f)), DamageType.Bludgeon),
                ("a vulnerability with no ladder for a Nether body, backed by an imperil", HittingDonor((FireVuln, 2.10f), (Imperil, 2.15f)), DamageType.Nether),
            };

            foreach (var (label, donor, body) in cases)
            {
                donor.PropertiesBodyPart = Body(body);

                var expected = 1.0 - donor.PropertiesSpellBook.Aggregate(1.0, (miss, b) => miss * (1.0 - MuleSpellBook.ChanceOf(b.Value)));
                var book = BookOf(donor, MuleArchetype.MeleeCaster);

                Assert.AreEqual(expected, MuleCasterBook.Total(book.Values), 2e-5, label);
                Assert.IsTrue(book.Count >= 1, label);
            }

            // the Nether case in particular: the Vulnerability had no ladder, so the Imperil carries the whole 23.5 percent
            var nether = Donor((FireVuln, 2.10f), (Imperil, 2.15f));
            nether.PropertiesBodyPart = Body(DamageType.Nether);
            var netherBook = BookOf(nether, MuleArchetype.MeleeCaster);
            Assert.AreEqual(1, netherBook.Count);
            Assert.AreEqual(1.0 - 0.9 * 0.85, MuleSpellBook.ChanceOf(netherBook.Single().Value), 2e-5);
        }

        [TestMethod]
        public void The_books_tier_is_the_donors_and_the_level_stamp_moves_it_to_the_curves()
        {
            // the donor's own rung, before any level
            var book = BookOf(HittingDonor((FireVuln, 2.10f), (Imperil, 2.10f)), MuleArchetype.MeleeCaster, weapon: FireSword);
            CollectionAssert.AreEqual(new[] { 6, 7 }, book.Keys.Select(DungeonSpellTier.TierOf).ToArray(), "Fire Vulnerability VI and Imperil VII");

            // the level's tier: the shared retier moves the whole ladder, the order stays
            foreach (var tier in new[] { 1, 4, 8 })
            {
                var stamped = new Dictionary<int, float>(book);

                DungeonSpellTier.SetTier(stamped, tier, MuleSpellBook.Union);

                CollectionAssert.AreEqual(new[] { tier, tier }, stamped.Keys.Select(DungeonSpellTier.TierOf).ToArray(), $"tier {tier}");
                Assert.IsTrue(MuleCasterBook.IsVulnerability(stamped.Keys.First(), out var element) && element == DamageType.Fire, "the same ladder");
                Assert.IsTrue(MuleCasterBook.IsImperil(stamped.Keys.Last()));
                CollectionAssert.AreEqual(book.Values.ToArray(), stamped.Values.ToArray(), "and the donor's chances");

                // the arrange that follows the retier in the live stamp has no damage spell to chain and leaves the book alone
                var before = stamped.ToList();
                Assert.IsTrue(MuleCasterBook.Arrange(stamped, tier, hybrid: true));
                CollectionAssert.AreEqual(before, stamped.ToList());
            }
        }

        [TestMethod]
        public void A_live_debuff_hybrid_is_stamped_to_the_level_tier_and_rolls_what_the_donor_did_at_every_level()
        {
            using var kit = new MuleWeaponKit();

            MuleFormCombat.WeenieOf = wcid => wcid == MuleWeaponKit.WeaponWcid ? kit.Weapon : null;

            var donor = Donor((ColdVuln, 2.10f), (Imperil, 2.15f));
            var expected = 1.0 - 0.9 * 0.85;

            foreach (var level in new[] { 40, 150, 300, 500 })
            {
                var shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, MuleArchetype.MeleeCaster, null, null, Array.Empty<int>(), MuleWeaponKit.WeaponWcid);
                var plan = new FightingMule.SummonPlan { Shaped = shaped, Archetype = MuleArchetype.MeleeCaster, FormWcid = MuleWeaponKit.FormWcid, Level = level };
                var mule = FightingMule.BuildOffline(plan, new ObjectGuid(0x7E6F0000u + (uint)level));
                var tier = Math.Min(8, MuleLevelCurve.Row(MuleArchetype.Caster, level).SpellTier);
                var book = mule.Biota.PropertiesSpellBook;

                Assert.IsTrue(tier > 0, $"fixture: level {level} has a spell tier");
                Assert.AreEqual(2, book.Count, $"level {level}");
                Assert.IsTrue(book.Keys.All(k => DungeonSpellTier.TierOf(k) == tier), $"level {level}: the curve's tier {tier}");
                CollectionAssert.AreEqual(new[] { DamageType.Slash }, VulnElements(book).ToArray(), $"level {level}: the donor weapon's element, not Cold");
                Assert.AreEqual(expected, MuleKitBuilder.CastChanceOf(mule), 2e-5, $"level {level}: the physical share is the donor's");
            }
        }

        // ---- the sim ------------------------------------------------------------------------------------------------------------

        private static DuelAttackCycle Cycle(double seconds = 1.0) => new DuelAttackCycle { AnimSeconds = seconds, StrikeFractions = new[] { 0.5 }, Weight = 1.0 };

        private static DuelAttackMode Physical(double normal, double imperiled, DamageType element = DamageType.Slash, double mix = 1.0) => new DuelAttackMode
        {
            Name = "swing",
            Mix = mix,
            HitChance = 1.0,
            NormalDamage = normal,
            CritDamage = normal,
            ImperiledNormalDamage = imperiled,
            ImperiledCritDamage = imperiled,
            DamageElement = element,
            Cycles = new[] { Cycle() },
        };

        private static DuelAttackMode ImperilCast(double seconds, double mix = 1.0, double gate = 0.0) => new DuelAttackMode
        {
            Name = "imperil",
            Mix = mix,
            HitChance = 1.0,
            ImperilArmorDelta = -225.0,
            ImperilSeconds = seconds,
            MagicGateSeconds = gate,
            Cycles = new[] { Cycle() },
        };

        private static DuelAttackMode VulnerabilityCast(DamageType element, double multiplier, double seconds, double mix = 1.0, double gate = 0.0) => new DuelAttackMode
        {
            Name = "vulnerability",
            Mix = mix,
            HitChance = 1.0,
            VulnerabilityElement = element,
            VulnerabilityMultiplier = multiplier,
            VulnerabilitySeconds = seconds,
            MagicGateSeconds = gate,
            Cycles = new[] { Cycle() },
        };

        private static DuelCombatant Dummy(double health) => new DuelCombatant { Name = "dummy", MaxHealth = health };

        private static SymmetricDuelSummary Duel(DuelCombatant attacker, double foeHealth) => SymmetricDuel.Run(attacker, Dummy(foeHealth), 1, 7);

        [TestMethod]
        public void An_imperil_makes_the_casters_physical_hits_deal_the_lowered_armor_numbers_until_it_lapses()
        {
            // alternating imperil cast (t 0 to 1, lands at 0.5) and swing (t 1 to 2, lands at 1.5), every 2 seconds
            DuelCombatant Side(double imperilSeconds) => new DuelCombatant
            {
                Name = "debuffer",
                MaxHealth = 1000,
                Alternate = true,
                Modes = new[] { ImperilCast(imperilSeconds), Physical(10, 25) },
            };

            var standing = Duel(Side(1.2), 1000);
            Assert.AreEqual(1, standing.WinsA);
            Assert.AreEqual(1.5 + 2.0 * 39, standing.MeanTimeToKillA, 1e-6, "the imperil (lands 0.5, stands to 1.7) is up at every swing: 40 hits of 25");

            var lapsed = Duel(Side(0.8), 1000);
            Assert.AreEqual(1, lapsed.WinsA);
            Assert.AreEqual(1.5 + 2.0 * 99, lapsed.MeanTimeToKillA, 1e-6, "it lapsed (stands to 1.3) before the swing at 1.5: 100 hits of 10");
        }

        [TestMethod]
        public void A_vulnerability_multiplies_the_physical_hits_of_its_element_only_while_it_stands()
        {
            DuelCombatant Side(DamageType castElement, double seconds, DamageType swingElement) => new DuelCombatant
            {
                Name = "debuffer",
                MaxHealth = 1000,
                Alternate = true,
                Modes = new[] { VulnerabilityCast(castElement, 2.5, seconds), Physical(10, 0, swingElement) },
            };

            Assert.AreEqual(1.5 + 2.0 * 39, Duel(Side(DamageType.Slash, 1.2, DamageType.Slash), 1000).MeanTimeToKillA, 1e-6, "Slash Vulnerability on a Slash swing: 2.5 x 10 = 25");
            Assert.AreEqual(1.5 + 2.0 * 99, Duel(Side(DamageType.Slash, 0.8, DamageType.Slash), 1000).MeanTimeToKillA, 1e-6, "expired before the swing");
            Assert.AreEqual(1.5 + 2.0 * 99, Duel(Side(DamageType.Fire, 1.2, DamageType.Slash), 1000).MeanTimeToKillA, 1e-6, "a Fire Vulnerability does nothing to a Slash swing: the mule has to cast the element it hits with");
        }

        [TestMethod]
        public void Both_debuffs_stack_on_one_physical_hit()
        {
            var side = new DuelCombatant
            {
                Name = "debuffer",
                MaxHealth = 1000,
                Alternate = true,

                // imperil, vulnerability, swing: a 3 second cycle; the swing lands at 2.5, both standing (seconds 4)
                Modes = new[] { ImperilCast(4.0), VulnerabilityCast(DamageType.Slash, 2.0, 4.0), Physical(10, 20) },
            };

            var result = Duel(side, 1000);

            Assert.AreEqual(1, result.WinsA);
            Assert.AreEqual(2.5 + 3.0 * 24, result.MeanTimeToKillA, 1e-6, "20 x 2.0 = 40 per swing: 25 swings");
        }

        [TestMethod]
        public void The_selector_hands_a_standing_debuffs_share_to_the_other_casts_but_a_book_of_debuffs_alone_casts_each_once_and_then_the_mule_fights()
        {
            const double Long = 1e6;

            DuelAttackMode Bolt() => new DuelAttackMode { Name = "bolt", Mix = 0.3, HitChance = 1.0, NormalDamage = 1.0, CritDamage = 1.0, MagicGateSeconds = 0.01, DamageElement = DamageType.Fire, Cycles = new[] { Cycle(0.1) } };

            DuelAttackMode Quick(DuelAttackMode m) { m.Cycles = new[] { Cycle(0.1) }; return m; }

            // a book of debuffs alone (the donor's 20 percent Vulnerability and 20 percent Imperil): every cast is up after the first landings, and a
            // fighting mule never takes the selector's flat pass, so it casts nothing and every attack decision is physical
            var onlyDebuffs = new DuelCombatant
            {
                Name = "debuffer",
                MaxHealth = 1,
                Modes = new[]
                {
                    Quick(Physical(0.0, 0.0, mix: 0.6)),
                    Quick(VulnerabilityCast(DamageType.Slash, 2.5, Long, 0.2, 0.01)),
                    Quick(ImperilCast(Long, 0.2, 0.01)),
                },
            };

            var plain = SymmetricDuel.Run(onlyDebuffs, Dummy(1e12), 1, 11);
            var swings = plain.SwingsA.Sum();

            Assert.IsTrue(swings > 3000, $"enough swings to measure: {swings}");
            Assert.IsTrue(plain.SwingsA[0] / (double)swings > 0.99, $"all but the first casts are physical: {plain.SwingsA[0]} of {swings}");
            Assert.IsTrue(plain.SwingsA[1] + plain.SwingsA[2] < 40, $"each debuff is cast only until it lands, never refreshed while it stands: {plain.SwingsA[1]} and {plain.SwingsA[2]}");
            Assert.IsTrue(plain.SwingsA[1] >= 1 && plain.SwingsA[2] >= 1, "and each was cast at least once");

            // with a damage spell in the book the standing debuffs are skipped and the spell takes their share: the physical share does not move
            var withBolt = new DuelCombatant
            {
                Name = "caster",
                MaxHealth = 1,
                Modes = new[]
                {
                    Quick(Physical(0.0, 0.0, mix: 0.5)),
                    Quick(VulnerabilityCast(DamageType.Slash, 2.5, Long, 0.1, 0.01)),
                    Quick(ImperilCast(Long, 0.1, 0.01)),
                    Bolt(),
                },
            };

            withBolt.Modes[3].Mix = 0.3;

            var skipped = SymmetricDuel.Run(withBolt, Dummy(1e12), 1, 11);
            swings = skipped.SwingsA.Sum();

            Assert.AreEqual(0.5, skipped.SwingsA[0] / (double)swings, 0.03, "the physical share is unchanged");
            Assert.AreEqual(0.5, skipped.SwingsA[3] / (double)swings, 0.03, "the bolt took the standing debuffs' share (0.3 + 0.1 + 0.1)");
            Assert.IsTrue(skipped.SwingsA[1] + skipped.SwingsA[2] < 40, $"the debuffs were cast only until they landed: {skipped.SwingsA[1]} and {skipped.SwingsA[2]}");
        }

        [TestMethod]
        public void The_live_roll_switches_the_flat_pass_off_for_a_fighting_mule_only()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_Magic.cs"), "private bool TryRollSpell()");

            StringAssert.Contains(body, "MonsterSpellSelector.TrySelect(");
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(body, @"out var spellId,\s*flatFallback:\s*!\(this is FightingMule\)\)"), "every other creature keeps flatFallback true");
        }

        // ---- the armor shift ----------------------------------------------------------------------------------------------------

        private static MonsterDefenderProfile ProfileWithArmor(float level, bool hollowToo = true)
        {
            var armor = new Dictionary<MonsterArmorKey, float>
            {
                [new MonsterArmorKey(CombatBodyPart.Head, DamageType.Slash, false, false)] = level,
            };

            if (hollowToo)
                armor[new MonsterArmorKey(CombatBodyPart.Head, DamageType.Slash, false, true)] = level;

            var quadrants = new List<IReadOnlyList<KeyValuePair<CombatBodyPart, float>>>();

            for (var i = 0; i < 12; i++)
                quadrants.Add(new List<KeyValuePair<CombatBodyPart, float>> { new KeyValuePair<CombatBodyPart, float>(CombatBodyPart.Head, 1.0f) });

            return new MonsterDefenderProfile
            {
                Label = "target",
                MaxHealth = 1000,
                DefenseSkills = new Dictionary<CombatType, uint> { [CombatType.Melee] = 0, [CombatType.Missile] = 0, [CombatType.Magic] = 0 },
                EffectiveArmorLevel = armor,
                QuadrantWeights = quadrants,
            };
        }

        private static AttackerSpec Swing(bool ignoreMagicResist = false) => new AttackerSpec
        {
            Label = "swing",
            CombatType = CombatType.Melee,
            DamageType = DamageType.Slash,
            AttackHeight = AttackHeight.Medium,
            AttackSkill = 1000,
            BaseDamageMin = 100,
            BaseDamageMax = 100,
            CritChance = 0,
            CritDamageMod = 1,
            PreMitigationMod = 1,
            ArmorRendingMod = 1,
            IgnoreShieldMod = 1,
            WeaponResistanceMod = 1,
            IgnoreMagicResist = ignoreMagicResist,
        };

        [TestMethod]
        public void The_armor_shift_moves_every_level_that_still_reads_the_enchantment_through_the_armor_curve()
        {
            var plain = ProfileWithArmor(400f);
            var shifted = plain.WithBodyArmorShift(-225f);

            Assert.AreEqual(400f, plain.EffectiveArmorLevel[new MonsterArmorKey(CombatBodyPart.Head, DamageType.Slash, false, false)], "the source profile is never written");
            Assert.AreEqual(175f, shifted.EffectiveArmorLevel[new MonsterArmorKey(CombatBodyPart.Head, DamageType.Slash, false, false)]);
            Assert.AreEqual(400f, shifted.EffectiveArmorLevel[new MonsterArmorKey(CombatBodyPart.Head, DamageType.Slash, false, true)], "a hollow row that ignores magic resist ignores the Imperil");

            var spec = Swing();
            var through = MonsterCombatSimulator.Analytic(spec, shifted).MeanDamagePerLandedHit;
            var base_ = MonsterCombatSimulator.Analytic(spec, plain).MeanDamagePerLandedHit;

            Assert.AreEqual(ACE.Server.WorldObjects.SkillFormula.CalcArmorMod(175f) / ACE.Server.WorldObjects.SkillFormula.CalcArmorMod(400f), through / base_, 1e-4, "the same curve the engine's physical hit reads");
            Assert.IsTrue(through > base_ * 1.5, "fixture: the shift is large enough to see");
            Assert.AreEqual(base_, MonsterCombatSimulator.Analytic(Swing(true), shifted).MeanDamagePerLandedHit, 1e-4, "an ignore-magic-resist strike reads neither");
        }

        [TestMethod]
        public void A_physical_mode_realizes_with_the_damage_it_deals_through_the_lowered_armor_and_a_spell_does_not()
        {
            var plain = ProfileWithArmor(400f);
            var shifted = plain.WithBodyArmorShift(-225f);

            var physical = new MuleModeTemplate { Kind = MuleModeKind.Melee, Name = "melee", Mix = 1.0, Spec = Swing(), Cycles = new[] { Cycle() } };
            var mode = physical.Realize(plain, shifted);

            Assert.AreEqual(MonsterCombatSimulator.Analytic(Swing(), plain).MeanDamagePerLandedHit, mode.NormalDamage, 1e-3);
            Assert.AreEqual(MonsterCombatSimulator.Analytic(Swing(), shifted).MeanDamagePerLandedHit, mode.ImperiledNormalDamage, 1e-3);
            Assert.IsTrue(mode.HasImperiledDamage && mode.ImperiledNormalDamage > mode.NormalDamage);

            Assert.IsFalse(physical.Realize(plain).HasImperiledDamage, "no Imperil, no imperiled numbers");

            var spell = new MuleModeTemplate
            {
                Kind = MuleModeKind.Caster,
                Name = "bolt",
                Mix = 1.0,
                Spec = new AttackerSpec { Label = "bolt", CombatType = CombatType.Magic, DamageType = DamageType.Fire, BaseDamageMin = 100, BaseDamageMax = 100, AttackSkill = 1000, PreMitigationMod = 1, WeaponResistanceMod = 1 },
                Cycles = new[] { Cycle() },
            };

            Assert.IsFalse(spell.Realize(plain, shifted).HasImperiledDamage, "a spell takes no armor term");

            var cast = new MuleModeTemplate
            {
                Kind = MuleModeKind.Caster,
                Name = "imperil",
                Mix = 1.0,
                Spec = Swing(),
                NoDamage = true,
                ImperilArmorDelta = -225.0,
                ImperilSeconds = 60.0,
                Cycles = new[] { Cycle() },
            }.Realize(plain, shifted);

            Assert.IsTrue(cast.IsImperilCast);
            Assert.AreEqual(60.0, cast.ImperilSeconds);
            Assert.AreEqual(0.0, cast.NormalDamage);
            Assert.IsFalse(cast.HasImperiledDamage);
        }

        // ---- the kit ------------------------------------------------------------------------------------------------------------

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void A_debuff_hybrids_kit_casts_the_vulnerability_and_the_imperil_with_the_donors_shares_and_swings_for_the_rest()
        {
            DecayingLevelXpTests.RequireDats();

            using var kit = new MuleWeaponKit();

            var oldFacts = MuleKitBuilder.VulnerabilityFactsOf;
            var oldSpec = MuleKitBuilder.VulnerabilitySpecOf;
            var oldImperil = MuleKitBuilder.ImperilFactsOf;
            var oldImperilSpec = MuleKitBuilder.ImperilSpecOf;

            try
            {
                MuleFormCombat.WeenieOf = wcid => wcid == MuleWeaponKit.WeaponWcid ? kit.Weapon : null;
                MuleKitBuilder.VulnerabilityFactsOf = id => MuleCasterBook.IsVulnerability(id, out var element) ? (element, 2.5, 60.0, ((SpellId)id).ToString()) : ((DamageType, double, double, string)?)null;
                MuleKitBuilder.VulnerabilitySpecOf = (mule, id, element) => MuleKitBuilder.VulnerabilitySpec(mule, "vulnerability", element, 0);
                MuleKitBuilder.ImperilFactsOf = id => MuleCasterBook.IsImperil(id) ? (-225.0, 90.0, ((SpellId)id).ToString()) : ((double, double, string)?)null;
                MuleKitBuilder.ImperilSpecOf = (mule, id) => CreatureAttackerSpecs.SpellFromValues(mule, "imperil", MagicSchool.LifeMagic, DamageType.Undef, 0, 0, 0, null);
                FightingMule.AttackCycleOf = (_, _) => MuleAttackCycle.ReferenceCycle(80);

                var baseWeenie = MuleWeaponKit.BaseWeenie();
                baseWeenie.PropertiesDID ??= new Dictionary<PropertyDataId, uint>();
                baseWeenie.PropertiesDID[PropertyDataId.MotionTable] = 0x09000006;
                baseWeenie.PropertiesDID[PropertyDataId.CombatTable] = 0x30000003;

                var donor = Donor((FireVuln, 2.10f), (Imperil, 2.15f));
                var plan = new FightingMule.SummonPlan
                {
                    Shaped = FightingMuleWeenie.Shape(baseWeenie, donor, MuleArchetype.MeleeCaster, null, null, Array.Empty<int>(), MuleWeaponKit.WeaponWcid),
                    Archetype = MuleArchetype.MeleeCaster,
                    FormWcid = MuleWeaponKit.FormWcid,
                    Level = 80,
                };

                Creature.SetBodyPartTable(FightingMule.CombatMuleWcid, new BodyPartTable(MuleWeaponKit.BaseWeenie()));

                MuleKit built;

                try
                {
                    built = MuleKitBuilder.Build(plan, "Debuffer", 80, new ObjectGuid(0x7E6F5000));
                }
                finally
                {
                    var cache = (System.Collections.Concurrent.ConcurrentDictionary<uint, BodyPartTable>)typeof(Creature)
                        .GetField("BPTableCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null);

                    cache.TryRemove(FightingMule.CombatMuleWcid, out _);
                }

                var cast = built.Modes.Where(m => m.Kind == MuleModeKind.Caster).ToList();
                var melee = built.Modes.Where(m => m.Kind == MuleModeKind.Melee).ToList();
                var castChance = 1.0 - 0.9 * 0.85;

                Assert.AreEqual(2, cast.Count, string.Join("; ", built.Notes));
                Assert.IsTrue(cast.All(m => m.NoDamage));
                Assert.IsTrue(cast[0].VulnerabilityMultiplier > 1.0 && cast[0].VulnerabilityElement == DamageType.Slash, "the Vulnerability of the weapon's element first");
                Assert.IsTrue(cast[1].ImperilArmorDelta < 0.0, "then the Imperil");
                Assert.AreEqual(0.0, built.UnpricedShare, "both are modelled, neither is an unpriced cast");
                Assert.AreEqual(castChance, cast.Sum(m => m.Mix), 1e-4, "the casts are the donor's debuff chance");
                Assert.AreEqual(1.0 - castChance, melee.Sum(m => m.Mix), 1e-4, "so the swing keeps its share");
                Assert.AreEqual(1.0, built.Modes.Sum(m => m.Mix), 1e-9);

                var realized = built.Realize(built.Profile);
                var imperil = realized.Modes.Single(m => m.IsImperilCast);
                var swing = realized.Modes.First(m => m.MagicGateSeconds == 0.0);

                Assert.IsTrue(imperil.HitChance > 0.0, "it keeps its resist roll");
                Assert.IsTrue(swing.HasImperiledDamage, "the swing carries what it deals through the lowered armor");
                Assert.IsTrue(swing.ImperiledNormalDamage >= swing.NormalDamage);
            }
            finally
            {
                MuleKitBuilder.VulnerabilityFactsOf = oldFacts;
                MuleKitBuilder.VulnerabilitySpecOf = oldSpec;
                MuleKitBuilder.ImperilFactsOf = oldImperil;
                MuleKitBuilder.ImperilSpecOf = oldImperilSpec;
                FightingMule.ResetSeams();
            }
        }
    }
}
