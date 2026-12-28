using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Avatars.Gauntlet;
using ACE.Server.Entity;
using ACE.Server.Factories;
using ACE.Server.WorldEvents.Hold;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Entity;

using static ACE.Server.Tests.Avatars.Gauntlet.GauntletFighterFixtures;

using DatSpellBase = ACE.DatLoader.Entity.SpellBase;
using DbSpell = ACE.Database.Models.World.Spell;

namespace ACE.Server.Tests.Avatars.Gauntlet
{
    /// <summary>
    /// Owner ruling 2026-12-03 (Discord 1577192906014457957): "Kits, spells, transfusion should all work" on the Avatar fighter,
    /// and players must not be able to attack it. The client is now told the fighter is attackable (the retail client casts
    /// nothing on a non-player creature without that bit), so every player harm path is refused on the server; the heal
    /// transfers (Infuse, Stamina / Mana to Health Other) are accepted on the fighter only and go through the ten-second heal
    /// budget; a Transfusion that finds the budget dry tells the caster. Dat-free (the real spell flags are pinned in
    /// AvatarFighterHealTransferDatTests); no PropertyManager key is read.
    /// </summary>
    [TestClass]
    public class AvatarFighterHealsTests
    {
        [ClassInitialize]
        public static void Init(TestContext _)
        {
            EnsureInitialized();
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        }

        [TestInitialize]
        public void ResetCount() => GauntletAvatarFighter.ResetOwnedCountForTests();

        [TestCleanup]
        public void ResetCountAfter()
        {
            GauntletAvatarFighter.ResetOwnedCountForTests();
            GauntletAvatarFighter.QueueHeal = (f, raw, reply) => f.QueueKitHeal(raw, reply);
        }

        private sealed class Owner : IGauntletFighterOwner
        {
            public bool Live = true;
            public bool IsLiveCopy => Live;
            public void OnFighterDied(GauntletAvatarFighter fighter) { }
        }

        // ---- presentation -------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheClientIsToldTheFighterIsAttackable()
        {
            var fighter = Fighter();

            Assert.IsTrue(AvatarFighterPresentationTests.ReadCreateHeader(fighter).descFlags.HasFlag(ObjectDescriptionFlag.Attackable),
                "the create sent to clients carries the Attackable bit, so the client lets a heal be cast on it");
            Assert.IsTrue(fighter.Attackable, "the server value is unchanged");

            Assert.IsTrue(GauntletAvatarFighter.ClientAttackable(fighter, false), "sent as attackable even were the server bit off");
            Assert.IsFalse(GauntletAvatarFighter.ClientAttackable(Monster(), false), "control: any other object is unchanged");
            Assert.IsTrue(GauntletAvatarFighter.ClientAttackable(Monster(), true), "control");
        }

        // ---- no player harm ----------------------------------------------------------------------------------------------

        private static readonly PlayerKillerStatus[] Statuses =
            { PlayerKillerStatus.NPK, PlayerKillerStatus.PK, PlayerKillerStatus.PKLite, PlayerKillerStatus.Free };

        /// <summary>
        /// Only the Free arm discriminates against master: an NPK, PK or PK-lite caster is already refused by the creature
        /// PK-type rule (the fighter is RubberGlue). A Free caster returned null there before RefusesPlayerHarm.
        /// </summary>
        [TestMethod]
        public void EveryPlayerAttack_IsRefused_WhateverTheCastersPkStatus()
        {
            var fighter = Fighter();

            foreach (var status in Statuses)
            {
                var player = SeededPlayer(status);

                Assert.IsNotNull(player.CheckPKStatusVsTarget(fighter, null), $"{status}: melee, missile, cleave, multi-shot and AoE probes (null spell) are refused");
                Assert.IsNotNull(player.CheckPKStatusVsTarget(fighter, BoostSpell(beneficial: false)), $"{status}: a harmful spell (Harm) is refused");
                Assert.IsNotNull(player.CheckPKStatusVsTarget(fighter, TransferSpell(TransferFlags.TargetSource | TransferFlags.CasterDestination, PropertyAttribute2nd.Health, PropertyAttribute2nd.Health)),
                    $"{status}: a Drain is refused");
                Assert.IsFalse(player.CanDamage(fighter), $"{status}: CanDamage refuses it (a CombatPet)");
            }

            // control: the same Free caster still reaches an ordinary monster
            Assert.IsNull(SeededPlayer(PlayerKillerStatus.Free).CheckPKStatusVsTarget(Monster(), null), "control: a monster is unaffected");
            Assert.IsNull(SeededPlayer(PlayerKillerStatus.NPK).CheckPKStatusVsTarget(Monster(), null), "control");
        }

        // ---- the intake backstop (code review F1) -----------------------------------------------------------------------

        private static GauntletAvatarFighter StampedFighter(uint max = 1000)
        {
            var fighter = Fighter(health: max);
            fighter.ApplyStamp(new GauntletFighterStamp { Level = 200, MaxHealth = max, MinDeathSeconds = 4, BurstSeconds = 1 }, fullHealth: true);
            return fighter;
        }

