using ACE.Entity.Enum;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldObjects;

namespace ACE.Server.WorldEvents
{
    /// <summary>
    /// Makes a roster-drawn creature fight the PLAYER rather than the rest of its own wave.
    ///
    /// Shared by World Events and Threads because they share the roster: both draw their monsters from the
    /// species tables under Content/events/axes/species (see DungeonRosterSelector's remarks), those tables
    /// are mined from retail content, and retail carries three separate mechanisms for one monster to attack
    /// another. It lives in the World Events namespace because that is the lower layer - ACE.Server.ThreadDungeons
    /// already depends on ACE.Server.WorldEvents and not the reverse.
    ///
    /// The three mechanisms, measured against ace_world on 2026-09-07 over the 1,544 wcids in those tables:
    ///
    ///  - Tolerance NoAttack or Monster, on 10 members. See <see cref="BannedTolerance"/>.
    ///  - Faction1Bits, on 11 members. ObjectMaint.ApplyFilter hands a faction mob EVERY other monster that
    ///    is not of its own faction as an attack target, and hands every non-faction monster the faction mob
    ///    back (WeenieObject.SameFaction is a bit AND, so "no faction" is never the same faction as "some
    ///    faction"). The values in the tables are 8, 16, 32, 64, 128 and 1024 - all outside
    ///    FactionBits.ValidFactions (0x7) - but ACE tests the property for non-null/non-zero rather than for
    ///    membership, so every one of them makes a faction mob. This is the reported symptom (2026-09-07):
    ///    shadow.json holds three level-240 Void Lords, wcids 43899, 72837 and 72869, all role 1, and only
    ///    72837 carries Faction1Bits, so a run that drew 72837 alongside either of the others opened with two
    ///    identically named Elite Void Lords killing each other.
    ///  - FoeType, on 0 members today. Cleared anyway because WeenieObject.PotentialFoe is symmetric and
    ///    reads the LIVE weenie, so one future roster addition carrying it would reintroduce the same bug.
    ///
    /// Hatred1/2/3Bits are deliberately NOT touched. Creature_Properties.cs holds the only reference to them
    /// anywhere in ACE.Server, and it is the accessor pair itself with no caller, so nothing in the server
    /// ever reads them and they are inert rather than a fourth mechanism. (ACE.Database's SQLWriter names
    /// them too, but only to serialize a weenie back out to SQL - it has no bearing on combat.)
    /// </summary>
    public static class SpawnedCreatureHostility
    {
        /// <summary>
        /// The Tolerance bits a roster-drawn creature may never keep. Both make it refuse the only fight
        /// there is:
        ///  - NoAttack (1) never attacks anything, which is the Frozen Gearknight defect (wcid 87259, dropped
        ///    from the shared roster in #949) reappearing on a member that is still in the tables.
        ///  - Monster (128) attacks ONLY other monsters and never a player (Monster_Awareness.GetAttackTargets
        ///    skips every Player and CombatPet when it is set), so a creature carrying it walks past the
        ///    players and picks a fight with the rest of the wave instead.
        ///
        /// Nothing else in the enum is banned. Appraise, Provoke, Target and Retaliate all describe WHEN a
        /// retail monster starts fighting a player, not whether it will, and 47 of the 63 roster members
        /// carrying any Tolerance at all carry Retaliate - stripping those would turn every ambush-style
        /// creature in the tables into an aggro-on-sight one for no reason the bug report asks for.
        /// </summary>
        public const Tolerance BannedTolerance = Tolerance.NoAttack | Tolerance.Monster;

        /// <summary>
        /// Pure half of <see cref="MakeHostileToPlayers"/>, split out so the bit rule is unit-testable
        /// without a live Creature.
        /// </summary>
        public static Tolerance PlayerHostileTolerance(Tolerance tolerance) => tolerance & ~BannedTolerance;

