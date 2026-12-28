using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Common;
using ACE.Database;
using ACE.Database.Models.World;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.MlTreasure;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.QuestTracker;

namespace ACE.Server.WorldObjects
{
    partial class Creature
    {
        /// <summary>
        /// The killer name written into a corpse's "Killed by X." LongDesc. VTank decides who owns a corpse by
        /// matching that LongDesc against ^Killed by ([a-zA-Z \-']*)\. and then splitting a pet name on "'s " to
        /// find the owner. Any other character in the name (a '(' in "Revenant Warden (Slashing)", a digit, the
        /// leading '+' of an admin name) breaks the match, and VTank then treats the corpse as nobody's and never
        /// auto-loots it. So every character outside that class is dropped and runs of spaces are collapsed.
        /// A name that sanitizes to nothing keeps its original text, so the LongDesc is never "Killed by ."
        /// </summary>
        public static string ToVtankKillerName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return name;

            var sb = new System.Text.StringBuilder(name.Length);

            foreach (var c in name)
            {
                var keep = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '-' || c == '\'';

                if (keep)
                    sb.Append(c);
                else if (c == ' ' && sb.Length > 0 && sb[sb.Length - 1] != ' ')
                    sb.Append(' ');
            }

            var result = sb.ToString().TrimEnd(' ');

            return result.Length > 0 ? result : name.TrimStart('+');
        }

        /// <summary>
        /// The name written into a corpse's "Killed by X." LongDesc for <paramref name="killer"/> (the corpse's top
        /// damager), already passed through <see cref="ToVtankKillerName"/>. A combat pet's kill names the pet's OWNER,
        /// exactly as if the owner had made the kill (owner ruling 2026-11-30): RynthAi's "My Kills Only" compares the
        /// whole killer name with the character name and has no "'s " split, so "Killed by Danie's Revenant Marksman."
        /// was never the player's, while VTank reads a plain owner name as the player's directly. KillerId (looting
        /// rights) was already the owner. Melee, missile and DoT kills all reach here the same way: each records the
        /// pet itself as the attacker in DamageHistory, and DamageHistoryInfo captures its PetOwner. A pet whose owner
        /// reference is gone (TryGetPetOwner null) keeps the pet's own name, which still reads "Owner's Pet" and which
        /// VTank still attributes; this matches KillerId, which falls back to the pet's guid in the same case. Hunter's
        /// Echo arrows resolve through the owner's own DamageTarget, so the owner is the attacker there already.
        /// Null or blank when the killer has no name.
        /// </summary>
        public static string CorpseKillerName(DamageHistoryInfo killer)
        {
            if (killer == null)
                return null;

            var name = killer.Name;

            if (killer.PetOwner != null)
            {
                var owner = killer.TryGetPetOwner();

                if (owner != null && !string.IsNullOrWhiteSpace(owner.Name))
                    name = owner.Name;
            }

            return string.IsNullOrWhiteSpace(name) ? name : ToVtankKillerName(name);
        }

        /// <summary>
        /// The authored level to use for loot gating when a spawner RAISED <see cref="WorldObject.Level"/>
        /// (null for every creature that was never raised). Per instance and never persisted, in the same style as
        /// <see cref="DefenseSkillCeilings"/>. Set only by the World Events band uplift
        /// (WorldEventSpawner.ApplyBandUplift), to the level the creature had BEFORE the uplift; Threads never sets
        /// it and keeps its own loot handling. Read through <see cref="LootGateLevelFor"/> by the rare-drop
        /// eligibility check in CreateCorpse, which recomputes CanGenerateRare from the level at death, so
        /// presetting that flag would not work.
        /// </summary>
        public int? LootGateLevel;

        /// <summary>
        /// True for a non-player ally whose hits must never take a kill's credit from the players who fought beside it (per
        /// instance, never persisted). Its damage is recorded like any hit, so the XP shares stay honest (its own share pays
        /// nobody), but <see cref="DamageHistory.GetTopDamager"/> passes over it whenever anyone else damaged the victim, so it
        /// never holds a corpse's looting rights or a rare roll. Set only by the Drift Tier defense on its striking knight
        /// (DriftDefenseRunner.PlaceKnight, defense.knightStrike).
        /// </summary>
        public bool NoKillCredit;

        /// <summary>
        /// Threads (WaffleACE): DeathTreasureOverride, when set, replaces the weenie's DeathTreasureType
        /// for this one creature (PLAN 7.2). It is an in-memory TreasureDeath the spawner built for the run, so it
        /// is checked first and short-circuits the world-database lookup entirely.
        /// </summary>
        public TreasureDeath DeathTreasure
        {
            get
            {
                if (DeathTreasureOverride != null)
                    return DeathTreasureOverride;

                return DeathTreasureType.HasValue ? DatabaseManager.World.GetCachedDeathTreasure(DeathTreasureType.Value) : null;
            }
        }

        /// <summary>
        /// The owner a combat pet's killing blow pays the utility on-kill weapon mods and the mule-form token kill to, or null
        /// (<see cref="ACE.Server.WeaponMods.WeaponModCombat.PetKillPaysOwner"/> owns the rule). A pet's melee
        /// (Monster_Melee), missile (ProjectileCollisionHelper, ProjectileSource = the pet) and spell
        /// (SpellProjectile, ProjectileSource = the pet) kills all record the PET as the attacker, and
        /// DamageHistoryInfo captures its P_PetOwner as PetOwner at that moment. PetOwner is readonly and set only
        /// in that constructor, only for a CombatPet attacker, so it alone says "a pet landed this" - never the
        /// pet's own weak reference, which a pet that fired and then expired may have lost to GC before the
        /// victim died (the same keying as DamageHistoryInfo.ResolvePetOwnerAsKiller). PetOwner is null for any
        /// non-pet attacker; it is tested here before TryGetPetOwner, which is itself null-safe now but never returns an owner for it.
        /// A DoT the pet cast is the same: EnchantmentManager.ApplyDamageTick resolves the enchantment's caster (the pet) and
        /// records it through DamageHistory.Add, so a finishing tick also captures PetOwner. Internal for the tests.
        /// </summary>
        internal Player ResolveWeaponModPetOwner(DamageHistoryInfo lastDamager)
        {
            if (lastDamager == null)
                return null;

            var killerWasCombatPet = lastDamager.PetOwner != null;
            var owner = killerWasCombatPet ? lastDamager.TryGetPetOwner() : null;

            var pays = ACE.Server.WeaponMods.WeaponModCombat.PetKillPaysOwner(
                lastDamager.TryGetAttacker() is Player, killerWasCombatPet, owner != null, this is Player, this is Pet);

            return pays ? owner : null;
        }

        private bool onDeathEntered = false;