        private static CombatPet PetOf(Player owner)
        {
            var pet = PlayerPet();
            pet.P_PetOwner = owner;
            return pet;
        }

        [TestMethod]
        public void Backstop_TakeDamage_FromAPlayerOrAPlayersPet_DealsNothing()
        {
            var fromPlayer = StampedFighter();
            Assert.AreEqual(0u, fromPlayer.TakeDamage(SeededPlayer(PlayerKillerStatus.Free), DamageType.Slash, 500f), "a player's hit reaching the write lands nothing");
            Assert.AreEqual(1000u, fromPlayer.Health.Current);

            var fromPet = StampedFighter();
            Assert.AreEqual(0u, fromPet.TakeDamage(PetOf(SeededPlayer(PlayerKillerStatus.NPK)), DamageType.Slash, 500f), "a player's pet: nothing");
            Assert.AreEqual(1000u, fromPet.Health.Current);

            // control: a monster still lands, capped as before (max 1000 over 4 s, 1 s of it as burst = 250)
            var fromMonster = StampedFighter();
            Assert.AreEqual(250u, fromMonster.TakeDamage(Monster(), DamageType.Slash, 500f), "a monster's hit lands, capped");
            Assert.AreEqual(750u, fromMonster.Health.Current);

            Assert.AreEqual(500f, GauntletAvatarFighter.CapGauntletFighterHit(Monster(), SeededPlayer(PlayerKillerStatus.NPK), 500f), "control: any other target is untouched");
        }

        [TestMethod]
        public void Backstop_IsPlayerSource_IsAPlayerOrAPlayerOwnedPet()
        {
            Assert.IsTrue(GauntletAvatarFighter.IsPlayerSource(SeededPlayer(PlayerKillerStatus.NPK)));
            Assert.IsTrue(GauntletAvatarFighter.IsPlayerSource(PetOf(SeededPlayer(PlayerKillerStatus.NPK))));
            Assert.IsFalse(GauntletAvatarFighter.IsPlayerSource(PlayerPet()), "an ownerless pet");
            Assert.IsFalse(GauntletAvatarFighter.IsPlayerSource(Fighter()), "the fighter itself (no owner)");
            Assert.IsFalse(GauntletAvatarFighter.IsPlayerSource(Monster()));
            Assert.IsFalse(GauntletAvatarFighter.IsPlayerSource(null));
        }

        [TestMethod]
        public void Backstop_SpellProjectileDamageTarget_FromAPlayersPet_DealsNothing()
        {
            // the real SpellProjectile.DamageTarget (the war-bolt write, which never reaches TakeDamage) on a bare projectile
            var fighter = StampedFighter();
            var monsterFighter = StampedFighter();

            DriveProjectile(PetOf(SeededPlayer(PlayerKillerStatus.NPK)), fighter, 500f);
            Assert.AreEqual(1000u, fighter.Health.Current, "a player's pet's bolt reaching the write lands nothing");

            // A Player source cannot be driven here: the player branch reads the caster's skills (GetSneakAttackMod) and a
            // Player cannot be constructed in this harness. The same backstop line is proved for a Player source through
            // Creature.TakeDamage above and by IsPlayerSource.

            DriveProjectile(Monster(), monsterFighter, 500f);
            Assert.AreEqual(750u, monsterFighter.Health.Current, "control: a monster's bolt lands, capped");
        }

        [TestMethod]
        public void Backstop_SourcePins_EveryIntakePassesItsSource()
        {
            var monster = Source("Monster_Combat.cs");
            var projectile = Source("SpellProjectile.cs");
            var magic = Source("WorldObject_Magic.cs");

            Assert.AreEqual(1, Count(monster, "CapGauntletFighterHit(this, source, amount);"), "Creature.TakeDamage passes the attacker");
            Assert.AreEqual(1, Count(projectile, "CapGauntletFighterHit(target, ProjectileSource, damage);"), "SpellProjectile.DamageTarget passes the caster");
            Assert.AreEqual(1, Count(magic, "CapGauntletFighterHit(targetCreature, this, holdHarm);"), "the life-magic Harm passes the caster");
        }