        /// <summary>
        /// Which <see cref="WorldEventSpawnKind"/>s are roster-drawn monsters, and so get normalized.
        ///
        /// Wave and Boss only, and the exclusions are the point:
        ///  - Source and InertObjective are AUTHORED objective props (a rift, a pillar) that happen to be
        ///    Creatures. TryPlace already stamps an InertObjective non-attackable on purpose, and a passive
        ///    objective authored with Tolerance.NoAttack would start swinging at players if it came through
        ///    here. Their wcids come from a theme's sources.json, never from the species roster. Checked
        ///    2026-09-07: none of the 20 wcids in Content/events/axes/sources.json (1002638-1002668) carries
        ///    Tolerance, Faction1Bits or FoeType at all, so excluding them hides no live instance of this bug.
        ///    That is a fact about today's content, not a guarantee - a future objective weenie authored with
        ///    faction bits would reproduce it, and the fix then is to author the weenie correctly rather than
        ///    to widen this gate, because normalizing a prop breaks what the prop is for.
        ///  - Npc is a friendly. PlaceNpcs builds those on its own path; making one hostile is the whole
        ///    failure this method exists to prevent, pointed the wrong way.
        ///  - Decor is not required to be a Creature at all.
        ///  - Add is a generator-spawned object adopted from WorldObject.OnGeneration, i.e. ALREADY in the
        ///    world by the time the event sees it. Writing these properties then would break the
        ///    nothing-after-EnterWorld rule, and an add is retail generator content rather than a roster draw.
        /// </summary>
        public static bool NormalizesHostility(WorldEventSpawnKind kind)
            => kind == WorldEventSpawnKind.Wave || kind == WorldEventSpawnKind.Boss;

        /// <summary>
        /// Clears every reason this creature has to attack another monster. MUST be called before EnterWorld.
        ///
        /// Per instance and safe to call on a creature freshly built from a cached weenie: Faction*Bits,
        /// Tolerance and FoeType are all PropertyInt, and PropertiesInt is COPIED into a new object's biota
        /// rather than shared with the cached weenie (ACE.Entity/Adapter/WeenieConverter.cs:29-30 - the path
        /// matters, ACE.Database/Adapter has a second file of the same name whose line 29 is unrelated),
        /// unlike the four collections (PropertiesCreateList, PropertiesEmote, PropertiesEventFilter,
        /// PropertiesGenerator) that the referenceWeenieCollectionsForCommonProperties: true argument at
        /// WorldObject.cs:125 makes reference-shared. Each setter calls RemoveProperty for null, which is what
        /// clears the row rather than storing a zero - Monster.SetMonsterState tests Faction1Bits for
        /// NON-NULL, so a stored 0 would still read as a faction mob there.
        ///
        /// SetMonsterState is re-run because it CACHES IsFactionMob and HasFoeType, and it last ran inside
        /// WorldObjectFactory.CreateNewWorldObject (Creature.cs:220) - before any of these writes. It
        /// recomputes IsMonster from Attackable/TargetingTactic, neither of which this method touches, so the
        /// re-run is otherwise a no-op. The physics WeenieObject, which caches the same facts for ObjectMaint,
        /// is built later still, from Landblock.AddWorldObjectInternal during EnterWorld (Landblock.cs:1533),
        /// so it reads the corrected values without any help.
        /// </summary>
        public static void MakeHostileToPlayers(Creature creature)
        {
            if (creature == null)
                return;

            creature.Tolerance = PlayerHostileTolerance(creature.Tolerance);

            creature.Faction1Bits = null;
            creature.Faction2Bits = null;
            creature.Faction3Bits = null;

            creature.FoeType = null;

            creature.SetMonsterState();
        }

        /// <summary>
        /// Pure half of <see cref="StampBattleSide"/>: the Faction1Bits value a creature of this side must carry, or
        /// null when it must carry nothing (<see cref="BattleSide.None"/>).
        /// </summary>
        public static int? BattleFactionBitsFor(BattleSide side)
            => side == BattleSide.None ? (int?)null : BattleSides.FactionBitsFor(side);