        /// <summary>
        /// Called when a monster or player dies, in conjunction with Die()
        /// </summary>
        /// <param name="lastDamager">The last damager that landed the death blow</param>
        /// <param name="damageType">The damage type for the death message</param>
        /// <param name="criticalHit">True if the death blow was a critical hit, generates a critical death message</param>
        public virtual DeathMessage OnDeath(DamageHistoryInfo lastDamager, DamageType damageType, bool criticalHit = false)
        {
            if (onDeathEntered)
                return GetDeathMessage(lastDamager, damageType, criticalHit);

            onDeathEntered = true;

            IsTurning = false;
            IsMoving = false;

            // puzzle-gate ambush (WaffleACE): a creature a wrong lever pull summoned grants nothing. Everything
            // below this line is an on-kill reward or a consequence the weenie authored - killer class-ability /
            // weapon-mod / vessel / mule-token hooks, the three kill-task slots, the death spawn, and XP plus
            // luminance (which EarnXP then shares to fellows and passes up the allegiance) - so returning here
            // closes all of them at once. Die() reads the same predicate for the corpse and the rest.
            if (IsRewardlessDeath(IsPuzzleAmbush, IsBattleDeathUnearned))
                return GetDeathMessage(lastDamager, damageType, criticalHit);

            // Attack/Defend crystals (Docs/Pvp/ATTACK-DEFEND.md "Death"): a match objective is not a kill. It skips the killer
            // hooks (class abilities, weapon mods, kill-fill vessels, mule tokens), the kill quests, the death spawn and the XP
            // grant below; only the death message is kept. Untagged creatures answer false and take the full path unchanged.
            if (IsBattlegroundObjectiveCorpselessDeath(BattlegroundObjective))
                return GetDeathMessage(lastDamager, damageType, criticalHit);

            // Kill progress (kill-fill vessels and mule-form tokens) is fed by neither a speed-course creature nor a
            // Balance Trials creature (FeedsKillProgressHooks, Creature_DeathRewards.cs; P_TrialRep, Creature_Trial.cs).
            // Read once here, ahead of both killer branches below, because the pet branch reads it too (mule tokens).
            var feedsProgress = FeedsKillProgressHooks(P_SpeedCourseCreature || P_TrialRep != null);

            // Nor does an Allegiance Gauntlet creature (P_Gauntlet, Creature_Gauntlet.cs). A separate line so the one
            // gate read above, which the speed-course and Trials pins hold verbatim, stays as it was.
            if (P_Gauntlet != null)
                feedsProgress = false;

            // class abilities that react to landing a killing blow (e.g. Nether Bloom). The onDeathEntered
            // guard above makes this fire exactly once per death; the Player dispatch owns the shared
            // preconditions (system enabled, PvP/pet/self exclusion).
            if (lastDamager?.TryGetAttacker() is Player killingPlayer)
            {
                killingPlayer.ApplyCreatureDeathClassAbilities(this);

                // Tier B weapon mods: Second Wind restores a fraction of the killer's maximum vitals. Same
                // once-per-death guarantee from onDeathEntered above, and the Player-side method owns the
                // shared preconditions (gate, PvP/pet/self exclusion). See Player_WeaponMods.cs.
                killingPlayer.ApplyWeaponModCreatureDeath(this);

                // Kill-fill vessels: a vessel in the killer's pack gains a charge. Same once-per-death
                // guarantee from onDeathEntered above, and the Player-side method owns the shared
                // preconditions. THE KILLING BLOW IS THE POINT: killingPlayer comes from
                // DamageHistory.LastDamager, not TopDamager and not the damage list, so a fellow who did
                // more damage gets nothing. That exclusion is the mechanic. See Player_KillFillVessel.cs.
                // feedsProgress is the kill-progress gate read above both branches.
                if (feedsProgress)
                    killingPlayer.ApplyKillFillVesselCreatureDeath(this);

                // Mule form tokens: an attuned token in the killer's pack records one kill toward a
                // mule appearance. Same once-per-death guarantee from onDeathEntered above, the same
                // killing-blow-only rule as the vessel line just above (killingPlayer is
                // DamageHistory.LastDamager, never TopDamager), and the Player-side method owns the
                // shared preconditions. Matches the attuned WeenieClassId, then a look-alike (same weenie name and CreatureType). See
                // Player_MuleFormToken.cs. A finishing DoT tick the player owns lands here too:
                // EnchantmentManager.ApplyDamageTick records the tick's credits in last-contribution order
                // (DotTickCredits.GroupByLastContribution) before the write, and the class-ability and
                // Elemental Proficiency acid ticks pass the player as TakeDamage's source.
                if (feedsProgress)
                    killingPlayer.ApplyMuleFormTokenCreatureDeath(this);
            }
            // A combat pet's killing blow pays its OWNER the three utility on-kill weapon mods (Second Wind, Mana Well,
            // Cleanse) and the mule-form token kill (owner ruling 2026-11-28), and nothing else from the block above: no
            // class abilities, no kill-fill vessel. A pet's melee, missile and spell kills, and a finishing DoT tick the pet
            // cast, all record the PET as the last damager, so all of them land here. The else makes the two branches
            // exclusive, so a death pays once even with both the owner and the pet in the damage history. The owner may be
            // ticked by another landblock group, so each effect is queued onto the owner's own action queue
            // (Player_WeaponMods.cs ApplyWeaponModPetKill, Player_MuleFormToken.cs ApplyMuleFormTokenCreatureDeath) rather
            // than called across threads from here. The mule token honours the same kill-progress gate as the
            // killing-player branch and, like ApplyWeaponModPetKill, skips an owner who is dead when the action runs.
            // A Hunter's Echo is a CombatPet whose P_PetOwner is its summoner, so its kills resolve here too.
            else if (ResolveWeaponModPetOwner(lastDamager) is Player petOwner)
            {
                petOwner.EnqueueAction(new ActionEventDelegate(() => petOwner.ApplyWeaponModPetKill(this)));

                if (feedsProgress)
                    petOwner.EnqueueAction(new ActionEventDelegate(() => { if (!petOwner.IsDead) petOwner.ApplyMuleFormTokenCreatureDeath(this); }));
            }

            // Summoner casters: the killing pet's OWN half of its owner's focus Second Wind and Cleanse (Shared mods), queued
            // onto the pet's own action queue, never run here on the victim's thread. A no-op for every other killer.
            SummonerFocus.EnqueuePetKillUtility(lastDamager?.TryGetAttacker(), this);

            // Jewelry Aspects Resolve: a chance to shake off one monster-cast debuff on a kill. Rolls for the killer
            // OR the owner of a killing pet (TryGetPetOwnerOrAttacker), which the block above does not cover. Runs
            // whether or not class abilities are enabled; the Player-side method owns the gate and the victim rules.
            if (lastDamager?.TryGetPetOwnerOrAttacker() is Player resolvePlayer)
                resolvePlayer.ApplyJewelryResolveCreatureDeath(this);

            //QuestManager.OnDeath(lastDamager?.TryGetAttacker());

            if (KillQuest != null)
                OnDeath_HandleKillTask(KillQuest, isPrimarySlot: true);
            if (KillQuest2 != null)
                OnDeath_HandleKillTask(KillQuest2, isPrimarySlot: false);
            if (KillQuest3 != null)
                OnDeath_HandleKillTask(KillQuest3, isPrimarySlot: false);

            // Quest Tracker kill detectors (Content/quest-guides {"kill": wcid, "need": N}). One HashSet lookup for every creature no
            // guide names. Beside the kill-task block because it credits the same recipients (KillCreditRecipients), minus fellow_kt_killer.
            OnDeath_QuestTrackerKill();

            // Death spawn (PropertyInt 9070 DeathSpawnWcid): the generic "adds on death" primitive, and the
            // mechanism behind the Bluespire rung 5 shell swap - the first form dies here and the real boss
            // steps out. Beside the KillQuest block because this is the same kind of thing: a consequence
            // the dying weenie itself authored. The onDeathEntered latch above makes it exactly once per
            // death, and TrySpawn short-circuits after ONE property read for every creature that authors
            // none - it reads DeathSpawnWcid first and returns before touching count or radius.
            ACE.Server.Entity.DeathSpawner.TrySpawn(this);

            if (!IsOnNoDeathXPLandblock)
                OnDeath_GrantXP();

            return GetDeathMessage(lastDamager, damageType, criticalHit);
        }


        public DeathMessage GetDeathMessage(DamageHistoryInfo lastDamagerInfo, DamageType damageType, bool criticalHit = false)
        {
            var lastDamager = lastDamagerInfo?.TryGetAttacker();

            if (lastDamagerInfo == null || lastDamagerInfo.Guid == Guid || lastDamager is Hotspot || lastDamager is Food)   // !(lastDamager is Creature)?
                return Strings.General[1];

            var deathMessage = Strings.GetDeathMessage(damageType, criticalHit);

            // if killed by a player, send them a message
            if (lastDamagerInfo.IsPlayer)
            {
                if (criticalHit && this is Player)
                    deathMessage = Strings.PKCritical[0];

                var killerMsg = string.Format(deathMessage.Killer, Name);

                if (lastDamager is Player playerKiller)
                    playerKiller.Session.Network.EnqueueSend(new GameEventKillerNotification(playerKiller.Session, killerMsg));
            }
            return deathMessage;
        }

        /// <summary>
        /// Kills a player/creature and performs the full death sequence
        /// </summary>
        public void Die()
        {
            Die(DamageHistory.LastDamager, DamageHistory.TopDamager);
        }

        private bool dieEntered = false;

