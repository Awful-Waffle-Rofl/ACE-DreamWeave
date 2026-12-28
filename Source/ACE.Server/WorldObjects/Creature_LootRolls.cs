using System;
using System.Collections.Generic;

using ACE.Common;
using ACE.Database.Models.World;
using ACE.Server.Factories;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// The loot-only rolls a creature death makes, with no corpse involved. Both loot models call these:
    /// GenerateTreasure (the corpse model) and ThreadCacheFiller.MaterializeEntry (the Threads pooled model,
    /// Docs/Threads/POOLED-LOOT-CACHE-DESIGN.md section 3), so the two cannot drift. Static and free of
    /// PropertyManager reads so the unit tests can drive them.
    /// </summary>
    partial class Creature
    {
        /// <summary>The DeathTreasure roll GenerateTreasure makes. Null profile -> empty list.</summary>
        internal static List<WorldObject> RollDeathTreasureItems(TreasureDeath deathTreasure)
        {
            if (deathTreasure == null)
                return new List<WorldObject>();

            return LootGenerationFactory.CreateRandomLootObjects(deathTreasure);
        }

        /// <summary>
        /// The Threads salvage-affinity roll: one draw per affinity, in list order, and an item created only
        /// when the draw does not exceed that affinity's chance. <paramref name="roll"/> and
        /// <paramref name="create"/> are test seams; production passes neither and gets ThreadSafeRandom and
        /// DungeonSalvageAffinity.TryCreate, exactly the calls GenerateTreasure made inline.
        /// </summary>
        internal static List<WorldObject> RollSalvageAffinityItems(IReadOnlyList<(int MaterialId, uint BaseWcid, double Chance)> affinities, int tier,
            Func<double> roll = null, Func<uint, int, int, WorldObject> create = null)
        {
            var items = new List<WorldObject>();

            if (affinities == null)
                return items;

            // An explicit null check, not ??=: a lambda has no natural type for ??= to target (CS0019).
            if (roll == null)
                roll = () => ThreadSafeRandom.Next(0.0f, 1.0f);
            create ??= ACE.Server.ThreadDungeons.DungeonSalvageAffinity.TryCreate;

            foreach (var affinity in affinities)
            {
                if (roll() > affinity.Chance)
                    continue;

                var wo = create(affinity.BaseWcid, affinity.MaterialId, tier);

                if (wo == null)
                    continue;

                items.Add(wo);
            }

            return items;
        }

        /// <summary>
        /// The level the rare-eligibility rule reads for a dying creature: the authored gate level when a spawner
        /// raised Level and recorded the original (<see cref="LootGateLevel"/>), else the live Level.
        /// </summary>
        internal static int? LootGateLevelFor(int? gateLevel, int? level) => gateLevel ?? level;

        /// <summary>
        /// CreateCorpse's CanGenerateRare rule, unchanged: a player (non-Olthoi) killer makes a level-100+
        /// creature, or a creature above the killer's level, rare-eligible; a player killer that meets neither
        /// leaves the creature's current value alone; any other killer, or none, makes it ineligible.
        /// <paramref name="killerPlayerLevel"/> is read only in the branch CreateCorpse read it in.
        /// </summary>
        internal static bool ResolveCanGenerateRare(bool current, int? creatureLevel, bool killerPresent, bool killerIsPlayer, bool killerIsOlthoiPlayer, Func<int?> killerPlayerLevel)
        {
            if (!(killerPresent && killerIsPlayer && !killerIsOlthoiPlayer))
                return false;

            if (creatureLevel >= 100)
                return true;

            var killerLevel = killerPlayerLevel?.Invoke();

            if (killerLevel != null && creatureLevel > killerLevel)
                return true;

            return current;
        }

        /// <summary>
        /// True when this death belongs to the Threads pooled-loot model: the same two-key guard as the run kill
        /// hook in Die (the in-memory back-reference AND the persisted run stamp, so a creature from a dead run
        /// is inert), plus the run's write-once switch.
        /// </summary>
        internal static bool IsPooledLootDeath(ACE.Server.ThreadDungeons.ThreadDungeonRun run, int? runIdStamp)
            => run != null && runIdStamp != null && run.PooledLoot;

        /// <summary>
        /// True when this death belongs to an ML digsite encounter, which leaves no corpse at all.
        ///
        /// The SIBLING of <see cref="IsPooledLootDeath"/>, and deliberately shaped the same way: the same
        /// two-key guard (the in-memory back-reference AND the persisted stamp, so a creature from a finished
        /// encounter is inert), OR-ed into the SAME local in Die and consumed at the SAME single corpse call
        /// site. One predicate per system, one call site for both.
        ///
        /// Suppressing the corpse is the point, not a side effect. PropertyBool.NoCorpse would NOT do this
        /// job: CreateCorpse's NoCorpse branch still calls GenerateTreasure and drops the rolled items on the
        /// ground, so an encounter's creatures would carpet the dig site in loot. Skipping the CreateCorpse
        /// call entirely is what actually suppresses it - and it also skips the rare roll, the ML treasure
        /// map drop and the Relaria trophy, all of which live INSIDE CreateCorpse. That is intended: an
        /// encounter's reward is its chest, and a wave of twelve must not also be twelve chances at a
        /// treasure map.
        ///
        /// NAMED "Corpseless", not after the engine property, and that is load-bearing rather than taste:
        /// PooledLootWiringTests reads Creature.Die's body and asserts the string does not appear in it at
        /// all, which is what keeps both systems off a mechanism that still generates treasure. A rename
        /// back would reintroduce the substring at the call site and fail that guard.
        /// </summary>
        internal static bool IsDigsiteCorpselessDeath(ACE.Server.MlDigsite.MlDigsiteEncounter encounter, int? encounterIdStamp)
            => encounter != null && encounterIdStamp != null;

        /// <summary>
        /// In memory only, never persisted: set by the Pinnacle encounter (LivePinnacleWorld.Spawn) on every creature it
        /// spawns (the head, the Grael body, the variants) before it enters the world. Read once by Die through <see cref="IsPinnacleCorpselessDeath"/>.
        /// </summary>
        public bool PinnacleCorpseless { get; set; }

        /// <summary>
        /// In memory only, never persisted: set by LivePinnacleWorld.Spawn on a head whose script opts into a corpse
        /// (PinnacleScriptData.HeadLeavesCorpse). Its corpse never rots (TimeToRot -1): an empty corpse otherwise rots in
        /// Corpse.EmptyDecayTime (15 s). The copy's unload removes it.
        /// </summary>
        public bool PinnacleCorpseKept { get; set; }

        /// <summary>
        /// True when this death is a Pinnacle encounter creature's, which leaves no corpse. Without it the head's corpse
        /// (CreateCorpse copies the Setup, the anim part swap and the 15.5 scale, without the translucency) stood in
        /// the room as an opaque copy of the head until the corpse decayed. Another sibling of
        /// <see cref="IsDigsiteCorpselessDeath"/>, OR-ed into the same corpse local in Die; the encounter's reward is
        /// its cache, so skipping CreateCorpse (and the treasure rolls inside it) is intended.
        /// </summary>
        internal static bool IsPinnacleCorpselessDeath(bool pinnacleCorpseless) => pinnacleCorpseless;

        /// <summary>
        /// True when this death must grant NOTHING to anyone: a puzzle-gate ambush creature (see
        /// <see cref="IsPuzzleAmbush"/>), which a player can summon for free with a wrong lever pull. Read once
        /// by OnDeath (which then skips every on-kill reward: killer hooks, kill tasks, death spawn, XP and
        /// luminance) and once by Die (corpse and treasure, death emote, speed-boss and objective-lock reports,
        /// the CreatureKills counter). One predicate, two consumers, so the two halves cannot disagree.
        /// A Battle army creature that died with no player damage on it (<see cref="IsBattleDeathUnearned"/>, decided once
        /// per death and cached) is rewardless the same way: the armies killing each other pays nothing.
        /// </summary>
        internal static bool IsRewardlessDeath(bool isPuzzleAmbush, bool isUnearnedBattleDeath) => isPuzzleAmbush || isUnearnedBattleDeath;

        /// <summary>
        /// True when this death belongs to the World Events pooled-loot model (world_events_pooled_loot_enabled): the
        /// event hook's two keys (the in-memory back-reference AND the persisted run stamp, so a creature from a
        /// finished run is inert), plus the run's per-run latch (a bank exists), and NOT the run's boss, which keeps its
        /// normal corpse and loot. A third sibling of <see cref="IsPooledLootDeath"/> and
        /// <see cref="IsDigsiteCorpselessDeath"/>, OR-ed into the same corpse local in Die.
        /// </summary>
        internal static bool IsWorldEventPooledDeath(ACE.Server.WorldEvents.WorldEvent evt, int? runIdStamp, uint creatureGuid)
            => IsWorldEventPooledDeath(evt != null, runIdStamp, evt?.LootPool != null, evt != null && evt.IsPooledLootBoss(creatureGuid));

        /// <summary>The same rule over plain values, so its truth table is testable without a run.</summary>
        internal static bool IsWorldEventPooledDeath(bool hasEventReference, int? runIdStamp, bool runLatchedOn, bool isBoss)
            => hasEventReference && runIdStamp != null && runLatchedOn && !isBoss;

        /// <summary>
        /// True when this death is a World Events TRASH death that leaves no corpse and banks nothing
        /// (world_events_trash_corpses_enabled latched off): the event hook's two keys (back-reference AND persisted run
        /// stamp, so a creature from a finished run is inert), the run's per-run latch, and NOT the run's boss, which
        /// keeps its normal corpse and loot (never a ground drop; see <see cref="IsWorldEventCorpseRequired"/>). Same boundary as <see cref="IsWorldEventPooledDeath(ACE.Server.WorldEvents.WorldEvent, int?, uint)"/>
        /// but keyed on the corpseless latch, never on a bank. The two are mutually exclusive by construction (a corpseless
        /// run never creates a bank). OR-ed into the same corpse local in Die.
        /// </summary>
        internal static bool IsWorldEventTrashCorpselessDeath(ACE.Server.WorldEvents.WorldEvent evt, int? runIdStamp, uint creatureGuid)
            => IsWorldEventTrashCorpselessDeath(evt != null, runIdStamp, evt != null && evt.TrashCorpseless, evt != null && evt.IsPooledLootBoss(creatureGuid));

        /// <summary>The same rule over plain values, so its truth table is testable without a run.</summary>
        internal static bool IsWorldEventTrashCorpselessDeath(bool hasEventReference, int? runIdStamp, bool runCorpseless, bool isBoss)
            => hasEventReference && runIdStamp != null && runCorpseless && !isBoss;

        /// <summary>
        /// True when this death is a World Events creature that has been cut loose from its run and is not the run's boss:
        /// it was adopted by the spawner (<see cref="WorldEventOwned"/>) but the in-memory back-reference is gone
        /// (WorldEventSpawner nulls it on every held creature the instant the run enters Rewarding, before the destroy
        /// is enqueued, so a creature killed in that gap has no run to ask), or it never had one (an npc, an inert
        /// objective, a generated add). Owner ruling 2026-12-11: event creatures other than the boss leave NOTHING when
        /// they die, so this death makes no corpse and generates no treasure. The boss and the Battle warlords are
        /// recorded on the creature itself (<see cref="WorldEventBoss"/>) because the run's boss lookup is unavailable once
        /// the back-reference is null; they keep their corpse. <paramref name="addKeepsCorpse"/> is the one exception: a
        /// generated add of a run that is still open and latched corpses ON follows its run's trash rule and keeps the normal
        /// corpse (the tunable is the owner's switch). Complements <see cref="IsWorldEventTrashCorpselessDeath(bool, int?, bool, bool)"/>,
        /// which covers the creatures that do hold the reference. OR-ed into the same corpse local in Die.
        /// </summary>
        internal static bool IsWorldEventOrphanDeath(bool hasEventReference, bool isEventOwned, bool isRecordedBoss, bool addKeepsCorpse)
            => !hasEventReference && isEventOwned && !isRecordedBoss && !addKeepsCorpse;

        /// <summary>
        /// The add exception to <see cref="IsWorldEventOrphanDeath"/>: the add belongs to a run (it was adopted as a generated
        /// add), that run's creature pass has not run yet, and the run latched world_events_trash_corpses_enabled ON.
        /// </summary>
        internal static bool IsWorldEventAddKeepsCorpse(bool hasAddRun, bool runClosed, bool runLatchedCorpsesOn)
            => hasAddRun && !runClosed && runLatchedCorpsesOn;

        /// <summary>
        /// True when a creature that reaches CreateCorpse with PropertyBool.NoCorpse set must still get a real corpse instead
        /// of CreateCorpse's NoCorpse branch, which rolls its treasure and scatters it on the ground (DropLootInWorld): the
        /// run's boss or a recorded warlord, or a creature of a run that latched corpses ON (its loot is meant to sit in a
        /// corpse). Trash of a run that never latched, or latched corpseless, is NOT overridden: under the default it dies
        /// through suppressCorpse before CreateCorpse, and a Rift or Source weenie that ships NoCorpse keeps its intent.
        /// Every other creature is unchanged.
        /// </summary>
        internal static bool IsWorldEventCorpseRequired(bool isRecordedBoss, bool runLatchedCorpsesOn) => isRecordedBoss || runLatchedCorpsesOn;
    }
}