        /// <summary>
        /// Puts a Battle creature on its army: Faction1Bits becomes the side's value and SetMonsterState is re-run, so
        /// the creature is a faction mob of exactly that faction. A no-op for <see cref="BattleSide.None"/>, which is
        /// what keeps every other goal byte-identical. MUST be called AFTER <see cref="MakeHostileToPlayers"/> (that
        /// method clears Faction1Bits, and this one writes it back) and BEFORE EnterWorld, for the same reasons as
        /// MakeHostileToPlayers: SetMonsterState caches IsFactionMob, and the physics WeenieObject that
        /// ObjectMaint.ApplyFilter reads is built later, during EnterWorld, from the corrected values.
        ///
        /// Faction2Bits, Faction3Bits, FoeType and the Tolerance bits stay as MakeHostileToPlayers left them, so the
        /// creature still fights players; only the faction rule changes, and under it the two armies see each other.
        /// </summary>
        public static void StampBattleSide(Creature creature, BattleSide side)
        {
            var bits = BattleFactionBitsFor(side);

            if (creature == null || bits == null)
                return;

            creature.Faction1Bits = (FactionBits)bits.Value;

            creature.SetMonsterState();

            StripBattleChildren(creature);
        }

        /// <summary>
        /// Holds a Battle creature (any side but <see cref="BattleSide.None"/>) inside the battlefield: stamps the run's
        /// <paramref name="perimeter"/> as its P_OutdoorPerimeter. A no-op for a side-less creature (every other goal) and for a
        /// null perimeter (an indoor anchor, no arena). MUST run before EnterWorld: P_OutdoorPerimeter is read on landblock
        /// threads and is written exactly once, here, during construction. HomeRadius is not touched.
        /// </summary>
        public static void StampBattlePerimeter(Creature creature, BattleSide side, ACE.Server.ThreadDungeons.OutdoorCreaturePerimeter perimeter)
        {
            if (creature == null || perimeter == null || side == BattleSide.None)
                return;

            creature.P_OutdoorPerimeter = perimeter;
        }

        /// <summary>
        /// Gives a Battle WAVE creature its army-wide awareness and its opening window: <paramref name="awarenessRange"/> metres
        /// become its VisualAwarenessRange (so every wake-up and target test across the battlefield reaches the other army), and
        /// <paramref name="armyFirstSeconds"/> starts the window in which it prefers the other army, counted from
        /// <paramref name="now"/> (server running time). MUST run before EnterWorld and before anything reads
        /// <c>VisualAwarenessRangeSq</c>, which caches its first value. A no-op for a creature with no side (every other goal),
        /// and for a value of 0 or less (the warlords pass none).
        /// </summary>
        public static void StampBattleArmy(Creature creature, double awarenessRange, double armyFirstSeconds, double now)
        {
            if (creature == null || creature.BattleSide == ACE.Server.WorldEvents.Battle.BattleSide.None)
                return;

            if (awarenessRange > 0 && double.IsFinite(awarenessRange))
                creature.VisualAwarenessRange = awarenessRange;

            if (armyFirstSeconds > 0)
                creature.StampBattleArmyFirst(now, armyFirstSeconds);
        }

        /// <summary>
        /// A Battle creature puts nothing into the world but itself. A roster weenie that carries generator profiles is a
        /// generator the moment it is built (93 roster wcids), and one with a DeathSpawnWcid spawns on death: the children are
        /// Attackable monsters that can only be adopted AFTER EnterWorld, where no property write is allowed, so they would stand
        /// in the battle with no side. They are never created: the generator and the death-spawn trigger are removed in the same
        /// construction step as the side stamp, before EnterWorld (ThreadDungeonSpawner.StripGenerator and StripDeathSpawn, the
        /// same two routes the Thread run closes). Per instance: the shared weenie collections are replaced, never mutated.
        /// Returns how many things were removed.
        /// </summary>
        public static int StripBattleChildren(Creature creature)
        {
            if (creature == null)
                return 0;

            var removed = ACE.Server.ThreadDungeons.ThreadDungeonSpawner.StripGenerator(creature);

            if (ACE.Server.ThreadDungeons.ThreadDungeonSpawner.StripDeathSpawn(creature))
                removed++;

            return removed;
        }