        /// <summary>
        /// Performs the full death sequence for non-Player creatures
        /// </summary>
        protected virtual void Die(DamageHistoryInfo lastDamager, DamageHistoryInfo topDamager)
        {
            if (dieEntered) return;

            dieEntered = true;

            // puzzle-gate ambush (WaffleACE): decided once, consumed by the corpse step and the reward-bearing
            // hooks below (see IsRewardlessDeath). The run / event / encounter hooks need back-references only
            // their own spawners set, so they are unreachable for an ambush creature and need no guard.
            var rewardless = IsRewardlessDeath(IsPuzzleAmbush, IsBattleDeathUnearned);

            // wave challenge (WaffleACE): a wave-gauntlet creature reports its death to the run that spawned it,
            // which advances the gauntlet once every creature in the live wave is down. Sits after the
            // exactly-once dieEntered guard so a wave creature can never be counted twice.
            if (GetProperty(PropertyBool.WaveChallengeCreature) == true)
                P_WaveOwner?.OnWaveCreatureDied(this);

            // DPS challenge (WaffleACE): the scored target dummy reports its death to the run that spawned it, which banks
            // the damage it had dealt by now. Without this the run reads the dummy's DamageHistory at expiry, and a dummy
            // that died (and was destroyed) mid-window scores 0. Sits after the exactly-once dieEntered guard.
            P_DpsChallengeOwner?.OnDpsChallengeTargetDied(this);

            // world events (WaffleACE): a creature a running world event spawned reports its death to that
            // run, which is what advances the objective, the alive count and the MVP ledger. Sits after the
            // exactly-once dieEntered guard for the same reason the wave hook does, and requires BOTH the
            // in-memory back-reference and the persisted stamp so a creature from a finished run is inert.
            ACE.Server.WorldEvents.WorldEventHooks.OnCreatureDied(this, lastDamager, topDamager);

            // Drift pedestal window (WaffleACE): a retail death a loaded window watches (the Torment Curator) opens it, holding
            // the retail door signal and wave 1. It sits after the exactly-once dieEntered guard and BEFORE EmoteManager.OnDeath
            // below, so the hold exists before the death emote sends the retail BossDead signal. One lock-free set lookup for
            // every other death; never throws.
            ACE.Server.DriftTiers.DriftSummoner.OnCreatureDiedLive(this);

            // World Events pooled loot (world_events_pooled_loot_enabled): a non-boss creature of a run that latched
            // the switch leaves no corpse and banks its kill on the run, to be split among the participants and built
            // into their own chests at claim time (WorldEventLootPool). Decided once, OR-ed into the corpse local below.
            // A bank that THROWS falls back to a normal corpse (BankKill destroys any rare it had rolled first, so the
            // corpse cannot add a second); a bank the pool REFUSES (closed) leaves no corpse and its rare is destroyed.
            // The P_WorldEvent test first keeps the property read off every non-event death.
            var eventPooledLoot = ACE.Server.WorldEvents.WorldEventHooks.IsPooledLootDeath(this);

            // A rewardless death (a puzzle ambush, or a Battle army creature no player damaged) banks nothing; the corpse is
            // suppressed by `rewardless` in suppressCorpse below, so such a kill leaves neither loot nor corpse.
            if (eventPooledLoot && !rewardless)
            {
                try
                {
                    ACE.Server.WorldEvents.WorldEventHooks.BankPooledKill(this, topDamager);
                }
                catch (Exception ex)
                {
                    eventPooledLoot = false;
                    log.Error($"[WORLDEVENT] pooled bank failed for {Name} (0x{Guid}, wcid {WeenieClassId}); it leaves a normal corpse instead", ex);
                }
            }

            // World Events trash without corpses (world_events_trash_corpses_enabled, default off): a non-boss creature of a
            // run that latched the switch OFF leaves no corpse and banks nothing, so none of its loot (rare rolls included) is
            // ever generated: CreateCorpse is the only caller of GenerateTreasure and it is skipped via suppressCorpse below.
            // The reward is paid at the Weave Cache claim instead (WorldEventClaimBonus). Mutually exclusive with
            // eventPooledLoot (a corpseless run never creates a bank). The boss keeps its normal corpse.
            var eventTrashCorpseless = ACE.Server.WorldEvents.WorldEventHooks.IsTrashCorpselessDeath(this);

            // World Events orphans (owner ruling 2026-12-11: event creatures other than the boss leave NOTHING): an adopted creature
            // (WorldEventOwned) whose back-reference is gone (killed after Finish nulled it) or never existed (npc, inert objective,
            // generated add) cannot ask its run whether it is trash, so it is decided from the creature alone. The boss and the
            // warlords are recorded on the creature (WorldEventBoss) and keep their corpse; a generated add of a still-open run
            // latched corpses ON keeps its corpse too. A fourth OR-ed predicate; no bank.
            var eventOrphan = ACE.Server.WorldEvents.WorldEventHooks.IsOrphanCorpselessDeath(this);

            // Threads pooled loot (Docs/Threads/POOLED-LOOT-CACHE-DESIGN.md sections 2-3): a creature of a pooled
            // run leaves no corpse and banks its loot on the run instead. Banked HERE, before the run kill hook just
            // below, so the kill that clears the run is already in the ledger when AnnounceCleared asks for
            // delivery. Decided once and captured by the corpse step at the end of this method.
            var pooledLoot = IsPooledLootDeath(P_DungeonRun, GetProperty(PropertyInt.ThreadDungeonRunId));

            // ML digsite encounters (WaffleACE): an encounter's creatures leave no corpse either. A SECOND
            // predicate OR-ed into the SAME local, so the corpse step at the end of this method stays the one
            // and only consumer - see IsDigsiteCorpselessDeath's own doc comment for why the engine's
            // corpse-suppression property is the wrong tool here and only skipping CreateCorpse works. Only
            // the corpse decision is shared; the pooled bank below stays keyed on pooledLoot alone, because
            // a digsite banks nothing.
            //
            // The predicate is named "Corpseless" on purpose. PooledLootWiringTests scans THIS method body
            // and asserts it never names that engine property, because naming it is how someone talks
            // themselves into using it. The explanation lives once, on the predicate; do not restate it here.
            // Attack/Defend crystals (Docs/Pvp/ATTACK-DEFEND.md "Death"): another predicate OR-ed into the same local. A tagged
            // crystal leaves no corpse and no treasure, and reports its destruction to the match exactly once (this point is
            // past the dieEntered guard). Untagged creatures answer false and are unchanged.
            var objectiveDeath = IsBattlegroundObjectiveCorpselessDeath(BattlegroundObjective);

            if (objectiveDeath)
                ReportBattlegroundObjectiveDestroyed(lastDamager);

            // Allegiance Gauntlet: a Gauntlet creature leaves no corpse (IsGauntletCorpselessDeath, Creature_Gauntlet.cs).
            var suppressCorpse = pooledLoot || IsDigsiteCorpselessDeath(P_DigsiteEncounter, GetProperty(PropertyInt.MlDigsiteEncounterId)) || rewardless || eventPooledLoot || eventTrashCorpseless || eventOrphan || IsPinnacleCorpselessDeath(PinnacleCorpseless) || IsGauntletCorpselessDeath(P_Gauntlet != null) || objectiveDeath;

            // Guarded: a throw here (the rare roll creates a world object) must not abort Die() after dieEntered is
            // set, or the kill is never recorded and the creature is never destroyed. pooledLoot stays true, so the
            // corpse is still skipped and a failed bank loses its loot.
            if (pooledLoot)
            {
                try
                {
                    ACE.Server.ThreadDungeons.ThreadLootPool.BankKill(this, topDamager);
                }
                catch (Exception ex)
                {
                    log.Error($"[DYNDUNGEON] pooled bank failed for {Name} (0x{Guid}, wcid {WeenieClassId}); its loot is lost", ex);
                }
            }

            // Threads (WaffleACE): a run-owned creature reports its death to the run, which is what
            // advances the clear. Same post-dieEntered slot and the same two-key check as the world-event hook:
            // the in-memory back-reference AND the persisted stamp, so a creature from a dead run is inert.
            if (P_DungeonRun != null && GetProperty(PropertyInt.ThreadDungeonRunId) != null)
                ACE.Server.ThreadDungeons.ThreadDungeonManager.OnRunCreatureDied(this, lastDamager, topDamager);

            // Balance Trials: a trial creature reports its death to the session that owns its room, which advances the
            // waves. After the Threads hook, so after OnDeath_GrantXP has paid the kill.
            if (P_TrialRep != null)
                ACE.Server.BalanceTrials.TrialManager.OnTrialCreatureDied(this);

            // Allegiance Gauntlet: a Gauntlet creature reports its death to the run that spawned it, which clears the wave.
            // After the Trials hook, so after OnDeath_GrantXP has paid the kill. The hook skips a run that is no longer live
            // and catches, so Die always completes.
            if (P_Gauntlet != null)
                ACE.Server.Avatars.Gauntlet.GauntletSpawner.OnCreatureDied(this);

            // ML digsite encounters (WaffleACE): a creature a dug-up encounter spawned reports its death to
            // that encounter, which is what clears a wave and what wins the fight when the death is the
            // objective's. Same post-dieEntered slot and the same TWO-KEY check as the hooks above - the
            // in-memory back-reference AND the persisted stamp - which here is not merely convention: the
            // digsite roster draws ORDINARY ISLAND WILDLIFE, so a wcid test would fire for every wild Carenzi
            // on Marae Lassel. Only a creature this encounter actually placed carries both keys.
            if (P_DigsiteEncounter != null && GetProperty(PropertyInt.MlDigsiteEncounterId) != null)
                ACE.Server.MlDigsite.MlDigsiteManager.OnEncounterCreatureDied(this);

            // Wave encounters (WaffleACE): a creature an object-anchored wave encounter spawned reports its
            // death to that encounter. Same post-dieEntered slot and the same TWO-KEY check as the digsite hook
            // above - the in-memory back-reference AND the persisted stamp - because the rosters draw ORDINARY
            // dungeon creatures (the D6 Tumeroks), so a wcid test would also fire for any hand-placed copy.
            // The hook only records: the next wave, the end and all cleanup run on the world-thread tick.
            if (P_WaveEncounter != null && GetProperty(PropertyInt.WaveEncounterId) != null)
                ACE.Server.WaveEncounters.WaveEncounterManager.OnEncounterCreatureDied(this);

            // speed challenge (WaffleACE): a boss flagged PropertyBool.SpeedChallengeBoss reports its death to
            // the runner, which is one of the two ways a timed Proving Grounds run finishes
            // (Docs/ProvingGroundsSpeed/DESIGN.md section 3.4). Sits in the same post-dieEntered cluster as the
            // two hooks above, for the same reason: dieEntered is what makes a death report exactly once.
            //
            // The one real divergence from the wave hook is how the player is found. Wave reads P_WaveOwner, an
            // in-memory back-reference stamped when the RUN spawned the creature (Player_WaveChallenge.cs:339).
            // A speed-dungeon boss is pre-placed content inside the ephemeral instance - nothing ever spawns it
            // on behalf of a run - so no back-reference exists to read and the runner must come from the damage
            // history instead. Top damager first, last damager as the fallback, resolved through
            // TryGetPetOwnerOrAttacker (not TryGetAttacker) so a kill landed by the runner's combat pet still
            // credits the runner - the same resolution WorldEventParticipation.ResolvePlayer uses
            // (WorldEventParticipation.cs:258-261), and it degrades to TryGetAttacker whenever no pet is involved.
            //
            // Resolving the WRONG player is not a scoring hazard: TryFinishSpeedChallenge re-validates through
            // IsSpeedRunValid (Player_SpeedChallenge.cs:86-92), which requires that player to have a run armed
            // AND to be standing in the exact ephemeral instance their own run is bound to, and it then gates
            // this creature's wcid against the season's declared ObjectiveWcid. A player who is not on a run in
            // this instance simply no-ops.
            if (!rewardless && GetProperty(PropertyBool.SpeedChallengeBoss) == true)
            {
                var speedRunner = topDamager?.TryGetPetOwnerOrAttacker() as Player
                    ?? lastDamager?.TryGetPetOwnerOrAttacker() as Player;

                if (speedRunner != null)
                    speedRunner.OnSpeedChallengeBossDied(this);
                else
                    log.Warn($"[SPEED] {Name} (0x{Guid}, wcid {WeenieClassId}) is flagged SpeedChallengeBoss but died with no resolvable player attacker - no run can be finished. Damage history holds no live player (killed by the environment, a non-player creature, or the killer logged out).");
            }

            // objective locks (WaffleACE): a creature carrying PropertyString.ObjectiveLockKey is a
            // CONTRIBUTOR to a count-based puzzle gate - this is the "the door opens when every creature in
            // the room is dead" case (see WorldObject_Objective.cs). Sits in the same post-dieEntered
            // cluster as the three hooks above, for the same reason they do: dieEntered is what makes a
            // death report exactly once, and here that matters for the wrong-answer path in particular -
            // ObjectiveLock absorbs a duplicate CONTRIBUTION (the same token key just replaces itself), but
            // a duplicate call on a creature flagged ObjectiveLockResets would wipe the room's progress a
            // second time.
            //
            // CurrentLandblock is NOT checked here and is not assumed to be non-null: nothing in Die()
            // reads it, so nothing in this path establishes it. ContributeToObjectiveLock does the
            // null-check and logs, which keeps that judgement in one place shared with the activation call
            // site.
            if (!rewardless && ObjectiveLockKey != null)
            {
                // Resolved only to address the progress message; the contribution itself needs no player.
                // Same resolution the speed hook above uses - top damager first, last damager as the
                // fallback, through TryGetPetOwnerOrAttacker so a kill landed by a combat pet still talks
                // to the pet's owner. A null result simply means nobody is told.
                var objectiveKiller = topDamager?.TryGetPetOwnerOrAttacker() as Player
                    ?? lastDamager?.TryGetPetOwnerOrAttacker() as Player;

                ContributeToObjectiveLock(objectiveKiller);
            }

            UpdateVital(Health, 0);

            if (topDamager != null)
            {
                KillerId = topDamager.Guid.Full;

                if (topDamager.IsPlayer && !rewardless)
                {
                    var topDamagerPlayer = topDamager.TryGetAttacker();

                    // A match objective is not a creature kill either (Docs/Pvp/ATTACK-DEFEND.md "Death").
                    if (topDamagerPlayer != null && !objectiveDeath)
                        topDamagerPlayer.CreatureKills = (topDamagerPlayer.CreatureKills ?? 0) + 1;
                }
            }

            CurrentMotionState = new Motion(MotionStance.NonCombat, MotionCommand.Ready);
            //IsMonster = false;

            PhysicsObj.StopCompletely(true);

            // broadcast death animation
            var motionDeath = new Motion(MotionStance.NonCombat, MotionCommand.Dead);
            var deathAnimLength = ExecuteMotion(motionDeath);

            // A Death emote can give items, XP or quest stamps; an ambush creature's never runs.
            if (!rewardless)
                EmoteManager.OnDeath(lastDamager);

            var dieChain = new ActionChain();

            // wait for death animation to finish
            //var deathAnimLength = DatManager.PortalDat.ReadFromDat<MotionTable>(MotionTableId).GetAnimationLength(MotionCommand.Dead);
            dieChain.AddDelaySeconds(deathAnimLength);

            dieChain.AddAction(this, () =>
            {
                // Suppressed corpse: no corpse, and therefore no GenerateTreasure. THE ONE call site, fed by
                // the ONE local decided at the top of this method, which ORs together the Threads pooled-loot
                // rule (the kill was banked above), the ML digsite rule (the encounter's chest is the
                // reward), the puzzle-gate ambush rule (a free summon pays nothing) and the Attack/Defend crystal
                // rule (a match objective is not a kill), and the World Events pooled-loot rule (the kill was banked
                // above). Destroy() still waits
                // out the death animation exactly as before.
                if (!suppressCorpse)
                    CreateCorpse(topDamager);

                Destroy();
            });

            dieChain.EnqueueChain();
        }

