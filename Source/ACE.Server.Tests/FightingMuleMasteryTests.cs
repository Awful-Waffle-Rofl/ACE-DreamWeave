using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.ClassAbilities.Abilities;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.MonsterEffects;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, mastery at level 300 (Frenzy, Mana Rush, Multishot +1, +25% size, quest stamp per form). Each test pins what the
    /// runtime receives at 299 against 300 (the effect set on the mule, the ramp multiplier after hits, the DefaultScale of the weenie
    /// the summon builds, the arrows a volley gets, the stamp calls a level crossing makes), not the constants.
    /// PropertyManager keys it moves are seeded and put back in a finally.
    /// </summary>
    [TestClass]
    public class FightingMuleMasteryTests
    {
        private const uint Account = 9811;
        private const uint Lugian = 1003151;
        private const uint Donor = 35132;

        private static uint nextGuid = 0x7E9A0000;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestCleanup]
        public void Cleanup()
        {
            Player.ResetMuleXpSeams();
            FightingMule.ResetSeams();
            MuleLevelStore.ResetForTests();
        }

        // ---- the pure rules ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_threshold_is_299_without_and_300_with_everything()
        {
            Assert.IsFalse(MuleMastery.IsMastered(299));
            Assert.IsTrue(MuleMastery.IsMastered(300));
            Assert.IsTrue(MuleMastery.IsMastered(301));

            Assert.IsNull(MuleMastery.OverlayFor(299));
            Assert.IsNotNull(MuleMastery.OverlayFor(300));

            Assert.AreEqual(0.5, MuleMastery.ScaleFor(0.5, 299));
            Assert.AreEqual(0.625, MuleMastery.ScaleFor(0.5, 300).Value, 1e-12);
            Assert.AreEqual(1.25, MuleMastery.ScaleFor(null, 300).Value, 1e-12, "a weenie with no authored scale stands at 1");
            Assert.IsNull(MuleMastery.ScaleFor(null, 299), "below mastery nothing is written");

            var below = new List<float>();
            var at = new List<float>();
            MuleMastery.AddExtraArrows(299, true, below, () => 0.6f);
            MuleMastery.AddExtraArrows(300, true, at, () => 0.6f);
            Assert.AreEqual(0, below.Count);
            CollectionAssert.AreEqual(new[] { 0.6f }, at);

            var melee = new List<float>();
            MuleMastery.AddExtraArrows(300, false, melee, () => 0.6f);
            Assert.AreEqual(0, melee.Count, "a mule that does not shoot gets no arrow");
        }

        [TestMethod]
        public void The_overlay_parses_into_a_frenzy_ramp_and_a_mana_rush_ramp()
        {
            ACE.Server.MonsterEffects.MonsterEffectParser.Parse(MuleMastery.OverlaySpec, out var specs, out var errors);

            Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
            Assert.AreEqual(2, specs.Count);
            Assert.AreEqual("ramp", specs[0].Kind);
            Assert.AreEqual("attackspeed", specs[0].GetString("axis"));
            Assert.AreEqual("hit", specs[0].GetString("on"));
            Assert.AreEqual("castspeed", specs[1].GetString("axis"));
            Assert.AreEqual("cast", specs[1].GetString("on"));

            foreach (var spec in specs)
            {
                Assert.AreEqual(0.04, spec.GetDouble("per", 0), 1e-12);
                Assert.AreEqual(5, spec.GetInt("max", 0));
                Assert.AreEqual(8.0, spec.GetDouble("window", 0), 1e-12);
            }
        }

        [TestMethod]
        public void Crossed_is_true_only_for_the_one_change_over_the_threshold()
        {
            Assert.IsTrue(MuleMastery.Crossed(299, 300));
            Assert.IsTrue(MuleMastery.Crossed(290, 305), "a jump over it still crosses");
            Assert.IsFalse(MuleMastery.Crossed(300, 301), "once past it, never again");
            Assert.IsFalse(MuleMastery.Crossed(298, 299));
            Assert.IsFalse(MuleMastery.Crossed(299, 299));
        }

        [TestMethod]
        public void QuestName_is_the_prefix_and_the_decimal_wcid()
        {
            Assert.AreEqual("MuleMastery_1003151", MuleMastery.QuestName(1003151));
            Assert.IsTrue(ACE.Server.Entity.QuestStamps.IsEligible(MuleMastery.QuestName(1003151)), "a stamp the account's distinct count includes");
        }

        [TestMethod]
        public void Backfill_owes_each_mastered_unheld_form_once_and_is_idempotent()
        {
            var forms = new[]
            {
                new KeyValuePair<uint, int>(1003152, 300),
                new KeyValuePair<uint, int>(1003151, 301),
                new KeyValuePair<uint, int>(1003150, 299),
                new KeyValuePair<uint, int>(1003153, 12),
                new KeyValuePair<uint, int>(1003151, 301),
            };

            var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { MuleMastery.QuestName(1003152) };

            var owed = MuleMastery.BackfillNames(forms, held.Contains);
            CollectionAssert.AreEqual(new[] { "MuleMastery_1003151" }, owed, "299 and 12 are not mastered, 1003152 is already held, and a duplicate row counts once");

            foreach (var name in owed)
                held.Add(name);

            Assert.AreEqual(0, MuleMastery.BackfillNames(forms, held.Contains).Count, "a second login owes nothing");
            Assert.AreEqual(0, MuleMastery.BackfillNames(Array.Empty<KeyValuePair<uint, int>>(), held.Contains).Count);
            Assert.AreEqual(0, MuleMastery.BackfillNames(null, held.Contains).Count);
        }

        // ---- the crossing stamp (Player.EarnMuleXp) ---------------------------------------------------------------------------

        private Func<uint, (bool, List<AccountMuleLevel>)> oldLoad;
        private Func<AccountMuleLevel, bool> oldSave;
        private Func<int, ulong> oldTotalFor;
        private Func<int> oldCeiling;
        private Action<Action> oldSchedule;

        private void SeedStore(int level)
        {
            oldLoad = MuleLevelStore.LoadSource;
            oldSave = MuleLevelStore.SaveSource;
            oldTotalFor = MuleLevelStore.TotalFor;
            oldCeiling = MuleLevelStore.Ceiling;
            oldSchedule = MuleLevelStore.Schedule;

            MuleLevelStore.ResetForTests();
            MuleLevelStore.TotalFor = lv => lv < 1 ? 0UL : (ulong)(lv - 1) * 100UL;
            MuleLevelStore.Ceiling = () => 400;
            MuleLevelStore.SaveSource = _ => true;
            MuleLevelStore.Schedule = work => work();
            MuleLevelStore.LoadSource = id => (true, new List<AccountMuleLevel>
            {
                new AccountMuleLevel { AccountId = Account, FormWcid = Lugian, Level = level, TotalXp = MuleLevelStore.TotalFor(level) },
            });
        }

        private void RestoreStore()
        {
            MuleLevelStore.LoadSource = oldLoad;
            MuleLevelStore.SaveSource = oldSave;
            MuleLevelStore.TotalFor = oldTotalFor;
            MuleLevelStore.Ceiling = oldCeiling;
            MuleLevelStore.Schedule = oldSchedule;
        }

        [TestMethod]
        public void The_stamp_fires_once_at_299_to_300_and_not_at_300_to_301()
        {
            SeedStore(299);

            try
            {
                var stamps = new List<(uint Form, bool RequireMissing)>();
                var chat = new List<string>();

                var held = new HashSet<string>();
                Player.MuleMasteryHeld = (owner, name) => held.Contains(name);
                Player.MuleMasteryStamp = (owner, form, requireMissing) => { stamps.Add((form, requireMissing)); held.Add(MuleMastery.QuestName(form)); return true; };
                Player.MuleRefreshVaultCaps = _ => { };
                Player.MuleChatSeam = (p, text) => chat.Add(text);

                var owner = FightingMuleTestKit.BarePlayer(Account, "Ann");

                owner.EarnMuleXp(Lugian, 50);
                Assert.AreEqual(0, stamps.Count, "299 with half a level of XP is no change at all");

                owner.EarnMuleXp(Lugian, 50);   // 29800 + 100 = level 300
                Assert.AreEqual(300, MuleLevelStore.Get(Account, Lugian).Level);
                CollectionAssert.AreEqual(new[] { (Lugian, false) }, stamps, "the crossing stamps this form on the owner, once");
                Assert.IsTrue(chat.Contains(MuleMastery.CrossingText));

                owner.EarnMuleXp(Lugian, 100);  // level 301
                Assert.AreEqual(301, MuleLevelStore.Get(Account, Lugian).Level);
                Assert.AreEqual(1, stamps.Count, "300 to 301 stamps nothing more");
            }
            finally
            {
                RestoreStore();
            }
        }

        [TestMethod]
        public void A_form_below_the_threshold_that_levels_up_stamps_nothing()
        {
            SeedStore(120);

            try
            {
                var stamps = 0;

                Player.MuleMasteryHeld = (owner, name) => false;
                Player.MuleMasteryStamp = (owner, form, requireMissing) => { stamps++; return true; };
                Player.MuleRefreshVaultCaps = _ => { };
                Player.MuleChatSeam = (p, text) => { };

                FightingMuleTestKit.BarePlayer(Account, "Ann").EarnMuleXp(Lugian, 500);

                Assert.IsTrue(MuleLevelStore.Get(Account, Lugian).Level > 120);
                Assert.AreEqual(0, stamps);
            }
            finally
            {
                RestoreStore();
            }
        }

        // ---- the summon: scale (Plan) ----------------------------------------------------------------------------------------

        private static Weenie DonorWeenie(uint wcid = Donor) => new Weenie
        {
            WeenieClassId = wcid,
            WeenieType = WeenieType.Creature,
            PropertiesDID = new Dictionary<PropertyDataId, uint> { [PropertyDataId.Setup] = 0x02000999 },
            PropertiesBodyPart = new Dictionary<CombatBodyPart, PropertiesBodyPart> { [CombatBodyPart.Head] = FightingMuleTestKit.Part(80, 200) },
        };

        private static Func<uint, Weenie> World(uint donorWcid = Donor) => wcid =>
            wcid == FightingMule.CombatMuleWcid ? FightingMuleTestKit.MuleBase() : wcid == donorWcid ? DonorWeenie(donorWcid) : null;

        private static double ScaleOf(FightingMule.SummonPlan plan) => plan.Shaped.PropertiesFloat[PropertyFloat.DefaultScale];

        private static FightingMule.SummonPlan PlanAt(int level, MuleFormLook? form, Func<uint, Weenie> world) =>
            FightingMule.Plan(Account, form, true, world, _ => 1.0f, _ => MuleArchetype.Melee, (a, f) => level);

        [TestMethod]
        public void The_default_look_is_built_a_quarter_bigger_at_300_and_not_at_299()
        {
            var at299 = ScaleOf(PlanAt(299, null, World()));
            var at300 = ScaleOf(PlanAt(300, null, World()));

            Assert.AreEqual(0.5, at299, 1e-9, "the base weenie's own scale is untouched below mastery");
            Assert.AreEqual(at299 * 1.25, at300, 1e-9);
        }

        [TestMethod]
        public void An_earned_form_is_built_a_quarter_bigger_at_300()
        {
            var look = new MuleFormLook(Donor, "Bokrok");

            var at299 = ScaleOf(PlanAt(299, look, World()));
            var at300 = ScaleOf(PlanAt(300, look, World()));

            Assert.IsTrue(at299 > 0);
            Assert.AreEqual(at299 * 1.25, at300, 1e-9);
        }

        [TestMethod]
        public void A_stand_in_form_is_built_a_quarter_bigger_at_300()
        {
            var look = new MuleFormLook(MuleFormStandIn.DarkSarcophagusWcid, "Sarcophagus");
            var world = World(MuleFormStandIn.DarkSarcophagusWcid);

            var at299 = ScaleOf(PlanAt(299, look, world));
            var at300 = ScaleOf(PlanAt(300, look, world));

            Assert.AreEqual(MuleFormStandIn.CoffinDefaultScale, at299, 1e-9, "the stand-in's own authored scale below mastery");
            Assert.AreEqual(MuleFormStandIn.CoffinDefaultScale * 1.25, at300, 1e-9);
        }

        [TestMethod]
        public void Building_a_mastered_plan_never_writes_into_the_cached_base_weenie()
        {
            var cached = FightingMuleTestKit.MuleBase();
            var world = (Func<uint, Weenie>)(wcid => wcid == FightingMule.CombatMuleWcid ? cached : null);

            PlanAt(300, null, world);
            PlanAt(300, null, world);

            Assert.AreEqual(0.5, cached.PropertiesFloat[PropertyFloat.DefaultScale], 1e-12, "the shared weenie keeps its scale, so a second summon does not compound");
        }

        // ---- the summon: Frenzy and Mana Rush on the mule ---------------------------------------------------------------------

        private static FightingMule StampedMule(int level, MuleArchetype archetype = MuleArchetype.Melee)
        {
            var owner = FightingMuleTestKit.BarePlayer(Account, "Ann");
            var mule = FightingMuleTestKit.MuleOf(owner, archetype);

            mule.StampForCombat(archetype, Lugian, level);

            return mule;
        }

        [TestMethod]
        public void A_mule_stamped_at_300_carries_frenzy_and_mana_rush_and_one_at_299_carries_nothing()
        {
            var plain = StampedMule(299);
            var master = StampedMule(300);

            var (plainKinds, plainCount) = plain.GetAttachedMonsterEffectKinds();
            var (masterKinds, masterCount) = master.GetAttachedMonsterEffectKinds();

            Assert.AreEqual(0, plainCount);
            Assert.AreEqual(0, plain.MonsterEffectStates?.Length ?? 0);
            Assert.AreEqual(2, masterCount, "one record each for Frenzy and Mana Rush");
            Assert.IsTrue(masterKinds.Contains("ramp"));
            Assert.AreEqual(2, master.MonsterEffectStates.Length);
        }

        [TestMethod]
        public void Frenzy_ramps_attack_speed_per_hit_to_the_cap_and_a_mule_at_299_does_not()
        {
            var master = StampedMule(300);
            var plain = StampedMule(299);
            var target = TestCreatures.CreateDefender();

            Assert.AreEqual(1.0, master.GetMonsterEffectRampMultiplier(MonsterRampAxis.AttackSpeed), 1e-9);

            for (var i = 0; i < 3; i++)
            {
                master.ApplyOutgoingHitMonsterEffects(target, new ACE.Server.Entity.DamageEvent { Damage = 10.0f, CombatType = CombatType.Melee });
                plain.ApplyOutgoingHitMonsterEffects(target, new ACE.Server.Entity.DamageEvent { Damage = 10.0f, CombatType = CombatType.Melee });
            }

            Assert.AreEqual(1.0 + 3 * 0.04, master.GetMonsterEffectRampMultiplier(MonsterRampAxis.AttackSpeed), 1e-6, "three hits, 4% each");
            Assert.AreEqual(1.0, plain.GetMonsterEffectRampMultiplier(MonsterRampAxis.AttackSpeed), 1e-9);

            for (var i = 0; i < 10; i++)
                master.ApplyOutgoingHitMonsterEffects(target, new ACE.Server.Entity.DamageEvent { Damage = 10.0f, CombatType = CombatType.Melee });

            Assert.AreEqual(1.0 + 5 * 0.04, master.GetMonsterEffectRampMultiplier(MonsterRampAxis.AttackSpeed), 1e-6, "capped at five stacks");
            Assert.AreEqual(1.0, master.GetMonsterEffectRampMultiplier(MonsterRampAxis.CastSpeed), 1e-9, "hits do not feed Mana Rush");
        }

        [TestMethod]
        public void Mana_Rush_ramps_cast_speed_per_completed_cast_and_shortens_the_caster_delay()
        {
            var master = StampedMule(300, MuleArchetype.Caster);
            var plain = StampedMule(299, MuleArchetype.Caster);

            var baseline = master.CasterMagicDelay;
            Assert.AreEqual(plain.CasterMagicDelay, baseline, 1e-9, "no stacks, the same delay");

            for (var i = 0; i < 5; i++)
            {
                master.OnMonsterEffectCastComplete(null, allowChaining: false);
                plain.OnMonsterEffectCastComplete(null, allowChaining: false);
            }

            Assert.AreEqual(1.0 + 5 * 0.04, master.GetMonsterEffectRampMultiplier(MonsterRampAxis.CastSpeed), 1e-6);
            Assert.AreEqual(1.0, plain.GetMonsterEffectRampMultiplier(MonsterRampAxis.CastSpeed), 1e-6);
            Assert.AreEqual(baseline / 1.2, master.CasterMagicDelay, 1e-6, "the caster brain's cast gate is divided by the cast ramp");
            Assert.AreEqual(baseline, plain.CasterMagicDelay, 1e-9);
        }

        [TestMethod]
        public void Mastery_follows_the_level_the_mule_was_summoned_at_not_a_later_level_up()
        {
            var mule = StampedMule(299);

            mule.ApplyLevel(300);   // the level-up path of a live fight (Player.EarnMuleXp)

            Assert.AreEqual(0, mule.GetAttachedMonsterEffectKinds().Count, "no live mid-fight change");
            var arrows = new List<float>();
            mule.AddExtraMultiShotMultipliers(arrows);
            Assert.AreEqual(0, arrows.Count);
        }

        // ---- the summon: the extra arrow --------------------------------------------------------------------------------------

        [TestMethod]
        public void A_mastered_missile_mule_adds_one_arrow_at_the_player_multishot_rank_one_figure()
        {
            foreach (var archetype in new[] { MuleArchetype.Missile, MuleArchetype.MissileCaster })
            {
                var plain = new List<float>();
                var master = new List<float>();

                StampedMule(299, archetype).AddExtraMultiShotMultipliers(plain);
                StampedMule(300, archetype).AddExtraMultiShotMultipliers(master);

                var expected = new List<float>();
                new MultishotAbility().AddExtraShots(null, 1, expected);

                Assert.AreEqual(0, plain.Count, $"{archetype} at 299");
                CollectionAssert.AreEqual(expected, master, $"{archetype} at 300 fires the ability's own rank-1 arrow");
                Assert.AreEqual(1, master.Count);
            }
        }

        [TestMethod]
        public void The_extra_arrow_follows_the_multishot_tunable_and_melee_and_caster_mules_get_none()
        {
            var key = "class_ability_multishot_damage_mult";
            var before = PropertyManager.GetDouble(key).Item;

            try
            {
                PropertyManager.ModifyDouble(key, 0.9);

                var list = new List<float>();
                StampedMule(300, MuleArchetype.Missile).AddExtraMultiShotMultipliers(list);
                Assert.AreEqual(0.9f, list.Single(), 1e-6f, "read through the ability, not a copy of its number");

                foreach (var archetype in new[] { MuleArchetype.Melee, MuleArchetype.Caster, MuleArchetype.MeleeCaster })
                {
                    var none = new List<float>();
                    StampedMule(300, archetype).AddExtraMultiShotMultipliers(none);
                    Assert.AreEqual(0, none.Count, $"{archetype} does not shoot");
                }
            }
            finally
            {
                PropertyManager.ModifyDouble(key, before);
            }
        }

        [TestMethod]
        public void The_pet_volley_asks_the_shooter_for_its_extra_arrows()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Missile.cs"), "internal void FireWeaponMultiShot(");

            StringAssert.Matches(body, new System.Text.RegularExpressions.Regex(@"WeaponMultiShotMultipliers\(weapon\);\s*AddExtraMultiShotMultipliers\(shotMultipliers\);"));
        }

        [TestMethod]
        public void A_crossing_is_silent_when_the_owner_already_holds_the_quest()
        {
            SeedStore(299);

            try
            {
                var stamps = 0;
                var chat = new List<string>();

                Player.MuleMasteryHeld = (owner, name) => name == MuleMastery.QuestName(Lugian);
                Player.MuleMasteryStamp = (owner, form, requireMissing) => { stamps++; return true; };
                Player.MuleRefreshVaultCaps = _ => { };
                Player.MuleChatSeam = (p, text) => chat.Add(text);

                FightingMuleTestKit.BarePlayer(Account, "Ann").EarnMuleXp(Lugian, 100);

                Assert.AreEqual(300, MuleLevelStore.Get(Account, Lugian).Level);
                Assert.AreEqual(0, stamps, "a cap dip and recovery does not stamp again");
                Assert.IsFalse(chat.Contains(MuleMastery.CrossingText), "nor repeat the announcement");
            }
            finally
            {
                RestoreStore();
            }
        }

        [TestMethod]
        public void The_login_read_runs_through_the_scheduler_and_stamps_on_the_players_queue()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_FightingMule.cs");
            var body = PooledLootSourceText.MethodBody(src, "internal void BackfillMuleMasteryStamps(");

            StringAssert.Matches(body, new System.Text.RegularExpressions.Regex(@"MuleLevelStore\.Schedule\(\(\)\s*=>\s*\{.*MuleLevelStore\.TryGetForms\(.*EnqueueAction\(", System.Text.RegularExpressions.RegexOptions.Singleline));
            Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch(body.Substring(0, body.IndexOf("Schedule", StringComparison.Ordinal)), @"TryGetForms"), "no read before the hop off the login thread");
        }

        [TestMethod]
        public void PlayerEnterWorld_runs_the_stamp_init_then_the_mastery_backfill()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Networking.cs"), "public void PlayerEnterWorld(");

            StringAssert.Matches(body, new System.Text.RegularExpressions.Regex(@"\bInitQuestStamps\(\);\s*(\w+\(\);\s*)*?BackfillMuleMasteryStamps\(\);"));
        }

        [TestMethod]
        public void Status_for_a_live_mule_summoned_before_mastery_says_it_arrives_at_the_next_summon()
        {
            var pending = MuleStatusText.Lines("Lugian", 300, 100, false, 1, 1, 300, 0, 0, true, 0, mastery: false, masteryPending: true);

            Assert.IsTrue(pending.Contains(MuleMastery.PendingStatusLine));
            Assert.IsFalse(pending.Contains(MuleMastery.StatusLine), "Frenzy, Mana Rush and the size are not active yet");
            Assert.IsTrue(MuleMastery.PendingStatusLine.Length < MuleStatusText.ChatLineLimit);
        }

        // ---- the status line ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Status_names_mastery_only_for_a_mastered_form()
        {
            var plain = MuleStatusText.Lines("Lugian", 299, 100, false, 1, 1, 299, 0, 0, true, 0, mastery: MuleMastery.IsMastered(299));
            var master = MuleStatusText.Lines("Lugian", 300, 100, false, 1, 1, 300, 0, 0, true, 0, mastery: MuleMastery.IsMastered(300));

            Assert.IsFalse(plain.Contains(MuleMastery.StatusLine));
            Assert.IsTrue(master.Contains(MuleMastery.StatusLine));
            Assert.IsTrue(MuleMastery.StatusLine.Length < MuleStatusText.ChatLineLimit);
        }
    }
}
