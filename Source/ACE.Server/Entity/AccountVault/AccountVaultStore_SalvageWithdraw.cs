using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using ACE.Common.Extensions;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// One vault line of FULL salvage bags of a single material, as <see cref="AccountVaultStore.TryGetFullSalvageLines"/>
    /// found it. A snapshot: the store may change after it is taken, and every withdraw re-checks the line itself.
    /// </summary>
    internal sealed class VaultSalvageLine
    {
        public VaultSalvageLine(VaultEntry entry, int count, int workmanship, string sortKey, int free, int burden)
        {
            Burden = burden;
            Entry = entry;
            Count = count;
            Workmanship = workmanship;
            SortKey = sortKey;
            Free = free;
        }

        /// <summary>The line to withdraw from: a counted class line, a stack ledger line, a stored group, or one stored bag.</summary>
        public VaultEntry Entry { get; }

        /// <summary>Full bags on the line.</summary>
        public int Count { get; }

        /// <summary>
        /// The line's workmanship as <see cref="VaultCollapse.WorkmanshipBucket"/> computes it (workmanship x 100,
        /// rounded). The lines come back sorted on this, lowest first, with a line that has no readable workmanship last.
        /// </summary>
        public int Workmanship { get; }

        /// <summary>The tie-break after <see cref="Workmanship"/>: "c:" plus the class display id, "l:" plus the ledger wcid, or "s:" plus the stored guid.</summary>
        public string SortKey { get; }

        /// <summary>
        /// How many of <see cref="Count"/> may be withdrawn without closing a market listing, from
        /// <see cref="AccountVaultStore.WithdrawWouldDelistHook"/>. Equal to Count when nothing on the line is listed.
        /// <see cref="AccountVaultStore.WithdrawGuardUnavailable"/> (negative) when the market could not tell.
        /// </summary>
        public int Free { get; }

        /// <summary>
        /// The burden of ONE bag of this line, read off the bag (or probe) that was judged; the heaviest member for a
        /// stored group. Lines can differ, because a material has more than one full-bag weenie.
        /// </summary>
        public int Burden { get; }
    }

    /// <summary>
    /// The read side of /mule withdraw salvage (Docs/MuleVendor/2026-11-28-bulk-salvage-withdraw.md, step 5a): which
    /// vault lines hold FULL bags of one salvage material, and how much of each line a withdraw may take without closing
    /// a market listing. Nothing here mutates the store; the withdraw itself goes through
    /// <see cref="VaultPackDelivery.WithdrawAllAndDeliver"/>, which reaches the ordinary <see cref="TryWithdraw(VaultEntry, int, VaultActor, out List{WorldObject}, out string, GroupTakeOrder)"/>.
    ///
    /// ONE DEFINITION OF A FULL BAG. Every line is judged by <see cref="SalvageForge.IsEligibleBag"/>, the same rule the
    /// Salvage Forge applies, whatever its wcid: a material has several full-bag weenies. A stored bag is judged as it
    /// sits in the vault. A class line is judged on a probe object materialized from its first member's payload, so the
    /// probe carries that line's own Structure and the template's MaxStructure, ItemType and MaterialType. Every member
    /// of a class line shares Structure (it is part of the display key, VaultCollapse.ClassDisplayGroupKey), so one
    /// probe answers for the whole line. A stack ledger line (a bag identical to its template, which is what a full bag
    /// authored with its Structure is until it is changed) is judged on a probe built from its wcid.
    ///
    /// FOOLPROOF BAGS STAY. A wcid <see cref="RecipeManager.IsFoolproofTinker"/> knows is skipped on every kind of line:
    /// a Foolproof bag passes the full-bag rule, but it is a guaranteed-success reward, not ordinary salvage.
    ///
    /// THE TEMPLATE PRE-CHECK keeps a large vault from building a probe per line: a class or ledger line whose template
    /// is not TinkeringMaterial of the asked material is skipped unprobed (<see cref="TemplateCouldBeSalvageBag"/>).
    /// Those two properties can only come from the template on such lines, because a class payload holds nothing but the
    /// collapsible whitelist (VaultItemClassOverrides enforces it). Stored bags are real objects and need no pre-check.
    ///
    /// LISTINGS ARE NEVER CLOSED. <see cref="SalvageUnlistedAmount"/> asks <see cref="WithdrawWouldDelistHook"/>, about
    /// every member of a stored group, for an owner and a grantee alike, so the amount handed to TryWithdraw never reaches the listed part of a line. For the
    /// owner this is stricter than TryWithdraw itself, which would auto-close the listing (the owner's 2026-11-28 ruling:
    /// a bulk withdraw leaves listed salvage in the vault).
    /// </summary>
    public partial class AccountVaultStore
    {
        /// <summary>
        /// Finds every vault line of full <paramref name="material"/> bags, of any wcid, sorted by
        /// workmanship ascending and then by <see cref="VaultSalvageLine.SortKey"/>. Runs read-only on the mutation queue.
        ///
        /// False, with a player-facing reason, when the store refused the work (retired), threw, or is not ready. An
        /// empty list with true means the vault genuinely holds no full bags of that material.
        ///
        /// NEVER CALL THIS FROM WORK ALREADY RUNNING ON THE MUTATION QUEUE, for the reason VaultPackDelivery.WithdrawToPack
        /// gives: on that arm an exception propagates instead of landing in Enqueue's out parameter.
        /// </summary>
        internal bool TryGetFullSalvageLines(MaterialType material, out List<VaultSalvageLine> lines, out string failReason)
        {
            List<VaultSalvageLine> found = null;
            string reason = null;

            var ran = Enqueue(() => found = GetFullSalvageLinesOnQueue(material, out reason), out var thrown);

            if (!ran)
            {
                lines = null;
                failReason = UnavailableMessage;
                return false;
            }

            if (thrown != null)
            {
                log.Error($"[VAULT] account {AccountId}: selecting full salvage lines of material {material} threw: {thrown.GetFullMessage()}");
                lines = null;
                failReason = UnavailableMessage;
                return false;
            }

            if (found == null)
            {
                lines = null;
                failReason = reason ?? UnavailableMessage;
                return false;
            }

            lines = found;
            failReason = null;
            return true;
        }

        /// <summary>The body of <see cref="TryGetFullSalvageLines"/>. Null, with the reason, when the store is not ready.</summary>
        private List<VaultSalvageLine> GetFullSalvageLinesOnQueue(MaterialType material, out string failReason)
        {
            AssertOnMutationQueue(nameof(GetFullSalvageLinesOnQueue));

            Touch();

            var classLines = new List<(VaultEntry Entry, VaultItemClassOverrides Overrides)>();
            var storedLines = new List<VaultEntry>();
            var ledgerLines = new List<VaultEntry>();

            lock (stateLock)
            {
                if (!CheckReadyLocked(out failReason))
                    return null;

                foreach (var entry in EnumerateEntriesLocked())
                {
                    if (entry == null || entry.Count <= 0 || RecipeManager.IsFoolproofTinker(entry.Wcid))
                        continue;

                    if (entry.Kind == VaultEntryKind.Class)
                    {
                        // The first member's row, read from the store's own row data. A row whose payload did not
                        // parse has no overrides and is skipped: it cannot be judged, so it is not taken.
                        if (entry.ClassMembers.Count > 0
                            && classes.TryGetValue(entry.ClassMembers[0].ClassKey, out var row)
                            && row.Overrides != null)
                        {
                            classLines.Add((entry, row.Overrides));
                        }

                        continue;
                    }

                    if (entry.Kind == VaultEntryKind.StoredItem)
                        storedLines.Add(entry);
                    else if (entry.Kind == VaultEntryKind.Ledger)
                        ledgerLines.Add(entry);
                }
            }

            var lines = new List<VaultSalvageLine>();

            // The pre-check's answer per wcid, so a vault with many lines of one weenie reads its template once per call.
            var couldBeBag = new Dictionary<uint, bool>();

            bool CouldBeBag(uint wcid)
            {
                if (!couldBeBag.TryGetValue(wcid, out var answer))
                    couldBeBag[wcid] = answer = TemplateCouldBeSalvageBag(ReadSalvageTemplate(wcid), material);

                return answer;
            }

            // Probes are built OUTSIDE stateLock, as the combine's template read is. Every class mutation runs on this
            // queue, and this is the queue's current work item, so the snapshot above cannot go stale meanwhile.
            foreach (var (entry, overrides) in classLines)
            {
                if (!CouldBeBag(entry.Wcid)
                    || !TryJudgeSalvageProbe(entry.Wcid, material, () => world.MaterializeClass(entry.Wcid, overrides, null), out var probed))
                {
                    continue;
                }

                var count = (int)Math.Min(entry.Count, int.MaxValue);

                var workmanship = VaultCollapse.WorkmanshipBucket(overrides.GetInt(PropertyInt.ItemWorkmanship),
                                                                  overrides.GetInt(PropertyInt.NumItemsInMaterial),
                                                                  overrides.GetInt(PropertyInt.Structure));

                lines.Add(new VaultSalvageLine(entry, count, workmanship, "c:" + entry.ClassDisplayId, SalvageUnlistedAmount(entry, count), probed.Burden));
            }

            foreach (var entry in ledgerLines)
            {
                if (!CouldBeBag(entry.Wcid)
                    || !TryJudgeSalvageProbe(entry.Wcid, material, () => world.CreateNewWorldObject(entry.Wcid), out var probed))
                {
                    continue;
                }

                var count = (int)Math.Min(entry.Count, int.MaxValue);

                lines.Add(new VaultSalvageLine(entry, count, probed.Workmanship, "l:" + entry.Wcid.ToString("X8", CultureInfo.InvariantCulture), SalvageUnlistedAmount(entry, count), probed.Burden));
            }

            foreach (var entry in storedLines)
            {
                // A group's members share Structure (it is part of the grouping bucket), so they are all full or all
                // not. Every member is checked anyway: a line is taken only when every member is a full bag.
                if (entry.Members.Count == 0 || !entry.Members.All(m => SalvageForge.IsEligibleBag(m, material)))
                    continue;

                var first = entry.Members[0];

                var workmanship = VaultCollapse.WorkmanshipBucket(first.GetProperty(PropertyInt.ItemWorkmanship),
                                                                  first.GetProperty(PropertyInt.NumItemsInMaterial),
                                                                  first.GetProperty(PropertyInt.Structure));

                var count = (int)Math.Min(entry.Count, int.MaxValue);

                lines.Add(new VaultSalvageLine(entry, count, workmanship, "s:" + entry.Guid.Full.ToString("X8", CultureInfo.InvariantCulture), SalvageUnlistedAmount(entry, count), entry.Members.Max(BagBurden)));
            }

            failReason = null;

            // A bag with no readable workmanship (the None and Unkeyable sentinels, both near int.MinValue) sorts LAST,
            // matching the pack-side forge order, rather than first as its raw bucket value would put it.
            return lines.OrderBy(l => IsUnkeyedWorkmanship(l.Workmanship) ? 1 : 0)
                        .ThenBy(l => l.Workmanship)
                        .ThenBy(l => l.SortKey, StringComparer.Ordinal)
                        .ToList();
        }

        private static bool IsUnkeyedWorkmanship(int bucket) =>
            bucket == VaultCollapse.WorkmanshipBucketNone || bucket == VaultCollapse.WorkmanshipBucketUnkeyable;

        /// <summary>
        /// Whether a weenie could produce a bag of <paramref name="material"/>: its template is TinkeringMaterial of
        /// that material. True when there is no template to read, so an unknown answer is settled by the probe rather
        /// than by skipping the line. Only narrows; <see cref="SalvageForge.IsEligibleBag"/> still judges the probe.
        /// </summary>
        internal static bool TemplateCouldBeSalvageBag(Weenie template, MaterialType material) =>
            template == null
            || (template.GetProperty(PropertyInt.ItemType) == (int)ItemType.TinkeringMaterial
                && template.GetProperty(PropertyInt.MaterialType) == (int)material);

        private Weenie ReadSalvageTemplate(uint wcid)
        {
            try
            {
                return world.GetTemplate(wcid);
            }
            catch (Exception ex)
            {
                log.Error($"[VAULT] account {AccountId}: reading the template of wcid {wcid} for a salvage selection threw; judging its lines by probe instead: {ex.GetFullMessage()}");
                return null;
            }
        }

        private static int BagBurden(WorldObject bag) => Math.Max(bag.EncumbranceVal ?? 0, bag.StackUnitEncumbrance ?? 0);

        /// <summary>
        /// Whether the object <paramref name="build"/> makes for a line of <paramref name="wcid"/> is a full bag of
        /// <paramref name="material"/>, judged by <see cref="SalvageForge.IsEligibleBag"/>, with its workmanship bucket
        /// and burden. A probe that cannot be built, or a build that throws, answers false: the line is left in the
        /// vault. The probe is always destroyed.
        /// </summary>
        private bool TryJudgeSalvageProbe(uint wcid, MaterialType material, Func<WorldObject> build, out (int Workmanship, int Burden) facts)
        {
            WorldObject probe = null;
            facts = default;

            try
            {
                probe = build();

                if (probe == null || !SalvageForge.IsEligibleBag(probe, material))
                    return false;

                facts = (VaultCollapse.WorkmanshipBucket(probe.GetProperty(PropertyInt.ItemWorkmanship),
                                                         probe.GetProperty(PropertyInt.NumItemsInMaterial),
                                                         probe.GetProperty(PropertyInt.Structure)),
                         BagBurden(probe));
                return true;
            }
            catch (Exception ex)
            {
                log.Error($"[VAULT] account {AccountId}: building a probe of wcid {wcid} to judge a salvage line threw; leaving the line in the vault: {ex.GetFullMessage()}");
                return false;
            }
            finally
            {
                if (probe != null)
                {
                    try
                    {
                        world.DestroyItem(probe);
                    }
                    catch (Exception destroyEx)
                    {
                        log.Error($"[VAULT] account {AccountId}: destroying a salvage-line probe of wcid {wcid} threw: {destroyEx.GetFullMessage()}");
                    }
                }
            }
        }

        /// <summary>
        /// How much of <paramref name="amount"/> may be withdrawn from <paramref name="entry"/> without closing a market
        /// listing, for ANY actor. <paramref name="amount"/> when the market is not running (null hook) or nothing on the
        /// line would be closed; the listing-safe remainder (0 for a listed stored bag or group) when something would;
        /// <see cref="WithdrawGuardUnavailable"/> when the hook threw or the market could not tell.
        ///
        /// A STORED LINE IS ASKED ABOUT EVERY MEMBER. A listing on a group names one member's guid, and that member need
        /// not be the first: a bag returned to the vault can take the front. Any listed member makes the whole group 0,
        /// and any member the market cannot answer for makes it unavailable.
        ///
        /// Asks the same hook that <see cref="CheckNonOwnerListing"/> asks inside TryWithdraw, so a clamped amount always
        /// passes that check, and the pre-withdraw auto-delist (which applies the same rule) closes nothing. Runs on the
        /// mutation queue and outside stateLock: it is called while selecting lines and again immediately before each
        /// withdraw, inside the same work item, so no other vault work runs in between. A listing made from the web market
        /// does not go through that queue and can still land there; the withdraw's own listing check then handles it.
        /// </summary>
        internal int SalvageUnlistedAmount(VaultEntry entry, int amount)
        {
            AssertOnMutationQueue(nameof(SalvageUnlistedAmount));

            if (entry == null || amount <= 0)
                return 0;

            var hook = WithdrawWouldDelistHook;

            if (hook == null)
                return amount;

            // A biota-less line (ledger or class) is one question with a null guid; a stored line is one per member.
            var guids = entry.Kind == VaultEntryKind.StoredItem
                ? entry.Members.Select(m => (uint?)m.Guid.Full).ToArray()
                : new uint?[] { null };

            var unlisted = amount;

            foreach (var guid in guids)
            {
                int? free;

                try
                {
                    free = hook(AccountId, guid, entry.Wcid, amount, entry.ClassDisplayId);
                }
                catch (Exception ex)
                {
                    log.Error($"[VAULT] account {AccountId}: the market listing guard threw while sizing a bulk salvage withdraw of wcid {entry.Wcid}; treating the market as unavailable: {ex.GetFullMessage()}");
                    return WithdrawGuardUnavailable;
                }

                if (free == null)
                    continue;

                if (free.Value < 0)
                    return WithdrawGuardUnavailable;

                // A listed member holds the whole stored line back, whichever member carries the listing.
                unlisted = guid != null ? 0 : Math.Min(free.Value, unlisted);
            }

            return unlisted;
        }
    }
}