        /// <summary>
        /// Called when an admin player uses the /smite command
        /// to instantly kill a creature
        /// </summary>
        public void Smite(WorldObject smiter, bool useTakeDamage = false)
        {
            if (useTakeDamage)
            {
                // deal remaining damage
                TakeDamage(smiter, DamageType.Bludgeon, Health.Current);
            }
            else
            {
                OnDeath();
                var smiterInfo = new DamageHistoryInfo(smiter);
                Die(smiterInfo, smiterInfo);
            }
        }

        public void OnDeath()
        {
            OnDeath(null, DamageType.Undef);
        }

        /// <summary>
        /// Grants XP to players in damage history
        /// </summary>
        /// <summary>A contributor's share of the kill's XP and luminance: their damage over the credited total, clamped to 1. Pure.</summary>
        internal static float KillSharePercent(float damage, float creditedHealth) => Math.Min(damage / creditedHealth, 1.0f);

        public void OnDeath_GrantXP()
        {
            if (this is Player && PlayerKillerStatus == PlayerKillerStatus.PKLite)
                return;

            // Credited damage only: a NoKillCredit ally's hits (the Drift defense's striking knight) never cut a player's share.
            var totalHealth = DamageHistory.CreditedHealth;

            if (totalHealth == 0)
                return;

            // Aggregate damage per awarded player first, so a player and their own pet(s) count as a
            // single contributor. Otherwise the owner could collect XP on their own damage slice AND
            // each pet slice; combined with an unclamped ratio that lets the owner exceed 100%.
            // A fighting mule is the one exception: SplitKillXp diverts its slice to the mule (PayMuleSlices below).
            var split = SplitKillXp(DamageHistory.TotalDamage.Values);

            var damageByPlayer = split.Players;

            foreach (var kvp in damageByPlayer)
            {
                var playerDamager = kvp.Key;

                // Clamp to 1.0 so overkill / heal-during-fight (recorded damage exceeding max health)
                // can never award a single contributor more than 100% of the creature's XP.
                var damagePercent = KillSharePercent(kvp.Value, totalHealth);

                var totalXP = (XpOverride ?? 0) * damagePercent;

                var xpAward = (long)Math.Round(totalXP);
                playerDamager.EarnXP(xpAward, XpType.Kill);

                // handle luminance
                var lumAward = 0L;
                if (LuminanceAward != null)
                {
                    lumAward = (long)Math.Round(LuminanceAward.Value * damagePercent);
                    playerDamager.EarnLuminance(lumAward, XpType.Kill);
                }

                // Balance Trials recorder: the kill's rounded award, kept on the creature for the kill event that
                // TrialManager.OnTrialCreatureDied emits. The run's XP total comes from the grant site, not from here.
                if (P_TrialRep != null)
                    ACE.Server.BalanceTrials.TrialHooks.OnKillAward(this, playerDamager, xpAward, lumAward);
            }

            if (split.Mules.Count > 0)
                PayMuleSlices(split.Mules, XpOverride ?? 0, totalHealth, this is FightingMule, DamageHistory.LastDamager, (this as FightingMule)?.OwnerAccountId ?? 0, (this as FightingMule)?.P_PetOwner);
        }

        /// <summary>
        /// One kill's damage, split by who is paid: <see cref="Players"/> is each awarded player's total (their own damage plus their plain
        /// pets', folded in), <see cref="Mules"/> each fighting mule's slice, one per (owner, form). A mule is NEVER folded into its owner.
        /// </summary>
        internal readonly record struct KillXpSplit(Dictionary<Player, float> Players, List<(Player Owner, uint FormWcid, float Damage)> Mules);

        /// <summary>
        /// The pure half of OnDeath_GrantXP: who gets paid and on how much damage. A fighting mule's entry is diverted to
        /// <see cref="KillXpSplit.Mules"/> BEFORE the pet-into-owner fold; every other entry folds exactly as it always has (a Player entry
        /// is its own player, a pet entry folds into its live owner, anything else is paid to no one). A mule whose form cannot fight, or
        /// whose owner is gone, is diverted and dropped: it earns nothing and does not feed its owner's slice either.
        /// </summary>
        internal static KillXpSplit SplitKillXp(IEnumerable<DamageHistoryInfo> entries)
        {
            var players = new Dictionary<Player, float>();
            var mules = new List<(Player Owner, uint FormWcid, float Damage)>();

            foreach (var info in entries)
            {
                // a fighting mule is paid on its own, and is never folded into its owner's slice
                if (info.IsFightingMule)
                {
                    var muleOwner = info.MuleCanFight ? info.TryGetPetOwner() : null;

                    if (muleOwner != null)
                        AddMuleSlice(mules, muleOwner, info.MuleFormWcid, info.TotalDamage);

                    continue;
                }

                var damager = info.TryGetAttacker();

                var playerDamager = damager as Player;

                if (playerDamager == null && info.PetOwner != null)
                    playerDamager = info.TryGetPetOwner();

                if (playerDamager == null)
                    continue;

                if (players.TryGetValue(playerDamager, out var existing))
                    players[playerDamager] = existing + info.TotalDamage;
                else
                    players[playerDamager] = info.TotalDamage;
            }

            return new KillXpSplit(players, mules);
        }

        private static void AddMuleSlice(List<(Player Owner, uint FormWcid, float Damage)> mules, Player owner, uint formWcid, float damage)
        {
            for (var i = 0; i < mules.Count; i++)
            {
                if (ReferenceEquals(mules[i].Owner, owner) && mules[i].FormWcid == formWcid)
                {
                    mules[i] = (owner, formWcid, mules[i].Damage + damage);
                    return;
                }
            }

            mules.Add((owner, formWcid, damage));
        }

        /// <summary>
        /// Test seam for a mule's payout: (owner, form wcid, XP, count a monster kill). Production hands the award to the OWNER's own action
        /// queue, because the payout loop runs on the victim's landblock thread and the owner may be on another.
        /// </summary>
        internal static Action<Player, uint, long, bool> MuleXpPayout = (owner, formWcid, xp, monsterKill) =>
            owner.EnqueueAction(new ACE.Server.Entity.Actions.ActionEventDelegate(() => owner.EarnMuleXp(formWcid, xp, monsterKill)));

        /// <summary>
        /// Test seam: counts one DUEL kill for (owner, form wcid). Production hands it to the OWNER's own action queue (the payout loop runs on
        /// the victim's landblock thread), right behind the XP that <see cref="MuleXpPayout"/> queued for the same slice.
        /// </summary>
        internal static Action<Player, uint> MuleDuelKillPayout = (owner, formWcid) =>
            owner.EnqueueAction(new ACE.Server.Entity.Actions.ActionEventDelegate(() => owner.RecordMuleKill(formWcid, true)));

        /// <summary>
        /// Test seam: tells a slice's owner their duel payout was withheld by the pair cooldown (<see cref="MuleCombatText.DuelRewardWithheld"/>).
        /// Production hands the chat to the OWNER's own action queue, like the payouts.
        /// </summary>
        internal static Action<Player, string> MuleDuelWithheldNotice = (owner, text) =>
            owner.EnqueueAction(new ACE.Server.Entity.Actions.ActionEventDelegate(() => owner.SendMuleChat(text)));

        /// <summary>
        /// Test seam: pays the winner's owner the Marks of the Hopeslayer for one duel kill (<see cref="Player.EarnMuleKillMarks"/>).
        /// Production hands it to the OWNER's own action queue, like the other payouts.
        /// </summary>
        internal static Action<Player> MuleKillMarksPayout = owner =>
            owner.EnqueueAction(new ACE.Server.Entity.Actions.ActionEventDelegate(() => owner.EarnMuleKillMarks()));

        /// <summary>Test seam: tells the victim's owner their mule kill window began (<see cref="MuleKillText.DeathNotice"/>), on the owner's own queue.</summary>
        internal static Action<Player, string> MuleKillProtectionNotice = (owner, text) =>
            owner.EnqueueAction(new ACE.Server.Entity.Actions.ActionEventDelegate(() => owner.SendMuleChat(text)));

        internal static void ResetMuleXpSeams()
        {
            MuleKillMarksPayout = owner =>
                owner.EnqueueAction(new ACE.Server.Entity.Actions.ActionEventDelegate(() => owner.EarnMuleKillMarks()));

            MuleKillProtectionNotice = (owner, text) =>
                owner.EnqueueAction(new ACE.Server.Entity.Actions.ActionEventDelegate(() => owner.SendMuleChat(text)));

            MuleKillProtection.ResetForTests();
            MuleKillMarksLedger.ResetForTests();

            MuleDuelWithheldNotice = (owner, text) =>
                owner.EnqueueAction(new ACE.Server.Entity.Actions.ActionEventDelegate(() => owner.SendMuleChat(text)));

            MuleDuelCooldown.ResetForTests();

            MuleXpPayout = (owner, formWcid, xp, monsterKill) =>
                owner.EnqueueAction(new ACE.Server.Entity.Actions.ActionEventDelegate(() => owner.EarnMuleXp(formWcid, xp, monsterKill)));

            MuleDuelKillPayout = (owner, formWcid) =>
                owner.EnqueueAction(new ACE.Server.Entity.Actions.ActionEventDelegate(() => owner.RecordMuleKill(formWcid, true)));
        }

