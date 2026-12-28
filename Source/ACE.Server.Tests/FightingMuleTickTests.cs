using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Common;
using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules review round 1 (I1, I2): the end-of-life path DRIVEN through <c>TickLifetime</c> (not a hand-picked reason), the
    /// /mule commands and the summon refusals, the off-thread progress flush, the settings cache and the spawn release. The owner's
    /// physics state is answered by FightingMule.OwnerStateReader; everything downstream of it (EndReason, the area rule with its real
    /// settings, EndNow, the owner hop) is the production code.
    /// </summary>
    [TestClass]
    public class FightingMuleTickTests
    {
        private const uint Account = 9701;

        private long savedBlockSeconds;
        private string savedAllowlist, savedDenylist, savedVaultDenylist;
        private bool savedCombatEnabled;
        private Action<Action> savedSchedule;
        private Func<uint, (bool, List<AccountMuleLevel>)> savedLoad;
        private Func<AccountMuleLevel, bool> savedSave;
        private MuleLinearCurve curve;

        private List<string> chat;
        private FightingMule.MuleOwnerState ownerState;
        private int stateReads;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            savedBlockSeconds = PropertyManager.GetLong("mule_combat_resummon_block_seconds").Item;
            savedAllowlist = PropertyManager.GetString("account_vault_allowlist").Item;
            savedVaultDenylist = PropertyManager.GetString("account_vault_denylist").Item;
            savedDenylist = PropertyManager.GetString("mule_combat_denylist").Item;
            savedCombatEnabled = PropertyManager.GetBool("mule_combat_enabled").Item;

            PropertyManager.ModifyLong("mule_combat_resummon_block_seconds", 120);
            PropertyManager.ModifyBool("mule_combat_enabled", true);
            PropertyManager.ModifyString("account_vault_allowlist", "0090");
            PropertyManager.ModifyString("account_vault_denylist", "");
            PropertyManager.ModifyString("mule_combat_denylist", "0066,0067,0069,00BC,586B");

            savedSchedule = MuleLevelStore.Schedule;
            savedLoad = MuleLevelStore.LoadSource;
            savedSave = MuleLevelStore.SaveSource;
            curve = new MuleLinearCurve();
            MuleLevelStore.Schedule = work => work();
            MuleLevelStore.LoadSource = id => (true, new List<AccountMuleLevel>());
            MuleLevelStore.SaveSource = _ => true;
            MuleLevelStore.ResetForTests();

            MuleCombatArea.ResetSeams();
            MuleCombatArea.GauntletRunInInstance = _ => null;
            MuleCombatArea.TrialInInstance = _ => false;
            MuleCombatArea.SpeedCourseInInstance = _ => false;
            MuleCombatArea.PvpMatchAt = _ => false;

            chat = new List<string>();
            Player.MuleChatSeam = (p, text) => chat.Add(text);

            stateReads = 0;
            ownerState = Healthy();

            FightingMule.OnOwnerThread = (owner, action) => action();
            FightingMule.OwnerRunRateReader = owner => 4.0f;
            FightingMule.HousingTest = _ => false;
            FightingMule.OwnerStateReader = (mule, owner, here) => { stateReads++; return ownerState; };
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyLong("mule_combat_resummon_block_seconds", savedBlockSeconds);
            PropertyManager.ModifyString("account_vault_allowlist", savedAllowlist);
            PropertyManager.ModifyString("account_vault_denylist", savedVaultDenylist);
            PropertyManager.ModifyString("mule_combat_denylist", savedDenylist);
            PropertyManager.ModifyBool("mule_combat_enabled", savedCombatEnabled);

            MuleLevelStore.Schedule = savedSchedule;
            MuleLevelStore.LoadSource = savedLoad;
            MuleLevelStore.SaveSource = savedSave;
            curve.Dispose();
            MuleLevelStore.ResetForTests();

            Player.MuleChatSeam = null;
            FightingMule.ResetSeams();
            MuleCombatArea.ResetSeams();
        }

        private static FightingMule.MuleOwnerState Healthy() => new FightingMule.MuleOwnerState { HoldsMule = true, SameInstance = true, Distance = 5.0f };

        private static Position At(ushort landblock, uint instance = 0) => new Position
        {
            LandblockId = new LandblockId(landblock),
            PositionX = 50f,
            PositionY = 50f,
            PositionZ = 0f,
            RotationW = 1f,
            Instance = instance,
        };

        /// <summary>An owner standing at <paramref name="at"/>, holding a mule that stands at <paramref name="muleAt"/> (default: the same place).</summary>
        private static (Player Owner, FightingMule Mule) Pair(Position at, Position muleAt = null)
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            owner.Location = at;

            var mule = FightingMuleTestKit.MuleOf(owner);
            mule.Location = muleAt ?? at;
            owner.CombatMule = mule;

            return (owner, mule);
        }

        // ---- the area rule, through the tick ------------------------------------------------------------------------------------

        [TestMethod]
        public void Tick_in_a_peaceful_area_ends_the_mule_with_the_vault_line_and_no_block()
        {
            var (owner, mule) = Pair(At(0x0090));

            Assert.IsTrue(mule.TickLifetime(1000.0), "the tick reports the mule ended");

            Assert.IsTrue(mule.IsDestroyed);
            Assert.AreEqual("peaceful", mule.RemovalReason);
            Assert.IsNull(owner.CombatMule);
            Assert.IsNull(owner.MuleCombatBlockedUntil);
            CollectionAssert.AreEqual(new[] { "Your mule returns to your vault." }, chat);
        }

        [TestMethod]
        public void Tick_on_open_ground_keeps_the_mule()
        {
            var (owner, mule) = Pair(At(0x0123));

            Assert.IsFalse(mule.TickLifetime(1000.0));

            Assert.IsFalse(mule.IsDestroyed);
            Assert.AreSame(mule, owner.CombatMule);
            Assert.AreEqual(0, chat.Count);
        }

        [TestMethod]
        public void Tick_in_a_Threads_style_ephemeral_instance_keeps_the_mule()
        {
            var (_, mule) = Pair(At(0x0123, instance: 0x80010005));

            Assert.IsFalse(mule.TickLifetime(1000.0));
            Assert.IsFalse(mule.IsDestroyed);
        }

        [TestMethod]
        public void Tick_in_a_refused_activity_ends_the_mule_with_the_cannot_fight_line_and_no_block()
        {
            MuleCombatArea.TrialInInstance = i => i == 0x80010007;

            var (owner, mule) = Pair(At(0x0123, instance: 0x80010007));

            Assert.IsTrue(mule.TickLifetime(1000.0));

            Assert.AreEqual("refusedarea", mule.RemovalReason);
            Assert.IsNull(owner.CombatMule);
            Assert.IsNull(owner.MuleCombatBlockedUntil);
            CollectionAssert.AreEqual(new[] { "Your mule cannot fight here." }, chat);
        }

        [TestMethod]
        public void Tick_in_a_combat_denylisted_landblock_ends_the_mule()
        {
            var (_, mule) = Pair(At(0x0066));

            Assert.IsTrue(mule.TickLifetime(1000.0));
            Assert.AreEqual("refusedarea", mule.RemovalReason);
        }

        [TestMethod]
        public void Tick_with_combat_switched_off_ends_a_mule_already_out()
        {
            PropertyManager.ModifyBool("mule_combat_enabled", false);

            var (_, mule) = Pair(At(0x0123));

            Assert.IsTrue(mule.TickLifetime(1000.0));
            Assert.AreEqual("refusedarea", mule.RemovalReason);
        }

        [TestMethod]
        public void The_area_is_read_at_the_owners_position_not_the_mules()
        {
            // the owner has walked into the allowlisted (peaceful) landblock; the mule is still on open ground behind it
            var (_, mule) = Pair(at: At(0x0090), muleAt: At(0x0123));

            Assert.IsTrue(mule.TickLifetime(1000.0));
            Assert.AreEqual("peaceful", mule.RemovalReason);

            // and the other way round: the owner is on open ground, the mule has strayed onto the peaceful landblock
            var (_, other) = Pair(at: At(0x0123), muleAt: At(0x0090));

            Assert.IsFalse(other.TickLifetime(2000.0));
            Assert.IsFalse(other.IsDestroyed);
        }

        // ---- the owner, through the tick ------------------------------------------------------------------------------------------

        [TestMethod]
        public void Tick_ends_the_mule_when_the_owner_is_too_far_or_on_another_instance()
        {
            ownerState = Healthy();
            ownerState.Distance = FightingMule.LeashDistance + 1;
            var (_, far) = Pair(At(0x0123));
            Assert.IsTrue(far.TickLifetime(1000.0));
            Assert.AreEqual("leash", far.RemovalReason);

            ownerState = Healthy();
            ownerState.SameInstance = false;
            var (_, elsewhere) = Pair(At(0x0123));
            Assert.IsTrue(elsewhere.TickLifetime(1000.0));
            Assert.AreEqual("leash", elsewhere.RemovalReason);
        }

        [DataTestMethod]
        [DataRow("lost")]
        [DataRow("dead")]
        [DataRow("portal")]
        [DataRow("superseded")]
        public void Tick_ends_the_mule_for_an_owner_that_is_gone_dead_portaling_or_no_longer_holds_it_and_sets_no_block(string what)
        {
            ownerState = Healthy();

            switch (what)
            {
                case "lost": ownerState.Lost = true; break;
                case "dead": ownerState.Dead = true; break;
                case "portal": ownerState.Teleporting = true; break;
                case "superseded": ownerState.HoldsMule = false; break;
            }

            var (owner, mule) = Pair(At(0x0123));

            Assert.IsTrue(mule.TickLifetime(1000.0));

            Assert.IsTrue(mule.IsDestroyed);
            Assert.IsNull(owner.MuleCombatBlockedUntil, what);
        }

        [TestMethod]
        public void A_lost_owner_never_reaches_the_area_read()
        {
            // the production reader reports Lost for an owner with no physics object; the area rule must not run on a null owner location
            FightingMule.OwnerStateReader = (mule, owner, here) => new FightingMule.MuleOwnerState { Lost = true };

            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = FightingMuleTestKit.MuleOf(owner);
            owner.CombatMule = mule;

            Assert.IsTrue(mule.TickLifetime(1000.0));
            Assert.AreEqual("ownerlost", mule.RemovalReason);
        }

        [TestMethod]
        public void The_production_reader_reports_a_bare_owner_as_lost()
        {
            FightingMule.OwnerStateReader = null;
            FightingMule.ResetSeams();
            FightingMule.OnOwnerThread = (owner, action) => action();
            FightingMule.OwnerRunRateReader = owner => 4.0f;

            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = FightingMuleTestKit.MuleOf(owner);
            mule.Location = owner.Location;
            owner.CombatMule = mule;

            Assert.AreEqual("ownerlost", mule.EndReason(owner, mule.Location, _ => false), "an owner with no physics object is lost");
        }

        [TestMethod]
        public void Tick_is_throttled_to_once_a_second()
        {
            var (_, mule) = Pair(At(0x0123));

            Assert.IsFalse(mule.TickLifetime(1000.0));
            Assert.AreEqual(1, stateReads);

            Assert.IsFalse(mule.TickLifetime(1000.5));
            Assert.AreEqual(1, stateReads, "inside the second: no owner read");

            Assert.IsFalse(mule.TickLifetime(1001.1));
            Assert.AreEqual(2, stateReads);
        }

        [TestMethod]
        public void A_destroyed_mule_ticks_to_true_without_reading_the_owner()
        {
            var (_, mule) = Pair(At(0x0123));
            mule.Destroy();

            Assert.IsTrue(mule.TickLifetime(1000.0));
            Assert.AreEqual(0, stateReads);
        }

        // ---- death ------------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Mule_death_sets_the_block_and_drops_the_link_through_the_owner_hop()
        {
            var (owner, mule) = Pair(At(0x0123));

            var hops = 0;
            FightingMule.OnOwnerThread = (o, action) => { hops++; action(); };

            mule.OnMuleDied();

            Assert.AreEqual(1, hops, "the block is an owner property, written on the owner's thread");
            Assert.IsNull(owner.CombatMule);
            Assert.IsTrue(owner.MuleCombatBlockedUntil.HasValue);
        }

        // ---- /mule dismiss and /mule status ---------------------------------------------------------------------------------------

        [TestMethod]
        public void Dismiss_ends_the_mule_says_so_and_sets_no_block()
        {
            var (owner, mule) = Pair(At(0x0123));

            owner.HandleActionMuleDismiss();

            Assert.IsTrue(mule.IsDestroyed);
            Assert.AreEqual("dismiss", mule.RemovalReason);
            Assert.IsNull(owner.CombatMule);
            Assert.IsNull(owner.MuleCombatBlockedUntil);
            CollectionAssert.AreEqual(new[] { "Your mule returns to your vault." }, chat);
        }

        [TestMethod]
        public void Dismiss_with_no_mule_says_none_is_summoned()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);

            owner.HandleActionMuleDismiss();

            CollectionAssert.AreEqual(new[] { "You have no mule summoned." }, chat);
        }

        // ---- the summon refusals ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void CombatRefusalText_truth_table()
        {
            var denied = MuleSummonHandler.SummonAreaVerdict.Denylisted;
            var outside = MuleSummonHandler.SummonAreaVerdict.OutsideAllowlist;

            Assert.IsNull(Player.CombatRefusalText(denied, true, true, "Danie"), "the vault's own refusal shows for a vault-denylisted landblock");
            Assert.IsNull(Player.CombatRefusalText(outside, false, true, "Danie"), "combat switched off: the vault's own refusal shows");
            Assert.AreEqual("Your mule cannot fight here.", Player.CombatRefusalText(outside, true, true, "Danie"));
            Assert.AreEqual("Only your own mule can fight. Summon Sam's mule in a peaceful area.", Player.CombatRefusalText(outside, true, false, "Sam"));
        }

        [TestMethod]
        public void A_dead_summoner_is_refused_with_the_dead_line()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            owner.Health.Current = 0;

            Assert.IsFalse(owner.TrySummonCombatMule(Account, out var reason));
            Assert.AreEqual("You cannot summon your mule while dead.", reason);
            Assert.IsNull(owner.CombatMule);
        }

        [TestMethod]
        public void A_blocked_summoner_is_told_how_long_and_keeps_the_existing_mule()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var existing = FightingMuleTestKit.MuleOf(owner);
            owner.CombatMule = existing;
            owner.MuleCombatBlockedUntil = (long)Time.GetUnixTime() + 90;

            Assert.IsFalse(owner.TrySummonCombatMule(Account, out var reason));

            StringAssert.Matches(reason, new System.Text.RegularExpressions.Regex(@"^Your mule is still recovering\. Try again in (89|90|91) seconds\.$"));
            Assert.AreSame(existing, owner.CombatMule, "a refused summon replaces nothing");
            Assert.IsFalse(existing.IsDestroyed);
        }

        // ---- I1: the progress flush is never inline on the tick thread --------------------------------------------------------------

        private (Player Owner, FightingMule Mule, List<Action> Queued, Func<int> Saves) FlushFixture()
        {
            var saves = 0;
            var queued = new List<Action>();

            MuleLevelStore.Schedule = work => queued.Add(work);
            MuleLevelStore.LoadSource = id => (true, new List<AccountMuleLevel>());
            MuleLevelStore.SaveSource = _ => { saves++; return true; };
            MuleLevelStore.ResetForTests();

            var owner = FightingMuleTestKit.BarePlayer(Account);
            owner.Location = At(0x0123);

            // InitAsCombatMule stamps OwnerAccountId from the owner; the placement seam refuses so nothing needs a world
            FightingMule.EnterWorldSeam = _ => false;
            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Melee, null, null, Array.Empty<int>());
            var mule = new FightingMule(shaped, new ObjectGuid(0x7E400001));
            Assert.IsFalse(mule.InitAsCombatMule(owner, MuleArchetype.Melee, 1003150, 1));
            Assert.AreEqual(Account, mule.OwnerAccountId);

            owner.CombatMule = mule;

            // one unsaved kill for the account
            MuleLevelStore.AddKill(Account, 1003150, false, 1, "Danie");
            queued.Clear();

            return (owner, mule, queued, () => saves);
        }

        [TestMethod]
        public void Ending_a_mule_does_not_write_to_the_database_on_the_calling_thread()
        {
            var f = FlushFixture();

            f.Mule.EndNow("dismiss");

            Assert.AreEqual(0, f.Saves(), "no database write inline");
            Assert.AreEqual(1, f.Queued.Count, "the flush was handed to the scheduler");

            f.Queued[0]();

            Assert.AreEqual(1, f.Saves(), "and the queued work saves the row");
        }

        [TestMethod]
        public void A_mule_death_does_not_write_to_the_database_on_the_calling_thread()
        {
            var f = FlushFixture();

            f.Mule.OnMuleDied();

            Assert.AreEqual(0, f.Saves());
            Assert.AreEqual(1, f.Queued.Count);

            f.Queued[0]();

            Assert.AreEqual(1, f.Saves());
        }

        // ---- the settings cache -------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_lists_raw_string_is_parsed_once_not_once_per_mule_per_second()
        {
            PropertyManager.ModifyString("mule_combat_denylist", "0066,00ZZ");

            // warm the three lists the tick reads
            FightingMule.AreaRoute(At(0x0123), _ => false);

            var before = ParsedLandblockListCache.ParseCount;

            for (var i = 0; i < 25; i++)
                FightingMule.AreaRoute(At(0x0123), _ => false);

            Assert.AreEqual(before, ParsedLandblockListCache.ParseCount, "25 mule ticks re-parsed nothing (a malformed entry warns once, not 25 times)");

            PropertyManager.ModifyString("mule_combat_denylist", "0067");
            FightingMule.AreaRoute(At(0x0123), _ => false);

            Assert.AreEqual(before + 1, ParsedLandblockListCache.ParseCount, "a changed setting is parsed again, once");
            Assert.AreEqual(MuleSummonRoute.Refuse, FightingMule.AreaRoute(At(0x0067), _ => false), "and the new value is the one in force");
        }

        // ---- the spawn release -----------------------------------------------------------------------------------------------------------

        private static uint buildGuid = 0x7E500000;

        /// <summary>The factory's weenie-to-object step without the guid manager (not running in unit tests).</summary>
        private static WorldObject Build(ACE.Entity.Models.Weenie weenie) =>
            ACE.Server.Factories.WorldObjectFactory.CreateWorldObject(weenie, new ObjectGuid(buildGuid++));

        [TestMethod]
        public void A_weenie_that_builds_something_else_is_released_not_leaked()
        {
            var bad = FightingMuleTestKit.MuleBase();
            bad.PropertiesBool.Remove(PropertyBool.FightingMule);

            WorldObject released = null;

            var mule = FightingMule.CreateFrom(bad, "Danie", wo => released = wo, Build);

            Assert.IsNull(mule);
            Assert.IsNotNull(released, "the built object was handed back for release");
            Assert.IsNotInstanceOfType(released, typeof(FightingMule));
        }

        [TestMethod]
        public void A_good_weenie_builds_a_mule_and_releases_nothing()
        {
            WorldObject released = null;

            var mule = FightingMule.CreateFrom(FightingMuleTestKit.MuleBase(), "Danie", wo => released = wo, Build);

            Assert.IsNotNull(mule);
            Assert.IsNull(released);
        }

        // ---- the setting text -------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_block_setting_says_it_applies_only_when_the_mule_dies()
        {
            var description = DefaultPropertyManager.DefaultLongProperties["mule_combat_resummon_block_seconds"].Description;

            StringAssert.Contains(description, "mule combat death");
            Assert.IsFalse(description.Contains("or dismissal"), description);
        }
    }
}
