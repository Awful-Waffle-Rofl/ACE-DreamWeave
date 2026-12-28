using System;
using System.IO;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Tests.Avatars.Gauntlet;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, mule_client_player_flag: with the pet owner withheld from a mule's description (so players can buff it), the retail
    /// client's attackable check (ClientCombatSystem::ObjectIsAttackable @ 0056a600) would offer the mule as an attack target. Describing
    /// it as a Player, with the PK, PK-lite and free-PK bits clear, makes the client refuse it, while the spell check
    /// (ClientMagicSystem::ObjectCompatibleWithSpellTargetType @ 00567230) still passes it.
    ///
    /// Pinned on the real wire bytes (SerializeGameDataOnly), the consumer being the description the client receives. The flag is WIRE ONLY:
    /// the duel tests below run with the setting on and prove no server rule sees it. Seeds the setting and restores it.
    /// </summary>
    [TestClass]
    public class FightingMuleClientPlayerFlagTests
    {
        private const string Key = "mule_client_player_flag";

        private bool saved;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        }

        [TestInitialize]
        public void Setup()
        {
            saved = PropertyManager.GetBool(Key).Item;
            PropertyManager.ModifyBool(Key, true);
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
            DuelKit.UseFlatWorld();
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyBool(Key, saved);
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
        }

        private static byte[] GameData(WorldObject wo)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            wo.SerializeGameDataOnly(writer);
            writer.Flush();
            return stream.ToArray();
        }

        private static bool Contains(byte[] haystack, uint value)
        {
            var needle = BitConverter.GetBytes(value);
            for (var i = 0; i + 4 <= haystack.Length; i++)
                if (haystack[i] == needle[0] && haystack[i + 1] == needle[1] && haystack[i + 2] == needle[2] && haystack[i + 3] == needle[3])
                    return true;
            return false;
        }

        private static ObjectDescriptionFlag Wire(WorldObject wo) => AvatarFighterPresentationTests.ReadCreateHeader(wo).descFlags;

        private static FightingMule OwnedMule(uint account, string name, PlayerKillerStatus? status = null)
        {
            var owner = FightingMuleTestKit.BarePlayer(account, name);
            var mule = FightingMuleTestKit.MuleOf(owner);
            mule.PetOwner = owner.Guid.Full;

            if (status.HasValue)
                mule.PlayerKillerStatus = status.Value;

            return mule;
        }

        private const ObjectDescriptionFlag PkBits = ObjectDescriptionFlag.PlayerKiller | ObjectDescriptionFlag.PkLiteStatus | ObjectDescriptionFlag.FreePkStatus;

        // ---- on: what the client receives -----------------------------------------------------------------------------------------

        [TestMethod]
        public void On_the_mules_description_is_a_player_with_no_pk_bits_no_pet_owner_and_still_attackable()
        {
            var mule = OwnedMule(9951, "Ann");
            var owner = mule.P_PetOwner;

            var flags = Wire(mule);

            Assert.IsTrue(flags.HasFlag(ObjectDescriptionFlag.Player), "the client is told it is a player");
            Assert.AreEqual(ObjectDescriptionFlag.None, flags & PkBits, "no PK, PK-lite or free-PK bit");
            Assert.IsTrue(flags.HasFlag(ObjectDescriptionFlag.Attackable), "Attackable is kept as it is");
            Assert.IsFalse(flags.HasFlag(ObjectDescriptionFlag.IncludesSecondHeader), "and no second header: still no pet owner");
            Assert.IsFalse(Contains(GameData(mule), owner.Guid.Full), "the owner's guid is not on the wire");
        }

        [TestMethod]
        [DataRow(PlayerKillerStatus.PK, ObjectDescriptionFlag.PlayerKiller)]
        [DataRow(PlayerKillerStatus.PKLite, ObjectDescriptionFlag.PkLiteStatus)]
        [DataRow(PlayerKillerStatus.Free, ObjectDescriptionFlag.FreePkStatus)]
        public void On_the_pk_bits_are_cleared_even_when_the_mule_carries_a_pk_status(PlayerKillerStatus status, ObjectDescriptionFlag bit)
        {
            var mule = OwnedMule(9952, "Bea", status);

            // the control: the same mule with the setting off DOES send the bit, so the clearing below is the setting's doing
            PropertyManager.ModifyBool(Key, false);
            Assert.IsTrue(Wire(mule).HasFlag(bit), "control: off, a " + status + " mule sends " + bit);

            PropertyManager.ModifyBool(Key, true);
            var on = Wire(mule);
            Assert.IsFalse(on.HasFlag(bit), "on, the " + bit + " bit is cleared");
            Assert.AreEqual(ObjectDescriptionFlag.None, on & PkBits);
            Assert.IsTrue(on.HasFlag(ObjectDescriptionFlag.Player));
            Assert.AreEqual(status, mule.PlayerKillerStatus, "the server's own status is untouched");
        }

        // ---- off: unchanged ----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Off_the_mules_description_is_exactly_as_before()
        {
            var mule = OwnedMule(9953, "Cy");
            PropertyManager.ModifyBool(Key, false);

            var flags = Wire(mule);

            Assert.IsFalse(flags.HasFlag(ObjectDescriptionFlag.Player), "no Player bit");
            Assert.IsTrue(flags.HasFlag(ObjectDescriptionFlag.Attackable));
            Assert.IsFalse(flags.HasFlag(ObjectDescriptionFlag.IncludesSecondHeader), "the pet owner is still withheld (PR 2726)");
            Assert.AreEqual(mule.ObjectDescriptionFlags, flags, "what is sent is exactly what the server computed");
        }

        // ---- untouched kinds ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void An_ordinary_combat_pet_is_byte_identical_with_the_setting_on_and_off()
        {
            var owner = FightingMuleTestKit.BarePlayer(9954, "Dee");
            var pet = FightingMuleTestKit.PetOf(owner);
            pet.PetOwner = owner.Guid.Full;

            PropertyManager.ModifyBool(Key, false);
            var off = GameData(pet);
            PropertyManager.ModifyBool(Key, true);
            var on = GameData(pet);

            CollectionAssert.AreEqual(off, on, "a plain pet's description does not change");
            var flags = Wire(pet);
            Assert.IsFalse(flags.HasFlag(ObjectDescriptionFlag.Player), "not described as a player");
            Assert.IsTrue(flags.HasFlag(ObjectDescriptionFlag.IncludesSecondHeader), "control: it still carries its pet owner");
            Assert.IsTrue(Contains(on, owner.Guid.Full));
        }

        [TestMethod]
        public void A_real_player_and_a_monster_are_unchanged_by_the_setting()
        {
            var player = FightingMuleTestKit.BarePlayer(9955, "Eve");
            var monster = DuelKit.Monster();

            foreach (var wo in new WorldObject[] { player, monster })
            {
                foreach (var start in new[]
                {
                    ObjectDescriptionFlag.None,
                    ObjectDescriptionFlag.Attackable,
                    ObjectDescriptionFlag.Player | ObjectDescriptionFlag.PlayerKiller,
                    ObjectDescriptionFlag.Attackable | PkBits,
                })
                {
                    Assert.AreEqual(start, WorldObject.ClientDescriptionFlags(wo, start), wo.GetType().Name + " flags pass through untouched");
                }
            }

            PropertyManager.ModifyBool(Key, false);
            var off = GameData(monster);
            PropertyManager.ModifyBool(Key, true);
            CollectionAssert.AreEqual(off, GameData(monster), "a monster's bytes do not change");
            Assert.IsFalse(Wire(monster).HasFlag(ObjectDescriptionFlag.Player));
        }

        // ---- wire only: nothing the server reads changes -----------------------------------------------------------------------

        [TestMethod]
        public void The_flag_is_wire_only_no_stored_description_or_status_changes()
        {
            var mule = OwnedMule(9956, "Fay");
            var status = mule.PlayerKillerStatus;

            Assert.IsTrue(Wire(mule).HasFlag(ObjectDescriptionFlag.Player), "fixture: serializing applied the flag to the wire");

            Assert.IsFalse(mule.ObjectDescriptionFlags.HasFlag(ObjectDescriptionFlag.Player), "the stored description flags never gain Player");
            Assert.AreEqual(ObjectDescriptionFlag.None, mule.ObjectDescriptionFlags & ObjectDescriptionFlag.Player);
            Assert.AreEqual(status, mule.PlayerKillerStatus, "the PK status is unchanged");
            Assert.IsNotInstanceOfType(mule, typeof(Player));
        }

        // ---- mules still fight each other with the setting on -------------------------------------------------------------------

        [TestMethod]
        public void On_two_mules_of_different_accounts_and_households_are_still_enemies_that_target_and_can_damage_each_other()
        {
            Assert.IsTrue(PropertyManager.GetBool(Key).Item, "fixture: the setting is on");

            var a = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9961, "Gus"), "10.0.0.1", 50f);
            var b = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9962, "Hal"), "10.0.0.2", 55f);
            var friend = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9961, "Gus"), "10.0.0.1", 45f);
            FightingMuleRegistry.Add(a);
            FightingMuleRegistry.Add(b);
            FightingMuleRegistry.Add(friend);

            // both have been described to a client (what the world does the moment either comes into view)
            Assert.IsTrue(Wire(a).HasFlag(ObjectDescriptionFlag.Player), "fixture: each is sent as a player");
            Assert.IsTrue(Wire(b).HasFlag(ObjectDescriptionFlag.Player));

            // (a) hostile
            Assert.IsTrue(FightingMuleRegistry.AreHostile(a, b));
            Assert.IsTrue(FightingMuleRegistry.AreHostile(b, a));
            Assert.IsFalse(FightingMuleRegistry.AreHostile(a, friend), "control: the same account is still no enemy");

            // (b) targeted: the method the mule AI uses to pick its opponent, and the checks that keep and hold it
            Assert.AreSame(b, a.NearestDuelOpponent(), "the same-account sibling is skipped, the enemy is chosen");
            Assert.AreSame(a, b.NearestDuelOpponent());
            Assert.AreSame(b, FightingMuleRegistry.NearestHostile(a, FightingMuleRegistry.DuelRange()));
            Assert.IsTrue(a.IsDuelOpponent(b));
            Assert.IsTrue(b.IsDuelOpponent(a));

            // (c) the damage gate: Creature.CanDamage between two pets, and the player-harm refusal that must NOT apply to a mule source
            Assert.IsTrue(a.CanDamage(b), "mule to mule is allowed");
            Assert.IsTrue(b.CanDamage(a));
            Assert.IsFalse(a.CanDamage(friend), "control: the same account's mules still cannot hurt each other");
            Assert.IsFalse(FightingMule.RefusesPlayerHarm(a, b), "the player-harm gate asks for a Player source; a mule is not one");
            Assert.IsTrue(FightingMule.RefusesPlayerHarm(FightingMuleTestKit.BarePlayer(9963, "Ivy"), b), "control: a player's harm to a mule is still refused");
        }

        [TestMethod]
        public void Off_the_same_duel_rules_hold_so_the_setting_changes_nothing_server_side()
        {
            PropertyManager.ModifyBool(Key, false);

            var a = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9964, "Jo"), "10.0.0.1", 50f);
            var b = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9965, "Kai"), "10.0.0.2", 55f);
            FightingMuleRegistry.Add(a);
            FightingMuleRegistry.Add(b);

            Assert.IsTrue(FightingMuleRegistry.AreHostile(a, b));
            Assert.AreSame(b, a.NearestDuelOpponent());
            Assert.IsTrue(a.CanDamage(b));
        }
    }
}