        /// <summary>
        /// Pays each fighting mule its damage share of the kill's XP, like a solo player: XP only, to the mule. There is no fellowship share,
        /// allegiance pass-up, luminance or skill XP, so this never reaches EarnXP. XP is the damage share. A monster kill (the stored MonsterKills counter, no longer a /top board
        /// since /top mule ranks level) is counted only for the mule that landed the killing blow, <paramref name="killer"/> (the victim's last damager), and never
        /// when the victim is itself a mule (that is a duel kill, counted right here for the same mule, once, through
        /// <see cref="MuleDuelKillPayout"/>).
        /// </summary>
        internal static void PayMuleSlices(List<(Player Owner, uint FormWcid, float Damage)> mules, int xpOverride, float totalHealth, bool victimIsMule, DamageHistoryInfo killer = null, uint victimAccountId = 0, Player victimOwner = null)
        {
            // a mule killed by ANOTHER account's mule starts the victim account's mule kill window, whether or not the pair cooldown withholds
            // the winner's reward below (the window is about the victim, the cooldown about the winner's payout)
            if (victimIsMule && killer != null && killer.IsFightingMule)
            {
                var killerAccount = killer.TryGetPetOwner()?.Account?.AccountId ?? 0;

                if (killerAccount != 0 && victimAccountId != 0 && killerAccount != victimAccountId && MuleKillProtection.Length() > TimeSpan.Zero)
                {
                    MuleKillProtection.ArmAfterMuleDeath(victimAccountId);

                    if (victimOwner != null)
                        MuleKillProtectionNotice(victimOwner, MuleKillText.DeathNotice(MuleKillProtection.Length()));
                }
            }

            // Duel pair cooldown (mule_duel_pair_cooldown_minutes): a duel payout between two accounts that are still on cooldown pays no XP
            // and counts no duel kill. Every slice of a mule victim is a duel-derived XP grant, so each is checked against its OWN pair
            // (its owner's account with the victim owner's account), and every slice that IS paid starts that pair's cooldown, the killing
            // blow or an assist alike (a withheld slice starts nothing). Two slices of one pair in the same kill (one owner, two forms)
            // are one payout between two accounts: the first claims, the second rides on that claim and is paid too.
            var withheld = new TimeSpan[mules.Count];

            if (victimIsMule)
            {
                var claimedThisKill = new HashSet<ulong>();

                for (var i = 0; i < mules.Count; i++)
                {
                    var sliceAccount = mules[i].Owner.Account?.AccountId ?? 0;

                    if (claimedThisKill.Contains(MuleDuelCooldown.KeyOf(sliceAccount, victimAccountId)))
                        continue;

                    withheld[i] = MuleDuelCooldown.TryClaim(sliceAccount, victimAccountId);

                    if (withheld[i] == TimeSpan.Zero)
                        claimedThisKill.Add(MuleDuelCooldown.KeyOf(sliceAccount, victimAccountId));
                }
            }

            for (var index = 0; index < mules.Count; index++)
            {
                var slice = mules[index];

                if (withheld[index] > TimeSpan.Zero)
                {
                    MuleDuelWithheldNotice(slice.Owner, MuleCombatText.DuelRewardWithheld(withheld[index].TotalMinutes));
                    continue;
                }

                var damagePercent = KillSharePercent(slice.Damage, totalHealth);

                var totalXP = xpOverride * damagePercent;

                var landedKillingBlow = killer != null && killer.IsFightingMule && killer.MuleFormWcid == slice.FormWcid
                    && ReferenceEquals(killer.TryGetPetOwner(), slice.Owner);

                // mule_xp_multiplier scales every mule XP award (monster kills and duel payouts alike) HERE, once, before rounding. Players' own
                // XP never passes through this method.
                MuleXpPayout(slice.Owner, slice.FormWcid, MuleXpRate.Scale(totalXP), !victimIsMule && landedKillingBlow);

                // a mule killed by ANOTHER player's mule is a duel kill, counted for the mule that landed the killing blow (and for no
                // monster kill above). XP was paid by the same damage-share rule just now, from the victim's own XpOverride
                // (FightingMule.ApplyLevel sets it from the curve row's KillXp). One kill, one payout: this is the only duel-kill call.
                if (victimIsMule && landedKillingBlow)
                {
                    MuleDuelKillPayout(slice.Owner, slice.FormWcid);
                    MuleKillMarksPayout(slice.Owner);
                }
            }
        }

        /// <summary>
        /// Handles the KillTask for a killed creature.
        /// </summary>
        /// <param name="isPrimarySlot">
        /// True only for the KillQuest call (PropertyString 45, slot 1). KillQuestCreatesRow (PropertyBool
        /// 9065) is a per-CREATURE property, not a per-slot one, so <see cref="ShouldBypassHasQuestGate"/>
        /// deliberately reads it only when this is true - see that method's doc comment for the incident
        /// (Menhir Drummer 1003262 + AunTumerokBountyCount on KillQuest2) that makes this matter.
        /// </param>
        public void OnDeath_HandleKillTask(string killQuest, bool isPrimarySlot)
        {
            /*var receivers = KillTask_GetEligibleReceivers(killQuest);

            foreach (var receiver in receivers)
            {
                var damager = receiver.Value.TryGetAttacker();

                var player = damager as Player;

                if (player == null && receiver.Value.PetOwner != null)
                    player = receiver.Value.TryGetPetOwner();

                if (player != null)
                    player.QuestManager.HandleKillTask(killQuest, this);
            }*/

            // new method

            // with full fellowship support and new config option for capping,
            // building a pre-flattened structure is no longer really necessary,
            // and we can do this more iteratively.

            // one caveat to do this, we need to keep track of player and summoning caps separately
            // this is to prevent ordering bugs, such as a player being processed after a summon,
            // and already being at the 1 cap for players

            var summon_credit_cap = (int)PropertyManager.GetLong("summoning_killtask_multicredit_cap").Item - 1;

            // Bluespire ladder (WaffleACE): the six rung-clear stamps, and ONLY those six, are allowed to
            // have their registry row CREATED by this kill instead of merely credited. See
            // BluespireLadderRewards.ShouldBootstrapClearRow for the bootstrap cycle that forces it - in
            // short, the ladder has no quest-giving NPC to arm the row, and arming it in content would be
            // the very row creation that pays the rung, so a pre-armed character would be paid on entry.
            //
            // The quest name is stripped of any @comment first, exactly as HasQuest and
            // KillTask_GetEligibleReceivers do, so an authored "Name@note" still matches the table.
            //
            // When this is false - which is every kill task in the game bar three bosses - every branch
            // below behaves exactly as it did before this line existed. The added cost is one dictionary
            // miss plus one PropertyManager read, in a method that already makes two of those.
            var ladderBootstrap = BluespireLadderRewards.ShouldBootstrapClearRow(
                QuestManager.GetQuestName(killQuest), BluespireLadder.Enabled);

            // WaffleACE fork (PropertyBool 9065, KillQuestCreatesRow): a general-purpose, per-creature version
            // of the same bootstrap bypass the Bluespire ladder's six rung names use above, for a kill task a
            // player can complete before its quest-giving NPC has armed the row (e.g. the Menhir Drummer:
            // Kanokeh arms BluespireMenhirDrummer with SetQuestCompletions at charge ACCEPTANCE, so a player
            // who kills it first holds no row yet). OR'd with ladderBootstrap (via ShouldBypassHasQuestGate)
            // so every branch below - the killer gate, the fellow gate, and TryHandleKillTask's own
            // bootstrapRow threading into QuestManager - shares one combined bypass instead of growing a
            // second parallel path. Absent or false (every creature in the game bar the ladder rungs and this
            // one) leaves every branch byte-identical to before this property existed. isPrimarySlot scopes
            // the per-creature flag to the KillQuest slot only - see ShouldBypassHasQuestGate.
            var killQuestCreatesRow = ShouldBypassHasQuestGate(ladderBootstrap, KillQuestCreatesRow, isPrimarySlot);

            var playerCredits = new Dictionary<ObjectGuid, int>();
            var summonCredits = new Dictionary<ObjectGuid, int>();

            // this option isn't really needed anymore, but keeping it around for compatibility
            // it is now synonymous with summoning_killtask_multicredit_cap <= 1
            if (!PropertyManager.GetBool("allow_summoning_killtask_multicredit").Item)
                summon_credit_cap = 0;

            foreach (var kvp in DamageHistory.TotalDamage)
            {
                if (kvp.Value.TotalDamage <= 0)
                    continue;

                var damager = kvp.Value.TryGetAttacker();

                var combatPet = false;

                var playerDamager = damager as Player;

                if (playerDamager == null && kvp.Value.PetOwner != null)
                {
                    playerDamager = kvp.Value.TryGetPetOwner();
                    combatPet = true;
                }

                if (playerDamager == null)
                    continue;

                var killTaskCredits = combatPet ? summonCredits : playerCredits;

                var cap = combatPet ? summon_credit_cap : 1;

                if (cap <= 0)
                {
                    // handle special case: use playerCredits
                    killTaskCredits = playerCredits;
                    cap = 1;
                }

                // killQuestCreatesRow (ladderBootstrap OR the per-creature KillQuestCreatesRow flag)
                // short-circuits the HasQuest gate for a bootstrap-eligible kill, and for nothing else. It
                // deliberately also short-circuits the fellow_kt_killer branch below: that option asks "did
                // the killer hold the kill task before passing it on", and under bootstrap the answer is yes
                // by construction, because this same kill creates the killer's row.
                if (killQuestCreatesRow || playerDamager.QuestManager.HasQuest(killQuest))
                {
                    TryHandleKillTask(playerDamager, killQuest, killTaskCredits, cap, killQuestCreatesRow);
                }
                // check option that requires killer to have killtask to pass to fellows
                else if (!PropertyManager.GetBool("fellow_kt_killer").Item)
                {
                    continue;
                }

                if (playerDamager.Fellowship == null)
                    continue;

                // share with fellows in kill task range
                var fellows = playerDamager.Fellowship.WithinRange(playerDamager);

                foreach (var fellow in fellows)
                {
                    // The SECOND half of the bootstrap, and the half that makes a group clear a group clear:
                    // on a first clear no fellow holds the row either, so gating them on HasQuest would credit
                    // the damagers and silently drop everybody else. The qualification rule is unchanged -
                    // Fellowship.WithinRange, which is instance-aware and indoors-aware, the same rule kill XP
                    // uses.
                    if (killQuestCreatesRow || fellow.QuestManager.HasQuest(killQuest))
                        TryHandleKillTask(fellow, killQuest, killTaskCredits, cap, killQuestCreatesRow);
                }
            }
        }

        /// <summary>
        /// Hands this death to every player who earned kill credit for it, for the Quest Tracker's kill detectors. Each recipient is
        /// ticked by its own landblock group, so the write is queued onto that player's action queue with the wcid captured: neither this
        /// creature nor a WorldObject crosses threads. A recipient whose primary guide has no kill step for this wcid is not queued.
        /// </summary>
        private void OnDeath_QuestTrackerKill()
        {
            var wcid = WeenieClassId;

            if (!QuestGuideCatalog.Current.HasKillDetector(wcid))
                return;

            var damagers = new List<(Player Player, float TotalDamage)>();

            foreach (var kvp in DamageHistory.TotalDamage)
            {
                var player = kvp.Value.TryGetAttacker() as Player;

                if (player == null && kvp.Value.PetOwner != null)
                    player = kvp.Value.TryGetPetOwner();

                damagers.Add((player, kvp.Value.TotalDamage));
            }

            var recipients = KillCreditRecipients.Resolve(damagers, p => p.Fellowship?.WithinRange(p));
            var id = (int)wcid;

            foreach (var recipient in recipients)
            {
                var player = recipient;

                if (!player.QuestTrackerWatchesKill(id))
                    continue;

                player.EnqueueAction(new ActionEventDelegate(() => player.OnQuestTrackerKill(id)));
            }
        }