        [TestMethod]
        public void RefusesPlayerHarm_Property_RefusedIsHarmfulAndNotAHealTransfer()
        {
            var fighter = Fighter();
            var monster = Monster();
            var flagSets = new[]
            {
                TransferFlags.CasterSource | TransferFlags.TargetDestination,
                TransferFlags.TargetSource | TransferFlags.TargetDestination,
                TransferFlags.TargetSource | TransferFlags.CasterDestination,
                TransferFlags.CasterSource | TransferFlags.CasterDestination,
            };
            var vitals = new[] { PropertyAttribute2nd.Health, PropertyAttribute2nd.Stamina, PropertyAttribute2nd.Mana };
            var checkedCount = 0;

            foreach (var beneficial in new[] { true, false })
            {
                var spells = new List<Spell> { BoostSpell(beneficial) };

                foreach (var flags in flagSets)
                    foreach (var src in vitals)
                        foreach (var dst in vitals)
                            spells.Add(TransferSpell(flags, src, dst, beneficial));

                foreach (var spell in spells)
                {
                    var expected = spell.IsHarmful && !GauntletAvatarFighter.IsHealTransfer(spell);
                    Assert.AreEqual(expected, GauntletAvatarFighter.RefusesPlayerHarm(fighter, spell), $"{spell.MetaSpellType} {spell.TransferFlags} {spell.Source}->{spell.Destination} beneficial={beneficial}");
                    Assert.IsFalse(GauntletAvatarFighter.RefusesPlayerHarm(monster, spell), "a non-fighter is never refused here");
                    checkedCount++;
                }
            }

            Assert.AreEqual(2 * (1 + 4 * 3 * 3), checkedCount, "the whole grid ran");
            Assert.IsTrue(GauntletAvatarFighter.RefusesPlayerHarm(fighter, null), "a null spell (melee / missile) is refused");
            Assert.IsFalse(GauntletAvatarFighter.RefusesPlayerHarm(monster, null));
            Assert.IsFalse(GauntletAvatarFighter.RefusesPlayerHarm(null, null));
        }

        private static void DriveProjectile(WorldObject source, Creature target, float damage)
        {
            var projectile = (SpellProjectile)RuntimeHelpers.GetUninitializedObject(typeof(SpellProjectile));
            SetInherited(projectile, "<Biota>k__BackingField", new Biota());
            SetInherited(projectile, "BiotaDatabaseLock", new ReaderWriterLockSlim());
            SetInherited(projectile, "positionCache", new Dictionary<PositionType, Position>());
            SetInherited(projectile, "ephemeralPositions", new Dictionary<PositionType, Position>());

            projectile.ProjectileSource = source;
            projectile.Spell = WarBolt();
            projectile.SpellType = ProjectileSpellType.Bolt;

            // every PropertyManager key the path reads, seeded at its config-defaults.tsv default and restored after
            using (PropertyCacheSeed.Bool("allow_negative_rating_curve", true))
                projectile.DamageTarget(target, damage, false, false, false);
        }

        private static Spell WarBolt()
        {
            var spell = FakeSpell(SpellType.Projectile, false, "Test Flame Bolt");
            SetBackingField(spell._spellBase, "School", MagicSchool.WarMagic);
            spell._spell = new DbSpell { EType = (uint)DamageType.Fire };
            return spell;
        }

        [TestMethod]
        public void RefusesPlayerHarm_IsTheFighterAndAHarmfulNonHealAction()
        {
            var fighter = Fighter();

            Assert.IsTrue(GauntletAvatarFighter.RefusesPlayerHarm(fighter, null));
            Assert.IsTrue(GauntletAvatarFighter.RefusesPlayerHarm(fighter, BoostSpell(beneficial: false)));
            Assert.IsFalse(GauntletAvatarFighter.RefusesPlayerHarm(fighter, BoostSpell(beneficial: true)), "a heal");
            Assert.IsFalse(GauntletAvatarFighter.RefusesPlayerHarm(fighter, StaminaToHealthOther()), "a heal transfer");
            Assert.IsFalse(GauntletAvatarFighter.RefusesPlayerHarm(Monster(), null), "any other target");
            Assert.IsFalse(GauntletAvatarFighter.RefusesPlayerHarm(PlayerPet(), null), "a player's pet: decided by CanDamage as before");
        }

        [TestMethod]
        public void ASpellOnTheFighter_IsNoAttack_NoAssistRecordAndNoWake()
        {
            var player = SeededPlayer(PlayerKillerStatus.NPK);

            player.OnAttackMonster(Fighter());
            Assert.IsNull(player.LastAttackedMonster, "a cast on the fighter never points the caster's pets at it");

            var monster = Monster();
            player.OnAttackMonster(monster);
            Assert.AreSame(monster, player.LastAttackedMonster, "control: an attacked monster is still recorded");
        }

        // ---- heal transfers ------------------------------------------------------------------------------------------------

