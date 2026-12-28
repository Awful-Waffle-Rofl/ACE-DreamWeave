using System;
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
using ACE.Server.Entity;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A combat pet's kill writes the OWNER's name into the corpse's "Killed by X." LongDesc (owner ruling 2026-11-30), so
    /// RynthAi's "My Kills Only" (a whole-name compare with no "'s " split) and VTank (fo.cs: a plain name equal to the
    /// character's is the character's) both treat the corpse as the owner's.
    ///
    /// CreateCorpse cannot run under this harness (it needs a live physics position), so this pins the two halves:
    /// 1. WHAT THE CORPSE IS HANDED, driven for real: a real victim Creature, a real CombatPet whose P_PetOwner is a bare
    ///    Player, and the victim's real DamageHistory fed the way the sinks feed it (a direct hit, which is where pet
    ///    melee and pet missile both land via Creature.TakeDamage with the pet as source; and a DoT tick replayed through
    ///    the production DotTickCredits grouping and split). CreateCorpse is handed DamageHistory.TopDamager, and the
    ///    assertion is on Creature.CorpseKillerName of that, through both plugins' parsers.
    /// 2. THAT CREATECORPSE WRITES IT, pinned against the comment-stripped source with a revert mutation.
    /// </summary>
    [TestClass]
    public class PetKillCorpseOwnerNameTests
    {
        private const string DeathFile = "Source/ACE.Server/WorldObjects/Creature_Death.cs";
        private const string OwnerName = "Danie";

        private static uint nextGuid = 0x7F5E0000;
        private static uint nextWcid = 995900;
        private static uint nextPlayerGuid = 0x50000600;

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Guid>k__BackingField")]
        private static extern ref ObjectGuid GuidField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Biota>k__BackingField")]
        private static extern ref ACE.Entity.Models.Biota BiotaField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "BiotaDatabaseLock")]
        private static extern ref ReaderWriterLockSlim BiotaLockField(WorldObject wo);

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();

            // a bare Player is created below, and DamageHistory.Add reaches Player statics (OnPvpDamageRecorded)
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();
        }

        // ---------------- plugin parsers ----------------

        /// <summary>
        /// RynthAi's corpse ownership test (RynthSuite CorpseOpenController.ExtractCorpseKillerName + NormalizeCharName,
        /// read 2026-11-30): the rest of the "Killed by " line, trimmed of the period, compared WHOLE with the character
        /// name after stripping leading '+', '@', '#'. There is no pet split.
        /// </summary>
        private static bool RynthSaysMine(string longDesc, string characterName)
        {
            const string prefix = "Killed by ";
            var idx = longDesc.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                return false;

            var killer = longDesc.Substring(idx + prefix.Length);
            var lineEnd = killer.IndexOfAny(new[] { '\r', '\n' });
            if (lineEnd >= 0)
                killer = killer.Substring(0, lineEnd);
            killer = killer.Trim().TrimEnd('.').Trim();

            static string Normalize(string n) => n.Trim().TrimStart('+', '@', '#').Trim();

            return killer.Length > 0 && Normalize(killer).Equals(Normalize(characterName), StringComparison.OrdinalIgnoreCase);
        }

        private static string CorpseText(Creature victim) => $"Killed by {Creature.CorpseKillerName(victim.DamageHistory.TopDamager)}.";

        private static void AssertBothPluginsSayOwner(string longDesc)
        {
            Assert.AreEqual($"Killed by {OwnerName}.", longDesc);
            Assert.IsTrue(RynthSaysMine(longDesc, OwnerName), "RynthAi My Kills Only must read the corpse as the owner's");
            Assert.AreEqual(OwnerName, CorpseKilledByVtankNameTests.VtankOwnerOf(longDesc), "VTank must read the corpse as the owner's");
        }

        // ---------------- fixtures ----------------

        /// <summary>A Player that was never constructed (its constructor needs the auth database), with a guid and a name.</summary>
        private static Player BarePlayer(string name = OwnerName)
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            GuidField(player) = new ObjectGuid(nextPlayerGuid++);
            BiotaField(player) = new ACE.Entity.Models.Biota
            {
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, name } },
            };
            BiotaLockField(player) = new ReaderWriterLockSlim();
            return player;
        }

        private static Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> Vitals() =>
            new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } };

        /// <summary>A CombatPet named the way Pet.Init names it ("Owner's Pet"), with a parenthesis the sanitizer must drop.</summary>
        private static CombatPet Pet(Player owner)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.CombatPet,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, owner.Name + "'s Revenant Marksman (Fire)" } },
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesAttribute2nd = Vitals(),
            };

            var pet = new CombatPet(weenie, new ObjectGuid(nextGuid++));
            pet.P_PetOwner = owner;
            return pet;
        }

        private static Creature Monster(string name = "Test Monster")
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, name } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesAttribute2nd = Vitals(),
            };

            var creature = new Creature(weenie, new ObjectGuid(nextGuid++));
            creature.Health.Current = creature.Health.MaxValue;
            return creature;
        }

        /// <summary>A direct hit in the order every damage sink uses: write the vital, then record the applied figure.</summary>
        private static void Hit(Creature victim, WorldObject attacker, uint amount)
        {
            var applied = (uint)-victim.UpdateVitalDelta(victim.Health, -(int)amount);
            victim.DamageHistory.Add(attacker, DamageType.Pierce, applied);
        }

        /// <summary>One DoT tick as EnchantmentManager.ApplyDamageTick lands it: grouped, split, recorded, then written.</summary>
        private static void DotTick(Creature victim, params (WorldObject Caster, float Amount)[] contributionsInListOrder)
        {
            var contributions = contributionsInListOrder.Select(c => new KeyValuePair<WorldObject, float>(c.Caster, c.Amount)).ToList();

            var entries = DotTickCredits.GroupByLastContribution(contributions);
            var rawAmounts = entries.Select(e => e.Value).ToList();

            var damageTotal = DotTickCredits.Total(rawAmounts);
            var appliedRounded = (uint)Math.Round(Math.Max(0.0f, Math.Min(damageTotal, victim.Health.Current)));
            var credits = DotTickCredits.Split(rawAmounts, appliedRounded);

            for (var i = 0; i < entries.Count; i++)
                victim.DamageHistory.Add(entries[i].Key, DamageType.Undef, credits[i]);

            victim.UpdateVitalDelta(victim.Health, -(int)Math.Round(damageTotal));
        }

        // ---------------- what the corpse is handed ----------------

        [TestMethod]
        public void Pet_direct_hit_kill_melee_or_missile_names_the_owner()
        {
            var owner = BarePlayer();
            var pet = Pet(owner);
            var victim = Monster();

            // a never-initiates pet (the Marksman) joins after the owner engages; the pet out-damages and kills
            Hit(victim, owner, 10);
            Hit(victim, pet, 200);

            Assert.IsFalse(victim.IsAlive, "fixture: the pet's hit killed");
            Assert.AreEqual(pet.Guid, victim.DamageHistory.TopDamager.Guid, "fixture: the pet is the corpse's killer");

            AssertBothPluginsSayOwner(CorpseText(victim));
        }

        [TestMethod]
        public void Pet_dot_finishing_tick_names_the_owner()
        {
            var owner = BarePlayer();
            var pet = Pet(owner);
            var victim = Monster();

            Hit(victim, pet, 60);
            DotTick(victim, (pet, 80f));

            Assert.IsFalse(victim.IsAlive, "fixture: the DoT tick killed");
            Assert.AreEqual(pet.Guid, victim.DamageHistory.TopDamager.Guid, "fixture: the pet is the corpse's killer");

            AssertBothPluginsSayOwner(CorpseText(victim));
        }

        [TestMethod]
        public void Owner_kill_still_names_the_owner()
        {
            var owner = BarePlayer();
            var pet = Pet(owner);
            var victim = Monster();

            Hit(victim, pet, 10);
            Hit(victim, owner, 200);

            Assert.AreEqual(owner.Guid, victim.DamageHistory.TopDamager.Guid, "fixture: the owner is the corpse's killer");

            AssertBothPluginsSayOwner(CorpseText(victim));
        }

        [TestMethod]
        public void Admin_owner_sigil_is_sanitized_like_a_player_kill()
        {
            var owner = BarePlayer("+" + OwnerName);
            var pet = Pet(owner);
            var victim = Monster();

            Hit(victim, pet, 200);

            Assert.AreEqual($"Killed by {OwnerName}.", CorpseText(victim));
        }

        [TestMethod]
        public void Pet_whose_owner_is_gone_keeps_the_pet_name_which_vtank_still_attributes()
        {
            var owner = BarePlayer();
            var pet = Pet(owner);
            var victim = Monster();

            Hit(victim, pet, 200);

            var killer = victim.DamageHistory.TopDamager;
            Assert.IsNotNull(killer.PetOwner, "fixture: the pet entry captured its owner");
            killer.PetOwner.SetTarget(null);

            var text = $"Killed by {Creature.CorpseKillerName(killer)}.";

            Assert.AreEqual($"Killed by {OwnerName}'s Revenant Marksman Fire.", text);
            Assert.AreEqual(OwnerName, CorpseKilledByVtankNameTests.VtankOwnerOf(text));
        }

        [TestMethod]
        public void Monster_killer_keeps_its_own_sanitized_name()
        {
            var monsterKiller = Monster("Revenant Warden (Slashing)");
            var victim = Monster();

            Hit(victim, monsterKiller, 200);

            Assert.AreEqual("Killed by Revenant Warden Slashing.", CorpseText(victim));
        }

        [TestMethod]
        public void No_killer_gives_no_name()
        {
            Assert.IsNull(Creature.CorpseKillerName(null));
        }

        /// <summary>Positive control: the pre-ruling text (the pet's own name) is what RynthAi skipped.</summary>
        [TestMethod]
        public void Pre_ruling_pet_name_text_is_not_mine_to_rynth()
        {
            var text = $"Killed by {Creature.ToVtankKillerName(OwnerName + "'s Revenant Marksman (Fire)")}.";

            Assert.IsFalse(RynthSaysMine(text, OwnerName));
            Assert.AreEqual(OwnerName, CorpseKilledByVtankNameTests.VtankOwnerOf(text), "VTank attributed it either way");
        }

        // ---------------- that CreateCorpse writes it ----------------

        private static string CreateCorpseFault(string src)
        {
            var body = PooledLootSourceText.MethodBody(src, "protected void CreateCorpse(DamageHistoryInfo killer, bool hadVitae = false)");

            if (!Regex.IsMatch(body, @"var corpseKillerName = CorpseKillerName\(killer\);"))
                return "CreateCorpse does not resolve the name through CorpseKillerName(killer)";

            if (!Regex.IsMatch(body, @"killerName = corpseKillerName;"))
                return "CreateCorpse does not use the resolved name";

            if (!body.Contains("corpse.LongDesc = $\"Killed by {killerName}.\";"))
                return "CreateCorpse does not write the resolved name into the LongDesc";

            if (body.Contains("ToVtankKillerName(killer.Name)"))
                return "CreateCorpse still writes the raw killer (pet) name";

            return null;
        }

        [TestMethod]
        public void SourceScan_CreateCorpse_writes_CorpseKillerName_into_the_LongDesc()
        {
            var src = PooledLootSourceText.Read(DeathFile);
            Assert.IsNull(CreateCorpseFault(src));

            // the change removed: the exact pre-ruling lines
            var reverted = src.Replace(
                "var corpseKillerName = CorpseKillerName(killer);\n\n                    if (!string.IsNullOrWhiteSpace(corpseKillerName))\n                        killerName = corpseKillerName;",
                "if (!string.IsNullOrWhiteSpace(killer.Name))\n                        killerName = ToVtankKillerName(killer.Name);");
            Assert.AreNotEqual(src, reverted, "guard: the revert mutation applied");
            Assert.IsNotNull(CreateCorpseFault(reverted), "mutation: the pre-ruling pet-name text");
        }
    }
}