        /// <summary>
        /// True when a kill task's slot may bypass the ordinary HasQuest gate and CREATE the registry row
        /// instead of only crediting one that already exists. Pure, so the combination is unit testable
        /// without a live Creature/Player (see KillQuestCreatesRowTests).
        ///
        /// <paramref name="ladderBootstrap"/> is already quest-name-scoped by the caller
        /// (BluespireLadderRewards.ShouldBootstrapClearRow keys off the specific quest name passed for THIS
        /// slot), so it applies here regardless of slot.
        ///
        /// <paramref name="creatureKillQuestCreatesRow"/> (PropertyBool 9065, KillQuestCreatesRow) is a
        /// per-CREATURE flag, not a per-slot one - the same GetProperty read is returned for KillQuest,
        /// KillQuest2 and KillQuest3 alike. It is deliberately read only when <paramref name="isPrimarySlot"/>
        /// is true (the KillQuest slot, PropertyString 45). Real incident this closes (2026-09-25): the
        /// Menhir Drummer (1003262) carries this flag true for its own BluespireMenhirDrummer bootstrap in
        /// KillQuest, and also briefly carried an unrelated quest, 'AunTumerokBountyCount', in KillQuest2
        /// (Content/sql/patches/marae_lassel_killquest_auntumerok.sql) - because the old code OR'd the flag
        /// into every slot equally, that second tag let the same kill bootstrap Hea Piritaha's 50-kill bounty
        /// row for any killer, skipping her HasQuest gate entirely. KillQuest2/KillQuest3 must stay
        /// HasQuest-gated regardless of what the creature's own flag says, so a future re-tag of slot 2 or 3
        /// for an unrelated quest can never inherit a bypass authored for slot 1.
        /// </summary>
        public static bool ShouldBypassHasQuestGate(bool ladderBootstrap, bool creatureKillQuestCreatesRow, bool isPrimarySlot)
        {
            return ladderBootstrap || (isPrimarySlot && creatureKillQuestCreatesRow);
        }

        /// <param name="bootstrapRow">
        /// Bluespire ladder (WaffleACE): let this kill CREATE the player's registry row rather than only
        /// credit an existing one. Threaded through from OnDeath_HandleKillTask's single ladder test so the
        /// discriminator lives in exactly one place; every other caller gets the default and the historic
        /// behaviour.
        /// </param>
        public bool TryHandleKillTask(Player player, string killTask, Dictionary<ObjectGuid, int> killTaskCredits, int cap, bool bootstrapRow = false)
        {
            if (killTaskCredits.TryGetValue(player.Guid, out var currentCredits))
            {
                if (currentCredits >= cap)
                    return false;

                killTaskCredits[player.Guid]++;
            }
            else
                killTaskCredits[player.Guid] = 1;

            player.QuestManager.HandleKillTask(killTask, this, bootstrapRow);

            return true;
        }

        /// <summary>
        /// Returns a flattened structure of eligible Players, Fellows, and CombatPets
        /// </summary>
        public Dictionary<ObjectGuid, DamageHistoryInfo> KillTask_GetEligibleReceivers(string killQuest)
        {
            // http://acpedia.org/wiki/Announcements_-_2012/12_-_A_Growing_Twilight#Release_Notes

            var questName = QuestManager.GetQuestName(killQuest);

            // we are using DamageHistoryInfo here, instead of Creature or WorldObjectInfo
            // WeakReference<CombatPet> may be null for expired CombatPets, but we still need the WeakReference<PetOwner> references

            var receivers = new Dictionary<ObjectGuid, DamageHistoryInfo>();

            foreach (var kvp in DamageHistory.TotalDamage)
            {
                if (kvp.Value.TotalDamage <= 0)
                    continue;

                var damager = kvp.Value.TryGetAttacker();

                var playerDamager = damager as Player;

                if (playerDamager == null && kvp.Value.PetOwner != null)
                {
                    // handle combat pets
                    playerDamager = kvp.Value.TryGetPetOwner();

                    if (playerDamager != null && playerDamager.QuestManager.HasQuest(questName))
                    {
                        // only add combat pet to eligible receivers if player has quest, and allow_summoning_killtask_multicredit = true (default, retail)
                        if (DamageHistory.HasDamager(playerDamager, true) && PropertyManager.GetBool("allow_summoning_killtask_multicredit").Item)
                            receivers[kvp.Value.Guid] = kvp.Value;  // add CombatPet
                        else
                            receivers[playerDamager.Guid] = new DamageHistoryInfo(playerDamager);   // add dummy profile for PetOwner
                    }

                    // regardless if combat pet is eligible, we still want to continue traversing to the pet owner, and possibly fellows

                    // in a scenario where combat pet does 100% damage:

                    // - regardless if allow_summoning_killtask_multicredit is enabled/disabled, it should continue traversing into pet owner and possibly their fellows

                    // - if pet owner doesn't have kill task, and fellow_kt_killer=false, any fellows with the task should still receive 1 credit
                }

                if (playerDamager == null)
                    continue;

                // factors:
                // - has quest
                // - is killer (last damager, top damager, or any damager? in current context, considering it to be any damager)
                // - has fellowship
                // - server option: fellow_kt_killer
                // - is within Fellowship.GetDistanceScalar range of the killer (same rule kill XP/luminance uses)

                if (playerDamager.QuestManager.HasQuest(questName))
                {
                    // just add a fake DamageHistoryInfo for reference
                    receivers[playerDamager.Guid] = new DamageHistoryInfo(playerDamager);
                }
                else if (PropertyManager.GetBool("fellow_kt_killer").Item)
                {
                    // if this option is enabled (retail default), the killer is required to have kill task
                    // for it to share with fellowship
                    continue;
                }

                // we want to add fellowship members in a flattened structure
                // in this inner loop, instead of the outer loop

                // scenarios:

                // i am a summoner in a fellowship with 1 other player
                // we both have a killtask

                // - my combatpet does 100% damage to the monster
                // result: i get 1 killtask credit, and my fellow gets 1 killtask credit

                // - my combatpet does 50% damage to monster, and i do 50% damage
                // result: i get 2 killtask credits (1 if allow_summoning_killtask_multicredit server option is disabled), and my fellow gets 1 killtask credit
                // after update should be 2/2, instead of 2/1

                // - my combatpet does 33% damage to monster, i do 33% damage, and fellow does 33% damage
                // result: same as previous scenario
                // after update should be 2/2, instead of 2/1 again

                // 2 players not in a fellowship both have a killtask
                // they each do 50% damage to monster

                // result: both players receive killtask credit

                if (playerDamager.Fellowship == null)
                    continue;

                // share with fellows in kill task range
                var fellows = playerDamager.Fellowship.WithinRange(playerDamager);

                foreach (var fellow in fellows)
                {
                    if (fellow.QuestManager.HasQuest(questName))
                        receivers[fellow.Guid] = new DamageHistoryInfo(fellow);
                }
            }
            return receivers;
        }

