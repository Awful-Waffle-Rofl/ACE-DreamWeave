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
    /// Mule form token ("Beast Effigy") credit for a combat pet's killing blow and for a finishing DoT tick (owner ruling
    /// 2026-11-28). Two halves, because Creature.OnDeath cannot run under this harness (no live Player, no Session, and
    /// EnqueueAction on a bare Player has no queue):
    ///
    /// 1. WHO IS RESOLVED, driven for real: a real victim Creature, a real CombatPet whose P_PetOwner is a bare Player, and
    ///    the victim's real DamageHistory fed in the order the production sinks use (a direct hit; or a DoT tick replayed
    ///    through the production DotTickCredits grouping and split, which is what EnchantmentManager.ApplyDamageTick does).
    ///    The assertion is on what OnDeath's two branch tests receive: LastDamager.TryGetAttacker() (the killing-player
    ///    branch) and ResolveWeaponModPetOwner(LastDamager) (the pet branch).
    /// 2. WHAT EACH BRANCH DOES WITH IT, pinned against the source text with mutations: the pet branch queues
    ///    ApplyMuleFormTokenCreatureDeath onto the owner behind the same kill-progress gate as the killing-player branch.
    /// </summary>
    [TestClass]
    public class MuleFormTokenPetAndDotCreditTests
    {
        private const string DeathFile = "Source/ACE.Server/WorldObjects/Creature_Death.cs";
        private const string EnchantmentFile = "Source/ACE.Server/WorldObjects/Managers/EnchantmentManager.cs";
        private const string OnDeathSig = "public virtual DeathMessage OnDeath(DamageHistoryInfo lastDamager, DamageType damageType, bool criticalHit = false)";

        private static uint nextGuid = 0x7F5D0000;
        private static uint nextWcid = 995800;
        private static uint nextPlayerGuid = 0x50000400;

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

        // ---------------- fixtures ----------------

        /// <summary>
        /// A Player that was never constructed (its constructor needs the auth database), given a player-range guid and an
        /// empty biota so that DamageHistoryInfo can read its Name when it is recorded as an attacker.
        /// </summary>
        private static Player BarePlayer()
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            GuidField(player) = new ObjectGuid(nextPlayerGuid++);
            BiotaField(player) = new ACE.Entity.Models.Biota();
            BiotaLockField(player) = new ReaderWriterLockSlim();
            return player;
        }

        private static Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> Vitals() =>
            new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } };

        private static CombatPet Pet(Player owner)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.CombatPet,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Test Pet" } },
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
            victim.DamageHistory.Add(attacker, DamageType.Slash, applied);
        }

        /// <summary>
        /// One combined DoT tick the way EnchantmentManager.ApplyDamageTick lands it on a monster: the contributions in
        /// enchantment-list order (each keyed by the enchantment's CASTER object), grouped by last contribution, the
        /// applied total capped to the health available, the credits split, every credit recorded through
        /// DamageHistory.Add, and only then the vital written. The order of those steps in production is pinned by
        /// <see cref="SourceScan_ApplyDamageTick_KeysByTheCaster_AndRecordsBeforeTheWrite"/>.
        /// </summary>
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

        /// <summary>
        /// The player OnDeath credits with the mule token for this death, read through the two branch tests OnDeath runs
        /// in order: the killing-player test first, then (its else) the pet-owner resolver. Null when neither pays.
        /// </summary>
        private static (Player Recipient, bool ViaPet) MuleCreditFor(Creature victim)
        {
            var lastDamager = victim.DamageHistory.LastDamager;

            if (lastDamager?.TryGetAttacker() is Player killingPlayer)
                return (killingPlayer, false);

            return (victim.ResolveWeaponModPetOwner(lastDamager), true);
        }

        // ---------------- 1. resolution, driven for real ----------------

        [TestMethod]
        public void PetMeleeKillingBlow_CreditsThePetsOwner_ThroughThePetBranch()
        {
            var owner = BarePlayer();
            var pet = Pet(owner);
            var victim = Monster();

            Hit(victim, owner, 60);
            Hit(victim, pet, 1000);

            Assert.AreEqual(0u, victim.Health.Current, "positive control: the pet's hit killed");

            var credit = MuleCreditFor(victim);
            Assert.AreSame(owner, credit.Recipient, "the pet's owner receives the kill");
            Assert.IsTrue(credit.ViaPet, "through the pet branch, which queues onto the owner");
        }

        [TestMethod]
        public void OwnerKillingBlow_AfterThePetHit_CreditsTheOwnerDirectly_NotThroughThePetBranch()
        {
            var owner = BarePlayer();
            var pet = Pet(owner);
            var victim = Monster();

            Hit(victim, pet, 60);
            Hit(victim, owner, 1000);

            var credit = MuleCreditFor(victim);
            Assert.AreSame(owner, credit.Recipient);
            Assert.IsFalse(credit.ViaPet, "the killing-player branch takes it, so the else-if pet branch never runs: one credit");
        }

        [TestMethod]
        public void PlayerDotFinishingTick_CreditsThePlayer_AsTheKillingPlayer()
        {
            var player = BarePlayer();
            var other = Monster("Bystander");
            var victim = Monster();

            // someone else hit it last before the tick: the tick must take the kill from them
            Hit(victim, other, 95);
            DotTick(victim, (player, 40.0f));

            Assert.AreEqual(0u, victim.Health.Current, "positive control: the tick killed");

            var credit = MuleCreditFor(victim);
            Assert.AreSame(player, credit.Recipient, "the DoT's owner is the killing player");
            Assert.IsFalse(credit.ViaPet);
        }

        [TestMethod]
        public void PetDotFinishingTick_CreditsThePetsOwner_ThroughThePetBranch()
        {
            var owner = BarePlayer();
            var pet = Pet(owner);
            var victim = Monster();

            Hit(victim, owner, 95);
            DotTick(victim, (pet, 40.0f));

            Assert.AreEqual(0u, victim.Health.Current, "positive control: the tick killed");

            var credit = MuleCreditFor(victim);
            Assert.AreSame(owner, credit.Recipient, "a DoT the pet cast is a pet kill, credited to the owner");
            Assert.IsTrue(credit.ViaPet);
        }

        [TestMethod]
        public void MixedOwnerAndPetDotTick_CreditsTheOwnerOnce_WhicheverSortsLast()
        {
            // [owner, pet]: the pet contributed last, so the pet is the last damager and the pet branch pays the owner
            var owner = BarePlayer();
            var pet = Pet(owner);
            var victim = Monster();

            Hit(victim, owner, 90);
            DotTick(victim, (owner, 20.0f), (pet, 20.0f));

            var credit = MuleCreditFor(victim);
            Assert.AreSame(owner, credit.Recipient);
            Assert.IsTrue(credit.ViaPet, "control: the order decides the branch");

            // [pet, owner]: the owner contributed last and takes the killing-player branch
            var owner2 = BarePlayer();
            var pet2 = Pet(owner2);
            var victim2 = Monster();

            Hit(victim2, owner2, 90);
            DotTick(victim2, (pet2, 20.0f), (owner2, 20.0f));

            var credit2 = MuleCreditFor(victim2);
            Assert.AreSame(owner2, credit2.Recipient);
            Assert.IsFalse(credit2.ViaPet);
        }

        [TestMethod]
        public void SomeoneElsesPet_DoesNotCreditAPlayerWhoHitEarlier()
        {
            // control for the killing-blow rule: another player's pet lands the blow, so ITS owner is credited, not the
            // player who did most of the damage
            var player = BarePlayer();
            var otherOwner = BarePlayer();
            var otherPet = Pet(otherOwner);
            var victim = Monster();

            Hit(victim, player, 95);
            DotTick(victim, (otherPet, 40.0f));

            var credit = MuleCreditFor(victim);
            Assert.AreSame(otherOwner, credit.Recipient);
            Assert.AreNotSame(player, credit.Recipient);
        }

        [TestMethod]
        public void OwnerlessPetKill_AndAMonsterKill_CreditNobody()
        {
            var ownerless = Pet(null);
            var victim = Monster();
            Hit(victim, ownerless, 1000);
            Assert.IsNull(MuleCreditFor(victim).Recipient, "an ownerless pet credits nobody");

            var monster = Monster("Killer Monster");
            var victim2 = Monster();
            Hit(victim2, monster, 1000);
            Assert.IsNull(MuleCreditFor(victim2).Recipient, "a monster kill credits nobody");
        }

        [TestMethod]
        public void PetKillOfAnotherPet_CreditsNobody()
        {
            var owner = BarePlayer();
            var pet = Pet(owner);
            var victimPet = Pet(BarePlayer());
            victimPet.Health.Current = victimPet.Health.MaxValue;

            Hit(victimPet, pet, 1000);

            Assert.IsNull(MuleCreditFor(victimPet).Recipient, "the pet branch keeps the monster-victims-only rule");
        }

        // ---------------- 2. what the branches do, pinned with mutations ----------------

        private const string PetBranchHead = "else if (ResolveWeaponModPetOwner(lastDamager) is Player petOwner)";
        private const string PetMuleLine = "if (feedsProgress)\n                    petOwner.EnqueueAction(new ActionEventDelegate(() => { if (!petOwner.IsDead) petOwner.ApplyMuleFormTokenCreatureDeath(this); }));";

        /// <summary>
        /// The pet branch, as OnDeath has it: the else of the killing-player block, a braced body that queues the weapon-mod
        /// payout and, behind the one kill-progress gate (read above both branches), the mule-form token skipping a dead
        /// owner, both onto the owner's own action queue. Null when the shape holds, else what is wrong.
        /// </summary>
        internal static string PetBranchFault(string source)
        {
            var body = PooledLootSourceText.MethodBody(source, OnDeathSig);

            var head = body.IndexOf(PetBranchHead, StringComparison.Ordinal);
            if (head < 0)
                return "no pet branch";

            var open = body.IndexOf('{', head);
            var close = open < 0 ? -1 : body.IndexOf("\n            }\n", open, StringComparison.Ordinal);
            if (open < 0 || close < 0 || body.Substring(head + PetBranchHead.Length, open - head - PetBranchHead.Length).Trim().Length != 0)
                return "the pet branch has no braced body";

            var branch = body.Substring(open, close - open);

            if (Regex.Matches(branch, Regex.Escape(PetMuleLine)).Count != 1)
                return "the pet branch does not queue the gated mule-token credit exactly once";

            if (Regex.Matches(body, Regex.Escape("ApplyMuleFormTokenCreatureDeath(")).Count != 2)
                return "the mule token is not credited from exactly the two branches";

            if (!branch.Contains("petOwner.EnqueueAction(new ActionEventDelegate(() => petOwner.ApplyWeaponModPetKill(this)));", StringComparison.Ordinal))
                return "the weapon-mod payout left the pet branch";

            var gate = body.IndexOf("var feedsProgress = FeedsKillProgressHooks(", StringComparison.Ordinal);
            var killer = body.IndexOf("if (lastDamager?.TryGetAttacker() is Player killingPlayer)", StringComparison.Ordinal);
            if (gate < 0 || killer < 0 || gate > killer)
                return "the kill-progress gate is not read ahead of both branches";

            if (branch.Contains("ApplyKillFillVesselCreatureDeath", StringComparison.Ordinal) || branch.Contains("ApplyCreatureDeathClassAbilities", StringComparison.Ordinal))
                return "the pet branch pays more than the ruling allows";

            return null;
        }

        [TestMethod]
        public void SourceScan_PetBranch_QueuesTheGatedMuleTokenOntoTheOwner()
        {
            var src = PooledLootSourceText.Read(DeathFile);
            Assert.IsNull(PetBranchFault(src));

            // the wiring removed: the exact pre-ruling pet branch
            var original = src.Replace(
                PetBranchHead + "\n            {\n                petOwner.EnqueueAction(new ActionEventDelegate(() => petOwner.ApplyWeaponModPetKill(this)));\n\n                " + PetMuleLine + "\n            }\n",
                PetBranchHead + "\n                petOwner.EnqueueAction(new ActionEventDelegate(() => petOwner.ApplyWeaponModPetKill(this)));\n");
            Assert.AreNotEqual(src, original, "guard: the revert mutation applied");
            Assert.IsNotNull(PetBranchFault(original), "mutation: the pre-ruling pet branch (no mule token)");

            Assert.IsNotNull(PetBranchFault(src.Replace(PetMuleLine, "")), "mutation: the mule line dropped");
            Assert.IsNotNull(PetBranchFault(src.Replace(PetMuleLine, "petOwner.EnqueueAction(new ActionEventDelegate(() => { if (!petOwner.IsDead) petOwner.ApplyMuleFormTokenCreatureDeath(this); }));")),
                "mutation: the mule line ungated");
            Assert.IsNotNull(PetBranchFault(src.Replace(PetMuleLine, "if (feedsProgress)\n                    petOwner.EnqueueAction(new ActionEventDelegate(() => petOwner.ApplyMuleFormTokenCreatureDeath(this)));")),
                "mutation: the dead-owner guard dropped");
            Assert.IsNotNull(PetBranchFault(src.Replace(PetMuleLine, "if (feedsProgress)\n                    petOwner.EnqueueAction(new ActionEventDelegate(() => { if (petOwner.IsDead) petOwner.ApplyMuleFormTokenCreatureDeath(this); }));")),
                "mutation: the dead-owner guard inverted");
            Assert.IsNotNull(PetBranchFault(src.Replace(PetMuleLine, "if (feedsProgress)\n                    petOwner.ApplyMuleFormTokenCreatureDeath(this);")),
                "mutation: called across threads instead of queued");
            Assert.IsNotNull(PetBranchFault(src.Replace(PetMuleLine, PetMuleLine + "\n                " + PetMuleLine)), "mutation: credited twice");
        }

        /// <summary>
        /// The DoT replay above mirrors production: a contribution is keyed by the enchantment's CASTER (so a pet's DoT is
        /// the pet's), and the credits are recorded in the grouped order before the write that kills.
        /// </summary>
        [TestMethod]
        public void SourceScan_ApplyDamageTick_KeysByTheCaster_AndRecordsBeforeTheWrite()
        {
            var src = PooledLootSourceText.Read(EnchantmentFile);

            StringAssert.Contains(src, "var damager = WorldObject.CurrentLandblock?.GetObject(enchantment.CasterObjectId);");
            StringAssert.Contains(src, "contributions.Add(new KeyValuePair<WorldObject, float>(damager, tickAmount));");
            StringAssert.Contains(src, "var entries = DotTickCredits.GroupByLastContribution(contributions);");

            var add = src.IndexOf("creature.DamageHistory.Add(entries[i].Key, damageType, credits[i]);", StringComparison.Ordinal);
            var write = src.IndexOf("creature.TakeDamageOverTime(damageTotal, damageType);", StringComparison.Ordinal);
            Assert.IsTrue(add >= 0 && write > add, "the credits are recorded before the write whose death check reads LastDamager");
        }

        /// <summary>The two player DoTs that tick outside the enchantment registry pass the player as TakeDamage's source.</summary>
        [TestMethod]
        public void SourceScan_ClassAbilityAcidTicks_RecordThePlayerAsTheSource()
        {
            StringAssert.Contains(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_ClassAbilityBuffs.cs"),
                "target.TakeDamage(this, DamageType.Base, dot.TickAmount, false, IncomingDamageOrigin.Secondary);");
            StringAssert.Contains(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_ElementalProficiency.cs"),
                "amount => target.TakeDamage(this, DamageType.Base, amount, false, IncomingDamageOrigin.Secondary),");
        }
    }
}
