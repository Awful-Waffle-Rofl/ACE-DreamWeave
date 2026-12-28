using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: a kill by the owner's combat mule leaves a corpse the OWNER may loot. CreateCorpse cannot run under this harness
    /// (it needs a live physics position), so this pins the two halves the way PetKillCorpseOwnerNameTests does: what the corpse is handed
    /// (the top damager is the mule and resolves to the owner, driven for real) and that CreateCorpse turns that into KillerId = owner
    /// (Creature_Death.cs, comment-stripped source, with a revert mutation). This pins EXISTING behaviour; it should pass at once.
    /// </summary>
    [TestClass]
    public class FightingMuleCorpseLootTests
    {
        private const string DeathFile = "Source/ACE.Server/WorldObjects/Creature_Death.cs";

        private static uint nextGuid = 0x7F5F0000;
        private static uint nextWcid = 996100;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            TestGameTables.EnsureInitialized();
            ACE.Server.Managers.DefaultPropertyManager.LoadDefaultProperties();
        }

        private static Creature Monster()
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Test Monster" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } },
            };

            var creature = new Creature(weenie, new ObjectGuid(nextGuid++));
            creature.Health.Current = creature.Health.MaxValue;
            return creature;
        }

        [TestMethod]
        public void Mule_top_damager_kill_sets_KillerId_to_owner()
        {
            var owner = FightingMuleTestKit.BarePlayer(9901, "Danie");
            var mule = FightingMuleTestKit.MuleOf(owner);
            var victim = Monster();

            var applied = (uint)-victim.UpdateVitalDelta(victim.Health, -200);
            victim.DamageHistory.Add(mule, DamageType.Slash, applied);

            Assert.IsFalse(victim.IsAlive, "fixture: the mule's hit killed");

            var killer = victim.DamageHistory.TopDamager;

            Assert.AreEqual(mule.Guid, killer.Guid, "fixture: the mule is the corpse's killer");
            Assert.AreNotEqual(owner.Guid.Full, killer.Guid.Full);

            // the exact resolution CreateCorpse performs: the killer's pet owner, if any, is what KillerId becomes
            Assert.IsNotNull(killer.PetOwner, "the mule is a combat pet, so its history entry captured the owner");
            Assert.AreSame(owner, killer.TryGetPetOwner());
            Assert.AreEqual(owner.Guid.Full, killer.TryGetPetOwner().Guid.Full);

            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(DeathFile), "protected void CreateCorpse(DamageHistoryInfo killer, bool hadVitae = false)");
            Assert.IsNull(Fault(body));

            var reverted = body.Replace("corpse.KillerId = petOwner.Guid.Full;", "");
            Assert.AreNotEqual(body, reverted, "guard: the revert mutation applied");
            Assert.IsNotNull(Fault(reverted), "mutation: a mule kill's corpse would no longer be the owner's to loot");
        }

        // ---- a melee mule's donor weapon ----------------------------------------------------------------------------------------

        /// <summary>
        /// A melee mule's donor weapon is a Wield create-list item, and a creature that dies hands its wielded treasure to the corpse (or, with
        /// NoCorpse, the ground): Creature_Death.GenerateTreasure takes every inventory and equipped item whose DestinationType has the drop flag.
        /// The weapon must never be selected under either value of creatures_drop_createlist_wield, so it carries no DestinationType, and it is
        /// worth nothing and bound besides. The control is the same weapon left as the donor authored it.
        /// </summary>
        [TestMethod]
        public void A_melee_mules_donor_weapon_never_reaches_a_corpse_or_the_ground()
        {
            using var kit = new MuleWeaponKit();
            FightingMule.AttackCycleOf = (_, _) => 2.0;

            try
            {
                var owner = MuleWeaponKit.Owner();
                var mule = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50);
                var raw = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50, init: false);

                foreach (var flags in new[] { DestinationType.Treasure, DestinationType.WieldTreasure })
                {
                    Assert.AreEqual(0, Selected(mule, flags), $"the mule's weapon is selected under {flags}");
                }

                Assert.AreEqual(1, Selected(raw, DestinationType.WieldTreasure), "control: the same weapon as authored is wielded treasure");
                Assert.AreEqual(0, mule.Inventory.Count, "nothing in a pack");
                Assert.AreEqual(0, mule.GetEquippedMeleeWeapon(true).GetProperty(PropertyInt.Value));
                Assert.IsTrue(mule.NoCorpse, "and the mule leaves no corpse of its own");

                // the production selection is still that expression
                var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(DeathFile), "private List<WorldObject> GenerateTreasure(DamageHistoryInfo killer, Corpse corpse)");
                Assert.IsTrue(Regex.IsMatch(body, @"foreach \(var item in WieldedTreasureToDrop\(this, dropFlags\)\)"),
                    "GenerateTreasure moves what WieldedTreasureToDrop selects for dropFlags");

                // and the neutralizer runs before the level stamp and the placement
                var mule_ = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs"), "internal void StampForCombat(MuleArchetype? archetype, uint formWcid, int level, Player owner = null, IReadOnlyList<PropertiesCreateList> wornRows = null)");
                var spawn_ = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs"), "internal bool InitAsCombatMule(Player owner, MuleArchetype? archetype, uint formWcid, int level, IReadOnlyList<PropertiesCreateList> wornRows = null)");
                Assert.IsTrue(Regex.IsMatch(spawn_, @"StampForCombat\(archetype, formWcid, level, owner, wornRows\);[\s\S]*EnterWorldSeam\(this\)"), "the combat stamp runs before the mule enters the world");
                Assert.IsTrue(Regex.IsMatch(mule_, @"NeutralizeDonorWeapon\(\);\s*Volatile\.Write\(ref muleWeapon,[^;]*;\s*RestoreSavedWeaponBuffs\(\);\s*ApplyLevel\(level\);"), "the weapon is stripped before it is stamped, before the mule enters the world");
            }
            finally
            {
                FightingMule.ResetSeams();
            }
        }

        private static int Selected(Creature creature, DestinationType flags) =>
            creature.Inventory.Values.Concat(creature.EquippedObjects.Values).Count(i => (i.DestinationType & flags) != 0);

        private static string Fault(string body)
        {
            if (!Regex.IsMatch(body, @"corpse\.KillerId = killer\.Guid\.Full;"))
                return "CreateCorpse does not set KillerId to the killer";

            if (!Regex.IsMatch(body, @"if \(killer\.PetOwner != null\)\s*\{\s*var petOwner = killer\.TryGetPetOwner\(\);\s*if \(petOwner != null\)\s*corpse\.KillerId = petOwner\.Guid\.Full;"))
                return "CreateCorpse does not hand a pet kill's corpse to the pet's owner";

            return null;
        }
    }
}