        /// <summary>
        /// Create a corpse for both creatures and players currently
        /// </summary>
        protected void CreateCorpse(DamageHistoryInfo killer, bool hadVitae = false)
        {
            // A World Events boss, warlord, or creature of a run latched with corpses ON never takes the ground drop: its loot is
            // meant to sit in a corpse, so it falls through to the real corpse below. The Olthoi early return stays ahead of that
            // override, so an Olthoi kill of such a creature behaves exactly as before. Everything else is unchanged.
            if (NoCorpse)
            {
                if (killer != null && killer.IsOlthoiPlayer) return;

                if (!ACE.Server.WorldEvents.WorldEventHooks.RequiresCorpse(this))
                {
                    var loot = GenerateTreasure(killer, null);

                    DropLootInWorld(loot, Location, Guid);
                    return;
                }
            }

            var cachedWeenie = DatabaseManager.World.GetCachedWeenie("corpse");

            var corpse = WorldObjectFactory.CreateNewWorldObject(cachedWeenie) as Corpse;

            var prefix = "Corpse";

            if (TreasureCorpse)
            {
                // Hardcoded values from PCAPs of Treasure Pile Corpses, everything else lines up exactly with existing corpse weenie
                corpse.SetupTableId  = 0x02000EC4;
                corpse.MotionTableId = 0x0900019B;
                corpse.SoundTableId  = 0x200000C2;
                corpse.ObjScale      = 0.4f;

                prefix = "Treasure";
            }
            else
            {
                corpse.SetupTableId = SetupTableId;
                corpse.MotionTableId = MotionTableId;
                //corpse.SoundTableId = SoundTableId; // Do not change sound table for corpses
                corpse.PaletteBaseDID = PaletteBaseDID;
                corpse.ClothingBase = ClothingBase;
                corpse.PhysicsTableId = PhysicsTableId;

                if (ObjScale.HasValue)
                    corpse.ObjScale = ObjScale;
                if (PaletteTemplate.HasValue)
                    corpse.PaletteTemplate = PaletteTemplate;
                if (Shade.HasValue)
                    corpse.Shade = Shade;
                //if (Translucency.HasValue) // Shadows have Translucency but their corpses do not, videographic evidence can be found on YouTube.
                //corpse.Translucency = Translucency;


                // Pull and save objdesc for correct corpse apperance at time of death
                var objDesc = CalculateObjDesc();

                corpse.Biota.PropertiesAnimPart = objDesc.AnimPartChanges.Clone(corpse.BiotaDatabaseLock);

                corpse.Biota.PropertiesPalette = objDesc.SubPalettes.Clone(corpse.BiotaDatabaseLock);

                corpse.Biota.PropertiesTextureMap = objDesc.TextureChanges.Clone(corpse.BiotaDatabaseLock);
            }

            // use the physics location for accuracy,
            // especially while jumping
            //
            // Held in a local as well as assigned, purely so the ML Treasure Hunt gate further down can read
            // the landblock and realm off it without going back through WorldObject.Location - that getter is
            // GetPosition(PositionType.Location), two dictionary probes, and it would run on EVERY creature
            // death server-wide. See the drop hook's comment below.
            var corpseLocation = PhysicsObj.Position.ACEPosition(PhysicsObj.CurInstance);

            corpse.Location = corpseLocation;

            corpse.VictimId = Guid.Full;
            corpse.Name = $"{prefix} of {Name}";

            // set 'killed by' for looting rights
            var killerName = "misadventure";
            if (killer != null)
            {
                if (!(Generator != null && Generator.Guid == killer.Guid) && Guid != killer.Guid)
                {
                    var corpseKillerName = CorpseKillerName(killer);

                    if (!string.IsNullOrWhiteSpace(corpseKillerName))
                        killerName = corpseKillerName;

                    corpse.KillerId = killer.Guid.Full;

                    if (killer.PetOwner != null)
                    {
                        var petOwner = killer.TryGetPetOwner();
                        if (petOwner != null)
                            corpse.KillerId = petOwner.Guid.Full;
                    }
                }
            }

            corpse.LongDesc = $"Killed by {killerName}.";

            bool saveCorpse = false;

            var player = this as Player;

            // Rare/treasure-map eligibility only (set below in the monster branch via
            // DamageHistoryInfo.ResolvePetOwnerAsKiller); declared here so TryGenerateRare below can reach it
            // regardless of branch. Unused, and left as the raw killer, on the player-death branch - that
            // branch's behavior is unchanged.
            var lootKiller = killer;

            if (player != null)
            {
                corpse.SetPosition(PositionType.Location, corpse.Location);

                var killerIsOlthoiPlayer = killer != null && killer.IsOlthoiPlayer;
                var killerIsPkPlayer = killer != null && killer.IsPlayer && killer.Guid != Guid;

                //var dropped = killer != null && killer.IsOlthoiPlayer ? player.CalculateDeathItems_Olthoi(corpse, hadVitae) : player.CalculateDeathItems(corpse);

                if (killerIsOlthoiPlayer || player.IsOlthoiPlayer)
                {
                    var dropped = player.CalculateDeathItems_Olthoi(corpse, hadVitae, killerIsOlthoiPlayer, killerIsPkPlayer);

                    foreach (var wo in dropped)
                        DoCantripLogging(killer, wo);

                    corpse.RecalculateDecayTime(player);

                    if (dropped.Count > 0)
                        saveCorpse = true;

                    corpse.PkLevel = PKLevel.PK;
                }
                else
                {
                    var dropped = player.CalculateDeathItems(corpse);

                    corpse.RecalculateDecayTime(player);

                    if (dropped.Count > 0)
                        saveCorpse = true;

                    if ((player.Location.Cell & 0xFFFF) < 0x100)
                    {
                        player.SetPosition(PositionType.LastOutsideDeath, new Position(corpse.Location));
                        player.Session.Network.EnqueueSend(new GameMessagePrivateUpdatePosition(player, PositionType.LastOutsideDeath, corpse.Location));

                        if (dropped.Count > 0)
                            player.Session.Network.EnqueueSend(new GameMessageSystemChat($"Your corpse is located at ({corpse.Location.GetMapCoordStr()}).", ChatMessageType.Broadcast));
                    }

                    var isPKdeath = player.IsPKDeath(killer);
                    var isPKLdeath = player.IsPKLiteDeath(killer);

                    if (isPKdeath)
                        corpse.PkLevel = PKLevel.PK;

                    if (!isPKdeath && !isPKLdeath)
                    {
                        var miserAug = player.AugmentationLessDeathItemLoss * 5;
                        if (miserAug > 0)
                            player.Session.Network.EnqueueSend(new GameMessageSystemChat($"Your augmentation has reduced the number of items you can lose by {miserAug}!", ChatMessageType.Broadcast));
                    }

                    if (dropped.Count == 0 && !isPKLdeath)
                        player.Session.Network.EnqueueSend(new GameMessageSystemChat($"You have retained all your items. You do not need to recover your corpse!", ChatMessageType.Broadcast));
                }
            }
            else
            {
                corpse.IsMonster = true;

                // Rare/treasure-map eligibility only: a kill landed by a player's CombatPet is eligible
                // exactly as if the owner had made the kill (DamageHistoryInfo.ResolvePetOwnerAsKiller).
                // GenerateTreasure/GenerateTreasure_Olthoi just below, and everything else in this method,
                // still read the raw killer - only the gate, TryGenerateRare and TryDropTreasureMap use this.
                lootKiller = DamageHistoryInfo.ResolvePetOwnerAsKiller(killer);

                // Anything a full corpse refuses comes back here and is placed in the world beside the corpse
                // (the same placement the NoCorpse path uses) instead of being left as an object that is in no
                // container and not in the world. That ground drop deliberately skips the corpse's killer-only
                // looting window: a full corpse is very rare and the alternative is losing the item.
                var overflow = (killer == null || !killer.IsOlthoiPlayer)
                    ? GenerateTreasure(killer, corpse)
                    : GenerateTreasure_Olthoi(killer, corpse);

                if (overflow.Count > 0)
                {
                    log.Warn($"[LOOT][OVERFLOW] corpse of {Name} (wcid {WeenieClassId}, {Guid}) is full: dropping {overflow.Count} refused item(s) on the ground: {string.Join(", ", overflow.Select(i => $"{i.Name} ({i.Guid})"))}");
                    DropLootInWorld(overflow, corpseLocation, Guid);
                }

                // ML Treasure Hunt (WaffleACE): a creature killed by a player on Marae Lassel rarely leaves a
                // treasure map on its corpse (Docs/Marae-Lassel/TREASURE-HUNT-PLAN.md section 6 "Drop", step 7).
                //
                // Beside GenerateTreasure in CreateCorpse, NOT in OnDeath, exactly as the plan specifies: the
                // map is loot, and CreateCorpse is the only path that owns a corpse to put loot in. Two of the
                // hook's required exclusions then come free from this position rather than from a check -
                // the enclosing else branch is the `player == null` branch, so a player death can never reach
                // here, and the NoCorpse early-return at the top of this method means a corpse-less creature
                // never reaches here either (the one exception is a World Events boss, warlord or corpses-ON creature whose
                // weenie carries NoCorpse: CreateCorpse deliberately gives it a real corpse, so it can reach this hook).
                //
                // THIS RUNS FOR EVERY CREATURE DEATH ON EVERY LANDBLOCK, FOREVER, ON THE TICK PATH. The entire
                // cost it adds to a kill that is NOT on Marae Lassel is the three lines below:
                //   - corpseLocation.LandblockId.Landblock: a struct field read (Position.landblockId, already
                //     populated, so the Raw == 0 fallback never runs) plus a shift and a mask;
                //   - corpseLocation.RealmID: Position.ParseInstanceID over the uint Instance field, a shift
                //     and two masks;
                //   - IsMaraeLassel: one comparison to reject a non-realm-1 death outright, and on realm 1 only
                //     a further shift, two masks and four range comparisons (MlTreasureLandblock.cs:26-30).
                // No allocation, no dictionary lookup, no property-table read, no PropertyManager read and no
                // RNG draw. All of those live behind this predicate inside MlTreasureDrop, which a non-ML
                // death never enters at all. Reading corpse.Location instead of the local would have added two
                // dictionary probes per death (WorldObject_Properties.cs:769), which is why the local exists.
                var corpseLandblock = corpseLocation.LandblockId.Landblock;
                var corpseRealm = corpseLocation.RealmID;

                if (MlTreasureLandblock.IsMaraeLassel(corpseLandblock, corpseRealm))
                {
                    MlTreasureDrop.TryDropTreasureMap(corpse, lootKiller, corpseLandblock, corpseRealm, Level ?? 0);

                    // ML Treasure Hunt step 11: a dug-up Aun Relaria pays its CAP trophy the first time a given
                    // character's dig is killed, and a repeat payout (ML Doubloons plus a low-chance permanent aura)
                    // after that. The credited player is the DIGGER, recorded on the boss at spawn - not the top
                    // damager. lootKiller only picks the route: the corpse when the digger is the loot killer,
                    // otherwise the digger's own inventory (a corpse keyed to someone else is one they cannot
                    // loot). A boss with no recorded or no online digger pays nothing; who the top damager was never gates payment, so a monster, an ownerless pet or an Olthoi player as top damager still pays the digger by inventory. Inside the same realm/box
                    // gate as the map drop, so a death anywhere else never enters the file; the first read is the
                    // 9066 marker only the dig spawn stamps. There is still never a second trophy and the boss
                    // weenie still carries no DeathTreasureType or create-list rows - XP and luminance still come
                    // from its XpOverride/LuminanceAward via the ordinary death path.
                    MlRelariaTrophy.TryDropTrophy(this, corpse, lootKiller);
                }

                // The rule itself lives in Creature_LootRolls.ResolveCanGenerateRare so the Threads pooled model
                // (ThreadLootPool.BankKill) applies the identical eligibility at kill time. The write pattern here is
                // the original one, exactly: a non-candidate killer clears the flag, a qualifying player killer sets
                // it, and a player killer that does not qualify writes nothing. Passing current: false makes the
                // rule return true only when that player killer qualifies. lootKiller (not killer) so a CombatPet's
                // kill reads as its owner's here, same as TryGenerateRare and TryDropTreasureMap below.
                if (!(lootKiller != null && lootKiller.IsPlayer && !lootKiller.IsOlthoiPlayer))
                    CanGenerateRare = false;
                else if (ResolveCanGenerateRare(false, LootGateLevelFor(LootGateLevel, Level), true, true, false, () => lootKiller.TryGetAttacker()?.Level))
                    CanGenerateRare = true;
            }

            corpse.RemoveProperty(PropertyInt.Value);

            if (CanGenerateRare && killer != null)
                corpse.TryGenerateRare(lootKiller);

            // Pinnacle (WaffleACE): a kept head corpse is empty, and an empty corpse rots in 15 s; it stays until the copy unloads
            if (PinnacleCorpseKept)
                corpse.TimeToRot = -1;

            corpse.InitPhysicsObj();

            // persist the original creature velocity (only used for falling) to corpse
            corpse.PhysicsObj.Velocity = PhysicsObj.Velocity;

            corpse.EnterWorld();

            if (player != null)
            {
                if (corpse.PhysicsObj == null || corpse.PhysicsObj.Position == null)
                    log.InfoFormat("[CORPSE] {0}'s corpse (0x{1}) failed to spawn! Tried at {2}", Name, corpse.Guid, player.Location.ToLOCString());
                else
                    log.InfoFormat("[CORPSE] {0}'s corpse (0x{1}) is located at {2}", Name, corpse.Guid, corpse.PhysicsObj.Position);
            }

            if (saveCorpse)
            {
                corpse.SaveBiotaToDatabase();

                foreach (var item in corpse.Inventory.Values)
                    item.SaveBiotaToDatabase();
            }
        }

