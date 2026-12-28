using System;
using System.Collections.Generic;
using System.Threading;

using log4net;

using ACE.Common;
using ACE.Database;
using ACE.DatLoader;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.ClassAbilities;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.WorldEvents;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// The summoned fighting mule (Fighting Mules, Docs/MuleVendor/2026-12-17-fighting-mules-design.md): the account's mule, in the
    /// account's earned look, fighting beside its owner outside the peaceful areas. Built by WorldObjectFactory from
    /// PropertyBool.FightingMule on wcid 1003160, after <see cref="FightingMuleWeenie.Shape"/> has made the weenie a fighter.
    ///
    /// A COMBAT PET THAT HOLDS NO PET SLOT, the Hunter's Echo shape (CombatPet_HuntersEcho). It NEVER runs Pet.Init: that path is
    /// bound to a pet device and the owner's two pet slots, retires the owner's other combat pets, and arms Soul Tether. The mule is
    /// held in its own reference, <see cref="Player.CombatMule"/>, so summoning, swapping or dismissing a pet never touches it and
    /// it never touches a pet (design rule 9). Its death never reaches Player.OnCombatPetDied.
    ///
    /// NEVER PERSISTED: WeenieType.CombatPet is refused by WorldObject.IsDynamicThatShouldPersistToShard. Progress (level, XP, kill
    /// counts) is NOT on this object: it lives in account_mule_level, keyed by (account, <see cref="FormWcid"/>), so it belongs to the
    /// mule TYPE and survives every summon (MuleLevelStore).
    ///
    /// IDENTITY IS THE TYPE: test <c>is FightingMule</c>, never the wcid or the name.
    ///
    /// LIFETIME. There is no Lifespan; the mule lives until it dies, is dismissed, or <see cref="EndReason"/> says its owner has left
    /// it. <see cref="TickLifetime"/> runs that check once a second from Monster_Tick. Only a death sets the resummon block
    /// (<see cref="Player.MuleCombatBlockedUntil"/>); a dismissal, a leash, the owner dying or portaling, and a peaceful or refused
    /// area never do (owner ruling).
    /// </summary>
    public sealed partial class FightingMule : CombatPet
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>The combat mule's base weenie (Content/sql/weenies/1003160 Combat Mule.sql).</summary>
        public const uint CombatMuleWcid = 1003160;

        /// <summary>
        /// The form wcid of the default look (no earned look): the vault vendor's wcid, 1003150, as the level store keys it.
        /// </summary>
        public const uint DefaultFormWcid = 1003150;

        /// <summary>
        /// Metres from its owner at which the mule is left behind and ends with no block. The same distance Pet.SlowTick has always
        /// used for a passive pet. A mule nearer than this that cannot keep up simply teleports to its owner (the pet follow rules).
        /// </summary>
        public const float LeashDistance = 192.0f;

        /// <summary>The seconds between end-of-life checks.</summary>
        private const double LifetimeCheckSeconds = 1.0;

        public FightingMule(Weenie weenie, ObjectGuid guid) : base(weenie, guid)
        {
            SetMuleDefaults();
        }

        public FightingMule(Biota biota) : base(biota)
        {
            SetMuleDefaults();
        }

        private void SetMuleDefaults()
        {
            // Pet.Init sets these for every summon; the mule never runs Pet.Init. Lifespan is stripped a second time (the first is
            // FightingMuleWeenie.Shape): WorldObject.Heartbeat deletes a spent one, and a content edit must not bring it back.
            NoCorpse = true;
            TimeToRot = -1;
            Lifespan = null;
        }

        // ---- identity ------------------------------------------------------------------------------------------------------

        /// <summary>
        /// The creature archetype, from the donor (design rule 15). Null means the form has no attack motions: it follows its owner,
        /// earns no XP and is no duel target (rule 14).
        /// </summary>
        public MuleArchetype? Archetype { get; private set; }

        /// <summary>True when this mule fights: its form has an archetype.</summary>
        public bool CanFight => Archetype.HasValue;

        /// <summary>The owner's account, stamped at spawn.</summary>
        public uint OwnerAccountId { get; private set; }

        /// <summary>
        /// The (account, form wcid) pair this mule's progress is stored under: <see cref="MuleFormKey.Of"/> the look, so 1003150 for the
        /// default look and for the Bokrok Lugian.
        /// </summary>
        public uint FormWcid { get; private set; }

        /// <summary>The wcid of the look this mule wears (its donor; 1003150 for the default look). Names it and keys its saved buffs: progress is <see cref="FormWcid"/>.</summary>
        public uint LookWcid { get; private set; }

        /// <summary>
        /// The owner's household key (IpLimitManager.HouseholdKey of the owner's session: the cluster, else the exempt account, else the
        /// normalized connection address), stamped at spawn. Two mules duel only when their owners are on different accounts AND different
        /// households, so clustered accounts count as the same player. A null key (no cluster, not exempt, no address) means no duel.
        /// Never read from the raw client address here: anything that limits by IP keys through HouseholdKey.
        /// </summary>
        public string OwnerIpKey { get; private set; }

        /// <summary>
        /// The level this mule was SUMMONED at (StampForCombat), never moved by a later level-up: mastery is decided from it, so a mule that
        /// passes level 299 mid-fight gets its mastery at its next summon (owner ruling).
        /// </summary>
        internal int SummonLevel { get; private set; }

        /// <summary>The level this mule was last restamped to (ApplyLevel). The progress itself is in MuleLevelStore.</summary>
        public int MuleLevel { get; private set; }

        // ---- spawn ---------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Test seam: how a mule enters the world. Production is WorldObject.EnterWorld; a test answers true or false without a landblock.
        /// </summary>
        internal static Func<FightingMule, bool> EnterWorldSeam = mule => mule.EnterWorld();

        /// <summary>
        /// Test seam: runs an action on the owner's own thread. Production is the owner's action queue; a test runs it inline.
        /// </summary>
        internal static Action<Player, Action> OnOwnerThread = (owner, action) => owner.EnqueueAction(new ActionEventDelegate(action));

        /// <summary>
        /// Test seam: reads what the lifetime check needs to know about the owner (<see cref="MuleOwnerState"/>). Production reads the live
        /// owner; a test answers any state without a physics world.
        /// </summary>
        internal static Func<FightingMule, Player, Position, MuleOwnerState> OwnerStateReader = ReadOwnerState;

        /// <summary>Test seam: is this position a housing settlement (a peaceful area)? Production asks the loaded landblock.</summary>
        internal static Func<Position, bool> HousingTest = MuleSummonHandler.IsHousingSettlement;

        /// <summary>Test seam: the owner's household key. Production is IpLimitManager.HouseholdKey over the owner's session (null for none).</summary>
        internal static Func<Player, string> HouseholdKeyOf = owner => IpLimitManager.HouseholdKey(owner.Session);

        internal static void ResetSeams()
        {
            ResetImprovisedSeams();
            HouseholdKeyOf = owner => IpLimitManager.HouseholdKey(owner.Session);
            EnterWorldSeam = mule => mule.EnterWorld();
            OnOwnerThread = (owner, action) => owner.EnqueueAction(new ActionEventDelegate(action));
            OwnerStateReader = ReadOwnerState;
            HousingTest = MuleSummonHandler.IsHousingSettlement;
            SwingPlaying = mule => mule.IsAnimating;
            SightTest = DefaultSightTest;
            ManaCostOfSpell = LiveManaCostOfSpell;
            OwnerRunRateReader = owner => owner.GetRunRate();
            ResetMeleeSeams();
        }

        /// <summary>
        /// Writes the account's progress out on a thread-pool thread (MuleLevelStore.Schedule), never inline: both callers run on the mule's
        /// landblock tick thread, and a slow or retrying shard database must not stall it.
        /// </summary>
        internal static void FlushProgressOffThread(uint accountId)
        {
            if (accountId == 0)
                return;

            MuleLevelStore.Schedule(() => MuleLevelStore.Flush(accountId));
        }

        /// <summary>
        /// Creates the owner's mule from <paramref name="shaped"/>, restats it to <paramref name="level"/> and puts it in the world on
        /// the owner's own spot. NEVER calls Pet.Init (see the class comment). Returns null, leaving nothing behind, when
        /// <paramref name="shaped"/> is null (the base weenie 1003160 is not in the world database: logged, never thrown), when the
        /// owner is not in the world, or when the mule could not be placed. Does not touch the owner's slot: the caller assigns
        /// <see cref="Player.CombatMule"/>.
        /// </summary>
        internal static FightingMule Spawn(Player owner, Weenie shaped, MuleArchetype? archetype, uint formWcid, int level, IReadOnlyList<PropertiesCreateList> wornRows = null)
        {
            if (shaped == null)
            {
                log.Error($"[MULE COMBAT] weenie {CombatMuleWcid} is missing from the world database; no combat mule for {owner?.Name}");
                return null;
            }

            if (owner?.Location == null || owner.CurrentLandblock == null)
                return null;

            var mule = CreateFrom(shaped, owner.Name);

            if (mule == null)
                return null;

            if (mule.InitAsCombatMule(owner, archetype, formWcid, level, wornRows))
            {
                // listed only once it is placed: every Destroy path takes it off again (WorldObject.Destroy)
                FightingMuleRegistry.Add(mule);
                return mule;
            }

            mule.Destroy();
            return null;
        }

        /// <summary>
        /// Builds the object from <paramref name="shaped"/> and answers it as a mule, or null. When the factory built something else (the
        /// weenie lost PropertyBool.FightingMule 9110 in the SQL) the built object is handed to <paramref name="release"/> (production:
        /// Destroy, which also recycles its guid) rather than dropped, so a bad weenie row cannot leak an object and a guid per summon.
        /// </summary>
        internal static FightingMule CreateFrom(Weenie shaped, string ownerName, Action<WorldObject> release = null, Func<Weenie, WorldObject> create = null)
        {
            var built = (create ?? WorldObjectFactory.CreateNewWorldObject)(shaped);

            if (built is FightingMule mule)
                return mule;

            if (built != null)
            {
                if (release != null)
                    release(built);
                else
                    built.Destroy();
            }

            log.Error($"[MULE COMBAT] weenie {CombatMuleWcid} did not build a FightingMule for {ownerName} - is PropertyBool.FightingMule (9110) missing from it?");
            return null;
        }

        /// <summary>
        /// Shapes this freshly created mule for <paramref name="owner"/> and enters it into the world (the InitAsHuntersEcho shape).
        /// FALSE when it could not be placed.
        /// </summary>
        internal bool InitAsCombatMule(Player owner, MuleArchetype? archetype, uint formWcid, int level, IReadOnlyList<PropertiesCreateList> wornRows = null)
        {
            // the owner's key, name and faction, and everything that makes this a mule of (form, archetype) at its level, in the order
            // they have always run: the saved buffs are keyed (owner account, look), so both are stamped before they are restored
            StampForCombat(archetype, formWcid, level, owner, wornRows);

            // the owner's exact spot (pets are Ethereal, so sharing it never collides), then the same spot lifted by the pet
            // placement bump as the one retry (Pet.GetLiftedOwnerSpotPlacement)
            Location = GetOwnerSpotPlacement(owner);

            if (!EnterWorldSeam(this))
            {
                Location = GetLiftedOwnerSpotPlacement(owner);

                if (!EnterWorldSeam(this))
                {
                    log.Debug($"[MULE COMBAT] could not place {Name} on {owner.Name}'s spot");
                    return false;
                }
            }

            // a form that cannot fight stands in peace; a fighter takes its archetype's stance (CombatPet.ChooseSummonStance). An improvised
            // strike that lives in the peaceful stance keeps the mule there: its table has no combat stance to enter.
            SetCombatMode(SummonStanceFor(archetype, improvisedPlan));

            MonsterState = State.Awake;
            IsAwake = true;

            LogSummoned(owner, null, null);

            return true;
        }

        /// <summary>
        /// Everything that turns a freshly built mule into a fighter of <paramref name="archetype"/> wearing the look <paramref name="formWcid"/>
        /// at <paramref name="level"/>, and nothing that needs a landblock or a session: the archetype and form, the caster brain flag, the
        /// owner's key, name and faction (only when <paramref name="owner"/> is given), the saved buffs (none without an OwnerAccountId), the
        /// donor weapon's neutralizer, the level stamp and full health. The statements run in the order the live summon always ran them
        /// (<see cref="InitAsCombatMule"/> is a call to this, then placement). The mule tourney (mule-tourney) calls it with no owner on an
        /// out-of-world mule through <see cref="BuildOffline"/>, so both read the same stamped numbers.
        /// </summary>
        internal void StampForCombat(MuleArchetype? archetype, uint formWcid, int level, Player owner = null, IReadOnlyList<PropertiesCreateList> wornRows = null)
        {
            Archetype = archetype;
            LookWcid = formWcid;
            FormWcid = MuleFormKey.Of(formWcid);
            SummonLevel = level;

            // mastery (level 300): Frenzy and Mana Rush, attached before the mule can enter the world (the overlay resets effect state).
            // Decided here from the summon's level, so a mule that levels past 299 mid-fight gets them at its next summon.
            ApplyMonsterEffectOverlay(MuleMastery.OverlayFor(level));

            // the one caster that starts its own fights (design rule 16): the brain's never-initiates flag is off. A HYBRID is marked a caster
            // too (so it earns the same Focus spell damage a Caster mule does, the one thing IsCasterPet gates besides the brain) but does
            // NOT run the caster brain: the brain never swings or shoots, and a hybrid picks each attack like its wild donor
            // (Creature.GetNextAttackType: the spell roll, else the physical attack), so it stays on the ordinary monster tick.
            if (archetype == MuleArchetype.Caster)
                MarkCasterPet(false);
            else if (archetype?.IsHybrid() == true)
                MarkHybridPet();

            if (owner != null)
            {
                OwnerAccountId = owner.Account?.AccountId ?? 0;
                OwnerIpKey = HouseholdKeyOf(owner);

                Name = MuleCombatText.MuleName(owner.Name) ?? Name;

                PetOwner = owner.Guid.Full;
                P_PetOwner = owner;
            }

            NoCorpse = true;
            TimeToRot = -1;
            Lifespan = null;

            // the same faction treatment as an ordinary combat pet (CombatPet.Init)
            if (owner != null)
                Faction1Bits = owner.Faction1Bits;

            // the buffs this account's mule of this form carried when it last ended, for what is left of them (owner ruling 2026-12-17).
            // Before ApplyLevel, so a max-health buff is in the maximum the restamp sizes health against, as for a live buffed mule.
            RestoreSavedBuffs();

            // a melee form whose body cannot swing from a combat stance fights with a motion of its own table (FightingMule_ImprovisedMelee). Read
            // with the donor's weapon still in hand (it decides the stance; the neutralizer keeps it wielded) and before ApplyLevel, whose
            // per-hit damage reads it
            PlanImprovisedAttack();

            // the donor's worn armor and clothing, for the look only (FightingMule_CosmeticPieces): built fresh, made inert, then worn
            WearCosmeticPieces(wornRows);

            // the donor's weapon is a look and a damage type, never power: stripped before the 0.1 s delayed cast of its item spells can run
            // (Creature.TryWieldObject), and before ApplyLevel stamps its damage
            NeutralizeDonorWeapon();

            // the one weapon this mule will ever wield: captured once so SaveBuffsForResummon (any thread) never walks the equipped list
            Volatile.Write(ref muleWeapon, Archetype?.FightsMelee() == true ? GetEquippedMeleeWeapon(true) : null);

            // the buffs that had landed on the old weapon go onto the new one, after the neutralizer (which takes back a donor weapon's own spells)
            RestoreSavedWeaponBuffs();

            // health and stats before the create message, so nobody sees a mule that is a placeholder for a tick
            ApplyLevel(level);

            // a summon is at FULL health (vitals are not part of what a resummon keeps). ApplyLevel keeps the health FRACTION of the
            // weenie's own base, which with a restored max-health buff on it would leave the new mule short of its buffed maximum.
            Health.Current = Health.MaxValue;
        }

        /// <summary>
        /// A fully stamped mule built from a summon plan with no owner, no landblock and no session (never entered into the world, never
        /// registered): the object the live summon would create for the same plan, up to the point it is placed. <paramref name="guid"/>
        /// must be unique among the objects of the caller's process (the tool hands out its own). Null when the plan's weenie did not
        /// build a FightingMule. For offline tools; a live summon goes through <see cref="Spawn"/>.
        /// </summary>
        // NOTE: the body size is NOT stamped here. Mastery's 25% larger body is written into the weenie by Plan (DefaultScale), which is what
        // plan.Shaped already carries; a caller overriding <level> gets the effects and the extra arrow of that level but the size of the plan's.
        internal static FightingMule BuildOffline(SummonPlan plan, ObjectGuid guid, int? level = null)
        {
            if (plan?.Shaped == null)
                return null;

            var built = WorldObjectFactory.CreateWorldObject(plan.Shaped, guid);

            if (!(built is FightingMule mule))
                return null;

            mule.StampForCombat(plan.Archetype, plan.LookWcid, level ?? plan.Level, null, plan.WornRows);

            return mule;
        }

        /// <summary>
        /// The stance a freshly summoned mule takes: a form that cannot fight (null archetype) stands in peace, a pure caster takes Magic, a
        /// missile fighter Missile, a melee fighter Melee (CombatPet.ChooseSummonStance). A hybrid takes its PHYSICAL stance (Melee or
        /// Missile) and casts from it, the way a wild creature that both casts and attacks does.
        /// </summary>
        internal static CombatMode StanceFor(MuleArchetype? archetype) =>
            archetype.HasValue ? ChooseSummonStance(archetype == MuleArchetype.Caster, archetype.Value.FightsMissile()) : CombatMode.NonCombat;

        // ---- buffs that survive a resummon (owner ruling 2026-12-17) ---------------------------------------------------------

        /// <summary>The melee weapon this mule wields, captured by InitAsCombatMule once the donor weapon is neutralized; null when unarmed or not melee.</summary>
        private WorldObject muleWeapon;

        /// <summary>The weapon captured at stamp time (see the field above); for tests and offline tools to compare with what the mule wields.</summary>
        internal WorldObject CapturedWeapon => Volatile.Read(ref muleWeapon);

        /// <summary>Set by the first <see cref="SaveBuffsForResummon"/>; a mule saves its buffs at most once.</summary>
        private int buffsSaved;

        /// <summary>
        /// Keeps this mule's running beneficial buffs in <see cref="MuleBuffStore"/>, keyed (owner account, look), for the account's next
        /// summon of this look (<see cref="RestoreSavedBuffs"/>). The LOOK, not the shared progress key: an item buff lands on the weapon
        /// of an armed look and on the body of a bare one, and a mule wearing both would count it twice. Called on EVERY end: WorldObject.Destroy (dismiss, death, owner logout or
        /// portal, leash, a refused or peaceful area, replacement, a failed placement) and, ahead of it, Player.QueueEndCombatMule, so a
        /// replacement summon that races the old mule's queued end still finds them. Safe from any thread (the registry is read under its
        /// own lock) and idempotent: a second call replaces the first with the same rows.
        /// </summary>
        internal void SaveBuffsForResummon()
        {
            // once per mule: Player.QueueEndCombatMule saves ahead of a replacement summon, and this mule's own queued end (its Destroy)
            // can run AFTER that replacement took the buffs, or after the replacement ended and saved its own. A second save from this old
            // mule would put its stale rows over the newer ones.
            if (Interlocked.Exchange(ref buffsSaved, 1) != 0)
                return;

            if (OwnerAccountId == 0)
                return;

            var live = Biota.PropertiesEnchantmentRegistry?.Clone(BiotaDatabaseLock);

            // the weapon redirect spells (Blood Drinker, Heart Seeker, Defender) land on the wielded weapon's own registry, not the mule's
            // read from the reference captured at spawn (InitAsCombatMule), never by enumerating EquippedObjects, which only the landblock
            // thread may touch: this runs from the owner's thread too
            var weapon = Volatile.Read(ref muleWeapon);
            var onWeapon = weapon?.Biota.PropertiesEnchantmentRegistry?.Clone(weapon.BiotaDatabaseLock);

            MuleBuffStore.Save(OwnerAccountId, LookWcid, live, Guid.Full, onWeapon);
        }

        /// <summary>Buffs <see cref="RestoreSavedBuffs"/> took that belong on the wielded weapon, held until <see cref="RestoreSavedWeaponBuffs"/>.</summary>
        private List<PropertiesEnchantmentRegistry> pendingWeaponBuffs;

        /// <summary>
        /// Puts the buffs saved for (owner account, look) back on this fresh mule, each with exactly its remaining duration (expiry minus
        /// now; an expired one was dropped). Layers are re-assigned per spell (AddEnchantmentAtFreeLayer) in their old order, the caster
        /// stays the player who cast the spell. Returns how many came back. Before the mule is in the world: nothing is broadcast.
        /// </summary>
        internal int RestoreSavedBuffs()
        {
            if (OwnerAccountId == 0)
                return 0;

            var rows = MuleBuffStore.Take(OwnerAccountId, LookWcid, out var weaponRows);

            // the weapon's own buffs wait for the new weapon to be neutralized (RestoreSavedWeaponBuffs, from InitAsCombatMule)
            pendingWeaponBuffs = weaponRows;

            if (rows.Count == 0)
                return 0;

            // through the manager: it assigns the free layers and runs the hooks every registry write must (changes flag, stat-mod cache and
            // debuff-feed invalidation), so the buffs affect the restamp that follows at once
            return EnchantmentManager.AddRestoredEnchantments(rows);
        }

        // ---- the level curve -----------------------------------------------------------------------------------------------

        /// <summary>
        /// Restats this mule from <see cref="MuleLevelCurve"/> at <paramref name="level"/>, the way GauntletAvatarFighter.ApplyStamp
        /// restamps its fighter: level, attributes, defence, attack and magic skills, maximum health, a casting form's mana pool,
        /// body-part damage and armour, and the kill XP it pays. The health fraction is kept (never 0 for a living mule), stamina and mana
        /// refill. A skill or
        /// attribute the weenie does not author is never added (FightingMuleWeenie.Shape authors every row this writes). A form that
        /// cannot fight is restatted from the melee curve: monsters still target it and it still has health and defences.
        /// Its landblock thread, or before it enters the world.
        /// </summary>
        internal void ApplyLevel(int level)
        {
            MuleLevel = Math.Max(1, level);

            // a hybrid's body, defences and spells read the Caster table (MuleLevelCurve.Row maps it): the population the curve measured wild
            // hybrids into. Its PHYSICAL attack reads the physical archetype's table instead (owner ruling 2026-12-19, "use the physical row
            // for their attacks"): Melee for a MeleeCaster, Missile for a MissileCaster. attackRow is the body row with the physical row's
            // attack skill, damage and variance, so everything below that is about the attack reads it and everything else reads row; for a
            // Melee, Missile or Caster mule the two rows are the same row and attackRow equals row.
            var row = MuleLevelCurve.Row(Archetype ?? MuleArchetype.Melee, MuleLevel);
            var physical = MuleLevelCurve.PhysicalRow(Archetype ?? MuleArchetype.Melee, MuleLevel);
            var attackRow = row with { Attack = physical.Attack, DamageVal = physical.DamageVal, DamageVariance = physical.DamageVariance };

            var oldMax = Health.MaxValue;
            var oldCurrent = Health.Current;

            SetProperty(PropertyInt.Level, MuleLevel);

            StampAttribute(PropertyAttribute.Strength, row.Strength);
            StampAttribute(PropertyAttribute.Endurance, row.Endurance);
            StampAttribute(PropertyAttribute.Coordination, row.Coordination);
            StampAttribute(PropertyAttribute.Quickness, row.Quickness);
            StampAttribute(PropertyAttribute.Focus, row.Focus);
            StampAttribute(PropertyAttribute.Self, row.Self);

            StampSkill(Skill.MeleeDefense, row.MeleeDefense);
            StampSkill(Skill.MissileDefense, row.MissileDefense);
            StampSkill(Skill.MagicDefense, row.MagicDefense);

            // each half the archetype carries is stamped from its own row: a hybrid writes the magic half from the Caster row and its
            // physical half from the physical archetype's row (attackRow)
            if (Archetype?.CastsSpells() == true)
            {
                foreach (var school in FightingMuleWeenie.MagicSchools)
                    StampSkill(school, row.MagicSkill);

                StampSpellTier(row);

                // after the retier and the attributes: the pool is sized from the spells just stamped and from this level's Self
                StampManaPool();
            }

            if (Archetype?.FightsMissile() == true)
            {
                // the Missile row's Attack carries the accuracy parity (derive.py apply_missile_parity, recomputed at load past retail data),
                // and a MissileCaster reads that same row
                StampSkill(Skill.MissileWeapons, attackRow.Attack);
                StampMissileDamage(attackRow);
            }
            else if (Archetype != MuleArchetype.Caster)
            {
                StampSkill(Skill.LightWeapons, attackRow.Attack);
            }

            // a melee mule's per-hit damage follows its attack cycle (MuleAttackCycle); every other archetype lands on the curve's DamageVal
            var damageVal = Archetype?.FightsMelee() == true ? MeleeHitDamage(attackRow) : attackRow.DamageVal;

            StampBodyParts(attackRow, damageVal);
            StampMeleeWeapon(attackRow, damageVal);

            // what a kill of this mule pays the players who killed it (the kill XP of an enemy of this level)
            XpOverride = (int)Math.Min(Math.Max(0L, row.KillXp), int.MaxValue);

            var stampedMax = StampedMaxHealth(row.MaxHealth, EnchantmentHealthBonus());

            if (stampedMax > 0)
                WorldEventSpawner.ApplyHealth(this, stampedMax);

            var max = Health.MaxValue;

            Health.Current = Math.Min(max, KeptHealth(oldCurrent, oldMax, max));

            if (Health.Current == 0 && !IsDead)
                Health.Current = 1;

            Stamina.Current = Stamina.MaxValue;
            Mana.Current = Mana.MaxValue;
        }

        private void StampAttribute(PropertyAttribute attribute, int value)
        {
            if (value > 0 && Attributes.TryGetValue(attribute, out var creatureAttribute) && creatureAttribute != null)
            {
                creatureAttribute.StartingValue = (uint)value;
                creatureAttribute.Ranks = 0;
            }
        }

        /// <summary>
        /// Stamps a skill so its EFFECTIVE value (<c>CreatureSkill.Base</c> = attribute formula + InitLevel + Ranks, before any
        /// enchantment) is <paramref name="value"/>. The curve columns are effective values (formula + init), so InitLevel is the value
        /// less what the mule's own, already stamped attributes contribute through the skill's formula: stamping the raw column
        /// counted the formula twice. A formula that already exceeds the value leaves InitLevel at 0 and HOLDS the skill at the value with a
        /// per-skill ceiling (<see cref="Creature.DefenseSkillCeilings"/>, applied in CreatureSkill.Base/Current before any enchantment,
        /// the mechanism Thread creatures use for the same situation). That happens once the Threads extension of the level curve carries
        /// the attributes (about 0.2% a level) faster than a skill column (0.05% to 0.1% above level 400): without the ceiling the skill
        /// would sit at its formula, above the curve, and the missile accuracy parity (derive.py apply_missile_parity) would not hold.
        /// A value the formula does not exceed carries no ceiling, and a restamp clears a ceiling the new level no longer needs.
        /// While the ceiling is active an attribute buff is masked: the clamp is on formula(current attributes) + InitLevel + Ranks, so a
        /// Strength or Coordination buff that raises the formula changes nothing (a direct skill enchantment still lands on top).
        /// </summary>
        private void StampSkill(Skill skill, int value)
        {
            // add: false - never hand the mule a skill its weenie does not author
            var creatureSkill = GetCreatureSkill(skill, false);

            if (creatureSkill == null || value <= 0)
                return;

            var formula = FormulaOf(creatureSkill);
            creatureSkill.InitLevel = InitLevelFor(value, formula, creatureSkill.Ranks);

            if ((long)formula + creatureSkill.Ranks > value)
                (DefenseSkillCeilings ??= new Dictionary<Skill, uint>())[skill] = (uint)value;
            else
                DefenseSkillCeilings?.Remove(skill);
        }

        /// <summary>What the attribute formula adds to the skill (zero for a skill the creature cannot use), from the BASE attributes, as CreatureSkill.Base reads it.</summary>
        private uint FormulaOf(ACE.Server.WorldObjects.Entity.CreatureSkill creatureSkill) =>
            creatureSkill.IsUsable ? AttributeFormula.GetFormula(this, creatureSkill.Skill, false) : 0;

        /// <summary>InitLevel that makes formula + init + ranks equal <paramref name="effective"/>, never below 0.</summary>
        internal static uint InitLevelFor(int effective, uint formula, uint ranks) =>
            (uint)Math.Max(0L, (long)effective - formula - ranks);

        /// <summary>
        /// The mule's body-part table as the FIRST level stamp found it: the donor's own part values, shaped by FightingMuleWeenie.Shape and
        /// not yet scaled. Every later stamp rescales from this, never from the current values (<see cref="StampBodyParts"/>). Null until the
        /// first stamp. Never exposed or written after that.
        /// </summary>
        private Dictionary<CombatBodyPart, PropertiesBodyPart> bodyPartBaseline;

        /// <summary>
        /// Body-part damage and armour from the curve row, scaled from <see cref="bodyPartBaseline"/> on every call. SetBossBodyParts keeps
        /// each part's share of the largest part and rounds it, so rescaling the CURRENT values rounded again on top of the last stamp's
        /// rounding: a mule re-leveled step by step drifted from a fresh one at the same level, by up to the quantisation of its smallest
        /// early level (a part that landed on 8 at level 1 kept that share for good). Scaling the stored baseline makes a stamp a pure
        /// function of the level, so a re-leveled mule equals a fresh one exactly. The scaling runs on a scratch copy and the finished table
        /// (variance set on every part that deals damage) is published in one assignment, so a reader never sees a half-scaled table.
        /// Rules: the baseline is never mutated, handed out or shared (every stamp clones it), and a published table is never written
        /// again (a reader may hold it), so nothing here can reach the cached weenie (FightingMuleWeenie.Shape deep-cloned the donor's
        /// parts). A body-part change that must survive a level-up has to be made on the baseline or re-applied after this method: the next
        /// stamp rebuilds the whole table from the baseline and would silently undo an in-place write. A row with no damage and no armor
        /// leaves the table at the donor's own values, the same as a fresh mule's first stamp.
        /// </summary>
        private void StampBodyParts(MuleCurveRow row, int damageVal)
        {
            if (Biota.PropertiesBodyPart == null || Biota.PropertiesBodyPart.Count == 0)
                return;

            bodyPartBaseline ??= CloneParts(Biota.PropertiesBodyPart);

            var scratch = new ACE.Entity.Models.Biota { PropertiesBodyPart = CloneParts(bodyPartBaseline) };

            ACE.Server.ThreadDungeons.DungeonCombatNormalizer.SetBossBodyParts(scratch, (uint)Math.Max(0, damageVal), (uint)Math.Max(0, row.ArmorLevel), 1.0, 1.0);

            foreach (var part in scratch.PropertiesBodyPart.Values)
            {
                if (part != null && part.DVal > 0)
                    part.DVar = row.DamageVariance;
            }

            // the table is complete before it is visible: a reader on another thread sees the old table or the whole new one
            // (Biota.PropertiesBodyPart is a property, so the release barrier is explicit rather than a Volatile.Write on a ref)
            var published = scratch.PropertiesBodyPart;
            Thread.MemoryBarrier();
            Biota.PropertiesBodyPart = published;
        }

        private static Dictionary<CombatBodyPart, PropertiesBodyPart> CloneParts(IDictionary<CombatBodyPart, PropertiesBodyPart> parts)
        {
            var clone = new Dictionary<CombatBodyPart, PropertiesBodyPart>(parts.Count);

            foreach (var kvp in parts)
                clone[kvp.Key] = kvp.Value?.Clone();

            return clone;
        }

        /// <summary>
        /// A missile mule's damage lands on the curve's DamageVal. A launched shot is the equipped ammunition's Damage times the
        /// wielded launcher's DamageMod (Monster_Missile.GetMissileDamage, then BaseDamageMod), and the curve measures exactly that
        /// product, so the ammunition's Damage becomes DamageVal over the launcher's mod (a thrown weapon is its own ammunition and
        /// no launcher scales it). The ammunition is THIS mule's own object, created from the weenie's Wield row, so writing its
        /// properties never reaches the cached ammunition weenie. Nothing wielded yet (a test, or a missing weenie) is a no-op.
        /// </summary>
        private void StampMissileDamage(MuleCurveRow row)
        {
            var ammo = GetMissileAmmo();

            if (ammo == null || row.DamageVal <= 0)
                return;

            var launcher = GetEquippedMissileLauncher();
            var mod = ThreadDungeons.ArchetypeUplift.LauncherDamageMod(launcher?.GetProperty(PropertyFloat.DamageMod));

            ammo.SetProperty(PropertyInt.Damage, Math.Max(1, (int)Math.Round(row.DamageVal / mod)));
            ammo.SetProperty(PropertyFloat.DamageVariance, row.DamageVariance);
        }

        /// <summary>
        /// A caster mule throws the level band's spells: every tierable spell in its OWN spellbook is moved to the row's SpellTier
        /// (up or down, DungeonSpellTier.SetTier, so a re-stamp after a level change lands on the new band's tier whichever way it
        /// moved). The brain's cached spell list is dropped so the next tick sees the new ids. The spellbook is this mule's own
        /// biota copy, never the cached weenie's. Two tiers of one family in a HYBRID's book collapse to one id with the UNION of their
        /// chances (the donor rolled both), not the larger the dungeons keep; a pure Caster's numbers are only weights, so it keeps the maximum.
        /// </summary>
        private void StampSpellTier(MuleCurveRow row)
        {
            if (row.SpellTier <= 0 || Biota.PropertiesSpellBook == null)
                return;

            BiotaDatabaseLock.EnterWriteLock();
            try
            {
                if (Archetype?.IsHybrid() == true)
                    ThreadDungeons.DungeonSpellTier.SetTier(Biota.PropertiesSpellBook, row.SpellTier, MuleSpellBook.Union);
                else
                    ThreadDungeons.DungeonSpellTier.SetTier(Biota.PropertiesSpellBook, row.SpellTier);

                // the Vulnerability of the primary element at this tier first, then the damage spells by DPS (a retier keeps order, but the
                // primary element can change with the tier, and a new tier's spells rank differently)
                MuleCasterBook.Arrange(Biota.PropertiesSpellBook, row.SpellTier, Archetype?.IsHybrid() == true);
            }
            finally
            {
                BiotaDatabaseLock.ExitWriteLock();
            }

            ResetCasterSpells();
        }

        /// <summary>How many casts of its costliest spell a casting mule's unenchanted maximum mana holds (owner ruling 2026-12-24: mana is a non issue).</summary>
        internal const int ManaPoolCasts = 1000;

        /// <summary>
        /// Test seam: the most one cast of a spell costs a mule. Live: <see cref="LiveManaCostOfSpell"/>, from the portal dat; 0 for a spell
        /// that does not load.
        /// </summary>
        internal static Func<int, uint> ManaCostOfSpell = LiveManaCostOfSpell;

        /// <summary>
        /// The spell's base mana plus, for a fellowship spell, its per-member part for the one caster: what Creature.CalculateManaUsage
        /// charges a mule, which trains no Mana Conversion and wields no casting implement. 0 with no dat or no such spell.
        /// </summary>
        private static uint LiveManaCostOfSpell(int spellId)
        {
            if (DatManager.PortalDat?.SpellTable?.Spells?.ContainsKey((uint)spellId) != true)
                return 0;

            var spell = new Spell(spellId, loadDB: false);

            return spell.BaseMana + (spell.IsFellowshipSpell ? spell.ManaMod : 0);
        }

        /// <summary>
        /// The mana vital's StartingValue as the FIRST pool stamp found it (the mule weenie's own). Every later stamp sizes the pool from
        /// this, never from the current value, so a mule whose level drops gives back what the higher level added.
        /// </summary>
        private uint? manaStartingBaseline;

        /// <summary>
        /// Raises a casting mule's maximum mana to <see cref="ManaPoolCasts"/> casts of the costliest spell in its own spellbook. Sized
        /// from the unenchanted formula, so a mana enchantment rides on top and is never counted into the base. Never lowers the pool the
        /// weenie authored.
        /// </summary>
        private void StampManaPool()
        {
            manaStartingBaseline ??= Mana.StartingValue;

            int[] spells = null;

            BiotaDatabaseLock.EnterReadLock();
            try
            {
                if (Biota.PropertiesSpellBook != null)
                    spells = new List<int>(Biota.PropertiesSpellBook.Keys).ToArray();
            }
            finally
            {
                BiotaDatabaseLock.ExitReadLock();
            }

            var formula = AttributeFormula.GetFormula(this, PropertyAttribute2nd.MaxMana, false);

            Mana.StartingValue = StampedManaStartingValue(manaStartingBaseline.Value, Mana.Ranks, formula, spells, ManaCostOfSpell);
        }

        /// <summary>
        /// The mana vital's StartingValue (pure): <paramref name="baseStarting"/>, raised only as far as the unenchanted maximum
        /// (starting value + <paramref name="ranks"/> + <paramref name="formula"/>) needs to hold <see cref="ManaPoolCasts"/> casts of the
        /// costliest spell in <paramref name="spellBook"/>. The wanted maximum is held at int.MaxValue, because the vital writes cast it to
        /// int. A null or empty book, or one whose spells cost nothing, keeps <paramref name="baseStarting"/>.
        /// </summary>
        internal static uint StampedManaStartingValue(uint baseStarting, uint ranks, uint formula, IReadOnlyCollection<int> spellBook, Func<int, uint> costOf)
        {
            if (spellBook == null || costOf == null)
                return baseStarting;

            uint costliest = 0;

            foreach (var spellId in spellBook)
                costliest = Math.Max(costliest, costOf(spellId));

            var wantedMax = Math.Min((long)costliest * ManaPoolCasts, int.MaxValue);
            var needed = wantedMax - ranks - formula;

            return needed > baseStarting ? (uint)needed : baseStarting;
        }

        /// <summary>The max health this mule's enchantments add (negative for a debuff) right now: its enchanted maximum less its unenchanted one.</summary>
        private long EnchantmentHealthBonus() => HealthBonusOf(Health.MaxValue, Health.GetMaxValue(false));

        /// <summary>
        /// The enchanted maximum less the unenchanted one, in long: the curve's MaxHealth reaches int.MaxValue at high levels, and a
        /// positive health enchantment on top of that exceeds int.MaxValue, which an (int) cast would wrap to a huge negative bonus
        /// (the restamp would then be skipped).
        /// </summary>
        internal static long HealthBonusOf(uint enchantedMax, uint unenchantedMax) => (long)enchantedMax - unenchantedMax;

        /// <summary>The base maximum to stamp so the enchanted maximum lands on the row's value plus the bonus: 0 (skip) when that is not positive, else at most int.MaxValue.</summary>
        internal static int StampedMaxHealth(int rowMaxHealth, long enchantmentBonus)
        {
            var total = (long)rowMaxHealth + enchantmentBonus;

            return total <= 0 ? 0 : (int)Math.Min(total, int.MaxValue);
        }

        /// <summary>
        /// The current health after a restamp: the same fraction of the new maximum, never 0 for a living mule (a fraction above 0 keeps
        /// at least 1), and full when the old maximum is unknown.
        /// </summary>
        internal static uint KeptHealth(uint current, uint oldMax, uint newMax)
        {
            if (newMax == 0)
                return 0;

            if (oldMax == 0)
                return newMax;

            var fraction = Math.Clamp(current / (double)oldMax, 0.0, 1.0);

            if (fraction <= 0)
                return 0;

            return (uint)Math.Clamp(Math.Round(fraction * newMax, MidpointRounding.AwayFromZero), 1.0, newMax);
        }

        // ---- thinking ------------------------------------------------------------------------------------------------------

        /// <summary>
        /// A form that cannot fight never picks a target: with none, Monster_Tick sends it back to its owner (CombatPet_Follow). A fighter
        /// drops a duel target that is gone, then lets a hostile mule in duel range take the target from a monster once the current swing
        /// ends (<see cref="MuleTargetPriority.MayPreempt"/>), then runs the ordinary combat-pet pick, which holds a duel target through
        /// <see cref="HoldsVisibleTarget"/> and never lets the owner's assist pull the mule off one (<see cref="AssistsLeaderTarget"/>).
        /// </summary>
        public override void HandleFindTarget()
        {
            if (!CanFight)
                return;

            DropStaleDuelTarget();

            TryPreemptForDuel();

            base.HandleFindTarget();
        }

        /// <summary>Test seam: whether a swing or cast is playing on a mule right now. Production: the mule's own animation state.</summary>
        internal static Func<FightingMule, bool> SwingPlaying = mule => mule.IsAnimating;

        /// <summary>
        /// A hostile mule in duel range takes the target from a monster (or from nothing) once the current swing has ended
        /// (<see cref="MuleTargetPriority.MayPreempt"/>); never while the mule is already fighting a mule. True when it switched.
        /// </summary>
        internal bool TryPreemptForDuel()
        {
            if (AttackTarget is FightingMule)
                return false;

            var hostile = NearestDuelOpponent();

            if (!MuleTargetPriority.MayPreempt(hostile != null, false, SwingPlaying(this)))
                return false;

            SwitchAttackTarget(hostile);
            return true;
        }

        // ---- duels (design rules 18-20) ----------------------------------------------------------------------------------------

        /// <summary>
        /// True when <paramref name="caster"/> is a mule casting a HARMFUL spell directly at a Player (the owner, a PK player, another mule's
        /// owner). The one rule behind the direct-cast backstop in WorldObject.HandleCastSpell.
        /// </summary>
        internal static bool RefusesHarmfulCast(WorldObject caster, WorldObject target, bool harmful) =>
            harmful && (caster is FightingMule && target is Player || RefusesPlayerHarm(caster, target));

        // ---- what a player may cast at a mule (owner ruling 2026-12-17) ------------------------------------------------------

        /// <summary>
        /// The WHITELIST of spells a player may cast at a combat mule, as a buff or a heal and nothing else: a beneficial Enchantment (a
        /// buff), a beneficial Boost (a heal or vital restore), and a beneficial Transfer that only GIVES to the mule (the caster is the
        /// source, the target the destination, never the other way: an Infuse, a Gift). Everything else is refused, beneficial flag or not:
        /// a PortalSending (it teleports a non-player target away from its owner), any Dispel of any alignment (it strips the buffs the
        /// persistence keeps), a Portal recall or summon, a Fellow spell, a projectile, a Harm or a drain. A beneficial ITEM-enchantment
        /// school Enchantment (an aura, an impenetrability, a bane) is accepted since the owner ruling of 2026-12-18; it lands on the
        /// mule itself when the mule lacks the gear it would redirect to (WorldObject.ItemEnchantmentLandingItem), and the mule's combat
        /// reads it from its own enchantment manager (<see cref="ApplyOwnAuras"/> and <see cref="OwnArmorVsType"/>). The spell's own target type must fit a creature
        /// (Player.VerifyNonComponentTargetType, the check every other creature target meets). One rule for Player.IsInvalidTarget
        /// (pre-cast) and WorldObject.HandleCastSpell (cast-time backstop).
        /// </summary>
        internal static bool AcceptsPlayerSpell(Spell spell, WorldObject target)
        {
            if (spell == null || !spell.IsBeneficial)
                return false;

            switch (spell.MetaSpellType)
            {
                case SpellType.Enchantment:
                case SpellType.Boost:
                    break;

                case SpellType.Transfer:
                    var flags = spell.TransferFlags;

                    if (!flags.HasFlag(TransferFlags.CasterSource) || !flags.HasFlag(TransferFlags.TargetDestination)
                        || flags.HasFlag(TransferFlags.TargetSource) || flags.HasFlag(TransferFlags.CasterDestination))
                        return false;
                    break;

                default:
                    return false;
            }

            return Player.VerifyNonComponentTargetType(spell, target);
        }

        // ---- what the mule's combat reads of an item buff on itself (owner ruling 2026-12-18) -------------------------------------

        /// <summary>
        /// An unarmed mule's melee base damage with the damage auras on ITSELF folded in, the terms BaseDamageMod's wielder constructor
        /// adds for an enchantable weapon (Blood Drinker into DamageBonus, the variance term, the bow damage term into DamageMod). A mule
        /// with a weapon never comes here: its weapon path already reads the wielder's auras.
        /// </summary>
        internal static void ApplyOwnAuras(ACE.Server.Entity.BaseDamageMod mod, Creature mule)
        {
            var enchantments = mule.EnchantmentManager;

            mod.DamageBonus += enchantments.GetDamageBonus();
            mod.VarianceMod *= enchantments.GetVarianceMod();
            mod.DamageMod += enchantments.GetDamageMod();
        }

        /// <summary>
        /// The mule's base armor against a damage type with an impenetrability and a bane on ITSELF folded in: (AL + impen) x (RL + bane),
        /// the product a worn piece of armor gives (Creature_BodyPart.GetArmorMod over a layer), because a mule wears none for them to land
        /// on. <paramref name="ignoreMagicArmor"/> is the hollow intensity the worn-piece path scales these two terms by. The bane
        /// is clamped to a layer's [-2, 2] resistance range. With no buff on the mule this is BaseArmor x its own armor-vs-type, unchanged.
        /// </summary>
        internal static float OwnArmorVsType(Creature mule, int baseArmor, DamageType damageType, double ignoreMagicArmor)
        {
            var enchantments = mule.EnchantmentManager;

            var impen = ignoreMagicArmor >= 1.0 ? 0 : HollowMath.ScaleInt(enchantments.GetArmorMod(), ignoreMagicArmor, false, null);
            var bane = ignoreMagicArmor >= 1.0 ? 0.0f : HollowMath.ScaleFloat(enchantments.GetArmorModVsType(damageType), ignoreMagicArmor, false, null);

            var vsType = (float)mule.GetArmorVsType(damageType);

            if (bane != 0.0f)
                vsType = Math.Clamp(vsType + bane, -2.0f, 2.0f);

            return (baseArmor + impen) * vsType;
        }

        /// <summary>
        /// True when a player-sourced cast (the player, or a gem or proc of theirs: <see cref="IsPlayerSourced"/>) is aimed at a mule with a
        /// spell outside <see cref="AcceptsPlayerSpell"/>. The cast-time backstop in WorldObject.HandleCastSpell; false for every other
        /// target and for a monster or mule caster, so those are decided as before.
        /// </summary>
        internal static bool RefusesPlayerSpell(WorldObject caster, WorldObject target, Spell spell) =>
            target is FightingMule && IsPlayerSourced(caster) && !AcceptsPlayerSpell(spell, target);

        // ---- no player ever damages a mule (owner ruling 2026-12-17) ---------------------------------------------------------

        /// <summary>
        /// True when the damage or harmful effect comes from a PLAYER: the player itself (melee, a cast, a class-ability strike, a thorns or
        /// reflect return, a damage rider, a DoT caster) or a projectile a player launched (an arrow, a bolt, a ring or wall piece). A plain
        /// pet of a player is NOT a player source here: it is already refused as a combat pet (Creature.CanDamage never lets a plain pet
        /// hurt a mule).
        /// </summary>
        internal static bool IsPlayerSourced(WorldObject source) => source is Player || source?.ProjectileSource is Player;

        /// <summary>
        /// THE rule behind every player-to-mule refusal: a <see cref="FightingMule"/> is never harmed by a player, its own owner included,
        /// PK or not. Asked at the damage intake (CombatPet.TakeDamage), the spell projectile's vital write and collision
        /// (SpellProjectile), the DoT tick's per-caster contributions (EnchantmentManager.ApplyDamageTick), the direct-cast gate
        /// (<see cref="RefusesHarmfulCast"/>) and the cleave and multi-shot target collections. False for every other victim, so a monster, a
        /// player or another pet is decided as before.
        /// </summary>
        internal static bool RefusesPlayerHarm(WorldObject source, WorldObject victim) => victim is FightingMule && IsPlayerSourced(source);

        /// <summary>The nearest hostile mule within mule_duel_range, or null. Never for a form that cannot fight.</summary>
        internal FightingMule NearestDuelOpponent() =>
            CanFight ? FightingMuleRegistry.NearestHostile(this, FightingMuleRegistry.DuelRange(), other => IsIgnoredAsUnreachable(other), other => !CanSee(other, Timers.RunningTime), HuntersEchoMath.MaxSightTestsPerPick) : null;

        // ---- line of sight (owner ruling 2026-12-18) ---------------------------------------------------------------------------

        /// <summary>Seconds a held target may stay out of sight before it is dropped, so a target stepping behind a pillar does not flip-flop the mule.</summary>
        internal const double SightGraceSeconds = 1.5;

        /// <summary>Seconds a sight answer is reused. IsDirectVisible runs a physics transition, so it is asked a couple of times a second per target, not per pick.</summary>
        internal const double SightCacheSeconds = 0.5;

        /// <summary>
        /// Test seam: is <paramref name="target"/> in clear line of sight of the mule? Production is IsDirectVisible, the missile-path sight
        /// test monsters, spell projectiles, multishot and the Hunter's Echo already use. A mule with no physics object (a unit-test fixture
        /// that was never placed; a placed mule always has one) cannot be asked, and is treated as seeing.
        /// </summary>
        internal static Func<FightingMule, Creature, bool> SightTest = DefaultSightTest;

        /// <summary>
        /// Gap (cylinder to cylinder, metres) under which a target counts as in sight without a ray. IsDirectVisible starts its ray at the
        /// mule's radius plus the sight object's, so a melee mule pressed against its target can read "not visible" and would drop it after
        /// the grace; a target that close is as good as in contact. Radius sum plus 1 m, as the cylinder gap is already net of both radii.
        /// </summary>
        internal const double SightContactMeters = 1.0;

        internal static bool SeenByContact(double cylinderGap) => cylinderGap < SightContactMeters;

        private static bool DefaultSightTest(FightingMule mule, Creature target)
        {
            if (mule.PhysicsObj == null)
                return true;

            return SeenByContactOrRay(mule.Archetype, () => target.PhysicsObj != null ? mule.GetCylinderDistance(target) : double.MaxValue, () => mule.IsDirectVisible(target));
        }

        /// <summary>
        /// The sight rule behind the default test: a MELEE mule's (Melee or MeleeCaster: its melee half needs the contact rule, its spells ride the ray) target within contact range is seen without a ray; every other mule (Missile,
        /// Caster, MissileCaster) always uses the ray. The cylinder gap is centre-to-centre minus the radii and knows nothing of walls, so a shooter or caster
        /// pressed against a thin wall would otherwise pick and fire through it; a melee mule in reach of its target is swinging at it anyway.
        /// </summary>
        internal static bool SeenByContactOrRay(MuleArchetype? archetype, Func<double> cylinderGap, Func<bool> ray) =>
            archetype?.FightsMelee() == true && SeenByContact(cylinderGap()) || ray();

        private readonly Dictionary<uint, (double At, bool Seen)> sightCache = new Dictionary<uint, (double At, bool Seen)>();
        private readonly Dictionary<uint, (double Since, double Last)> sightLostSince = new Dictionary<uint, (double Since, double Last)>();

        /// <summary>Entries above which the sight maps are pruned (stale ones only), and the hard ceiling above which they are cleared.</summary>
        private const int SightMapSoftCap = 64;
        private const int SightMapHardCap = 1024;

        /// <summary>
        /// Whether <paramref name="target"/> is in sight right now (an answer up to <see cref="SightCacheSeconds"/> old). Runs on the mule's own
        /// tick thread, and only for a target that thread may read: monsters in the mule's visible set, and a mule opponent only after
        /// FightingMuleRegistry.AreHostile has passed SharesTickGroup (every caller asks that first).
        /// </summary>
        internal bool CanSee(Creature target, double now)
        {
            if (target == null)
                return false;

            var id = target.Guid.Full;

            if (sightCache.TryGetValue(id, out var cached) && now - cached.At < SightCacheSeconds)
                return cached.Seen;

            if (sightCache.Count > SightMapSoftCap)
                PruneSightCache(now);

            var seen = SightTest(this, target);
            sightCache[id] = (now, seen);
            return seen;
        }

        /// <summary>
        /// Whether the CURRENT target is still held: in sight, or out of it for less than <see cref="SightGraceSeconds"/> (counted from the first
        /// answer that lost it). Regaining sight clears the count.
        /// </summary>
        internal bool HoldsSight(Creature current, double now)
        {
            if (current == null)
                return false;

            var id = current.Guid.Full;

            if (CanSee(current, now))
            {
                sightLostSince.Remove(id);
                return true;
            }

            if (!sightLostSince.TryGetValue(id, out var lost))
            {
                if (sightLostSince.Count > SightMapSoftCap)
                    PruneSightLost(now);

                lost = (now, now);
            }

            // Last is when this target was last asked about while out of sight: a held target is asked every tick, so only abandoned ids age out
            sightLostSince[id] = (lost.Since, now);

            return now - lost.Since < SightGraceSeconds;
        }

        /// <summary>Drops cached answers older than the cache window (they would be re-asked anyway); clears only past the hard ceiling.</summary>
        private void PruneSightCache(double now)
        {
            List<uint> stale = null;

            foreach (var entry in sightCache)
                if (now - entry.Value.At >= SightCacheSeconds)
                    (stale ??= new List<uint>()).Add(entry.Key);

            if (stale != null)
                foreach (var id in stale)
                    sightCache.Remove(id);

            if (sightCache.Count > SightMapHardCap)
                sightCache.Clear();
        }

        /// <summary>Drops lost-sight marks of ids not asked about for several graces (a target long gone), never a held target's live grace.</summary>
        private void PruneSightLost(double now)
        {
            List<uint> stale = null;

            foreach (var entry in sightLostSince)
                if (now - entry.Value.Last > SightGraceSeconds * 4.0)
                    (stale ??= new List<uint>()).Add(entry.Key);

            if (stale != null)
                foreach (var id in stale)
                    sightLostSince.Remove(id);

            if (sightLostSince.Count > SightMapHardCap)
                sightLostSince.Clear();
        }

        /// <summary>Failure memory for the pick-time sight tests (guid to expiry), the same gate the Hunter's Echo uses, so a blocked monster is not re-tested every pick.</summary>
        private readonly HuntersEchoPickGate sightPickGate = new HuntersEchoPickGate();

        /// <summary>
        /// One sight test for a PICK (never the bulk target filter): the target the mule already holds gets the grace, every other candidate
        /// a plain (cached) sight answer. A failure is remembered for HuntersEchoMath.SightFailureTtlSeconds so the next pick tests other
        /// candidates first. Owner ruling 2026-12-18: a mule never picks, shoots or casts at a target it cannot see.
        /// </summary>
        private bool SeesForPick(Creature creature, double now)
        {
            var seen = ReferenceEquals(creature, AttackTarget) ? HoldsSight(creature, now) : CanSee(creature, now);

            if (!seen)
                sightPickGate.RecordSightFailure(creature.Guid.Full, now);

            return seen;
        }

        /// <summary>
        /// The monster pick: the nearest of <paramref name="candidates"/> within <paramref name="maxDistance"/> that the mule can see. The
        /// range and every cheap rule have already run; sight (a physics transition) is asked nearest first, stops at the first clear one, and
        /// never runs on more than HuntersEchoMath.MaxSightTestsPerPick candidates a pick (HuntersEchoMath.SelectTarget, the Echo's own
        /// pick), so a crowd of visible monsters costs a handful of rays, not one per monster.
        /// </summary>
        internal Creature PickInSight(List<Creature> candidates, Func<Creature, float> distance, float maxDistance, double now) =>
            HuntersEchoMath.SelectTarget<Creature>(null, candidates, creature => true, distance, maxDistance,
                creature => SeesForPick(creature, now),
                HuntersEchoMath.MaxSightTestsPerPick,
                creature => sightPickGate.SightRecentlyFailed(creature.Guid.Full, now));

        /// <summary>
        /// <see cref="PickInSight"/> behind the Echo's empty-pick backoff (HuntersEchoPickGate.ShouldPick / OnPicked, 0.6 s): a pick that finds
        /// nothing in sight makes the next ones return at once until the backoff passes, so a mule whose in-range monsters are all behind walls
        /// does not re-test its recent failures (pass 2 of the pick) on every tick.
        /// </summary>
        internal Creature PickWithBackoff(List<Creature> candidates, Func<Creature, float> distance, float maxDistance, double now)
        {
            if (!sightPickGate.ShouldPick(false, now))
                return null;

            var picked = PickInSight(candidates, distance, maxDistance, now);

            sightPickGate.OnPicked(picked != null, now);
            return picked;
        }

        protected override Creature PickNearestMonster(List<Creature> candidates) =>
            PickWithBackoff(candidates, creature => (float)PhysicsObj.get_distance_sq_to_object(creature.PhysicsObj, true), VisualAwarenessRangeSq, Timers.RunningTime);

        /// <summary>The owner-assist candidate is one creature, so one (cached) sight answer is the whole cost.</summary>
        protected override bool AssistTargetInSight(Creature candidate) => SeesForPick(candidate, Timers.RunningTime);

        /// <summary>
        /// The caster brain's enemies, in order (the current target, then nearest first): drops the ones the mule cannot see, so a caster never
        /// casts at an unseen enemy, projectile or not. A mule duel opponent is kept as it is (NearestDuelOpponent and DuelTargetValid already
        /// proved its sight). Capped like the monster pick: at most HuntersEchoMath.MaxSightTestsPerPick candidates are tested, and the rest
        /// are left out of this decision (a later one, after the failure memory, reaches them), so a crowd costs a handful of rays.
        /// </summary>
        protected override void LimitCasterEnemiesBySight(List<Creature> enemies, List<float> distances)
        {
            KeepSightedEnemies(enemies, distances, Timers.RunningTime);
        }

        internal void KeepSightedEnemies(List<Creature> enemies, List<float> distances, double now)
        {
            var keep = new bool[enemies.Count];
            var testsLeft = HuntersEchoMath.MaxSightTestsPerPick;
            var wanted = MaxCasterEnemies;
            var kept = 0;
            List<int> recentlyFailed = null;

            for (var i = 0; i < enemies.Count && kept < wanted; i++)
            {
                if (enemies[i] is FightingMule)
                {
                    keep[i] = true;
                    kept++;
                    continue;
                }

                // out of tests: skip this monster but go on, so a duel opponent mule farther down the list is still kept
                if (testsLeft == 0)
                    continue;

                if (sightPickGate.SightRecentlyFailed(enemies[i].Guid.Full, now))
                {
                    (recentlyFailed ??= new List<int>()).Add(i);
                    continue;
                }

                testsLeft--;

                if (SeesForPick(enemies[i], now))
                {
                    keep[i] = true;
                    kept++;
                }
            }

            // whatever budget is left re-tests the recent failures, so a target that only flickered behind cover is not shut out for the memory window
            if (recentlyFailed != null)
            {
                foreach (var i in recentlyFailed)
                {
                    if (testsLeft == 0 || kept >= wanted)
                        break;

                    testsLeft--;

                    if (SeesForPick(enemies[i], now))
                    {
                        keep[i] = true;
                        kept++;
                    }
                }
            }

            var write = 0;

            for (var read = 0; read < enemies.Count; read++)
            {
                if (!keep[read])
                    continue;

                enemies[write] = enemies[read];
                distances[write] = distances[read];
                write++;
            }

            enemies.RemoveRange(write, enemies.Count - write);
            distances.RemoveRange(write, distances.Count - write);
        }

        /// <summary>
        /// Whether <paramref name="other"/> is still a mule this one may be fighting: alive, in the world, hostile (the registry rule, which
        /// also keeps both on one tick thread) and inside <c>MaxChaseRange</c>, the distance Movement() abandons a chase at. Mules are never
        /// in a mule's visible targets, so this is the whole validity test for a mule target.
        /// </summary>
        internal bool DuelTargetValid(FightingMule other) =>
            other != null && CanFight && FightingMuleRegistry.AreHostile(this, other)
            && FightingMuleRegistry.DistanceBetween(this, other) < MaxChaseRange && !IsIgnoredAsUnreachable(other)
            && HoldsSight(other, Timers.RunningTime);

        /// <summary>Drops the current target when it is a mule that is no longer a valid duel target. True when it was dropped.</summary>
        internal bool DropStaleDuelTarget()
        {
            if (!(AttackTarget is FightingMule current) || DuelTargetValid(current))
                return false;

            DropAttackTarget();
            return true;
        }

        /// <summary>
        /// Drift Tier level gate, the mule side (final review I2): a mule never takes a gated creature as a target when the creature's gate
        /// refuses the mule (its owner is below the gate), because the creature would never hit back and the mule could not be hurt.
        /// </summary>
        protected override bool RefusesPetTarget(Creature creature) => TargetLevelGate.RefusesMuleHit(this, creature);

        protected override bool HoldsVisibleTarget(Creature current) =>
            current is FightingMule other ? DuelTargetValid(other) : base.HoldsVisibleTarget(current) && HoldsSight(current, Timers.RunningTime);

        /// <summary>The owner's /summonattackontarget never pulls a mule off a duel it is in.</summary>
        protected override bool AssistsLeaderTarget(Player leader) =>
            !(AttackTarget is FightingMule current && DuelTargetValid(current)) && base.AssistsLeaderTarget(leader);

        internal override bool IsDuelOpponent(Creature creature) =>
            creature is FightingMule other && CanFight && FightingMuleRegistry.AreHostile(this, other);

        /// <summary>The caster brain weighs the nearest hostile mule, and the mule it is already fighting while that is still valid, with the monsters.</summary>
        protected override List<Creature> WithDuelOpponents(List<Creature> visible) => DuelOpponentsForCaster(visible);

        internal List<Creature> DuelOpponentsForCaster(List<Creature> visible)
        {
            var nearest = NearestDuelOpponent();
            var current = AttackTarget as FightingMule;

            if (current != null && !DuelTargetValid(current))
                current = null;

            if (nearest == null && current == null)
                return visible;

            var all = new List<Creature>(visible);

            if (current != null)
                all.Add(current);

            if (nearest != null && !ReferenceEquals(nearest, current))
                all.Add(nearest);

            return all;
        }

        /// <summary>
        /// The nearest hostile mule in duel range, else the ordinary combat-pet pick: a mule outranks any monster
        /// (<see cref="MuleTargetPriority.Decide"/>). Taking the mule is a target switch, so a half-made approach to the old target is cleared.
        /// </summary>
        public override bool FindNextTarget()
        {
            var hostile = NearestDuelOpponent();

            var chosen = MuleTargetPriority.Decide(AttackTarget as Creature, hostile, () => base.FindNextTarget() ? AttackTarget as Creature : null);

            if (chosen == null)
                return false;

            if (ReferenceEquals(chosen, hostile) && !ReferenceEquals(AttackTarget, hostile))
                SwitchAttackTarget(hostile);

            return true;
        }

        // ---- run speed: the owner's (owner ruling 2026-12-18) -----------------------------------------------------------------

        /// <summary>
        /// The owner's run rate (Creature.GetRunRate: Run skill and burden, so buffs, exhaustion and load are in it) as last read ON THE
        /// OWNER'S OWN THREAD, or 0 before the first read. The mule may tick on another landblock group (FightingMuleRegistry), and
        /// GetRunRate walks the owner's enchantment manager, whose caches are plain fields (the Monster_Magic.cs remark), so the mule never
        /// calls it: it asks the owner's thread to publish this number (<see cref="SyncOwnerRunRate"/>) and reads only the float. A float
        /// write is atomic, and volatile makes it visible across the two threads.
        /// </summary>
        private volatile float ownerRunRate;

        /// <summary>The owner's run rate as last published, 0 when none yet. Test and diagnostics read.</summary>
        internal float OwnerRunRate => ownerRunRate;

        /// <summary>
        /// Publishes <paramref name="owner"/>'s current run rate. MUST run on the owner's thread: it is only called from the action
        /// <see cref="RequestOwnerRunRate"/> queues onto it, on the mule's first lifetime tick and then once a second.
        /// </summary>
        internal void SyncOwnerRunRate(Player owner)
        {
            if (owner != null)
                ownerRunRate = OwnerRunRateReader(owner);
        }

        /// <summary>Test seam: how the owner's run rate is read (production: Creature.GetRunRate). A bare unit-test player has no attributes to read it from.</summary>
        internal static Func<Player, float> OwnerRunRateReader = owner => owner.GetRunRate();

        /// <summary>Asks the owner's thread to re-publish its run rate. Cheap and idempotent: one queued float write per call.</summary>
        internal void RequestOwnerRunRate(Player owner)
        {
            if (owner == null)
                return;

            var self = this;
            OnOwnerThread(owner, () =>
            {
                if (!self.IsDestroyed)
                    self.SyncOwnerRunRate(owner);
            });
        }

        /// <summary>
        /// The speed multiplier that makes a mover whose own cached ground speed is <paramref name="muleMoveSpeed"/> travel as fast as a
        /// player running at <paramref name="ownerRunRate"/>: the player's run is MotionInterp.RunAnimSpeed (4 m/s) times its run rate, the
        /// mule's is its cached MoveSpeed (motion table run speed x its own run rate x scale) times this factor. 1.0 (no change) when either
        /// input is not yet known. Clamped to [0.1, 10] so a bad read can neither freeze the mule nor launch it.
        /// </summary>
        internal static float MatchOwnerSpeedFactor(float ownerRunRate, float muleMoveSpeed)
        {
            if (ownerRunRate <= 0.0f || muleMoveSpeed <= 0.0f)
                return 1.0f;

            return Math.Clamp(ACE.Server.Physics.Animation.MotionInterp.RunAnimSpeed * ownerRunRate / muleMoveSpeed, 0.1f, 10.0f);
        }

        /// <summary>
        /// Every monster move writes this into BOTH halves (wire MoveToParameters.Speed and server MovementParameters.Speed), so the
        /// mule's chase and its follow both run at the owner's speed. Replaces the combat pet's wasp-swarm floor (CombatPet_SpeedFloor.cs)
        /// once the owner's rate is known, and keeps the class-ability move slow on top (a pinned mule is still slowed). Until then it is
        /// the combat pet's own value.
        /// </summary>
        public override float MovementSpeedFactor
        {
            get
            {
                var rate = ownerRunRate;

                if (rate <= 0.0f)
                    return base.MovementSpeedFactor;

                if (MoveSpeed == 0.0f)
                    GetMovementSpeed();

                return CurrentMovementSlowFactor * MatchOwnerSpeedFactor(rate, MoveSpeed);
            }
        }

        private double nextLifetimeCheck;

        /// <summary>
        /// The end-of-life check, run by Monster_Tick before anything else. Once a second (the pet slow-tick rate), so a landblock full of
        /// mules pays one owner read per second each. Returns TRUE when the mule has ended and the tick must stop.
        /// </summary>
        internal bool TickLifetime(double currentUnixTime)
        {
            if (IsDestroyed)
                return true;

            if (currentUnixTime < nextLifetimeCheck)
                return false;

            nextLifetimeCheck = currentUnixTime + LifetimeCheckSeconds;

            SlowTick(currentUnixTime);

            // the owner's speed may have changed since the last second (a buff, a load, exhaustion): ask its thread for a fresh read
            if (!IsDestroyed)
                RequestOwnerRunRate(P_PetOwner);

            return IsDestroyed;
        }

        /// <summary>
        /// Pet.SlowTick is only ever called for a passive pet, so a combat mule's owner-lost destroy, leash and area checks are driven
        /// from <see cref="TickLifetime"/> through this override. It ends the mule with <see cref="EndReason"/>; it does NOT chase the
        /// owner (that is the combat pet's own follow) and never sets the resummon block.
        /// </summary>
        public override void SlowTick(double currentUnixTime)
        {
            var reason = EndReason(P_PetOwner, Location, HousingTest);

            if (reason != null)
                EndNow(reason);
        }

        /// <summary>
        /// Why the mule must end now, or null while it may stay. In order: its owner is gone, dead or portaling; it is no longer its
        /// owner's mule (a newer one, a dismissal); it is on another instance or past <see cref="LeashDistance"/>; its owner stands in a
        /// peaceful area (the vault vendor's ground: <see cref="MuleSummonRoute.Vendor"/>) or a refused one.
        /// None of these is a death, so none sets the resummon block.
        /// </summary>
        internal string EndReason(Player owner, Position here, Func<Position, bool> isHousingSettlement)
        {
            var state = OwnerStateReader(this, owner, here);

            // the area is read only when nothing above ends the mule: it is the dearest check. It is read at the OWNER's position, as the
            // summon rule is: the mule trailing its owner across a landblock edge must not decide where the owner is standing.
            return EndReasonFor(state, state.Lost || state.Dead || state.Teleporting || !state.HoldsMule || !state.SameInstance || state.Distance > LeashDistance
                ? MuleSummonRoute.Combat
                : AreaRoute(owner.Location, isHousingSettlement));
        }

        /// <summary>The production <see cref="OwnerStateReader"/>: the live owner, read once.</summary>
        private static MuleOwnerState ReadOwnerState(FightingMule mule, Player owner, Position here)
        {
            var state = new MuleOwnerState
            {
                Lost = owner == null || owner.IsDestroyed || owner.PhysicsObj == null || owner.Location == null || here == null,
            };

            if (!state.Lost)
            {
                state.Dead = owner.IsDead;
                state.Teleporting = owner.Teleporting;
                state.HoldsMule = ReferenceEquals(owner.CombatMule, mule);
                state.SameInstance = owner.Location.Instance == here.Instance;
                state.Distance = state.SameInstance ? mule.GetCylinderDistance(owner) : 0.0f;
            }

            return state;
        }

        /// <summary>What <see cref="EndReasonFor"/> needs to know about the mule's owner, read once.</summary>
        internal struct MuleOwnerState
        {
            /// <summary>The owner is gone from the world (null, destroyed, no physics object or position), or the mule has none.</summary>
            public bool Lost;
            public bool Dead;
            public bool Teleporting;

            /// <summary>The owner still holds this very mule in <see cref="Player.CombatMule"/>.</summary>
            public bool HoldsMule;

            public bool SameInstance;

            /// <summary>Cylinder distance to the owner, metres.</summary>
            public float Distance;
        }

        /// <summary>
        /// The pure rule behind <see cref="EndReason"/>, so every reason is testable without a live owner. In order: the owner is gone, dead
        /// or portaling; it is no longer its owner's mule (a newer one, a dismissal); it is on another instance or past
        /// <see cref="LeashDistance"/>; the route for its area is the vault vendor (a peaceful area) or a refusal. None of these is a death,
        /// so none sets the resummon block.
        /// </summary>
        internal static string EndReasonFor(MuleOwnerState owner, MuleSummonRoute areaRoute)
        {
            if (owner.Lost)
                return "ownerlost";

            if (owner.Dead)
                return "ownerdeath";

            if (owner.Teleporting)
                return "ownerportal";

            if (!owner.HoldsMule)
                return "superseded";

            if (!owner.SameInstance || owner.Distance > LeashDistance)
                return "leash";

            switch (areaRoute)
            {
                case MuleSummonRoute.Vendor:
                    return "peaceful";

                case MuleSummonRoute.Refuse:
                    return "refusedarea";

                default:
                    return null;
            }
        }

        /// <summary>
        /// The route a summon at <paramref name="here"/> would take for this mule's own account, read from the same rule the summon
        /// uses (<see cref="MuleSummonRouting.Decide"/>), so a mule can never stand where it could not have been summoned.
        /// </summary>
        internal static MuleSummonRoute AreaRoute(Position here, Func<Position, bool> isHousingSettlement)
        {
            var verdict = MuleSummonHandler.CheckSummonArea(here, isHousingSettlement);

            if (verdict != MuleSummonHandler.SummonAreaVerdict.OutsideAllowlist)
                return MuleSummonRouting.Decide(verdict, MuleSummonHandler.GetAllowlistLandblocks().Count > 0, false, true, true);

            return MuleSummonRouting.Decide(verdict, true, MuleCombatArea.IsRefused(here), PropertyManager.GetBool("mule_combat_enabled").Item, true);
        }

        // ---- ending --------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Ends the mule with <paramref name="reason"/>: its progress is written out, its owner told (for a peaceful or refused area),
        /// its owner's link dropped on the owner's own thread, and it is destroyed. Idempotent: a queued end (Player.QueueEndCombatMule)
        /// can arrive after the mule already ended itself. Its landblock thread. Never sets the block (only a death does:
        /// <see cref="OnMuleDied"/>).
        /// </summary>
        internal void EndNow(string reason)
        {
            if (IsDestroyed)
                return;

            RemovalReason = reason;

            var owner = P_PetOwner;

            FlushProgressOffThread(OwnerAccountId);

            if (owner != null)
            {
                var self = this;
                var text = MuleCombatText.EndMessage(reason);

                OnOwnerThread(owner, () =>
                {
                    if (ReferenceEquals(owner.CombatMule, self))
                        owner.CombatMule = null;

                    if (text != null)
                        owner.SendMuleChat(text);
                });
            }

            Destroy();
        }

        /// <summary>
        /// This mule died. The owner's link is dropped and the resummon block armed, on the owner's own thread (the block is an owner
        /// property, written from this mule's landblock thread otherwise). Progress is written out so a death never loses a level.
        /// </summary>
        internal void OnMuleDied()
        {
            // off the duel list at once: a dead mule is nobody's target, and a blow still in flight must not find it hostile
            FightingMuleRegistry.Remove(this);

            var owner = P_PetOwner;

            FlushProgressOffThread(OwnerAccountId);

            if (owner == null)
                return;

            var self = this;

            OnOwnerThread(owner, () => owner.OnCombatMuleDied(self));
        }

        // ---- mastery (level 300) -------------------------------------------------------------------------------------------

        /// <summary>
        /// Mastery's extra arrow: a mule stamped at level 300 or more that fights with a launcher (Missile or MissileCaster) adds one arrow to
        /// every volley (Creature.FireWeaponMultiShot, reached from Monster_Missile.LaunchMissile for every combat pet). The arrow flies at
        /// a nearby valid target through the shared GetMultiShotTargets, which keeps the line-of-sight ray (IsDirectVisible, the same test a
        /// missile mule's own target pick uses) and the pet target rules; with none it overflows onto the primary at a third, as for a player.
        /// Its damage is the player Multishot ability's own rank-1 extra-arrow figure, read through the ability so a retune moves both. The
        /// arrow's damage resolves as this mule's (ResolveMultiShotArrowImpact), so a kill it lands pays the owner's mule XP like the primary's.
        /// </summary>
        internal override void AddExtraMultiShotMultipliers(List<float> multipliers) =>
            MuleMastery.AddExtraArrows(SummonLevel, Archetype?.FightsMissile() == true, multipliers, MasteryArrowMultiplier);

        private static readonly ACE.Server.ClassAbilities.Abilities.MultishotAbility MultishotForMastery = new ACE.Server.ClassAbilities.Abilities.MultishotAbility();

        /// <summary>The rank-1 extra-arrow multiplier of the player Multishot ability, with no affinity and no gear (a mule has neither).</summary>
        internal static float MasteryArrowMultiplier()
        {
            var one = new List<float>(1);

            // the ability holds no state (its definition is read-only and AddExtraShots reads the tunables live), so one instance serves every volley
            MultishotForMastery.AddExtraShots(null, 1, one);

            return one[0];
        }

        // ---- looks ---------------------------------------------------------------------------------------------------------

        /// <summary>
        /// What a combat summon needs, decided before anything is built: the weenie to create, its archetype, the form wcid its progress
        /// is stored under and the level to start at. Pure over its delegates, so every fallback is testable with no world database.
        /// </summary>
        internal sealed class SummonPlan
        {
            public Weenie Shaped { get; init; }
            public MuleArchetype? Archetype { get; init; }
            /// <summary>The wcid progress is stored under (<see cref="MuleFormKey.Of"/> <see cref="LookWcid"/>).</summary>
            public uint FormWcid { get; init; }

            /// <summary>The wcid of the look built: the donor's, or 1003150 for the default look. A plan that names none wears its form's.</summary>
            public uint LookWcid { get => lookWcid == 0 ? FormWcid : lookWcid; init => lookWcid = value; }

            private readonly uint lookWcid;

            public int Level { get; init; }

            /// <summary>The donor's worn armor and clothing as fresh Wield rows (<see cref="MuleCosmeticPieces.WornRows"/>, its rolled pieces fixed by
            /// account and form), worn for the look only; empty for the default look.</summary>
            public IReadOnlyList<PropertiesCreateList> WornRows { get; init; } = Array.Empty<PropertiesCreateList>();
        }

        /// <summary>
        /// The plan for <paramref name="accountId"/>'s combat mule, or null when the base weenie 1003160 is missing (logged).
        ///
        /// EVERY FAILURE OF THE LOOK FALLS BACK TO THE DEFAULT LOOK, never a refusal (as the vendor does): a disabled mule_form_enabled,
        /// a donor weenie deleted from the world database, a donor that cannot be measured. The fallback is the base weenie (the
        /// default look) stored under form 1003150, so the level read is the default form's, not the vanished donor's: progress for
        /// that donor stays stored and unused.
        ///
        /// <paramref name="classify"/> answers the form's archetype from its donor (null donor = the default look); null means the form
        /// cannot fight. <paramref name="loadoutOf"/> answers what that archetype brings from the donor (the launcher and ammo, or the
        /// spells); null reads MuleFormCombat.LoadoutFor, and a null donor (the default look) brings nothing. A form that cannot fight keeps its OWN body and look: only the donor's body, never
        /// a replacement, is ever worn. <paramref name="treasureOf"/> answers a WieldedTreasureType's rows for the worn pieces the donor rolls;
        /// null reads the world database.
        /// </summary>
        internal static SummonPlan Plan(uint accountId, MuleFormLook? form, bool formEnabled, Func<uint, Weenie> getWeenie, Func<uint, float> setupHeight,
            Func<Weenie, MuleArchetype?> classify, Func<uint, uint, int> levelOf, Func<Weenie, MuleArchetype?, MuleFormCombat.Loadout> loadoutOf = null,
            Func<uint, List<ACE.Database.Models.World.TreasureWielded>> treasureOf = null)
        {
            var baseWeenie = getWeenie(CombatMuleWcid);

            if (baseWeenie == null)
            {
                log.Error($"[MULE COMBAT] weenie {CombatMuleWcid} is missing from the world database; no combat mule for account {accountId}");
                return null;
            }

            var body = baseWeenie;
            Weenie donor = null;
            var lookWcid = DefaultFormWcid;

            if (formEnabled && form != null)
            {
                var candidate = getWeenie(form.Value.Wcid);

                if (candidate != null)
                {
                    var clone = MuleFormBody.CloneWithDonorBody(baseWeenie, candidate, MuleSummonHandler.MuleTargetHeight(baseWeenie, setupHeight), setupHeight);

                    if (clone != null)
                    {
                        body = clone;
                        donor = candidate;
                        lookWcid = form.Value.Wcid;
                    }
                }
            }

            var archetype = classify(donor);
            var loadout = (donor == null ? null : loadoutOf != null ? loadoutOf(donor, archetype) : MuleFormCombat.LoadoutFor(donor, archetype, accountId))
                ?? MuleFormCombat.Loadout.None;

            var formWcid = MuleFormKey.Of(lookWcid);
            var level = Math.Max(1, levelOf(accountId, formWcid));
            var shaped = FightingMuleWeenie.Shape(body, donor, archetype, loadout.Launcher, loadout.Ammo, loadout.Spells, loadout.MeleeWeapon);

            // mastery (level 300): the body is built a quarter bigger, for every form and stand-in. Shape returned its own copy of the float
            // dictionary, so this never writes into the cached base weenie.
            var scale = MuleMastery.ScaleFor(shaped.PropertiesFloat.TryGetValue(PropertyFloat.DefaultScale, out var authoredScale) ? authoredScale : (double?)null, level);

            if (scale.HasValue)
                shaped.PropertiesFloat[PropertyFloat.DefaultScale] = scale.Value;

            return new SummonPlan
            {
                Shaped = shaped,
                WornRows = MuleCosmeticPieces.WornRows(donor, id => getWeenie(id), accountId, lookWcid,
                    treasureOf ?? (type => DatabaseManager.World.GetCachedWieldedTreasure(type))),
                Archetype = archetype,
                FormWcid = formWcid,
                LookWcid = lookWcid,
                Level = level,
            };
        }
    }
}