        [TestMethod]
        public void IsHealTransfer_IsATargetHealthGainThatTakesNoTargetHealth()
        {
            const SpellType T = SpellType.Transfer;
            const PropertyAttribute2nd H = PropertyAttribute2nd.Health, S = PropertyAttribute2nd.Stamina, M = PropertyAttribute2nd.Mana;
            var casterToTarget = TransferFlags.CasterSource | TransferFlags.TargetDestination;
            var targetToTarget = TransferFlags.TargetSource | TransferFlags.TargetDestination;

            Assert.IsTrue(GauntletAvatarFighter.IsHealTransfer(T, casterToTarget, H, H), "Infuse Health Other");
            Assert.IsTrue(GauntletAvatarFighter.IsHealTransfer(T, targetToTarget, S, H), "Stamina to Health Other");
            Assert.IsTrue(GauntletAvatarFighter.IsHealTransfer(T, targetToTarget, M, H), "Mana to Health Other");

            Assert.IsFalse(GauntletAvatarFighter.IsHealTransfer(T, TransferFlags.TargetSource | TransferFlags.CasterDestination, H, H), "Drain Health Other");
            Assert.IsFalse(GauntletAvatarFighter.IsHealTransfer(T, TransferFlags.TargetSource | TransferFlags.CasterDestination, S, S), "Drain Stamina Other");
            Assert.IsFalse(GauntletAvatarFighter.IsHealTransfer(T, casterToTarget, M, M), "Infuse Mana Other heals no health");
            Assert.IsFalse(GauntletAvatarFighter.IsHealTransfer(T, TransferFlags.CasterSource | TransferFlags.CasterDestination, S, H), "Stamina to Health Self");
            Assert.IsFalse(GauntletAvatarFighter.IsHealTransfer(T, targetToTarget, H, H), "a target health-to-health shuffle");
            Assert.IsFalse(GauntletAvatarFighter.IsHealTransfer(T, casterToTarget | TransferFlags.CasterDestination, H, H), "a destination on both sides");
            Assert.IsFalse(GauntletAvatarFighter.IsHealTransfer(T, TransferFlags.TargetDestination, S, H), "no source at all");
            Assert.IsFalse(GauntletAvatarFighter.IsHealTransfer(SpellType.Boost, targetToTarget, S, H), "only a Transfer");

            Assert.IsTrue(GauntletAvatarFighter.IsHealTransfer(StaminaToHealthOther()));
            Assert.IsFalse(GauntletAvatarFighter.IsHealTransfer(null));
            Assert.IsFalse(GauntletAvatarFighter.IsHealTransfer(BoostSpell(beneficial: true)), "a heal spell is no transfer");
        }

