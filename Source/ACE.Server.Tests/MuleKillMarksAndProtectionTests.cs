using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Command.Handlers;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;
using ACE.Server.Tests.ThreadDungeons;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: mule kill Marks of the Hopeslayer (mule_kill_marks, mule_kill_marks_daily_cap) and the /mk "non mule-kill" window
    /// (mule_kill_protection_minutes). Seeds all four keys and the arena reset keys, and restores them: PropertyManager's caches are shared
    /// by every test class. The clocks are seams, so no test sleeps.
    /// </summary>
    [TestClass]
    public class MuleKillMarksAndProtectionTests
    {
        private long savedMarks, savedCap, savedMinutes, savedCooldown, savedResetHour;
        private string savedZone;
        private double savedRange;
        private DateTime now;

        private readonly object gate = new object();
        private List<Player> marks;
        private List<(Player Owner, string Text)> notices;
        private List<(Player Owner, string Text)> chats;

        private Player ann, bob, cat;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            savedMarks = PropertyManager.GetLong("mule_kill_marks").Item;
            savedCap = PropertyManager.GetLong("mule_kill_marks_daily_cap").Item;
            savedMinutes = PropertyManager.GetLong("mule_kill_protection_minutes").Item;
            savedCooldown = PropertyManager.GetLong("mule_duel_pair_cooldown_minutes").Item;
            savedResetHour = PropertyManager.GetLong("pvp_arena_blood_reset_hour", 0).Item;
            savedZone = PropertyManager.GetString("pvp_arena_blood_reset_timezone", "America/New_York").Item;
            savedRange = PropertyManager.GetDouble("mule_duel_range").Item;

            PropertyManager.ModifyLong("mule_kill_marks", 2);
            PropertyManager.ModifyLong("mule_kill_marks_daily_cap", 50);
            PropertyManager.ModifyLong("mule_kill_protection_minutes", 60);
            PropertyManager.ModifyLong("mule_duel_pair_cooldown_minutes", 0);
            PropertyManager.ModifyLong("pvp_arena_blood_reset_hour", 0);
            PropertyManager.ModifyString("pvp_arena_blood_reset_timezone", "America/New_York");
            PropertyManager.ModifyDouble("mule_duel_range", 20.0);

            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
            Creature.ResetMuleXpSeams();
            DuelKit.UseFlatWorld();

            now = new DateTime(2026, 12, 18, 15, 0, 0, DateTimeKind.Utc);
            MuleKillProtection.UtcNow = () => now;
            MuleKillMarksLedger.UtcNow = () => now;
            MuleDuelCooldown.UtcNow = () => now;

            marks = new List<Player>();
            notices = new List<(Player, string)>();
            chats = new List<(Player, string)>();

            Creature.MuleXpPayout = (owner, form, xp, kill) => { };
            Creature.MuleDuelKillPayout = (owner, form) => { };
            Creature.MuleKillMarksPayout = owner => { lock (gate) marks.Add(owner); };
            Creature.MuleKillProtectionNotice = (owner, text) => { lock (gate) notices.Add((owner, text)); };
            Creature.MuleDuelWithheldNotice = (owner, text) => { };

            Player.MuleChatSeam = (owner, text) => { lock (gate) chats.Add((owner, text)); };
            Player.MuleKillMarksDeliverSeam = (owner, amount) => amount;
            Player.MuleKillMarksBankSeam = (owner, amount) => { };

            ann = FightingMuleTestKit.BarePlayer(9901, "Ann");
            bob = FightingMuleTestKit.BarePlayer(9902, "Bob");
            cat = FightingMuleTestKit.BarePlayer(9903, "Cat");
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyLong("mule_kill_marks", savedMarks);
            PropertyManager.ModifyLong("mule_kill_marks_daily_cap", savedCap);
            PropertyManager.ModifyLong("mule_kill_protection_minutes", savedMinutes);
            PropertyManager.ModifyLong("mule_duel_pair_cooldown_minutes", savedCooldown);
            PropertyManager.ModifyLong("pvp_arena_blood_reset_hour", savedResetHour);
            PropertyManager.ModifyString("pvp_arena_blood_reset_timezone", savedZone);
            PropertyManager.ModifyDouble("mule_duel_range", savedRange);

            Player.MuleChatSeam = null;
            Player.MuleKillMarksDeliverSeam = null;
            Player.MuleKillMarksBankSeam = null;
            Player.MuleKillMarksCountSeam = null;

            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
            Creature.ResetMuleXpSeams();
            MuleLevelStore.ResetForTests();
        }

        // ---- protection state ------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Window_arms_expires_and_restarts()
        {
            Assert.IsFalse(MuleKillProtection.IsProtected(100));

            MuleKillProtection.ArmAfterMuleDeath(100);
            Assert.IsTrue(MuleKillProtection.IsProtected(100));
            Assert.IsFalse(MuleKillProtection.IsProtected(101), "per account");

            now = now.AddMinutes(59);
            Assert.IsTrue(MuleKillProtection.IsProtected(100));

            // a second death restarts the full hour
            MuleKillProtection.ArmAfterMuleDeath(100);
            now = now.AddMinutes(59);
            Assert.IsTrue(MuleKillProtection.IsProtected(100), "restarted: 59 minutes after the second death");

            now = now.AddMinutes(2);
            Assert.IsFalse(MuleKillProtection.IsProtected(100), "expired");
            Assert.AreEqual(TimeSpan.Zero, MuleKillProtection.WindowLeft(100));
        }

        [TestMethod]
        public void A_new_death_restarts_the_window_and_undoes_mk_on()
        {
            MuleKillProtection.ArmAfterMuleDeath(100);
            Assert.IsTrue(MuleKillProtection.SetOn(100));
            Assert.IsFalse(MuleKillProtection.IsProtected(100));

            MuleKillProtection.ArmAfterMuleDeath(100);
            Assert.IsTrue(MuleKillProtection.IsProtected(100));
        }

        [TestMethod]
        public void Off_is_refused_outside_the_window_and_allowed_inside()
        {
            Assert.IsFalse(MuleKillProtection.TrySetOff(100, out var none));
            Assert.AreEqual(TimeSpan.Zero, none);
            Assert.IsFalse(MuleKillProtection.IsProtected(100), "a refused /mk off protects nothing");

            MuleKillProtection.ArmAfterMuleDeath(100);
            now = now.AddMinutes(20);

            Assert.IsTrue(MuleKillProtection.TrySetOff(100, out var left));
            Assert.AreEqual(TimeSpan.FromMinutes(40), left);
            Assert.IsTrue(MuleKillProtection.IsProtected(100));
            Assert.AreEqual(TimeSpan.FromMinutes(40), MuleKillProtection.WindowLeft(100), "off does not extend the window");

            now = now.AddMinutes(41);
            Assert.IsFalse(MuleKillProtection.TrySetOff(100, out _), "the window ended");
        }

        [TestMethod]
        public void On_inside_the_window_unprotects_and_outside_is_a_noop()
        {
            Assert.IsFalse(MuleKillProtection.SetOn(100));

            MuleKillProtection.ArmAfterMuleDeath(100);
            Assert.IsTrue(MuleKillProtection.SetOn(100));
            Assert.IsFalse(MuleKillProtection.IsProtected(100));

            // off again inside the same window works, on the remaining time
            Assert.IsTrue(MuleKillProtection.TrySetOff(100, out _));
            Assert.IsTrue(MuleKillProtection.IsProtected(100));
        }

        [TestMethod]
        public void Setting_zero_or_less_turns_the_feature_off()
        {
            PropertyManager.ModifyLong("mule_kill_protection_minutes", 0);

            MuleKillProtection.ArmAfterMuleDeath(100);
            Assert.IsFalse(MuleKillProtection.IsProtected(100));

            PropertyManager.ModifyLong("mule_kill_protection_minutes", -5);
            MuleKillProtection.ArmAfterMuleDeath(100);
            Assert.IsFalse(MuleKillProtection.IsProtected(100));
        }

        // ---- hostility -------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_protected_account_on_either_side_makes_the_pair_not_hostile()
        {
            var a = DuelKit.Mule(ann, "10.0.0.1", 50f);
            var b = DuelKit.Mule(bob, "10.0.0.2", 55f);

            Assert.IsTrue(FightingMuleRegistry.AreHostile(a, b));

            MuleKillProtection.ArmAfterMuleDeath(9902);
            Assert.IsFalse(FightingMuleRegistry.AreHostile(a, b), "the victim's mule is not attacked");
            Assert.IsFalse(FightingMuleRegistry.AreHostile(b, a), "and does not attack: symmetric");

            now = now.AddMinutes(61);
            Assert.IsTrue(FightingMuleRegistry.AreHostile(a, b), "the window ended");

            MuleKillProtection.ArmAfterMuleDeath(9901);
            Assert.IsFalse(FightingMuleRegistry.AreHostile(a, b), "the other account protected");
            Assert.IsFalse(FightingMuleRegistry.AreHostile(b, a));

            MuleKillProtection.SetOn(9901);
            Assert.IsTrue(FightingMuleRegistry.AreHostile(a, b), "/mk on lifts it");
        }

        [TestMethod]
        public void A_duel_target_is_dropped_on_the_next_recheck_once_protected()
        {
            var a = DuelKit.Mule(ann, "10.0.0.1", 50f);
            var b = DuelKit.Mule(bob, "10.0.0.2", 55f);
            FightingMuleRegistry.Add(a);
            FightingMuleRegistry.Add(b);

            Assert.IsNotNull(FightingMuleRegistry.NearestHostile(a, 20.0));

            MuleKillProtection.ArmAfterMuleDeath(9902);

            Assert.IsNull(FightingMuleRegistry.NearestHostile(a, 20.0), "the re-check finds nobody hostile");
        }

        // ---- /mk command -----------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Mk_command_parser_and_texts()
        {
            Assert.AreEqual("Mule kill is ON: your mule fights other players' mules.", MuleKillCommand.Run(new string[0], 100));
            Assert.AreEqual("Mule kill is already ON.", MuleKillCommand.Run(new[] { "on" }, 100));
            Assert.AreEqual("You can only turn mule kill off for 1 hour after your mule is killed by another player's mule. Mule kill stays ON.", MuleKillCommand.Run(new[] { "off" }, 100));
            Assert.AreEqual("Usage: /mk [on|off]", MuleKillCommand.Run(new[] { "maybe" }, 100));
            Assert.AreEqual("Usage: /mk [on|off]", MuleKillCommand.Run(new[] { "on", "off" }, 100));

            MuleKillProtection.ArmAfterMuleDeath(100);
            now = now.AddMinutes(10).AddSeconds(30);

            Assert.AreEqual("Mule kill is OFF for 50 minutes more. Type /mk on to fight sooner.", MuleKillCommand.Run(new string[0], 100));
            Assert.AreEqual("Mule kill OFF for 50 minutes more: your mule will not fight other players' mules. This only lasts until 1 hour after your mule was killed by another mule, then mule kill turns back on.", MuleKillCommand.Run(new[] { "OFF" }, 100));
            Assert.AreEqual("Mule kill ON: your mule will fight other players' mules again.", MuleKillCommand.Run(new[] { "on" }, 100));
            Assert.AreEqual("Mule kill is ON: your mule fights other players' mules.", MuleKillCommand.Run(new string[0], 100), "opted in inside the window reads as ON");
        }

        [TestMethod]
        public void Mk_texts_follow_the_window_setting()
        {
            PropertyManager.ModifyLong("mule_kill_protection_minutes", 30);

            StringAssert.Contains(MuleKillCommand.Run(new[] { "off" }, 100), "for 30 minutes after your mule is killed");
            Assert.AreEqual("Your mule was slain by another player's mule. Mule kill is OFF for 30 minutes: your mule will not fight other players' mules. Type /mk on to fight again sooner.", MuleKillText.DeathNotice(MuleKillProtection.Length()));
            Assert.AreEqual("Your mule was slain by another player's mule. Mule kill is OFF for 1 hour: your mule will not fight other players' mules. Type /mk on to fight again sooner.", MuleKillText.DeathNotice(TimeSpan.FromMinutes(60)));
            Assert.AreEqual("1 minute", MuleKillText.LeftPhrase(TimeSpan.FromSeconds(5)), "rounded up, never below 1");
        }

        [TestMethod]
        public void Mk_slash_command_is_recognised_like_mule()
        {
            Assert.IsTrue(MuleCommands.IsMkSlashCommand("/mk"));
            Assert.IsTrue(MuleCommands.IsMkSlashCommand("/MK off"));
            Assert.IsFalse(MuleCommands.IsMkSlashCommand("/mkx"));
            Assert.IsFalse(MuleCommands.IsMkSlashCommand("mk"));
        }

        [TestMethod]
        public void Mule_help_lists_mk()
        {
            StringAssert.Contains(MuleCommandParser.HelpText, "/mk [on|off]");
            StringAssert.Contains(MuleCommandParser.HelpText, "mule kill on/off (off only for 1 hour after your mule is killed by another mule)");
            Assert.IsTrue(MuleCommandParser.HelpLines.Any(l => l.StartsWith("/mk [on|off]") && l.IndexOf("- mule kill") == 31));
        }

        // ---- the duel payout -------------------------------------------------------------------------------------------------------

        private static DamageHistoryInfo Killer(FightingMule mule) => new DamageHistoryInfo(mule, 100);

        private void PayDuel(FightingMule killer, Player winnerOwner, uint victimAccount, Player victimOwner, params (Player Owner, uint Form, float Damage)[] extraSlices)
        {
            var slices = new List<(Player Owner, uint Form, float Damage)> { (winnerOwner, DuelKit.Lugian, 80f) };
            slices.AddRange(extraSlices);

            Creature.PayMuleSlices(slices, 1000, 100f, true, Killer(killer), victimAccount, victimOwner);
        }

        [TestMethod]
        public void A_duel_kill_pays_marks_to_the_winner_owner_only_and_arms_the_victim()
        {
            var killer = DuelKit.Mule(ann, "10.0.0.1");
            var assister = DuelKit.Mule(cat, "10.0.0.3");

            PayDuel(killer, ann, 9902, bob, (cat, DuelKit.Lugian, 20f));

            Assert.AreEqual(1, marks.Count, "one kill, one payout");
            Assert.AreSame(ann, marks[0], "the killing blow's owner, not the assist");
            Assert.IsTrue(MuleKillProtection.IsProtected(9902));
            Assert.IsFalse(MuleKillProtection.IsProtected(9901));
            Assert.IsFalse(MuleKillProtection.IsProtected(9903));
            Assert.AreEqual(1, notices.Count);
            Assert.AreSame(bob, notices[0].Owner);
            StringAssert.Contains(notices[0].Text, "Mule kill is OFF for 1 hour");
        }

        [TestMethod]
        public void A_withheld_duel_kill_pays_no_marks_but_still_arms_the_victim()
        {
            PropertyManager.ModifyLong("mule_duel_pair_cooldown_minutes", 30);

            var killer = DuelKit.Mule(ann, "10.0.0.1");

            PayDuel(killer, ann, 9902, bob);
            Assert.AreEqual(1, marks.Count, "the first kill pays");

            marks.Clear();
            MuleKillProtection.ResetForTests();
            MuleKillProtection.UtcNow = () => now;

            PayDuel(killer, ann, 9902, bob);

            Assert.AreEqual(0, marks.Count, "the pair is on cooldown: no marks");
            Assert.IsTrue(MuleKillProtection.IsProtected(9902), "the victim is protected regardless");
        }

        [TestMethod]
        public void A_monster_kill_pays_no_marks_and_arms_nobody()
        {
            var killer = DuelKit.Mule(ann, "10.0.0.1");

            Creature.PayMuleSlices(new List<(Player, uint, float)> { (ann, DuelKit.Lugian, 100f) }, 1000, 100f, false, Killer(killer), 0, null);

            Assert.AreEqual(0, marks.Count);
            Assert.AreEqual(0, notices.Count);
            Assert.IsFalse(MuleKillProtection.IsProtected(9901));
        }

        [TestMethod]
        public void An_assist_alone_pays_no_marks()
        {
            var killer = DuelKit.Mule(ann, "10.0.0.1");

            // the killing blow came from Ann's mule but only Cat's slice is in the list (Ann's owner could not be resolved)
            Creature.PayMuleSlices(new List<(Player, uint, float)> { (cat, DuelKit.Lugian, 100f) }, 1000, 100f, true, Killer(killer), 9902, bob);

            Assert.AreEqual(0, marks.Count);
        }

        [TestMethod]
        public void A_mule_killed_by_a_monster_or_its_own_account_arms_nobody()
        {
            var own = DuelKit.Mule(bob, "10.0.0.2");

            PayDuel(own, bob, 9902, bob);
            Assert.IsFalse(MuleKillProtection.IsProtected(9902), "same account is not another player's mule");

            Creature.PayMuleSlices(new List<(Player, uint, float)> { (bob, DuelKit.Lugian, 100f) }, 1000, 100f, true, null, 9902, bob);
            Assert.IsFalse(MuleKillProtection.IsProtected(9902), "no killer");
        }

        [TestMethod]
        public void Setting_zero_arms_nobody_and_sends_no_notice()
        {
            PropertyManager.ModifyLong("mule_kill_protection_minutes", 0);

            var killer = DuelKit.Mule(ann, "10.0.0.1");
            PayDuel(killer, ann, 9902, bob);

            Assert.IsFalse(MuleKillProtection.IsProtected(9902));
            Assert.AreEqual(0, notices.Count);
            Assert.AreEqual(1, marks.Count, "the marks are independent of the window setting");
        }

        // ---- daily cap -------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Cap_24_kills_48_then_25th_pays_2_to_reach_50_and_26th_pays_0_with_the_cap_message()
        {
            for (var i = 0; i < 24; i++)
                ann.EarnMuleKillMarks();

            Assert.AreEqual(24, chats.Count);
            Assert.IsTrue(chats.All(c => c.Text == "Your mule's kill earned you 2 Marks of the Hopeslayer."));

            ann.EarnMuleKillMarks();
            Assert.AreEqual("Your mule's kill earned you 2 Marks of the Hopeslayer.", chats.Last().Text, "48 + 2 = 50");

            ann.EarnMuleKillMarks();
            Assert.AreEqual("Your account has reached today's limit of 50 Marks of the Hopeslayer from mule kills.", chats.Last().Text);
            Assert.AreEqual(26, chats.Count);

            ann.EarnMuleKillMarks();
            Assert.AreEqual(27, chats.Count, "still capped");
            StringAssert.Contains(chats.Last().Text, "limit");
        }

        [TestMethod]
        public void Cap_51_last_kill_pays_1()
        {
            PropertyManager.ModifyLong("mule_kill_marks_daily_cap", 51);

            for (var i = 0; i < 26; i++)
                ann.EarnMuleKillMarks();

            Assert.AreEqual("Your mule's kill earned you 1 Mark of the Hopeslayer.", chats[25].Text);

            ann.EarnMuleKillMarks();
            StringAssert.Contains(chats.Last().Text, "limit of 51");
        }

        [TestMethod]
        public void Cap_is_per_account_not_per_character()
        {
            PropertyManager.ModifyLong("mule_kill_marks_daily_cap", 2);

            var annAlt = FightingMuleTestKit.BarePlayer(9901, "AnnAlt");

            ann.EarnMuleKillMarks();
            annAlt.EarnMuleKillMarks();

            StringAssert.Contains(chats[0].Text, "earned you 2");
            StringAssert.Contains(chats[1].Text, "limit");

            bob.EarnMuleKillMarks();
            StringAssert.Contains(chats[2].Text, "earned you 2");
        }

        [TestMethod]
        public void Cap_resets_on_the_next_day()
        {
            PropertyManager.ModifyLong("mule_kill_marks_daily_cap", 2);

            ann.EarnMuleKillMarks();
            ann.EarnMuleKillMarks();
            StringAssert.Contains(chats.Last().Text, "limit");

            now = now.AddHours(25);

            ann.EarnMuleKillMarks();
            StringAssert.Contains(chats.Last().Text, "earned you 2");
        }

        [TestMethod]
        public void Cap_zero_or_less_is_no_cap()
        {
            PropertyManager.ModifyLong("mule_kill_marks_daily_cap", 0);

            for (var i = 0; i < 40; i++)
                ann.EarnMuleKillMarks();

            Assert.IsTrue(chats.All(c => c.Text.StartsWith("Your mule's kill earned you 2")));
        }

        [TestMethod]
        public void Marks_setting_zero_pays_nothing_and_says_nothing()
        {
            PropertyManager.ModifyLong("mule_kill_marks", 0);

            ann.EarnMuleKillMarks();

            Assert.AreEqual(0, chats.Count);
        }

        [TestMethod]
        public void A_full_pack_banks_the_remainder_and_says_so()
        {
            var banked = 0;
            Player.MuleKillMarksDeliverSeam = (owner, amount) => 1;
            Player.MuleKillMarksBankSeam = (owner, amount) => banked += amount;

            ann.EarnMuleKillMarks();

            Assert.AreEqual(1, banked);
            Assert.AreEqual("Your mule's kill earned you 2 Marks of the Hopeslayer. (1 sent to your bank: your pack is full.)", chats.Single().Text);
        }

        [TestMethod]
        public void A_delivery_that_throws_banks_everything()
        {
            var banked = 0;
            Player.MuleKillMarksDeliverSeam = (owner, amount) => throw new InvalidOperationException("no room");
            Player.MuleKillMarksBankSeam = (owner, amount) => banked += amount;

            ann.EarnMuleKillMarks();

            Assert.AreEqual(2, banked);
        }

        [TestMethod]
        public void The_cap_is_claimed_atomically_across_threads()
        {
            PropertyManager.ModifyLong("mule_kill_marks_daily_cap", 50);

            var paid = 0;
            System.Threading.Tasks.Parallel.For(0, 4000, i =>
            {
                var grant = MuleKillMarksLedger.Claim(77, out _);
                System.Threading.Interlocked.Add(ref paid, grant);
            });

            Assert.AreEqual(50, paid);
        }

        [TestMethod]
        public void A_delivery_that_puts_marks_in_the_pack_and_then_throws_banks_only_the_rest()
        {
            // the deliverer lands 1 of the 2 marks in the pack, then throws (a send or a save failed after the stack was created)
            var pack = 10;
            var banked = 0;
            Player.MuleKillMarksCountSeam = owner => pack;
            Player.MuleKillMarksDeliverSeam = (owner, amount) => { pack += 1; throw new InvalidOperationException("send failed"); };
            Player.MuleKillMarksBankSeam = (owner, amount) => banked += amount;

            ann.EarnMuleKillMarks();

            Assert.AreEqual(1, banked, "grant 2 - 1 that arrived: the stack that reached the pack is not banked as well");
            Assert.AreEqual("Your mule's kill earned you 2 Marks of the Hopeslayer. (1 sent to your bank: your pack is full.)", chats.Single().Text);
        }

        [TestMethod]
        public void A_count_that_throws_falls_back_to_the_deliverers_own_counter()
        {
            var banked = 0;
            Player.MuleKillMarksCountSeam = owner => throw new InvalidOperationException("count failed");
            Player.MuleKillMarksDeliverSeam = (owner, amount) => 1;
            Player.MuleKillMarksBankSeam = (owner, amount) => banked += amount;

            ann.EarnMuleKillMarks();

            Assert.AreEqual(1, banked);
        }

        [TestMethod]
        public void Toggling_never_loses_a_concurrent_arm_and_never_moves_the_window_end()
        {
            long ticks = 0;
            var origin = now;
            MuleKillProtection.UtcNow = () => origin.AddSeconds(System.Threading.Interlocked.Read(ref ticks));

            MuleKillProtection.ArmAfterMuleDeath(500);

            var stop = false;
            var togglers = Enumerable.Range(0, 3).Select(t => System.Threading.Tasks.Task.Run(() =>
            {
                while (!System.Threading.Volatile.Read(ref stop))
                {
                    MuleKillProtection.TrySetOff(500, out _);
                    MuleKillProtection.SetOn(500);
                }
            })).ToArray();

            const int arms = 20000;

            for (var i = 1; i <= arms; i++)
            {
                System.Threading.Interlocked.Exchange(ref ticks, i);
                MuleKillProtection.ArmAfterMuleDeath(500);
            }

            System.Threading.Volatile.Write(ref stop, true);
            System.Threading.Tasks.Task.WaitAll(togglers);

            // the clock back at the origin: the window left is the LAST arm's end (arms seconds past the origin plus the hour), whatever interleaved
            System.Threading.Interlocked.Exchange(ref ticks, 0);
            Assert.AreEqual(TimeSpan.FromMinutes(60) + TimeSpan.FromSeconds(arms), MuleKillProtection.WindowLeft(500), "a toggle never wrote a stale, earlier end over the latest arm");
        }

        [TestMethod]
        public void Toggling_keeps_the_same_window_end()
        {
            MuleKillProtection.ArmAfterMuleDeath(501);
            var first = MuleKillProtection.WindowLeft(501);

            for (var i = 0; i < 5; i++)
            {
                Assert.IsTrue(MuleKillProtection.TrySetOff(501, out _));
                Assert.IsTrue(MuleKillProtection.SetOn(501));
            }

            Assert.AreEqual(first, MuleKillProtection.WindowLeft(501), "N toggles at a fixed clock leave the end where the death put it");

            now = now.AddMinutes(30);
            Assert.IsTrue(MuleKillProtection.TrySetOff(501, out var left));
            Assert.AreEqual(TimeSpan.FromMinutes(30), left);
            now = now.AddMinutes(31);
            Assert.IsFalse(MuleKillProtection.IsProtected(501), "off never extended the window");
        }

        [TestMethod]
        public void With_the_feature_off_mk_off_and_status_say_so()
        {
            PropertyManager.ModifyLong("mule_kill_protection_minutes", 0);

            Assert.AreEqual("Mule kill protection is turned off on this server.", MuleKillCommand.Run(new[] { "off" }, 100));
            Assert.AreEqual("Mule kill protection is turned off on this server.", MuleKillCommand.Run(new string[0], 100));
            Assert.AreEqual("Mule kill is already ON.", MuleKillCommand.Run(new[] { "on" }, 100));
        }

        // ---- the runtime wiring ----------------------------------------------------------------------------------------------------

        private static void GiveRealQueue(Player player)
        {
            var field = typeof(Player).GetField("actionQueue", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            field.SetValue(player, new ACE.Server.Entity.Actions.ActionQueue());
        }

        private static void RunQueue(Player player)
        {
            var field = typeof(Player).GetField("actionQueue", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            ((ACE.Server.Entity.Actions.ActionQueue)field.GetValue(player)).RunActions();
        }

        [TestMethod]
        public void The_default_seams_hand_the_marks_to_the_winner_and_the_notice_to_the_victim_on_their_own_queues()
        {
            Creature.ResetMuleXpSeams();   // the production defaults, not the test recorders

            GiveRealQueue(ann);
            GiveRealQueue(bob);

            var earned = new List<Player>();
            Player.MuleKillMarksDeliverSeam = (owner, amount) => { lock (gate) earned.Add(owner); return amount; };
            Creature.MuleXpPayout = (owner, form, xp, kill) => { };
            Creature.MuleDuelKillPayout = (owner, form) => { };

            var killer = DuelKit.Mule(ann, "10.0.0.1");
            PayDuel(killer, ann, 9902, bob);

            Assert.AreEqual(0, earned.Count, "nothing runs on the loop's thread: it is queued on the owner");
            Assert.AreEqual(0, chats.Count);

            RunQueue(bob);
            Assert.AreEqual(1, chats.Count, "the death notice runs on the VICTIM owner's queue");
            Assert.AreSame(bob, chats[0].Owner);
            StringAssert.Contains(chats[0].Text, "Mule kill is OFF");
            Assert.AreEqual(0, earned.Count);

            RunQueue(ann);
            Assert.AreEqual(1, earned.Count, "the marks run on the WINNER owner's queue");
            Assert.AreSame(ann, earned[0]);
        }

        [TestMethod]
        public void GameActionTalk_rewrites_slash_mk_before_the_at_branch()
        {
            var talk = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Network/GameAction/Actions/GameActionTalk.cs"),
                "public static void Handle(ClientMessage clientMessage, Session session)");

            var intercept = talk.IndexOf("MuleCommands.IsMkSlashCommand(message)", StringComparison.Ordinal);
            var atBranch = talk.IndexOf("if (message.StartsWith(\"@\"))", StringComparison.Ordinal);

            Assert.IsTrue(intercept > 0, "GameActionTalk does not intercept /mk");
            Assert.IsTrue(atBranch > intercept, "the rewrite must precede the @ branch");
            StringAssert.Contains(talk.Substring(intercept, 140), "message = \"@\" + message.Substring(1);");
        }

        [TestMethod]
        public void Settings_have_the_agreed_defaults()
        {
            // read in Setup before it seeds anything, so these are what LoadDefaultProperties (or a prior class's restore) left
            Assert.AreEqual(2L, savedMarks);
            Assert.AreEqual(50L, savedCap);
            Assert.AreEqual(60L, savedMinutes);
        }
    }
}
