using System;
using System.Collections.Generic;

using ACE.Common;
using ACE.Database;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// The summoner-side half of the fighting mule (Docs/MuleVendor/2026-12-17-fighting-mules-design.md): the one reference the player holds
    /// to it, how a bare /mule routes to it, and /mule dismiss and /mule status. The mule itself is <see cref="FightingMule"/>.
    /// </summary>
    partial class Player
    {
        /// <summary>
        /// The summoner's one live combat mule. NOT a pet slot: <see cref="CurrentActivePet"/> and <see cref="SecondaryActivePet"/> never hold
        /// it and a pet's end never touches it, exactly as <see cref="HuntersEcho"/> holds the Echo (design rule 9). Cleared in
        /// WorldObject.Destroy, identity-checked, so a late end can never drop its replacement.
        /// </summary>
        public FightingMule CombatMule { get; internal set; }

        /// <summary>
        /// Unix time (seconds, UTC) before which this player may not summon a combat mule: armed for mule_combat_resummon_block_seconds after
        /// a mule DIES, and only then. Null or past means free. The vault vendor is never blocked.
        /// </summary>
        public long? MuleCombatBlockedUntil
        {
            get => GetProperty(PropertyInt64.MuleCombatBlockedUntil);
            set { if (!value.HasValue) RemoveProperty(PropertyInt64.MuleCombatBlockedUntil); else SetProperty(PropertyInt64.MuleCombatBlockedUntil, value.Value); }
        }

        /// <summary>
        /// Test seam: the archetype a form has, from its donor weenie (null = the default look). Null means the form cannot fight (design
        /// rule 14). Live: MuleFormCombat.ClassifyLive (the dats and the world database).
        /// </summary>
        internal static Func<Weenie, MuleArchetype?> ClassifyMuleForm = MuleFormCombat.ClassifyLive;

        // ---- the summon -------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Where a bare /mule goes from here for <paramref name="storeAccountId"/>'s vault: the vendor, the combat mule, or a refusal
        /// (<see cref="MuleSummonRouting.Decide"/> over this player's own position and the settings).
        /// </summary>
        internal MuleSummonRoute DecideMuleRoute(uint storeAccountId, Func<Position, bool> isHousingSettlement, out MuleSummonHandler.SummonAreaVerdict verdict, out bool combatEnabled, out bool ownAccount)
        {
            verdict = MuleSummonHandler.CheckSummonArea(Location, isHousingSettlement);
            combatEnabled = PropertyManager.GetBool("mule_combat_enabled").Item;
            ownAccount = storeAccountId != 0 && storeAccountId == (Account?.AccountId ?? 0);

            // the combat-area lookups run only where a combat mule could be summoned at all
            var combatAreaRefused = verdict == MuleSummonHandler.SummonAreaVerdict.OutsideAllowlist && combatEnabled && ownAccount && MuleCombatArea.IsRefused(Location);

            return MuleSummonRouting.Decide(verdict, MuleSummonHandler.GetAllowlistLandblocks().Count > 0, combatAreaRefused, combatEnabled, ownAccount);
        }

        /// <summary>
        /// The refusal sentence for a <see cref="MuleSummonRoute.Refuse"/>, or null when the VAULT's own refusal (MuleSummonHandler.TrySummon)
        /// is the right one to show: a vault-denylisted landblock, or combat switched off, behave exactly as before this feature.
        /// </summary>
        internal static string CombatRefusalText(MuleSummonHandler.SummonAreaVerdict verdict, bool combatEnabled, bool ownAccount, string ownerName)
        {
            if (verdict == MuleSummonHandler.SummonAreaVerdict.Denylisted || !combatEnabled)
                return null;

            return ownAccount ? MuleCombatText.CannotFightHere : MuleCombatText.OnlyOwnMule(ownerName);
        }

        /// <summary>
        /// The combat summon: dead and block checks, the plan (look, archetype, form, level), one mule at a time, then the spawn. Returns
        /// false with the player-facing reason. The vault command throttle was already taken by TrySummonMuleCore.
        /// </summary>
        internal bool TrySummonCombatMule(uint storeAccountId, out string failReason)
        {
            if (!MuleSummonHandler.TrySummonerState(this, out failReason, MuleCombatText.DeadSummoner))
                return false;

            var blockedUntil = MuleCombatBlockedUntil;

            if (blockedUntil.HasValue)
            {
                var left = blockedUntil.Value - Time.GetUnixTime();

                if (left > 0)
                {
                    failReason = MuleCombatText.StillRecovering(left);
                    return false;
                }
            }

            // no swapping a hurt mule for a fresh one mid-fight, and no dismiss-then-resummon: the stamp is the owner's (MuleCombatLockout)
            var lockoutLeft = MuleCombatLockoutLeft(Time.GetUnixTime());

            if (lockoutLeft > 0.0)
            {
                failReason = MuleCombatText.InCombat(lockoutLeft);
                return false;
            }

            var form = AccountVaultManager.GetStore(storeAccountId)?.GetMuleForm();

            var plan = FightingMule.Plan(storeAccountId, form, PropertyManager.GetBool("mule_form_enabled").Item, DatabaseManager.World.GetCachedWeenie,
                MuleFormToken.DatSetupHeight, ClassifyMuleForm, (account, formWcid) => MuleLevelStore.Get(account, formWcid).Level);

            if (plan == null)
            {
                failReason = MuleCombatText.CouldNotSummon;
                return false;
            }

            // one mule at a time, whichever kind: a live combat mule (replaced) and an open vault vendor both go
            QueueEndCombatMule("replaced");
            CurrentSummonedVendor?.Destroy();

            var mule = FightingMule.Spawn(this, plan.Shaped, plan.Archetype, plan.LookWcid, plan.Level, plan.WornRows);

            if (mule == null)
            {
                failReason = MuleCombatText.CouldNotSummon;
                return false;
            }

            CombatMule = mule;

            failReason = null;
            return true;
        }

        // ---- ending ------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Ends the live combat mule, if any, with <paramref name="reason"/>. Runs on the OWNER's thread: the link is dropped here and now (so
        /// a new mule can take it), and the destroy runs on the mule's OWN action queue, since it may sit in another landblock group.
        ///
        /// WHY IT CANNOT BE LOST (the QueueEndHuntersEcho argument): WorldObject.EnqueueAction hands the action to the mule's landblock queue
        /// while it has a CurrentLandblock, drained on the mule's own tick whether or not the owner is still in the world, so a logout does
        /// not strand it. A mule with no CurrentLandblock would have its action discarded, so that case ends it directly. Should the queued
        /// action somehow never run, the mule's own tick ends it as "superseded" (its owner no longer holds it).
        ///
        /// Never arms the resummon block: only a death does that (OnCombatMuleDied).
        /// </summary>
        internal void QueueEndCombatMule(string reason)
        {
            var mule = CombatMule;

            if (mule == null)
                return;

            CombatMule = null;

            if (mule.IsDestroyed)
                return;

            // keep its buffs NOW, on this thread, before the end is queued on the mule's: a replacement summon that follows at once
            // (TrySummonCombatMule) must find them, and the end itself runs later
            mule.SaveBuffsForResummon();

            if (mule.CurrentLandblock == null)
            {
                mule.EndNow(reason);
                return;
            }

            mule.EnqueueAction(new ActionEventDelegate(() => mule.EndNow(reason)));
        }

        /// <summary>The mule died (its own thread has handed this to the owner's). Drops the link and arms the resummon block.</summary>
        internal void OnCombatMuleDied(FightingMule mule)
        {
            if (ReferenceEquals(CombatMule, mule))
                CombatMule = null;

            ArmMuleCombatBlock();
        }

        /// <summary>Blocks combat summons for mule_combat_resummon_block_seconds from now. A setting of 0 or less is no block.</summary>
        private void ArmMuleCombatBlock()
        {
            var seconds = PropertyManager.GetLong("mule_combat_resummon_block_seconds").Item;

            MuleCombatBlockedUntil = seconds > 0 ? (long)Math.Ceiling(Time.GetUnixTime()) + seconds : (long?)null;
        }

        /// <summary>Test seam: receives every mule chat line instead of the session. Null in production.</summary>
        internal static Action<Player, string> MuleChatSeam;

        internal void SendMuleChat(string text)
        {
            if (MuleChatSeam != null)
            {
                MuleChatSeam(this, text);
                return;
            }

            Session?.Network?.EnqueueSend(new GameMessageSystemChat(text, ChatMessageType.System));
        }

        // ---- XP and levels -----------------------------------------------------------------------------------------------------

        /// <summary>Test seam: runs an action on the mule's own thread. Production is the mule's action queue.</summary>
        internal static Action<FightingMule, Action> MuleOnMuleThread = (mule, action) => mule.EnqueueAction(new ActionEventDelegate(action));

        /// <summary>Test seam: a script played on the mule for every viewer. Production is a broadcast of GameMessageScript from the mule.</summary>
        internal static Action<FightingMule, PlayScript> MulePlayScript = (mule, script) => mule.EnqueueBroadcast(new GameMessageScript(mule.Guid, script));

        /// <summary>Test seam: the vault and market capacity refresh a level-up triggers (AccountVaultManager.RefreshCapacityBonuses).</summary>
        internal static Action<uint> MuleRefreshVaultCaps = accountId => AccountVaultManager.RefreshCapacityBonuses(accountId);

        /// <summary>Test seam: the mastery quest stamp (owner, form wcid, require that no character on the account holds it). Production is <see cref="TryStampMuleMastery"/>.</summary>
        internal static Func<Player, uint, bool, bool> MuleMasteryStamp = (owner, formWcid, requireAccountMissing) => owner.TryStampMuleMastery(formWcid, requireAccountMissing);

        /// <summary>Test seam: does this character already hold the mastery quest. Production reads its quest registry.</summary>
        internal static Func<Player, string, bool> MuleMasteryHeld = (owner, name) => owner.QuestManager.HasQuest(name);

        internal static void ResetMuleXpSeams()
        {
            MuleMasteryHeld = (owner, name) => owner.QuestManager.HasQuest(name);
            MuleMasteryStamp = (owner, formWcid, requireAccountMissing) => owner.TryStampMuleMastery(formWcid, requireAccountMissing);
            MuleChatSeam = null;
            MuleOnMuleThread = (mule, action) => mule.EnqueueAction(new ActionEventDelegate(action));
            MulePlayScript = (mule, script) => mule.EnqueueBroadcast(new GameMessageScript(mule.Guid, script));
            MuleRefreshVaultCaps = accountId => AccountVaultManager.RefreshCapacityBonuses(accountId);
            MuleRunOnWorld = work => WorldManager.EnqueueAction(new ActionEventDelegate(work));
        }

        /// <summary>
        /// Pays this player's mule of form <paramref name="formWcid"/> its share of a kill. Runs on THIS player's thread (the payout loop hands it
        /// over through the owner's action queue). The progress is saved by MuleLevelStore under (account, form), whether or not that mule is
        /// still in the world. XP only: nothing here reaches EarnXP, luminance, a fellowship or an allegiance.
        ///
        /// On a level gain: the live mule of that form, if any, is restamped and plays LevelUp on ITS thread; the owner is told; and the
        /// account's vault and market capacity is refreshed (it follows the account's highest mule level).
        /// <paramref name="monsterKill"/> counts one monster kill for the form (a slice of a monster's death).
        /// <paramref name="cap"/> is a level cap the caller already decided on (<see cref="UseMuleXpGem"/>); null reads it in the store.
        /// </summary>
        internal void EarnMuleXp(uint formWcid, long amount, bool monsterKill = false, int? cap = null)
        {
            var accountId = Account?.AccountId ?? 0;

            if (accountId == 0)
                return;

            if (monsterKill)
                RecordMuleKill(formWcid, false);

            // the live mule and the mastery stamp below are found by the form's key
            formWcid = MuleFormKey.Of(formWcid);

            var change = MuleLevelStore.AddXp(accountId, formWcid, amount, Guid.Full, Name, cap);

            if (change.NewLevel <= change.OldLevel)
                return;

            // mastery: the form crossed level 300 on this award. The stamp is the owner's (so it counts toward the account's quest stamp
            // milestones); the mule itself gets its mastery at its next summon.
            // not again when this character already holds the quest (a level cap dip and recovery crosses 300 a second time)
            if (MuleMastery.Crossed(change.OldLevel, change.NewLevel) && !MuleMastery.IsHeld(formWcid, name => MuleMasteryHeld(this, name)))
            {
                MuleMasteryStamp(this, formWcid, false);
                SendMuleChat(MuleMastery.CrossingText);
            }

            // the live mule of that form (never another form's, never a dead one) restamps and plays the effect on its OWN thread
            var mule = CombatMule;

            if (mule != null && mule.FormWcid == formWcid && !mule.IsDestroyed && !mule.IsDead)
            {
                var level = change.NewLevel;

                MuleOnMuleThread(mule, () =>
                {
                    if (mule.IsDestroyed || mule.IsDead)
                        return;

                    mule.ApplyLevel(level);
                    MulePlayScript(mule, PlayScript.LevelUp);
                });
            }

            SendMuleChat(MuleCombatText.LevelUp(change.NewLevel));

            // vault entries and market listings follow the account's highest mule level, which the store now holds
            MuleRefreshVaultCaps(accountId);
        }

        /// <summary>
        /// Mule's Gem of Knowledge (<see cref="MuleXpGem"/>): grants the gem's XP to the form of the live summoned fighting mule. The gem
        /// is not spent unless the award will land: the progress and the cap are read once, <see cref="MuleXpGem.Decide"/> judges them,
        /// and the award is made under that same cap. One gem is consumed first, and the XP is paid only if the consume succeeded.
        /// It is not a kill, and mule_xp_multiplier never applies (that is scaled where kill and duel awards are computed).
        /// Runs on this player's thread.
        /// </summary>
        internal void UseMuleXpGem(Gem gem)
        {
            var amount = gem.GetProperty(PropertyInt64.MuleXpGemAmount) ?? 0;
            var accountId = Account?.AccountId ?? 0;
            var mule = CombatMule;
            var live = mule != null && !mule.IsDestroyed && !mule.IsDead;
            var formWcid = live ? mule.FormWcid : 0u;

            MuleLevelSnapshot snapshot = default;
            var cap = 0;
            var read = live && accountId != 0 && MuleLevelStore.TryGet(accountId, formWcid, out snapshot, out cap);

            var decision = MuleXpGem.Decide(amount, live, read, snapshot, cap, MuleLevelStore.TotalFor);

            if (decision.Refusal != MuleXpGemRefusal.None)
            {
                SendMuleChat(MuleXpGem.RefusalText(decision.Refusal));
                return;
            }

            if (!TryConsumeFromInventoryWithNetworking(gem, 1))
                return;

            EarnMuleXp(formWcid, amount, monsterKill: false, cap: cap);
            SendMuleChat(MuleXpGem.SuccessText(decision.Gain));
        }

        /// <summary>The live summoned mule of <paramref name="formWcid"/> (never another form's, never a dead one) takes <paramref name="level"/> on its own thread.</summary>
        internal void RestampLiveMule(uint formWcid, int level)
        {
            var mule = CombatMule;

            if (mule == null || mule.FormWcid != MuleFormKey.Of(formWcid) || mule.IsDestroyed || mule.IsDead)
                return;

            MuleOnMuleThread(mule, () =>
            {
                if (!mule.IsDestroyed && !mule.IsDead)
                    mule.ApplyLevel(level);
            });
        }

        /// <summary>
        /// Stamps the owner's quest <c>MuleMastery_&lt;form wcid&gt;</c> through the normal quest path (QuestManager.Stamp), so the stamp
        /// ledger, the account-wide distinct count and the milestone raise run as for any other quest. The name needs no world quest row:
        /// QuestManager.Update reads a quest row only to look up MaxSolves, and treats none as no limit. Nothing happens when the quest
        /// stamp feature is off for this character (quest_stamps_enabled, mule and PvP-template guards), when this character already
        /// holds the quest, or, with <paramref name="requireAccountMissing"/>, when any character on the account does. Returns whether it stamped.
        /// Runs on this player's thread.
        /// </summary>
        internal bool TryStampMuleMastery(uint formWcid, bool requireAccountMissing)
        {
            var name = MuleMastery.QuestName(MuleFormKey.Of(formWcid));

            if (!QuestStampsActive() || MuleMastery.IsHeld(formWcid, held => QuestManager.HasQuest(held)))
                return false;

            EnsureAccountStampState();

            if (requireAccountMissing && MuleMastery.IsHeld(formWcid, held => accountStampedQuests.Contains(held)))
                return false;

            QuestManager.Stamp(name);

            return true;
        }

        /// <summary>
        /// Display only: what the stamp notification calls <paramref name="questName"/>. A mastery stamp reads as "Mule Mastery: &lt;creature&gt;"
        /// (the account's saved form name when it is the current form, else the donor weenie's name, the sources /mule status uses); every
        /// other name, and a mastery name whose form cannot be named, returns null so the caller prints the raw name.
        /// </summary>
        internal string QuestStampDisplayName(string questName)
        {
            if (questName == null || !questName.StartsWith(MuleMastery.QuestPrefix, StringComparison.Ordinal))
                return null;

            // Runs after the stamp state is committed (and in the login backfill loop): never load from the world database here (the
            // no-load cache seam, as /mule status) and never throw; a form that cannot be named prints the raw quest name.
            return GuardedStampDisplayName(questName, () => AccountVaultManager.GetStore(Account?.AccountId ?? 0)?.GetMuleForm(), MuleFormCacheLookup, msg => log.Warn(msg));
        }

        /// <summary>
        /// The guarded half of <see cref="QuestStampDisplayName"/>: the display name, or null when <paramref name="questName"/> is not a
        /// mastery name, the form cannot be named, or anything in <paramref name="currentLook"/> or <paramref name="cacheLookup"/> throws
        /// (reported through <paramref name="warn"/>), so the caller prints the raw name.
        /// </summary>
        internal static string GuardedStampDisplayName(string questName, Func<MuleFormLook?> currentLook, Func<uint, string> cacheLookup, Action<string> warn)
        {
            try
            {
                var look = currentLook?.Invoke();

                return MuleMastery.TryDisplayName(questName, wcid => MuleStampFormName(wcid, look, cacheLookup), out var display) ? display : null;
            }
            catch (Exception ex)
            {
                warn?.Invoke($"mule mastery stamp display name failed for {questName}: {ex.Message}");
                return null;
            }
        }

        /// <summary>The creature name of a form: the cached donor weenie's name, else the account's saved form_Name when it is the current form, else null.</summary>
        internal static string MuleStampFormName(uint wcid, MuleFormLook? current, Func<uint, string> weenieName)
        {
            var name = weenieName?.Invoke(wcid);

            if (!string.IsNullOrWhiteSpace(name))
                return name;

            return current.HasValue && current.Value.Wcid == wcid && !string.IsNullOrWhiteSpace(current.Value.Name) ? current.Value.Name : null;
        }

        /// <summary>
        /// Login backfill: every form of this account already at mastery that no character on the account holds a stamp for gets one, on
        /// this character. Idempotent (a stamped form is in <see cref="accountStampedQuests"/>, so a second login finds nothing owed) and
        /// writes nothing when nothing is owed. Called from PlayerEnterWorld right after InitQuestStamps, which builds the account's
        /// stamped-quest set this reads.
        ///
        /// OFF THE LOGIN THREAD: MuleLevelStore.TryGetForms loads the account's rows with a synchronous shard query when its entry is cold,
        /// and nothing earlier in the login is known to warm it, so the read runs through the store's own scheduler (the thread pool) and
        /// the stamping comes back to this player's action queue (<see cref="ApplyMuleMasteryBackfill"/>), where the quest registry is safe.
        /// </summary>
        internal void BackfillMuleMasteryStamps()
        {
            var accountId = Account?.AccountId ?? 0;

            if (accountId == 0 || !QuestStampsActive() || accountStampedQuests == null)
                return;

            MuleLevelStore.Schedule(() =>
            {
                if (!MuleLevelStore.TryGetForms(accountId, out var forms))
                    return;

                var levels = new List<KeyValuePair<uint, int>>(forms.Count);

                foreach (var form in forms)
                    levels.Add(new KeyValuePair<uint, int>(form.Key, form.Value.Level));

                if (MuleMastery.BackfillNames(levels, _ => false).Count == 0)
                    return;

                EnqueueAction(new ActionEventDelegate(() => ApplyMuleMasteryBackfill(levels)));
            });
        }

        /// <summary>The stamping half of the backfill. Runs on this player's thread, which owns the quest registry and <see cref="accountStampedQuests"/>.</summary>
        internal void ApplyMuleMasteryBackfill(List<KeyValuePair<uint, int>> levels)
        {
            if (!QuestStampsActive() || accountStampedQuests == null)
                return;

            foreach (var owed in MuleMastery.BackfillNames(levels, name => accountStampedQuests.Contains(name)))
                MuleMasteryStamp(this, uint.Parse(owed.Substring(MuleMastery.QuestPrefix.Length), System.Globalization.CultureInfo.InvariantCulture), true);
        }

        /// <summary>
        /// A character's level-up can raise the account's mule level cap (MuleLevelStore.CapFor), and with it the account max mule level the
        /// vault and market capacity follow. Reads of the cap are live, but the vault's capacity term is cached, so it is refreshed through the
        /// same seam a mule level-up uses. A storage mule (IsMule) does not count toward the cap, and a character at or below the level floor
        /// cannot change it, so neither refreshes. Called from CheckForLevelup on this player's thread with no lock held (the refresh reaches
        /// PlayerManager's own lock).
        /// </summary>
        internal void RefreshMuleCapAfterLevelUp()
        {
            if (IsMule || (Level ?? 0) <= MuleLevelStore.MinLevel)
                return;

            var accountId = Account?.AccountId ?? 0;

            if (accountId == 0)
                return;

            // the account's cached best-character level is stale now
            MuleLevelStore.InvalidateCap(accountId);

            MuleRefreshVaultCaps(accountId);
        }

        /// <summary>Test seam: runs work on the world thread (the roster-change refresh below). Production is WorldManager's action queue.</summary>
        internal static Action<Action> MuleRunOnWorld = work => WorldManager.EnqueueAction(new ActionEventDelegate(work));

        /// <summary>
        /// The account's set of counting characters changed (one was deleted or restored), so its best-character level, and with it the mule
        /// level cap, may have moved in either direction. Marks the cached level stale and refreshes the cached vault capacity on the world
        /// thread (the refresh reaches PlayerManager and the shard database, so it is never run on the database callback that reports the
        /// change). An unknown account (0) can only invalidate everything. Caller must hold no store lock.
        /// </summary>
        internal static void MuleCapRosterChanged(uint accountId)
        {
            if (accountId == 0)
            {
                MuleLevelStore.InvalidateAllCaps();
                return;
            }

            MuleLevelStore.InvalidateCap(accountId);

            MuleRunOnWorld(() => MuleRefreshVaultCaps(accountId));
        }

        /// <summary>
        /// Counts one kill for this account's mule of form <paramref name="formWcid"/>: a duel kill (it killed another player's mule) when
        /// <paramref name="duel"/>, else a monster kill. THE ONE PLACE a mule kill is counted: a monster kill arrives here from
        /// <see cref="EarnMuleXp"/>, a duel kill from Creature.PayMuleSlices, each for the slice that landed the killing blow only, so a kill
        /// is never counted twice. Runs on THIS player's thread. Progress is saved by MuleLevelStore under (account, form).
        /// </summary>
        internal void RecordMuleKill(uint formWcid, bool duel)
        {
            var accountId = Account?.AccountId ?? 0;

            if (accountId == 0)
                return;

            MuleLevelStore.AddKill(accountId, formWcid, duel, Guid.Full, Name);
        }

        /// <summary>Test seam: puts up to (amount) Marks of the Hopeslayer in the player's pack and returns how many arrived. Null in production.</summary>
        internal static Func<Player, int, int> MuleKillMarksDeliverSeam;

        /// <summary>Test seam: the Marks of the Hopeslayer in the pack, so a test can model a deliverer that puts marks in the pack and then throws. Null in production.</summary>
        internal static Func<Player, int> MuleKillMarksCountSeam;

        private int? TryCountMuleKillMarks()
        {
            try
            {
                return MuleKillMarksCountSeam != null ? MuleKillMarksCountSeam(this) : CountArenaBloodInPack();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Test seam: receives the marks that did not fit the pack instead of the bank balance. Null in production.</summary>
        internal static Action<Player, int> MuleKillMarksBankSeam;

        /// <summary>
        /// A duel kill by this player's mule pays mule_kill_marks Marks of the Hopeslayer, capped per ACCOUNT per day
        /// (<see cref="MuleKillMarksLedger"/>; the cap is claimed before delivery). The marks go to the pack; whatever does not fit is
        /// banked into BankedHopeslayerMarks, so a full pack never loses them. Runs on THIS player's thread.
        /// </summary>
        internal void EarnMuleKillMarks()
        {
            var accountId = Account?.AccountId ?? 0;

            if (accountId == 0)
                return;

            var grant = MuleKillMarksLedger.Claim(accountId, out var capReached);

            if (grant <= 0)
            {
                if (capReached)
                    SendMuleChat(MuleKillText.CapReached(MuleKillMarksLedger.DailyCap()));

                return;
            }

            var delivered = 0;

            // the pack is MEASURED, outside the try: a stack that reached the pack before a throw (send, save) counts as delivered, so it
            // is never banked as well. A count that itself throws falls back to the deliverer's own counter.
            var before = TryCountMuleKillMarks();

            try
            {
                if (MuleKillMarksDeliverSeam != null)
                    delivered = MuleKillMarksDeliverSeam(this, grant);
                else
                    DeliverArenaBlood(grant, ref delivered);
            }
            catch (Exception ex)
            {
                log.Error($"[MULE] {Name} (0x{Guid.Full:X8}): delivering {grant} kill Marks threw; the rest is banked", ex);
            }

            var after = before.HasValue ? TryCountMuleKillMarks() : null;

            if (before.HasValue && after.HasValue)
                delivered = Math.Max(delivered, after.Value - before.Value);

            delivered = Math.Clamp(delivered, 0, grant);

            var banked = grant - delivered;

            if (banked > 0)
            {
                if (MuleKillMarksBankSeam != null)
                    MuleKillMarksBankSeam(this, banked);
                else
                    ModifyBankBalance(PropertyInt64.BankedHopeslayerMarks, banked);
            }

            SendMuleChat(MuleKillText.MarksEarned(grant, banked));

            log.Info($"[MULE] {Name} (0x{Guid.Full:X8}): mule kill paid {grant} Marks ({delivered} to the pack, {banked} banked)");

            if (MuleKillMarksDeliverSeam == null)
                RushNextPlayerSave(5);
        }

        // ---- commands ------------------------------------------------------------------------------------------------------------

        /// <summary>/mule dismiss: sends the combat mule (or, failing that, an open vault vendor) back to the vault. No block.</summary>
        internal void HandleActionMuleDismiss()
        {
            if (CombatMule != null)
            {
                QueueEndCombatMule("dismiss");
                SendMuleChat(MuleCombatText.ReturnsToVault);
                return;
            }

            var vendor = CurrentSummonedVendor;

            if (vendor != null && !vendor.IsDestroyed)
            {
                vendor.Destroy();
                SendMuleChat(MuleCombatText.ReturnsToVault);
                return;
            }

            SendMuleChat(MuleCombatText.NoMuleSummoned);
        }

        /// <summary>/mule status: the lines of <see cref="BuildMuleStatusLines"/>, one chat line each.</summary>
        internal void HandleActionMuleStatus()
        {
            foreach (var line in BuildMuleStatusLines(MuleFormCacheLookup))
                SendMuleChat(line);
        }

        /// <summary>
        /// Test seam: a form's donor name, from the world cache ONLY. Production never loads here (TryGetCachedWeenieNoLoad): /mule status runs
        /// on the player's thread and must not cost a world-database read per form. Null when the donor is not cached.
        /// </summary>
        internal static Func<uint, string> MuleFormCacheLookup = wcid => DatabaseManager.World.TryGetCachedWeenieNoLoad(wcid)?.GetName();

        /// <summary>A form's display name: the cache, else the account's saved form_Name when it is the current form, else "form &lt;wcid&gt;".</summary>
        internal static string ResolveMuleFormName(uint wcid, Func<uint, string> cacheLookup, MuleFormLook? current)
            => MuleStampFormName(wcid, current, cacheLookup) ?? $"form {wcid}";

        /// <summary>
        /// The /mule status text. With a live mule it is that mule's form, level, XP to next level, kill counts, whether it can fight and
        /// the resummon block left. Without one it is the account's current form read the same way (it can fight unless it is known not to),
        /// then one line listing the level of every form the account has trained. A level read that failed says so instead of claiming level 1.
        /// </summary>
        internal IReadOnlyList<string> BuildMuleStatusLines(Func<uint, string> formNameOf)
        {
            var accountId = Account?.AccountId ?? 0;
            var mule = CombatMule != null && !CombatMule.IsDestroyed ? CombatMule : null;

            // the mule's archetype (Task 6 classifies it); a form with none cannot fight
            var currentLook = mule == null ? AccountVaultManager.GetStore(accountId)?.GetMuleForm() : null;

            // the LOOK names the form; the level reads go by its progress key (MuleLevelStore maps it)
            var formWcid = mule != null
                ? mule.LookWcid
                : currentLook?.Wcid ?? FightingMule.DefaultFormWcid;

            var canFight = mule == null || MuleStatusCanFight(mule);

            // the cap is read ONCE (by TryGet) and used for the level, the XP-to-next and the wording, so one status cannot mix two caps
            if (!MuleLevelStore.TryGet(accountId, formWcid, out var snapshot, out var cap) || !MuleLevelStore.TryAccountMaxLevel(accountId, out var accountMax))
                return new[] { "Your mule's level is unavailable right now. Try again in a moment." };

            accountMax = Math.Max(MuleLevelStore.MinLevel, Math.Min(accountMax, cap));

            var name = ResolveMuleFormName(formWcid, formNameOf, currentLook);

            // A mule rises no higher than the account's best character (MuleLevelStore.CapFor), so XP-to-next is measured against that cap.
            var ceiling = MuleLevelStore.Ceiling();
            var atCeiling = snapshot.Level >= ceiling;
            var atCap = !atCeiling && snapshot.Level >= cap;

            // "held by your best character" is only true when the character binds; at or below the floor the floor is what holds it
            var atCharacterCap = atCap && cap > MuleLevelStore.MinLevel;
            var atFloorCap = atCap && !atCharacterCap;
            var toNext = MuleProgress.ToNext(snapshot.Level, snapshot.TotalXp, MuleLevelStore.TotalFor, Math.Min(ceiling, cap));

            var blocked = MuleCombatBlockedUntil;
            var blockSeconds = blocked.HasValue ? (int)Math.Ceiling(blocked.Value - Time.GetUnixTime()) : 0;

            var lines = new List<string>(MuleStatusText.Lines(name, snapshot.Level, toNext, atCeiling,
                MuleLevelCapacity.VaultEntries(accountMax), MuleLevelCapacity.Listings(accountMax), accountMax,
                snapshot.MonsterKills, snapshot.DuelKills, canFight, blockSeconds > 0 ? blockSeconds : 0, atCharacterCap, atFloorCap, mule?.HasImprovisedAttack == true,
                mule == null ? MuleMastery.IsMastered(snapshot.Level) : MuleMastery.IsMastered(mule.SummonLevel),
                mule != null && !MuleMastery.IsMastered(mule.SummonLevel) && MuleMastery.IsMastered(snapshot.Level)));

            if (mule == null && MuleLevelStore.TryGetForms(accountId, out var forms) && forms.Count > 0)
            {
                var entries = new List<KeyValuePair<string, int>>();

                foreach (var form in forms)
                {
                    // the row the current look shares is listed under the look's own name
                    var listed = form.Key == MuleFormKey.Of(formWcid) ? formWcid : form.Key;

                    entries.Add(new KeyValuePair<string, int>(ResolveMuleFormName(listed, formNameOf, currentLook), form.Value.Level));
                }

                lines.Add(MuleStatusText.FormsLine(entries));
            }

            return lines;
        }

        /// <summary>
        /// THE ONE SPOT for "can this live mule fight": a form with no archetype cannot (design rule 14). Task 6 classifies the form into
        /// <see cref="FightingMule.Archetype"/>; until it lands every form is a Melee fighter, so this reads true. Nothing else in /mule status
        /// asks the question.
        /// </summary>
        private static bool MuleStatusCanFight(FightingMule mule) => mule.CanFight;
    }
}