        [TestMethod]
        public void AHealTransfer_PassesThePkRules_OnTheFighterOnly()
        {
            var fighter = Fighter();
            var transfer = StaminaToHealthOther();
            Assert.IsTrue(transfer.IsHarmful, "fixture: harmful, as the dat flags it");

            foreach (var status in new[] { PlayerKillerStatus.NPK, PlayerKillerStatus.PK, PlayerKillerStatus.PKLite })
                Assert.IsNull(SeededPlayer(status).CheckPKStatusVsTarget(fighter, transfer), $"{status}: a heal transfer on the fighter passes");

            var rubberGlue = Monster();
            rubberGlue.PlayerKillerStatus = PlayerKillerStatus.RubberGlue;
            Assert.IsNotNull(SeededPlayer(PlayerKillerStatus.NPK).CheckPKStatusVsTarget(rubberGlue, transfer), "control: any other RubberGlue creature refuses it as before");

            Assert.IsTrue(GauntletAvatarFighter.SkipsPkTypeRule(fighter, transfer));
            Assert.IsFalse(GauntletAvatarFighter.SkipsPkTypeRule(Monster(), transfer));
        }

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "IsInvalidTarget")]
        private static extern bool IsInvalidTarget(Player player, Spell spell, WorldObject target);

        [TestMethod]
        public void AHealTransfer_IsAValidSpellTarget_OnALiveFighterOnly()
        {
            var player = BarePlayer();
            var owner = new Owner();
            var fighter = Fighter();
            fighter.Owner = owner;

            Assert.IsFalse(IsInvalidTarget(player, StaminaToHealthOther(), fighter), "Stamina to Health Other on a live fighter");
            Assert.IsFalse(IsInvalidTarget(player, InfuseHealthOther(), fighter), "Infuse Health Other on a live fighter");
            Assert.IsTrue(IsInvalidTarget(player, TransferSpell(TransferFlags.TargetSource | TransferFlags.CasterDestination, PropertyAttribute2nd.Health, PropertyAttribute2nd.Health), fighter),
                "a Drain stays refused");
            Assert.IsTrue(IsInvalidTarget(player, BoostSpell(beneficial: false), fighter), "a Harm stays refused");

            owner.Live = false;
            Assert.IsTrue(IsInvalidTarget(player, StaminaToHealthOther(), fighter), "not a live copy: refused like a heal");

            Assert.IsTrue(GauntletAvatarFighter.IsInvalidFighterSpell(acceptsBeneficial: true, isSupport: false));
            Assert.IsFalse(GauntletAvatarFighter.IsInvalidFighterSpell(acceptsBeneficial: true, isSupport: true));

            // control: on an ordinary monster the spell is decided as before (a harmful spell on a monster is valid)
            Assert.IsFalse(IsInvalidTarget(player, StaminaToHealthOther(), Monster()), "control: unchanged on a monster");
            Assert.IsFalse(GauntletAvatarFighter.IsSupportSpellOn(Monster(), StaminaToHealthOther()), "and it is no support spell there");
            Assert.IsTrue(GauntletAvatarFighter.IsSupportSpellOn(fighter, StaminaToHealthOther()));
        }

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HandleCastSpell_Transfer")]
        private static extern void HandleCastSpell_Transfer(WorldObject caster, Spell spell, Creature targetCreature, bool isSecondaryStrike);

        [TestMethod]
        public void StaminaToHealthOther_OnTheFighter_TakesTheTenSecondHealBudget()
        {
            var fighter = LiveFighterWithStamina(max: 1000, current: 100, stamina: 2000, out var _);
            var player = SeededPlayer(PlayerKillerStatus.NPK);
            SeedAliveVitals(player);

            var replies = new List<HoldHealOutcome>();
            GauntletAvatarFighter.QueueHeal = (f, raw, reply) =>
            {
                var healed = f.ApplyKitHeal(raw, ACE.Common.Time.GetUnixTime(), out var outcome);
                replies.Add(outcome);
                reply(healed, outcome);
                return true;
            };

            // drain the bucket first (25% of 1000 max health in any ten seconds), on the real clock the transfer reads
            Assert.AreEqual(250, fighter.ApplyKitHeal(1_000_000, ACE.Common.Time.GetUnixTime(), out _), "fixture: a huge kit spends the whole bucket");
            Assert.AreEqual(350u, fighter.Health.Current);

            var staminaBefore = fighter.Stamina.Current;
            HandleCastSpell_Transfer(player, StaminaToHealthOther(), fighter, false);

            Assert.AreEqual(350u, fighter.Health.Current, "a dry budget: the transfer heals nothing (it used to write the health straight in)");
            Assert.AreEqual(0, replies.Count, "nothing to queue: the budget capped the transfer to 0");
            Assert.AreEqual(staminaBefore, fighter.Stamina.Current, "and a dry budget costs the source nothing (code review F3)");

            // a fresh fighter with room: the heal is converted like a kit heal, and the source pays only for what the budget takes
            var fresh = LiveFighterWithStamina(max: 1000, current: 100, stamina: 2000, out var _);
            var freshStamina = fresh.Stamina.Current;
            var uncappedCost = (uint)Math.Round(freshStamina * 0.5f);
            replies.Clear();
            HandleCastSpell_Transfer(player, StaminaToHealthOther(), fresh, false);

            Assert.AreEqual(1, replies.Count, "queued once");
            Assert.AreEqual(HoldHealOutcome.Healed, replies[0]);
            Assert.IsTrue(fresh.Health.Current > 100u && fresh.Health.Current <= 350u, $"healed within the bucket ({fresh.Health.Current})");

            var paid = freshStamina - fresh.Stamina.Current;
            Assert.IsTrue(paid > 0 && paid < uncappedCost, $"the source cost scales down with the budget ({paid} of an uncapped {uncappedCost})");
        }

        [TestMethod]
        public void AHealTransferWithRoom_HealsPastTenPercent_BoundedOnlyByTheBucket()
        {
            // a big transfer (20000 stamina x 0.5 x 0.75 = 7500 raw) on a fighter missing 900 of 1000: the 250-raw-point
            // Transfusion ceiling would stop it at 10% of max (100); the bucket's 25% (250) is the only limit for a heal transfer.
            // Stamina to Health Other drives the same destination branch and cap as Infuse (whose source is the caster's
            // health, which this harness cannot give a real maximum).
            var fighter = LiveFighterWithStamina(max: 1000, current: 100, stamina: 20000, out var _);
            var player = SeededPlayer(PlayerKillerStatus.NPK);
            SeedAliveVitals(player);

            GauntletAvatarFighter.QueueHeal = (f, raw, reply) =>
            {
                var healed = f.ApplyKitHeal(raw, ACE.Common.Time.GetUnixTime(), out var outcome);
                reply(healed, outcome);
                return true;
            };

            Assert.AreEqual(250u, ACE.Server.WorldEvents.WorldEventHooks.RawPointsForHealth(250, 1000), "fixture: the Transfusion bid ceiling");
            Assert.IsTrue(fighter.HealTransferDemand(ACE.Common.Time.GetUnixTime()) > 250u, "the heal-transfer room has no ceiling");

            HandleCastSpell_Transfer(player, StaminaToHealthOther(), fighter, false);

            var healed = fighter.Health.Current - 100u;
            Assert.IsTrue(healed > 100u, $"more than 10% of max health in one cast ({healed})");
            Assert.AreEqual(250u, healed, "and exactly the bucket's 25%, no more");
        }

        // ---- Transfusion ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TransfusionBudgetDry_IsAHurtAcceptingFighterThatBidNothing()
        {
            Assert.IsTrue(GauntletAvatarFighter.TransfusionBudgetDry(true, 1000, 400, 0));
            Assert.IsFalse(GauntletAvatarFighter.TransfusionBudgetDry(true, 1000, 1000, 0), "full health: nothing to say");
            Assert.IsFalse(GauntletAvatarFighter.TransfusionBudgetDry(false, 1000, 400, 0), "not a live copy: silent as before");
            Assert.IsFalse(GauntletAvatarFighter.TransfusionBudgetDry(true, 1000, 400, 50), "it bid: it takes a share");

            Assert.AreEqual("Allegiance Avatar has been healed as much as it can be for now.", GauntletAvatarFighter.TransfusionBudgetDryLine("Allegiance Avatar"),
                "the kit and heal-spell budget line, verbatim");
        }

        [TestMethod]
        public void IsTransfusionBudgetDry_CollectsOnlyADryHurtFighter()
        {
            var dry = LiveFighterWithStamina(max: 1000, current: 100, stamina: 0, out _);
            Assert.AreEqual(250, dry.ApplyKitHeal(1_000_000, ACE.Common.Time.GetUnixTime(), out _), "fixture: the bucket is spent");

            var demand = dry.TransfusionDemand(ACE.Common.Time.GetUnixTime());
            Assert.AreEqual(0u, demand, "fixture: a dry bucket bids nothing");
            Assert.IsTrue(GauntletAvatarFighter.IsTransfusionBudgetDry(dry, demand), "a hurt fighter with a dry budget is collected");

            var full = LiveFighterWithStamina(max: 1000, current: 1000, stamina: 0, out _);
            Assert.IsFalse(GauntletAvatarFighter.IsTransfusionBudgetDry(full, 0), "full health");

            var room = LiveFighterWithStamina(max: 1000, current: 100, stamina: 0, out _);
            Assert.IsFalse(GauntletAvatarFighter.IsTransfusionBudgetDry(room, room.TransfusionDemand(1000.0)), "a bidding fighter");

            Assert.IsFalse(GauntletAvatarFighter.IsTransfusionBudgetDry(Monster(), 0), "not a fighter");
        }

        [TestMethod]
        public void DryLine_NeedsASurplus_OncePerCast_ThrottledPerCasterFor10Seconds()
        {
            var sent = new List<(Player, string)>();
            var prior = GauntletAvatarFighter.SendDryLine;
            GauntletAvatarFighter.SendDryLine = (caster, text) => sent.Add((caster, text));

            try
            {
                var caster = SeededPlayer(PlayerKillerStatus.NPK);
                var dry = new List<Creature> { Fighter(), Fighter() };

                Assert.IsFalse(GauntletAvatarFighter.TryTellTransfusionBudgetDry(caster, dry, 0, 1000.0), "a cast with no surplus: no line");
                Assert.AreEqual(0, sent.Count);

                Assert.IsTrue(GauntletAvatarFighter.TryTellTransfusionBudgetDry(caster, dry, 40, 1000.0), "a surplus passed over a dry fighter: told");
                Assert.AreEqual(1, sent.Count, "one line per cast, however many fighters are dry");
                Assert.AreEqual("Allegiance Avatar has been healed as much as it can be for now.", sent[0].Item2);

                Assert.IsFalse(GauntletAvatarFighter.TryTellTransfusionBudgetDry(caster, dry, 40, 1009.9), "a second cast inside 10 s: nothing");
                Assert.IsTrue(GauntletAvatarFighter.TryTellTransfusionBudgetDry(caster, dry, 40, 1010.0), "10 s on: told again");

                var other = SeededPlayer(PlayerKillerStatus.NPK);
                Assert.IsTrue(GauntletAvatarFighter.TryTellTransfusionBudgetDry(other, dry, 40, 1010.5), "the throttle is per caster");

                // a Crimson Harvest secondary strike never scans for fighters (the scan is primary-only), so it arrives with none
                Assert.IsFalse(GauntletAvatarFighter.TryTellTransfusionBudgetDry(SeededPlayer(PlayerKillerStatus.NPK), null, 40, 2000.0), "no dry fighters: nothing");
                Assert.AreEqual(3, sent.Count);

                Assert.IsTrue(GauntletAvatarFighter.DryLineDue(0, 5.0, 10.0), "never told: due");

                // the offered surplus: the gain past the caster's missing health, transfer cap first, share applied
                Assert.AreEqual(0u, GauntletHooks.OfferedDrainSurplus(100, 0, 100, 1.0), "the caster takes it all: no surplus");
                Assert.AreEqual(50u, GauntletHooks.OfferedDrainSurplus(150, 0, 100, 1.0));
                Assert.AreEqual(20u, GauntletHooks.OfferedDrainSurplus(150, 120, 100, 1.0), "bounded by the transfer cap");
                Assert.AreEqual(20u, GauntletHooks.OfferedDrainSurplus(150, 0, 100, 0.4), "the Transfusion share");
                Assert.IsFalse(GauntletAvatarFighter.DryLineDue(100.0, 105.0, 10.0));
            }
            finally
            {
                GauntletAvatarFighter.SendDryLine = prior;
            }
        }

        [TestMethod]
        public void SourcePin_DryFightersAreCollectedInTheScan_AndToldOnceAtThePayout()
        {
            var magic = Source("WorldObject_Magic.cs");

            var demandAt = magic.IndexOf("var demand = ACE.Server.Avatars.Gauntlet.GauntletHooks.TransfusionDemand(fighter, now);", StringComparison.Ordinal);
            var collectAt = magic.IndexOf("if (demand == 0 && ACE.Server.Avatars.Gauntlet.GauntletHooks.IsTransfusionBudgetDry(fighter, demand))", StringComparison.Ordinal);
            var skipAt = magic.IndexOf("if (demand == 0 || (results != null && results.Contains(fighter)))", StringComparison.Ordinal);
            Assert.IsTrue(demandAt > 0 && collectAt > demandAt && skipAt > collectAt, "demand read, dry fighter collected, then the skip");

            Assert.AreEqual(0, Count(magic, "TryTellTransfusionBudgetDry(caster,"), "the scan itself never sends");

            var surplusAt = magic.IndexOf("GauntletHooks.OfferedDrainSurplus(destVitalChange, effectiveTransferCap, missingDest, drainShareFraction)", StringComparison.Ordinal);
            var capAt = magic.IndexOf("if (destVitalChange > maxDestVitalChange)", StringComparison.Ordinal);
            var tellAt = magic.IndexOf("ACE.Server.Avatars.Gauntlet.GauntletHooks.TryTellTransfusionBudgetDry(this as Player, dryFighters, offeredSurplus, ACE.Common.Time.GetUnixTime());", StringComparison.Ordinal);
            var payoutAt = magic.IndexOf("if (drainFellows != null && destVitalChange > missingDest)", StringComparison.Ordinal);

            Assert.IsTrue(surplusAt > 0 && capAt > surplusAt, "the offered surplus is read before the recipient cap hides it");
            Assert.IsTrue(tellAt > capAt && payoutAt > tellAt, "told once, at the payout");
            Assert.AreEqual(1, Count(magic, "GauntletHooks.TryTellTransfusionBudgetDry("), "one call site");
        }

        [TestMethod]
        public void SourcePin_HandCast_ReportsSupportForTheCrate_AfterTheResistChecks()
        {
            var magic = Source("Player_Magic.cs");
            const string call = "ACE.Server.Avatars.Gauntlet.GauntletHooks.OnBeneficialAct(this, target, spell.IsBeneficial || ACE.Server.Avatars.Gauntlet.GauntletHooks.IsHealTransferOnFighter(target, spell));";

            Assert.AreEqual(1, Count(magic, call), "the hand cast reports once");

            var resistAt = magic.IndexOf("if (TryResistSpell(target, spell, itemCaster))", StringComparison.Ordinal);
            var immuneAt = magic.IndexOf("targetCreature.NonProjectileMagicImmune", StringComparison.Ordinal);
            var callAt = magic.IndexOf(call, StringComparison.Ordinal);
            var castAt = magic.IndexOf("HandleCastSpell(spell, target, itemCaster, caster, isWeaponSpell);", callAt, StringComparison.Ordinal);

            Assert.IsTrue(resistAt > 0 && immuneAt > resistAt && callAt > immuneAt && castAt > callAt, "after the resist and immunity checks, before the cast");
        }

        [TestMethod]
        public void SourcePin_AHealTransferOnTheFighter_FiresNoAttackProcs()
        {
            var magic = Source("Player_Magic.cs");

            Assert.AreEqual(1, Count(magic, "if (spell.IsHarmful && target != this && !ACE.Server.Avatars.Gauntlet.GauntletHooks.IsHealTransferOnFighter(target, spell))"),
                "self procs skip a heal transfer on the fighter");
            Assert.AreEqual(1, Count(magic, "if (spell.IsHarmful && !ACE.Server.Avatars.Gauntlet.GauntletHooks.IsHealTransferOnFighter(targetCreature, spell))"),
                "target procs and the harmful proficiency path skip it too");
        }

        // ---- fixtures -------------------------------------------------------------------------------------------------------

        private static GauntletAvatarFighter LiveFighterWithStamina(uint max, uint current, uint stamina, out Owner owner)
        {
            var donor = Donor(health: max);
            donor.PropertiesAttribute2nd[PropertyAttribute2nd.MaxStamina] = new PropertiesAttribute2nd { InitLevel = stamina };

            var fighter = WorldObjectFactory.CreateWorldObject(GauntletAvatarFighter.BuildFighterWeenie(donor, GauntletAvatarFighter.FighterName), NextGuid()) as GauntletAvatarFighter;
            Assert.IsNotNull(fighter);
            fighter.Location = At(50.0f, InstanceA);
            WithPhysics(fighter, InstanceA);

            owner = new Owner();
            fighter.Owner = owner;
            fighter.ApplyStamp(new GauntletFighterStamp { Level = 200, MaxHealth = max, MinDeathSeconds = 20, BurstSeconds = 5 }, fullHealth: true);
            fighter.Health.Current = current;

            if (stamina > 0)
                Assert.IsTrue(fighter.Stamina.Current > 0, "fixture: the fighter has stamina to spend");

            return fighter;
        }

        private static Spell StaminaToHealthOther() =>
            TransferSpell(TransferFlags.TargetSource | TransferFlags.TargetDestination, PropertyAttribute2nd.Stamina, PropertyAttribute2nd.Health);

        private static Spell InfuseHealthOther() =>
            TransferSpell(TransferFlags.CasterSource | TransferFlags.TargetDestination, PropertyAttribute2nd.Health, PropertyAttribute2nd.Health, beneficial: true);

        /// <summary>A faked Life Magic Transfer (no DatManager), harmful unless asked, with the retail row shape (proportion 0.5, loss 25%).</summary>
        private static Spell TransferSpell(TransferFlags flags, PropertyAttribute2nd source, PropertyAttribute2nd destination, bool beneficial = false)
        {
            var spell = FakeSpell(SpellType.Transfer, beneficial, "Test Transfer Other");
            spell._spell = new DbSpell { TransferBitfield = (uint)flags, Source = (int)source, Destination = (int)destination, Proportion = 0.5f, LossPercent = 0.25f, TransferCap = 0 };
            return spell;
        }

        private static Spell BoostSpell(bool beneficial)
        {
            var spell = FakeSpell(SpellType.Boost, beneficial, beneficial ? "Test Heal Other" : "Test Harm Other");
            spell._spell = new DbSpell { Boost = beneficial ? 50 : -50, BoostVariance = 0, DamageType = (int)DamageType.Health };
            return spell;
        }

        private static Spell FakeSpell(SpellType type, bool beneficial, string name)
        {
            var spellBase = (DatSpellBase)RuntimeHelpers.GetUninitializedObject(typeof(DatSpellBase));

            SetBackingField(spellBase, "Name", name);
            SetBackingField(spellBase, "School", MagicSchool.LifeMagic);
            SetBackingField(spellBase, "Category", SpellCategory.Undef);
            SetBackingField(spellBase, "MetaSpellId", 9999u);
            SetBackingField(spellBase, "MetaSpellType", type);
            SetBackingField(spellBase, "Bitfield", beneficial ? (uint)SpellFlags.Beneficial : 0u);
            SetBackingField(spellBase, "NonComponentTargetType", (uint)ItemType.Creature);

            var spell = (Spell)RuntimeHelpers.GetUninitializedObject(typeof(Spell));
            spell._spellBase = spellBase;
            return spell;
        }

        private static void SetBackingField(object target, string propertyName, object value)
        {
            var field = target.GetType().GetField($"<{propertyName}>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, $"{target.GetType().Name}.<{propertyName}>k__BackingField was not found by reflection");
            field.SetValue(target, value);
        }

        private static Player SeededPlayer(PlayerKillerStatus status)
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));

            SetInherited(player, "<Biota>k__BackingField", new Biota());
            SetInherited(player, "BiotaDatabaseLock", new ReaderWriterLockSlim());
            SetInherited(player, "positionCache", new Dictionary<PositionType, Position>());
            SetInherited(player, "ephemeralPositions", new Dictionary<PositionType, Position>());

            player.PlayerKillerStatus = status;
            player.Location = new Position { LandblockId = new LandblockId(0x00900100), PositionX = 50f, PositionY = 50f, RotationW = 1f };

            return player;
        }

        /// <summary>Vitals on a bare player (the MuleSummonTests pattern): the transfer's death check reads the caster's health.</summary>
        private static void SeedAliveVitals(Player player)
        {
            player.Biota.PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>();

            var vitalsField = typeof(Creature).GetField("Vitals", BindingFlags.Public | BindingFlags.Instance);
            Assert.IsNotNull(vitalsField, "Creature.Vitals was not found by reflection - has it been renamed?");
            vitalsField.SetValue(player, new Dictionary<PropertyAttribute2nd, CreatureVital>());

            player.Vitals[PropertyAttribute2nd.MaxHealth] = new CreatureVital(player, PropertyAttribute2nd.MaxHealth);
            player.Health.Current = 100;

            Assert.IsFalse(player.IsDead, "fixture: the caster is alive");
        }

        private static void SetInherited(WorldObject wo, string name, object value)
        {
            var field = typeof(WorldObject).GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            Assert.IsNotNull(field, $"WorldObject.{name} was not found by reflection - has it been renamed?");
            field.SetValue(wo, value);
        }

        private static string Source(string file)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Source", "ACE.Server", "WorldObjects", file)))
                dir = dir.Parent;

            if (dir == null)
                Assert.Inconclusive($"Could not find {file} by walking up from the test assembly.");

            return File.ReadAllText(Path.Combine(dir.FullName, "Source", "ACE.Server", "WorldObjects", file)).Replace("\r\n", "\n");
        }

        private static int Count(string haystack, string needle)
        {
            var n = 0;

            for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
                n++;

            return n;
        }
    }
}