        public bool CanGenerateRare
        {
            get => GetProperty(PropertyBool.CanGenerateRare) ?? false;
            set { if (!value) RemoveProperty(PropertyBool.CanGenerateRare); else SetProperty(PropertyBool.CanGenerateRare, value); }
        }

        /// <summary>
        /// What a dying creature moves to its corpse from what it carries and wears: an item whose DestinationType carries <paramref name="dropFlags"/>
        /// and that is not Bonded Destroy. GenerateTreasure's own selection, a function of the creature so a test runs it without a live world.
        /// </summary>
        internal static List<WorldObject> WieldedTreasureToDrop(Creature creature, DestinationType dropFlags)
        {
            return creature.Inventory.Values.Concat(creature.EquippedObjects.Values).Where(i => (i.DestinationType & dropFlags) != 0 && i.Bonded != BondedStatus.Destroy).ToList();
        }

        /// <summary>
        /// Transfers generated treasure from creature to corpse. Returns the items that must be placed in the
        /// world instead: every item when corpse is null, otherwise only the items a full corpse refused.
        /// </summary>
        private List<WorldObject> GenerateTreasure(DamageHistoryInfo killer, Corpse corpse)
        {
            var droppedItems = new List<WorldObject>();

            // create death treasure from loot generation factory
            if (DeathTreasure != null)
            {
                List<WorldObject> items = RollDeathTreasureItems(DeathTreasure);
                foreach (WorldObject wo in items)
                {
                    AddToCorpseOrCollect(corpse, wo, droppedItems);

                    DoCantripLogging(killer, wo);
                }

                // Thread Shrine loot blessing, corpse model (pooled loot off): extra DeathTreasure rolls from the killer's
                // blessing (Docs/Threads/ENCOUNTERS.md "Shrine"). 0 with no draw for every creature no run owns and every
                // killer without a blessing. Exactly like the roll above: an item a full corpse refuses is collected and
                // dropped on the ground beside it by CreateCorpse.
                var extraRolls = ACE.Server.ThreadDungeons.ThreadLootPool.CorpseExtraRolls(P_DungeonRun, GetProperty(PropertyInt.ThreadDungeonRunId), killer);

                for (var extra = 0; extra < extraRolls; extra++)
                {
                    foreach (var wo in RollDeathTreasureItems(DeathTreasure))
                    {
                        AddToCorpseOrCollect(corpse, wo, droppedItems);

                        DoCantripLogging(killer, wo);
                    }
                }
            }

            // move wielded treasure over, which also should include Wielded objects not marked for destroy on death.
            // allow server operators to configure this behavior due to errors in createlist post 16py data
            var dropFlags = PropertyManager.GetBool("creatures_drop_createlist_wield").Item ? DestinationType.WieldTreasure : DestinationType.Treasure;

            foreach (var item in WieldedTreasureToDrop(this, dropFlags))
            {
                if (TryDequipObjectWithBroadcasting(item.Guid, out var wo, out var wieldedLocation))
                    EnqueueBroadcast(new GameMessagePublicUpdateInstanceID(item, PropertyInstanceId.Wielder, ObjectGuid.Invalid));

                // WaffleACE fork: undo a runtime-only scale (World Events boss scale) before the item can be
                // looted, so it does not keep the boss's size. No-op for every unscaled creature.
                RestoreRuntimeItemScale(item);

                // A wielded item may be unique or quest-bound, so a refusal never destroys it: it is dropped.
                // The helper returns false (and collects the item) for a null corpse too, so a true result means
                // the item is in the corpse and the broadcast is correct.
                var took = AddToCorpseOrCollect(corpse, item, droppedItems);

                if (took)
                    EnqueueBroadcast(new GameMessagePublicUpdateInstanceID(item, PropertyInstanceId.Container, corpse.Guid), new GameMessagePickupEvent(item));
            }

            // contain and non-wielded treasure create
            if (Biota.PropertiesCreateList != null)
            {
                var createList = Biota.PropertiesCreateList.Where(i => (i.DestinationType & DestinationType.Contain) != 0 ||
                                (i.DestinationType & DestinationType.Treasure) != 0 && (i.DestinationType & DestinationType.Wield) == 0).ToList();

                var selected = CreateListSelect(createList);

                foreach (var item in selected)
                {
                    var wo = WorldObjectFactory.CreateNewWorldObject(item);

                    if (wo != null)
                    {
                        AddToCorpseOrCollect(corpse, wo, droppedItems);
                    }
                }
            }

            // Threads (WaffleACE): salvage affinity. A gem carrying one of the affinity modifiers
            // gives every creature in its run a per-KILL chance to leave one extra ordinary item made of that
            // material, which the player salvages themselves. Per kill rather than per rolled item, so the
            // magnitude the gem advertises is the observed rate and stays orthogonal to lootQuantityMult.
            //
            // Guarded on the SAME two keys as the run's death hook (Creature_Death.cs:158): the in-memory
            // back-reference AND the persisted stamp, so a creature left over from a dead run is inert.
            //
            // ThreadSafeRandom, never the gem's seeded Random - the population plan must stay bit-identical
            // to a gem with no affinity modifier, and there is a determinism test that says so.
            if (P_DungeonRun != null && GetProperty(PropertyInt.ThreadDungeonRunId) != null && P_DungeonSalvageAffinities != null)
            {
                // A run creature always leaves a corpse (ThreadDungeonSpawner clears NoCorpse), but the
                // dropped-items branch is handled anyway rather than assumed away.
                // The draws and creates are Creature_LootRolls.RollSalvageAffinityItems, shared with the pooled
                // model. It draws and creates in the same order this loop did; adding to the corpse afterwards
                // consumes no random draw and no guid, so the outcome is unchanged.
                foreach (var wo in RollSalvageAffinityItems(P_DungeonSalvageAffinities, DeathTreasure?.Tier ?? 1))
                {
                    AddToCorpseOrCollect(corpse, wo, droppedItems);
                }
            }

            return droppedItems;
        }

        /// <summary>
        /// Adds an item to the corpse. Returns true when the corpse took it. When there is no corpse, or the corpse
        /// is full and refuses it, the item is appended to <paramref name="refused"/> so the caller can place it in
        /// the world, and false is returned. This is the ONLY way GenerateTreasure adds to a corpse, so a refusal
        /// can never be ignored.
        /// </summary>
        internal static bool AddToCorpseOrCollect(Container corpse, WorldObject item, List<WorldObject> refused)
        {
            if (corpse != null && corpse.TryAddToInventory(item))
                return true;

            refused.Add(item);
            return false;
        }

        /// <summary>
        /// Places loot in the world at a position: used when there is no corpse, and for items a full corpse refused.
        /// An item the landblock will not take is destroyed (logged) rather than left in no container and not in the world.
        /// </summary>
        internal static bool DropLootInWorld(IEnumerable<WorldObject> loot, Position at, ObjectGuid generatorGuid)
        {
            var allPlaced = true;

            foreach (var item in loot)
            {
                if (!string.IsNullOrEmpty(item.Quest)) // if the item has a Quest string, make the creature a "generator" of the item so that the pickup action applies the quest.
                    item.GeneratorId = generatorGuid.Full;
                item.Location = new Position(at);

                if (!LandblockManager.AddObject(item))
                {
                    log.Warn($"[LOOT][OVERFLOW] landblock refused dropped item {item.Name} ({item.Guid}) at {at.ToLOCString()}; destroying it");
                    item.Destroy();
                    allPlaced = false;
                }
            }

            return allPlaced;
        }

        /// <summary>
        /// Generates random amounts of slag on a corpse
        /// when an OlthoiPlayer is the killer
        /// </summary>
        private List<WorldObject> GenerateTreasure_Olthoi(DamageHistoryInfo killer, Corpse corpse)
        {
            var refused = new List<WorldObject>();

            if (DeathTreasure == null) return refused;

            var slag = LootGenerationFactory.RollSlag(DeathTreasure);

            if (slag == null) return refused;

            AddToCorpseOrCollect(corpse, slag, refused);

            return refused;
        }

        public void DoCantripLogging(DamageHistoryInfo killer, WorldObject wo)
        {
            var epicCantrips = wo.EpicCantrips;
            var legendaryCantrips = wo.LegendaryCantrips;

            if (epicCantrips.Count > 0 && log.IsDebugEnabled)
                log.Debug($"[LOOT][EPIC] {Name} ({Guid}) generated item with {epicCantrips.Count} epic{(epicCantrips.Count > 1 ? "s" : "")} - {wo.Name} ({wo.Guid}) - {GetSpellList(epicCantrips)} - killed by {killer?.Name} ({killer?.Guid})");

            if (legendaryCantrips.Count > 0 && log.IsDebugEnabled)
                log.Debug($"[LOOT][LEGENDARY] {Name} ({Guid}) generated item with {legendaryCantrips.Count} legendar{(legendaryCantrips.Count > 1 ? "ies" : "y")} - {wo.Name} ({wo.Guid}) - {GetSpellList(legendaryCantrips)} - killed by {killer?.Name} ({killer?.Guid})");
        }

        public static string GetSpellList(Dictionary<int, float> spellTable)
        {
            var spells = new List<Server.Entity.Spell>();

            foreach (var kvp in spellTable)
                spells.Add(new Server.Entity.Spell(kvp.Key, false));

            return string.Join(", ", spells.Select(i => i.Name));
        }

        public bool IsOnNoDeathXPLandblock => Location != null ? NoDeathXP_Landblocks.Contains(Location.LandblockId.Landblock) : false;

        /// <summary>
        /// A list of landblocks the player gains no xp from creature kills
        /// </summary>
        public static HashSet<ushort> NoDeathXP_Landblocks = new HashSet<ushort>()
        {
            0x00B0,     // Colosseum Arena One
            0x00B1,     // Colosseum Arena Two
            0x00B2,     // Colosseum Arena Three
            0x00B3,     // Colosseum Arena Four
            0x00B4,     // Colosseum Arena Five
            0x5960,     // Gauntlet Arena One (Celestial Hand)
            0x5961,     // Gauntlet Arena Two (Celestial Hand)
            0x5962,     // Gauntlet Arena One (Eldritch Web)
            0x5963,     // Gauntlet Arena Two (Eldritch Web)
            0x5964,     // Gauntlet Arena One (Radiant Blood)
            0x5965,     // Gauntlet Arena Two (Radiant Blood)
            0x596B,     // Gauntlet Staging Area (All Societies)
        };
    }
}