        /// <summary>
        /// Pure half of <see cref="ReleaseImmobileWithoutRangedAttack"/>: does this creature have any reason
        /// left to stand still?
        ///
        /// Reported symptom (2026-09-15): a player watched an "Elite Disciple of Misery" (wcid 51551) stand
        /// motionless in a level-255 Thread while it was killed. wcid 51551 carries PropertyBool.AiImmobile
        /// (52) and an empty spell book, and its only damaging body part is melee-range (key 5, d_Val 175) -
        /// Monster_Navigation.StartTurn picks TurnTo over MoveTo whenever AiImmobile is set
        /// (Monster_Navigation.cs:89), and Monster_Tick only lets a creature attack once targetDist is inside
        /// MaxRange (Monster_Tick.cs:159), so an immobile creature with no ranged attack turns in place forever
        /// and can never close to melee range on its own.
        ///
        /// Measured against ace_world (2026-09-15): of the 38 wcids in the shared species roster
        /// (Content/events/axes/species/*.json) that carry AiImmobile, 8 have no spells at all (51551, 51550,
        /// 51579, 51902, 46278, 87047, 87262, 87275) and are the ones this rule releases. The other 30 are
        /// stationary spellcasters retail intended as turrets and are deliberately left immobile - they play
        /// fine standing still, since GetSpellMaxRange lets StartTurn face a target that is still far away
        /// (Monster_Navigation.cs:89).
        ///
        /// Updated (2026-09-16): 87047, 87262, and 87275 were removed from the roster entirely (owner ruling -
        /// they are event controller/prop weenies, not real monsters, identifiable by PhysicsState 6292508 and
        /// empty spell books - see tools/we-species-tables/authored-roster.tsv). The roster now carries 35
        /// AiImmobile wcids, of which 5 have no spells (51551, 51550, 51579, 51902, 46278) and are released by
        /// this rule; the other 30 stationary spellcasters are unchanged.
        ///
        /// A missile-armed immobile creature is kept immobile for the same reason: it can already reach a
        /// player without moving, so releasing it would only make a retail-authored turret walk when it never
        /// did. Spells are not classified as harmful or beneficial here - that needs client dat data the server
        /// does not have - so any non-empty spell book counts as "has a ranged attack" and keeps AiImmobile set.
        /// </summary>
        public static bool ShouldReleaseImmobile(bool aiImmobile, bool hasSpells, bool hasMissileWeapon)
            => aiImmobile && !hasSpells && !hasMissileWeapon;

        /// <summary>
        /// Clears AiImmobile on a creature that has no ranged attack left, so it walks to the player like any
        /// other monster instead of turning in place forever (see <see cref="ShouldReleaseImmobile"/> for the
        /// full symptom and the 35/5 counts, derived from the 38/8 measurement minus the three removed controllers). MUST be called before EnterWorld, same rule as
        /// <see cref="MakeHostileToPlayers"/>: AiImmobile is read live off the creature by Monster_Melee.cs:70,
        /// 375 and Monster_Navigation.cs:89, 157, 450, not cached, so a pre-EnterWorld write is picked up with
        /// no extra refresh needed.
        ///
        /// Callers that also strip spells from the book (Threads' AoE/drain filter, ThreadDungeonSpawner.cs)
        /// MUST call this AFTER that strip runs, not before: the strip can empty a book that started non-empty,
        /// and this method has to see the FINAL book to avoid releasing a creature that only looks unarmed
        /// because its spells have not been removed yet.
        ///
        /// Returns true iff AiImmobile was cleared. Null-safe; a null creature is a no-op that returns false.
        /// </summary>
        public static bool ReleaseImmobileWithoutRangedAttack(Creature creature)
        {
            if (creature == null)
                return false;

            var hasSpells = creature.Biota.PropertiesSpellBook != null && creature.Biota.PropertiesSpellBook.Count > 0;
            var hasMissileWeapon = creature.GetEquippedMissileWeapon() != null;

            if (!ShouldReleaseImmobile(creature.AiImmobile, hasSpells, hasMissileWeapon))
                return false;

            creature.AiImmobile = false;
            return true;
        }
    }
}
