using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Database;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.AutoTest;
using ACE.Server.Command.Handlers;
using ACE.Server.Entity;
using ACE.Server.Factories;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Pvp.Templates;
using ACE.Server.QuestStatus;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.Realms;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// The /test command family (automated playtest setup, assertions and teardown), executor side. The handler parses and gates;
    /// <see cref="RunAutoTest"/> runs on this player's own action queue and sends every reply itself, through
    /// <see cref="AutoTestReply"/>, as one chat line each. Every action targets this player only.
    /// </summary>
    partial class Player
    {
        private const ChatMessageType AutoTestChannel = ChatMessageType.x1C;

        /// <summary>Test seam: sees every /test reply line, in place of the session send. Null in production.</summary>
        internal Action<string> AutoTestReplyHook;

        /// <summary>Test seam: takes the destination of a /test goto in place of the validation and the teleport (a unit test has no world). Null in production.</summary>
        internal Action<ACE.Entity.Position> AutoTestTeleportHook;

        /// <summary>Test seam: the standing places of a landblock for /test goto set, in place of the world database. Null in production.</summary>
        internal Func<ushort, int, IReadOnlyList<AutoTestSpot>> AutoTestSpotsHook;

        /// <summary>Test seams for the verbs that reach the world database, the object factory or the pack (see <see cref="AutoTestSeams"/>). Null in production.</summary>
        internal AutoTestSeams AutoTestHooks;

        private ACE.Entity.Models.Weenie AutoTestWeenie(uint wcid)
            => AutoTestHooks?.Weenie != null ? AutoTestHooks.Weenie(wcid) : DatabaseManager.World.GetCachedWeenie(wcid);

        private void SendAutoTest(string line)
        {
            if (AutoTestReplyHook != null)
                AutoTestReplyHook(line);
            else
                Session?.Network.EnqueueSend(new GameMessageSystemChat(line, AutoTestChannel));
        }

        private void SendAutoTest(IEnumerable<string> lines)
        {
            foreach (var line in lines)
                SendAutoTest(line);
        }

        internal void RunAutoTest(AutoTestCommand cmd)
        {
            try
            {
                // Defense in depth: the gate is read again where the queued work runs, not only in the handler.
                AutoTestRouter.Run(cmd, () => AutoTestGate.IsOpenLive(Session?.AccessLevel ?? AccessLevel.Player), SendAutoTest, Dispatch);
            }
            catch (Exception ex)
            {
                log.Error($"[AutoTest] {cmd.Verb} threw for {Name}", ex);
                SendAutoTest(AutoTestReply.Error(cmd.Seq, cmd.Verb, "exception", ("type", ex.GetType().Name)));
            }
        }

        private void Dispatch(AutoTestCommand c)
        {
            switch (c.Op)
            {
                case AutoTestOp.Ping:
                    SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Ok, null, AutoTestPing.Pairs(QuestGuideCatalog.Current)));
                    break;

                case AutoTestOp.ResetQuests: AutoTestResetQuestsCommand(c); break;
                case AutoTestOp.ResetInv: AutoTestResetInv(c); break;
                case AutoTestOp.StampSet: AutoTestStampSet(c); break;
                case AutoTestOp.StampErase: AutoTestStampErase(c); break;
                case AutoTestOp.AssertStamp: AutoTestAssertStamp(c); break;
                case AutoTestOp.AssertStep: AutoTestAssertStep(c); break;
                case AutoTestOp.AssertGuide: AutoTestAssertGuide(c); break;
                case AutoTestOp.AssertItem: AutoTestAssertItem(c); break;
                case AutoTestOp.GotoNpc:
                case AutoTestOp.GotoStep:
                case AutoTestOp.GotoLoc:
                case AutoTestOp.GotoSet:
                case AutoTestOp.GotoItem:
                    AutoTestGoto(c);
                    break;

                case AutoTestOp.Give: AutoTestGive(c); break;
                case AutoTestOp.Spawn: AutoTestSpawn(c); break;
                case AutoTestOp.SnapshotInv: AutoTestSnapshotInv(c); break;
                case AutoTestOp.SnapshotStamps: AutoTestSnapshotStamps(c); break;
                case AutoTestOp.Track: AutoTestTrack(c); break;
                case AutoTestOp.AssertTracked: AutoTestAssertTracked(c); break;
                case AutoTestOp.Kill: AutoTestKill(c); break;
                case AutoTestOp.LocateItem: AutoTestLocateItem(c); break;
                case AutoTestOp.RegenItem: AutoTestRegenItem(c); break;
                case AutoTestOp.ReloadLb: AutoTestReloadLb(c); break;
            }
        }

        // ---- quests and stamps ----------------------------------------------------------------------------------------

        private void AutoTestResetQuestsCommand(AutoTestCommand c)
        {
            // A test navto target ends with the quest state it was set against.
            AutoTestNav.Clear();

            var catalog = QuestGuideCatalog.Current;
            var guides = AutoTestResetPlan.Resolve(c.All, c.GuideIds, catalog.Guides, catalog.Get, out var unknown);

            if (unknown.Count > 0)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "unknownguide", ("id", unknown[0])));
                return;
            }

            var rows = AutoTestResetPlan.RowsFor(guides, g => catalog.WrapsOf(g).Select(w => w.Bound));
            var erased = AutoTestResetQuests(rows);

            SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Ok, null,
                ("guides", guides.Count.ToString()), ("rows", rows.Count.ToString()), ("erased", erased.ToString())));
        }

        /// <summary>
        /// Teardown for the quest tracker, in the order that matters: clear the tracked guide FIRST (clearing a latched guide writes its
        /// completion row, so it must happen before the erase, which then removes that row if the guide is being reset), then erase each
        /// named registry row the character holds, then ask the web feed to resend. Never QuestManager.EraseAll: that would wipe system
        /// rows such as ClassAbility_*. Returns how many rows were actually held and erased.
        /// </summary>
        internal int AutoTestResetQuests(IReadOnlyCollection<string> rows)
        {
            return AutoTestResetPlan.Run(rows,
                () => GetProperty(PropertyString.QuestTrackerPrimary) != null,
                () => WriteQuestTrackerPrimary(null),
                QuestManager.HasQuest,
                QuestManager.Erase,
                () => QuestTracker?.Resync());
        }

        private void AutoTestStampSet(AutoTestCommand c)
        {
            // Update is a silent no-op for a mule and a PvP template: say so up front instead of erasing and then failing to set.
            if (MuleBlocked(MuleAction.AdvanceQuest, notify: false) || PvpTemplateBlocked(PvpTemplateAction.QuestStamp) != null)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "blocked", ("have", QuestManager.GetCurrentSolves(c.Name).ToString()), ("want", c.Count.ToString())));
                return;
            }

            // Not SetQuestCompletions: it clamps to the world quest row's MaxSolves, and with no world row GetMaxSolves is 0, so it would store 0.
            // Update advances one solve at a time and stops at a real MaxSolves. Each Update fires the usual quest side effects (tracker hooks,
            // first-row stamp payout), which is acceptable on a test shard.
            QuestManager.Erase(c.Name);

            for (var i = 0; i < c.Count; i++)
                QuestManager.Update(c.Name);

            var have = QuestManager.GetCurrentSolves(c.Name);
            // Only a shortfall needs a reason. The solve limit comes from the non-blocking cache peek: no database query on the action queue.
            string reason = null;

            if (have != c.Count)
            {
                int? worldMax = WorldQuestStatusQuestCache.Instance.TryGet(ACE.Server.Managers.QuestManager.GetQuestName(c.Name), out var worldQuest) && worldQuest != null ? worldQuest.MaxSolves : null;
                reason = AutoTestAssert.StampSetReason(have, c.Count, worldMax);
            }

            SendAutoTest(reason == null
                ? AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Ok, null, ("have", have.ToString()))
                : AutoTestReply.Error(c.Seq, c.Verb, reason, ("have", have.ToString()), ("want", c.Count.ToString())));
        }

        private void AutoTestStampErase(AutoTestCommand c)
        {
            var held = QuestManager.HasQuest(c.Name);

            if (held)
                QuestManager.Erase(c.Name);

            SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Ok, null, ("erased", held ? "1" : "0")));
        }

        private void AutoTestAssertStamp(AutoTestCommand c)
        {
            var have = QuestManager.GetCurrentSolves(c.Name);
            var pass = AutoTestAssert.Compare(have, c.Cmp, c.Count);

            SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, pass ? AutoTestReply.Pass : AutoTestReply.Fail, null, ("have", have.ToString())));
        }

        private PlayerQuestStatusFacts AutoTestFacts() => new PlayerQuestStatusFacts(this, WorldQuestStatusQuestCache.Instance);

        /// <summary>Whether the tracked primary is this guide AND latched complete (the "done" half of the primary value).</summary>
        private bool AutoTestLatched(string guideId)
            => QuestTrackerPrimary.Parse(GetProperty(PropertyString.QuestTrackerPrimary), out var id, out var done) == PrimaryKind.Quest
               && done && string.Equals(id, guideId, StringComparison.OrdinalIgnoreCase);

        private void AutoTestAssertStep(AutoTestCommand c)
        {
            var guide = QuestGuideCatalog.Current.Get(c.GuideId);

            if (guide == null)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "unknownguide", ("id", c.GuideId)));
                return;
            }

            // World quest rows load off-thread; the evaluator reads them from the non-blocking cache. A cold cache answers PEND (the runner retries).
            var r = AutoTestAssert.Step(guide, c.StepRef, c.WantDone, AutoTestFacts(), AutoTestLatched(guide.Id), WorldQuestStatusQuestCache.Instance.EnsureCached);

            if (r.Pending)
            {
                SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Pend));
                return;
            }

            if (!r.Found)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "unknownstep", ("ref", c.StepRef), ("steps", guide.Steps.Count.ToString())));
                return;
            }

            SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, r.Pass ? AutoTestReply.Pass : AutoTestReply.Fail, null, ("state", r.State.ToString()), ("idx", r.Index.ToString())));
        }

        private void AutoTestAssertGuide(AutoTestCommand c)
        {
            var guide = QuestGuideCatalog.Current.Get(c.GuideId);

            if (guide == null)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "unknownguide", ("id", c.GuideId)));
                return;
            }

            var complete = AutoTestAssert.GuideComplete(guide, AutoTestFacts(), AutoTestLatched(guide.Id), WorldQuestStatusQuestCache.Instance.EnsureCached);

            if (complete == null)
            {
                SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Pend));
                return;
            }

            SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, complete.Value ? AutoTestReply.Pass : AutoTestReply.Fail));
        }

        private void AutoTestAssertItem(AutoTestCommand c)
        {
            var have = AutoTestAssert.ItemCount(this, EquippedObjects.Values, c.Wcid);
            var pass = AutoTestAssert.Compare(have, c.Cmp, c.Count);

            SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, pass ? AutoTestReply.Pass : AutoTestReply.Fail, null, ("have", have.ToString())));
        }

        // ---- movement ---------------------------------------------------------------------------------------------------

        /// <summary>The display name of a weenie class (its Name property), or null when it has none or is unknown.</summary>
        private string AutoTestWeenieName(uint wcid) => AutoTestWeenie(wcid)?.GetName();

        /// <summary>The pairs, then <c>name=</c> last, from the weenie's display name (see <see cref="AutoTestNames.WithName"/>).</summary>
        private (string, string)[] WithName(uint wcid, params (string, string)[] pairs)
            => AutoTestNames.WithName(pairs, AutoTestWeenieName(wcid));

        /// <summary>The position fields every goto-style reply starts with: cell, x, y, z, realm.</summary>
        private static List<(string, string)> AutoTestPlacePairs(Position dest) => new List<(string, string)>
        {
            ("cell", dest.Cell.ToString("X8")),
            ("x", dest.PositionX.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)),
            ("y", dest.PositionY.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)),
            ("z", dest.PositionZ.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)),
            ("realm", dest.RealmID.ToString()),
        };

        private void AutoTestTeleportTo(AutoTestCommand c, Position dest, params (string, string)[] extra)
        {
            // The player is about to be somewhere else: a pick priced from where they stood no longer applies.
            autoTestPickSeq++;

            if (AutoTestTeleportHook != null)
            {
                AutoTestTeleportHook(dest);
            }
            else
            {
                // The same check Teleport runs: a refused or rerouted destination is an ERR here, never an OK that echoes where we asked to go.
                dest.ValidateInstanceDestination(this, out var rejection);

                if (rejection != ACE.Server.Realms.InstanceRejection.None)
                {
                    SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "badrealm", ("reason", rejection.ToString())));
                    return;
                }

                Teleport(dest, source: "autotest");
            }

            var pairs = AutoTestPlacePairs(dest);

            pairs.AddRange(extra);
            SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Ok, null, pairs.ToArray()));
        }

        /// <summary>
        /// The one destination every goto-style verb resolves, shared by goto (teleport there) and navto (route there): false after the reply
        /// (PEND or an ERR) has been sent. <paramref name="extra"/> is the reply pairs after the position fields; <paramref name="label"/> names the place on the route.
        /// </summary>
        private bool AutoTestResolveGoto(AutoTestCommand c, out Position dest, out (string, string)[] extra, out string label)
        {
            switch (c.Op)
            {
                case AutoTestOp.GotoNpc: return AutoTestResolveNpc(c, out dest, out extra, out label);
                case AutoTestOp.GotoStep: return AutoTestResolveStep(c, out dest, out extra, out label);
                case AutoTestOp.GotoLoc: return AutoTestResolveLoc(c, out dest, out extra, out label);
                case AutoTestOp.GotoSet: return AutoTestResolveSet(c, out dest, out extra, out label);
                case AutoTestOp.GotoItem: return AutoTestResolveGotoItem(c, out dest, out extra, out label);
            }

            dest = null;
            extra = Array.Empty<(string, string)>();
            label = null;
            return false;
        }

        /// <summary>goto and navto: the same resolution, then a teleport there or a Nav route there.</summary>
        private void AutoTestGoto(AutoTestCommand c)
        {
            // Any newer goto or navto supersedes a cheapest-copy pick that is still being planned (a goto moves the player, so the pick's route would
            // start from somewhere else): that one stops planning and answers "stopped".
            autoTestPickSeq++;

            // navto npc with no index prices the copies by route first (the player thread must not plan: the pick runs on the Nav background job).
            if (c.Navto && c.Op == AutoTestOp.GotoNpc && !c.PlacementIndexGiven)
            {
                AutoTestNavtoNpcCheapest(c);
                return;
            }

            if (!AutoTestResolveGoto(c, out var dest, out var extra, out var label))
                return;

            if (c.Navto)
                AutoTestStartNav(c, dest, extra, label);
            else
                AutoTestTeleportTo(c, dest, extra);
        }

        private bool AutoTestResolveNpc(AutoTestCommand c, out Position dest, out (string, string)[] extra, out string label)
        {
            dest = null;
            extra = Array.Empty<(string, string)>();
            label = null;

            if (!AutoTestNpcPlacements(c, out var ordered))
                return false;

            if (c.PlacementIndex >= ordered.Count)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "badindex", ("n", ordered.Count.ToString())));
                return false;
            }

            AutoTestNpcDestination(c, ordered, c.PlacementIndex, out dest, out extra, out label);
            return true;
        }

        /// <summary>The placements of the NPC in the stable order every index refers to; false after the reply (PEND or an ERR) has been sent.</summary>
        private bool AutoTestNpcPlacements(AutoTestCommand c, out List<WcidPlacement> ordered)
        {
            ordered = null;

            if (!(AutoTestHooks?.Placements ?? WorldWcidPlacements.Instance).TryGet(c.Wcid, out var list))
            {
                SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Pend));
                return false;
            }

            if (list == null || list.Count == 0)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "noplacement", ("wcid", c.Wcid.ToString())));
                return false;
            }

            // The database query has no ORDER BY, so put the placements in a stable order before [i] picks one (the wcid's own rows first, so their indices stay as they were; then each generator's places).
            ordered = AutoTestOrderPlacements(list);
            return true;
        }

        private static List<WcidPlacement> AutoTestOrderPlacements(IReadOnlyList<WcidPlacement> list)
            => list.OrderBy(p => p.Via == 0 ? 0 : 1).ThenBy(p => p.Via).ThenBy(p => p.Realm ?? 0).ThenBy(p => p.Cell).ThenBy(p => p.X).ThenBy(p => p.Y).ThenBy(p => p.Z).ToList();

        /// <summary>Where one placement of the NPC is. A base placement (no realm) lives in realm 0, not in whatever realm the player stands in (after the Unbidden Door she is in realm 1, where Holtburg has no NPCs), so a test teleport lands her in the home instance.</summary>
        private static Position AutoTestNpcPosition(WcidPlacement pick)
            => new Position(pick.Cell, pick.X, pick.Y, pick.Z, 0f, 0f, 0f, 1f, Position.InstanceIDFromVars(pick.Realm ?? 0, 0, false));

        private void AutoTestNpcDestination(AutoTestCommand c, IReadOnlyList<WcidPlacement> ordered, int index, out Position dest, out (string, string)[] extra, out string label)
        {
            AutoTestNpcDestination(c, c.Wcid, ordered[index], ordered.Count, index, out dest, out extra, out label);
        }

        /// <summary>
        /// Where one placement of NPC <paramref name="wcid"/> is. n and i are that wcid's own stable order (so <c>goto npc &lt;wcid&gt; i</c> repeats the pick), and a navto
        /// reply also names the wcid it went to (<c>wcid=</c>, before the name): with several wcids listed it is the only way to tell which one won.
        /// </summary>
        private void AutoTestNpcDestination(AutoTestCommand c, uint wcid, WcidPlacement placement, int count, int index, out Position dest, out (string, string)[] extra, out string label)
        {
            dest = AutoTestNpcPosition(placement);

            var pairs = new List<(string, string)> { ("n", count.ToString()), ("i", index.ToString()) };

            if (c.Navto)
                pairs.Add(("wcid", wcid.ToString()));

            extra = WithName(wcid, pairs.ToArray());
            label = AutoTestWeenieName(wcid);
        }

        /// <summary>The newest navto's sequence: a pick that comes back under an older one is dropped (player thread).</summary>
        private int autoTestPickSeq;

        /// <summary>
        /// navto npc with no index: the copy with the CHEAPEST ROUTE from where the player stands, not the nearest by grid distance. The grid places
        /// separate dungeon copies side by side, so the grid-nearest copy can be one the planner cannot reach, or reaches by a long way round (live run
        /// 2026-12-13: Sentry 30990, grid-nearest copy an 8-step route the client got stuck on). The copies are priced, best grid rank first, in
        /// batches of <see cref="NavCheapestPick.MaxCandidates"/> on one Nav background job (<see cref="NavRequests.PickCheapest"/>; a later batch only
        /// when no earlier one has a route), the lowest cost in the deciding batch wins, a tie goes to the earlier entry of the ranking (the better grid rank; with a wcid list, the earlier round, then the better grid rank within it, then the earlier listed wcid), and the route is then started to the winner in the ordinary way (so the winning route is planned twice). The reply's <c>i=</c> names
        /// the stable-order entry that won; with no route to any candidate it is the planner's reason (<c>noroute</c>). <c>navto npc W1,W2</c> prices the copies of
        /// all the listed wcids as one set, still in batches of 8 (up to 5 batches, so at most 40 copies): each wcid is ranked on its own and the rankings are
        /// interleaved round robin, so the first batch holds every wcid's nearest copies (live run 2026-12-17: a dropper that spawns only in other landblocks,
        /// a second that spawns in every academy). The reply's <c>wcid=</c> names the wcid that won (<c>n=</c> and <c>i=</c> are then that wcid's own stable order).
        /// </summary>
        private void AutoTestNavtoNpcCheapest(AutoTestCommand c)
        {
            if (!AutoTestNavtoNpcCopies(c, out var copies))
                return;

            // Each source is ranked on its own and the rankings are interleaved (a source with many near copies must not fill every batch of the pick). A source is a
            // wcid's own placed rows, or the places ONE generator creates it at (Via): a generator placed forty times must not crowd out one placed once.
            var grouped = copies.GroupBy(x => (x.Wcid, x.Placement.Via)).ToList();
            copies = grouped.SelectMany(g => g).ToList();
            var groups = grouped.Select(g => (IReadOnlyList<WcidPlacement>)g.Select(x => x.Placement).ToList()).ToList();
            var ranked = AutoTestNpcPick.RankedRoundRobin(groups, Location, copies.Count);
            var targets = ranked.Select(i => AutoTestNavOverride.TargetFor(AutoTestNpcPosition(copies[i].Placement), AutoTestWeenieName(copies[i].Wcid))).ToList();
            var seq = autoTestPickSeq;

            Action<IReadOnlyList<NavTarget>, Action<NavPick>, Func<bool>> pick = AutoTestHooks?.NavPickCheapest ?? NavPickCheapest;
            Func<bool> stale = () => System.Threading.Volatile.Read(ref autoTestPickSeq) != seq;

            var returned = false;

            pick(targets, answer =>
            {
                try
                {
                    AutoTestNavPicked(c, copies, ranked, seq, answer);
                }
                catch (Exception ex)
                {
                    // An answer given before the pick call returned is still inside RunAutoTest, which replies "exception" for it (as it does for a start that throws).
                    if (!returned)
                        throw;

                    log.Error($"[AutoTest] {c.Verb} pick threw for {Name}", ex);
                    SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "exception", ("type", ex.GetType().Name)));
                }
            }, stale);

            returned = true;
        }

        /// <summary>One placement of one listed NPC, with its place in that wcid's own stable order (<see cref="Index"/> of <see cref="Count"/>).</summary>
        private readonly record struct AutoTestNpcCopy(uint Wcid, WcidPlacement Placement, int Index, int Count);

        /// <summary>
        /// Every copy of every wcid the navto names, in the order the wcids were listed and each wcid's stable order within it (a tie in the pick goes to
        /// the better grid rank, then to this order). A single wcid answers exactly as before (PEND or noplacement for it). Several: PEND while ANY is still
        /// loading (every wcid is asked first, so the loads overlap); a wcid with no placement is dropped, and only when none has one is it
        /// <c>noplacement</c> (wcid= the list). False after the reply has been sent.
        /// </summary>
        private bool AutoTestNavtoNpcCopies(AutoTestCommand c, out List<AutoTestNpcCopy> copies)
        {
            copies = new List<AutoTestNpcCopy>();

            if (c.Wcids.Count < 2)
            {
                if (!AutoTestNpcPlacements(c, out var ordered))
                    return false;

                for (var i = 0; i < ordered.Count; i++)
                    copies.Add(new AutoTestNpcCopy(c.Wcid, ordered[i], i, ordered.Count));

                return true;
            }

            var source = AutoTestHooks?.Placements ?? WorldWcidPlacements.Instance;
            var lists = new List<IReadOnlyList<WcidPlacement>>();
            var eventOnly = new List<bool>();
            var pending = false;

            foreach (var wcid in c.Wcids)
            {
                if (source.TryGet(wcid, out var list, out var fallback))
                {
                    lists.Add(list);
                    eventOnly.Add(fallback);
                }
                else
                {
                    pending = true;
                    lists.Add(null);
                    eventOnly.Add(false);
                }
            }

            if (pending)
            {
                SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Pend));
                return false;
            }

            // Prefer live across the candidates too: a wcid whose every place hangs under an event that is off (the event-only fallback) is a creature that is not there now,
            // so while any other candidate has a place that spawns, the fallback-only ones are not offered to the pick (the Dryreach Tumerok Guard, nearer than the
            // droppers that really stand there). When no candidate has a live place they are all kept. Read from the live event state at each ask.
            var anyLive = Enumerable.Range(0, lists.Count).Any(i => lists[i] != null && lists[i].Count > 0 && !eventOnly[i]);

            for (var w = 0; w < c.Wcids.Count; w++)
            {
                if (lists[w] == null || lists[w].Count == 0)
                    continue;

                if (anyLive && eventOnly[w])
                    continue;

                var ordered = AutoTestOrderPlacements(lists[w]);

                for (var i = 0; i < ordered.Count; i++)
                    copies.Add(new AutoTestNpcCopy(c.Wcids[w], ordered[i], i, ordered.Count));
            }

            if (copies.Count == 0)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "noplacement", ("wcid", string.Join(",", c.Wcids))));
                return false;
            }

            return true;
        }

        private void AutoTestNavPicked(AutoTestCommand c, List<AutoTestNpcCopy> copies, List<int> ranked, int seq, NavPick answer)
        {
            // The ERR pairs a refused route carries (cell, realm), taken from the best grid-ranked copy, as a navto to it would have said.
            (string, string)[] RefusedPairs()
            {
                var pairs = AutoTestPlacePairs(AutoTestNpcPosition(copies[ranked[0]].Placement));
                return pairs.Take(1).Concat(pairs.Skip(4)).ToArray();
            }

            if (seq != autoTestPickSeq)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "stopped", RefusedPairs()));
                return;
            }

            switch (answer.Kind)
            {
                case NavPickKind.Picked:
                    var won = copies[ranked[answer.Index]];
                    AutoTestNpcDestination(c, won.Wcid, won.Placement, won.Count, won.Index, out var dest, out var extra, out var label);
                    AutoTestStartNav(c, dest, extra, label);
                    return;

                case NavPickKind.Pending:
                    SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Pend));
                    return;

                default:
                    SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, AutoTestNavReason(answer.Reason), RefusedPairs()));
                    return;
            }
        }

        private bool AutoTestResolveStep(AutoTestCommand c, out Position dest, out (string, string)[] extra, out string label)
        {
            dest = null;
            extra = Array.Empty<(string, string)>();
            label = null;

            var guide = AutoTestHooks?.Guide != null ? AutoTestHooks.Guide(c.GuideId) : QuestGuideCatalog.Current.Get(c.GuideId);

            if (guide == null)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "unknownguide", ("id", c.GuideId)));
                return false;
            }

            if (!AutoTestAssert.TryResolveStep(guide, c.StepRef, out var index))
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "unknownstep", ("ref", c.StepRef), ("steps", guide.Steps.Count.ToString())));
                return false;
            }

            // A step with parts and no place of its own stands for its first placed part, here and for the name below.
            var (placedIn, placed) = AutoTestStepOrigin.PlacedStep(guide, index);

            // The origin realm is chosen per step (AutoTestStepOrigin): realm 0 for a surface step, the guide's realm when the step's content lives there.
            dest = AutoTestStepOrigin.Resolve(AutoTestHooks?.Planner ?? QuestPinPlanner.Shared, AutoTestHooks?.Placements ?? WorldWcidPlacements.Instance,
                placedIn, placed, Location, out var pending);

            if (pending)
            {
                SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Pend));
                return false;
            }

            if (dest == null)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "noplacement", ("idx", index.ToString())));
                return false;
            }

            // A step pinned to a placed wcid (its npc, or a {wcid} pin) also says who is there.
            var pinned = AutoTestNames.PinnedWcid(placed);

            extra = pinned == 0 ? new[] { ("idx", index.ToString()) } : WithName(pinned, ("idx", index.ToString()));
            label = pinned == 0 ? guide.Title : AutoTestWeenieName(pinned) ?? guide.Title;
            return true;
        }

        private bool AutoTestResolveLoc(AutoTestCommand c, out Position dest, out (string, string)[] extra, out string label)
        {
            // No realm means realm 0, as goto npc does for a base placement: never the realm the player happens to stand in.
            var instance = Position.InstanceIDFromVars((ushort)(c.Realm ?? 0), 0, false);

            dest = new Position(c.Cell, c.X, c.Y, c.Z, 0f, 0f, 0f, 1f, instance);
            extra = Array.Empty<(string, string)>();
            label = null;
            return true;
        }

        /// <summary>
        /// <c>goto set &lt;guideId&gt; &lt;setKey&gt; [i=0]</c>: the i-th landblock of the guide's landblock set, onto a known standing place in it
        /// (<see cref="AutoTestSetPlan"/>), in the guide's realm. The detector then sees what the guide's <c>enter</c> step compares: that landblock and that realm.
        /// </summary>
        private bool AutoTestResolveSet(AutoTestCommand c, out Position dest, out (string, string)[] extra, out string label)
        {
            dest = null;
            extra = Array.Empty<(string, string)>();
            label = null;

            var guide = QuestGuideCatalog.Current.Get(c.GuideId);

            if (guide == null)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "unknownguide", ("id", c.GuideId)));
                return false;
            }

            // A cold landblock loads on a worker and answers PEND (goto npc does the same), so the action queue never waits on the world database.
            var lookup = AutoTestHooks?.Spots ?? (AutoTestSpotsHook != null ? AutoTestSetPlan.Immediate(AutoTestSpotsHook) : AutoTestSpotSource.Cache.TryGet);
            var plan = AutoTestSetPlan.Resolve(guide, c.SetKey, c.PlacementIndex, lookup);

            switch (plan.Status)
            {
                case AutoTestSetStatus.Pending:
                    SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Pend));
                    return false;

                case AutoTestSetStatus.UnknownSet:
                    SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "unknownset", ("set", c.SetKey)));
                    return false;

                case AutoTestSetStatus.BadIndex:
                    SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "badindex", ("n", plan.Count.ToString())));
                    return false;

                case AutoTestSetStatus.NoPlacement:
                    SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "noplacement", ("lb", plan.Landblock.ToString("X4"))));
                    return false;
            }

            var spot = plan.Spot;
            var instance = Position.InstanceIDFromVars((ushort)guide.Realm, 0, false);
            var inv = System.Globalization.CultureInfo.InvariantCulture;

            dest = new Position(spot.Cell, spot.X, spot.Y, spot.Z, 0f, 0f, 0f, 1f, instance);
            extra = new[]
            {
                ("lb", plan.Landblock.ToString("X4")),
                ("loc", $"{spot.Cell:X8}/{spot.X.ToString("0.##", inv)}/{spot.Y.ToString("0.##", inv)}/{spot.Z.ToString("0.##", inv)}"),
                ("n", plan.Count.ToString()), ("i", c.PlacementIndex.ToString()),
            };
            label = guide.Title;
            return true;
        }

        // ---- navto: the same destination as goto, as a Nav route -------------------------------------------------------------

        /// <summary>Test seam for the nav override and the replies of a navto: the override this player holds (null target when none).</summary>
        internal AutoTestNavOverride AutoTestNavTarget => AutoTestNav;

        private AutoTestNavOverride autoTestNav;

        /// <summary>Created on first use: a Player built without its constructor (a unit test's bare player) has no field initializers.</summary>
        private AutoTestNavOverride AutoTestNav => autoTestNav ??= new AutoTestNavOverride();

        private bool AutoTestGateOpenNow()
            => AutoTestHooks?.GateOpen != null ? AutoTestHooks.GateOpen() : AutoTestGate.IsOpenLive(Session?.AccessLevel ?? AccessLevel.Player);

        /// <summary>Logout (<see cref="LogOut_Inner"/>): a test target never outlives the session.</summary>
        private void AutoTestOnLogOut()
        {
            autoTestPickSeq++;
            autoTestNav?.Clear();
        }

        /// <summary>
        /// navto: stores the destination as the test target that indicator 0 reads FIRST (<see cref="NavLookupTarget"/>), then asks for one Nav route
        /// to indicator 0 (<see cref="NavRequests.AskTest"/>: nothing reaches the page). The reply waits for the plan: OK with the step count, PEND while
        /// the planner is not ready, or the planner's reason. Anything but a route drops the target again, so it leaves nothing behind for a later /navto quest.
        /// </summary>
        private void AutoTestStartNav(AutoTestCommand c, Position dest, (string, string)[] extra, string label)
        {
            var target = AutoTestNavOverride.TargetFor(dest, label);

            AutoTestNav.Set(target);

            Action<Action<NavSettled>> start = AutoTestHooks?.NavStart ?? (callback => NavAskTest(0, callback));

            try
            {
                start(settled =>
                {
                    try
                    {
                        AutoTestNavSettled(c, dest, extra, target, settled);
                    }
                    catch (Exception ex)
                    {
                        log.Error($"[AutoTest] {c.Verb} reply threw for {Name}", ex);
                        SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "exception", ("type", ex.GetType().Name)));
                    }
                });
            }
            catch
            {
                // A start that throws leaves no answer to come: do not leave the target set (RunAutoTest replies exception).
                if (ReferenceEquals(AutoTestNav.Target, target))
                    AutoTestNav.Clear();

                throw;
            }
        }

        private void AutoTestNavSettled(AutoTestCommand c, Position dest, (string, string)[] extra, NavTarget target, NavSettled settled)
        {
            var pairs = AutoTestPlacePairs(dest);

            if (settled.Reason == NavClearReason.None)
            {
                pairs.Add(("steps", settled.Steps.ToString()));
                pairs.AddRange(extra);
                SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Ok, null, pairs.ToArray()));
                return;
            }

            // Only the target this navto set: a newer navto that replaced it keeps its own.
            if (ReferenceEquals(AutoTestNav.Target, target))
                AutoTestNav.Clear();

            // The planner or the quest location is still loading: the runner sends the navto again on PEND.
            if (settled.Reason == NavClearReason.NotReady)
            {
                SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Pend));
                return;
            }

            SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, AutoTestNavReason(settled.Reason), pairs.Take(1).Concat(pairs.Skip(4)).ToArray()));
        }

        /// <summary>The ERR reason of a navto that got no route.</summary>
        internal static string AutoTestNavReason(NavClearReason reason) => reason switch
        {
            NavClearReason.NoRoute => "noroute",
            NavClearReason.OtherRealm => "otherrealm",
            NavClearReason.GraphFailed => "graphfailed",
            NavClearReason.TargetGone => "targetgone",
            NavClearReason.NotHere => "nothere",
            NavClearReason.Disabled => "navdisabled",
            NavClearReason.Stopped => "stopped",
            _ => "ended",
        };

        // ---- item locator: locate, goto, navto and regen item ------------------------------------------------------------------

        /// <summary>
        /// The candidate an item verb acts on: live objects first (the ground in loaded landblocks), else the static answer from the world database
        /// (PEND while it loads), put in the stable order of <see cref="AutoTestItemLocator.Order"/>, then the index given or the nearest. False after the
        /// reply (PEND or an ERR) has been sent.
        /// </summary>
        private bool AutoTestResolveItem(AutoTestCommand c, out AutoTestItemCandidate candidate, out int n, out int index, bool generatorOwnedOnly = false)
        {
            candidate = default;
            n = 0;
            index = -1;

            Func<uint, IReadOnlyList<AutoTestItemCandidate>> liveItems = AutoTestHooks?.LiveItems ?? AutoTestItemSource.Live;
            var live = liveItems(c.Wcid) ?? Array.Empty<AutoTestItemCandidate>();

            // regen acts on a generator, so for it only generator-owned candidates count: a dropped or spawned stray on the ground must not hide the generator's own.
            var pool = generatorOwnedOnly ? live.Where(l => l.HasGenerator).ToList() : live;
            var anything = live.Count > 0;

            if (pool.Count == 0)
            {
                AutoTestItemLookup lookup = AutoTestHooks?.Items ?? new AutoTestItemLookup(AutoTestItemSource.TryGetStatic);

                if (!lookup(c.Wcid, out var found))
                {
                    SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Pend));
                    return false;
                }

                found ??= Array.Empty<AutoTestItemCandidate>();
                anything |= found.Count > 0;
                pool = generatorOwnedOnly ? found.Where(f => f.Kind != AutoTestItemKind.Plain).ToList() : found;
            }

            var ordered = AutoTestItemLocator.Order(pool).ToList();

            if (ordered.Count == 0)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, anything ? "nogenerator" : "noplacement", ("wcid", c.Wcid.ToString())));
                return false;
            }

            index = AutoTestItemLocator.Pick(ordered, c.PlacementIndexGiven, c.PlacementIndex, Location);

            if (index < 0)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "badindex", ("n", ordered.Count.ToString())));
                return false;
            }

            candidate = ordered[index];
            n = ordered.Count;
            return true;
        }

        /// <summary>The reply pairs after the position fields: kind, n, i, then (live) gen=0|1, genwcid= for an owned item, nostamp=1 when a pickup would not stamp, name last.</summary>
        private (string, string)[] AutoTestItemPairs(uint wcid, AutoTestItemCandidate cand, int n, int i)
        {
            var pairs = new List<(string, string)> { ("kind", AutoTestItemLocator.Name(cand.Kind)), ("n", n.ToString()), ("i", i.ToString()) };

            if (cand.Kind == AutoTestItemKind.Live)
                pairs.Add(("gen", cand.HasGenerator ? "1" : "0"));

            if (cand.GenWcid != 0)
                pairs.Add(("genwcid", cand.GenWcid.ToString()));

            if (cand.NoStamp)
                pairs.Add(("nostamp", "1"));

            return WithName(wcid, pairs.ToArray());
        }

        private bool AutoTestResolveGotoItem(AutoTestCommand c, out Position dest, out (string, string)[] extra, out string label)
        {
            dest = null;
            extra = Array.Empty<(string, string)>();
            label = null;

            if (!AutoTestResolveItem(c, out var cand, out var n, out var i))
                return false;

            dest = cand.ToPosition();
            extra = AutoTestItemPairs(c.Wcid, cand, n, i);
            label = AutoTestWeenieName(c.Wcid);
            return true;
        }

        private void AutoTestLocateItem(AutoTestCommand c)
        {
            if (!AutoTestResolveItem(c, out var cand, out var n, out var i))
                return;

            var pairs = AutoTestPlacePairs(cand.ToPosition());

            pairs.AddRange(AutoTestItemPairs(c.Wcid, cand, n, i));
            SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Ok, null, pairs.ToArray()));
        }

        /// <summary>regen item: the owning generator of the chosen candidate spawns the item now (on its landblock's thread; the reply comes from there).</summary>
        private void AutoTestRegenItem(AutoTestCommand c)
        {
            if (!AutoTestResolveItem(c, out var cand, out var n, out var i, generatorOwnedOnly: true))
                return;

            Action<AutoTestItemCandidate, uint, Action<AutoTestRegenOutcome>> regen = AutoTestHooks?.Regen ?? AutoTestItemSource.Regen;

            regen(cand, c.Wcid, outcome =>
            {
                try
                {
                    if (outcome.Error != null)
                    {
                        var err = new List<(string, string)>();

                        if (outcome.Error == "notloaded")
                            err.Add(("lb", ((ushort)(cand.Cell >> 16)).ToString("X4")));

                        err.Add(("kind", AutoTestItemLocator.Name(cand.Kind)));
                        SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, outcome.Error, err.ToArray()));
                        return;
                    }

                    var pairs = new List<(string, string)> { ("spawned", outcome.Spawned.ToString()), ("present", outcome.Present.ToString()) };

                    if (outcome.At != null)
                        pairs.AddRange(AutoTestPlacePairs(outcome.At));

                    pairs.AddRange(AutoTestItemPairs(c.Wcid, cand, n, i));
                    SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Ok, null, pairs.ToArray()));
                }
                catch (Exception ex)
                {
                    log.Error($"[AutoTest] {c.Verb} reply threw for {Name}", ex);
                    SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "exception", ("type", ex.GetType().Name)));
                }
            });
        }

        /// <summary>
        /// reload lb: the reply is sent from the completion, after every loaded landblock has had its objects destroyed and <c>Init(true)</c> called, so it never
        /// arrives before the reload is applied. The generators repopulate asynchronously after it.
        /// </summary>
        private void AutoTestReloadLb(AutoTestCommand c)
        {
            Action<IReadOnlyList<ushort>, Action<AutoTestReloadOutcome>> reload = AutoTestHooks?.Reload ?? ((ids, done) => AutoTestReloadLive.Run(ids, this, done));

            reload(c.Landblocks, outcome =>
            {
                try
                {
                    SendAutoTest(AutoTestReloadPlan.Reply(c.Seq, c.Verb, outcome));
                }
                catch (Exception ex)
                {
                    log.Error($"[AutoTest] {c.Verb} reply threw for {Name}", ex);
                }
            });
        }

        // ---- items ----------------------------------------------------------------------------------------------------

        private List<AutoTestInvItem> AutoTestPossessions()
            => GetAllPossessions().Select(i => new AutoTestInvItem(i.Guid.Full, i.WeenieClassId, EquippedObjects.ContainsKey(i.Guid), i.WeenieType == WeenieType.Container, i)).ToList();

        private void AutoTestResetInv(AutoTestCommand c)
        {
            var (removed, kept, failed) = AutoTestInvPlan.Run(AutoTestPossessions(), new HashSet<uint>(c.Keep), item => TryConsumeFromInventoryWithNetworking((WorldObject)item.Tag));

            SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, failed == 0 ? AutoTestReply.Ok : AutoTestReply.Err, null,
                ("removed", removed.ToString()), ("kept", kept.ToString()), ("failed", failed.ToString())));
        }

        private WorldObject AutoTestCreate(ACE.Entity.Models.Weenie weenie)
            => AutoTestHooks?.Create != null ? AutoTestHooks.Create(weenie) : WorldObjectFactory.CreateNewWorldObject(weenie);

        private int AutoTestFreeSlots() => AutoTestHooks?.FreeSlots != null ? AutoTestHooks.FreeSlots() : GetFreeInventorySlots();

        private void AutoTestGive(AutoTestCommand c)
        {
            var weenie = AutoTestWeenie(c.Wcid);

            if (weenie != null && !AutoTestGuard.CanGive(weenie.WeenieType))
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "badtype", ("type", weenie.WeenieType.ToString())));
                return;
            }

            var first = weenie == null ? null : AutoTestCreate(weenie);

            if (first == null)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "noweenie", ("wcid", c.Wcid.ToString())));
                return;
            }

            // A stackable weenie goes out in stacks of its MaxStackSize; anything else is one object per unit.
            var maxStack = first.MaxStackSize is ushort m && m > 1 ? (int)m : 1;
            var stackable = maxStack > 1;
            var slots = stackable ? (c.Count + maxStack - 1) / maxStack : c.Count;

            // The whole grant or none of it: a free-slot check up front, so a full pack never leaves a half grant.
            if (AutoTestFreeSlots() < slots)
            {
                first.Destroy();
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "nospace", ("need", slots.ToString()), ("free", AutoTestFreeSlots().ToString())));
                return;
            }

            var remaining = c.Count;
            var given = 0;

            for (var i = 0; i < slots; i++)
            {
                var item = i == 0 ? first : AutoTestCreate(weenie);

                if (item == null)
                    break;

                var units = stackable ? Math.Min(maxStack, remaining) : 1;

                if (stackable)
                    item.SetStackSize(units);

                if (!(AutoTestHooks?.Place != null ? AutoTestHooks.Place(item) : TryCreateInInventoryWithNetworking(item)))
                {
                    item.Destroy();
                    break;
                }

                remaining -= units;
                given += units;
            }

            var givePairs = new List<(string, string)>
            {
                ("wcid", c.Wcid.ToString()), ("given", given.ToString()), ("have", AutoTestAssert.ItemCount(this, EquippedObjects.Values, c.Wcid).ToString()),
            };

            // name= only on the OK reply (a partial grant is an ERR and keeps its shape).
            if (given == c.Count)
                givePairs = WithName(c.Wcid, givePairs.ToArray()).ToList();

            SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, given == c.Count ? AutoTestReply.Ok : AutoTestReply.Err, given == c.Count ? null : "partial", givePairs.ToArray()));
        }

        private void AutoTestSpawn(AutoTestCommand c)
        {
            var weenie = DatabaseManager.World.GetCachedWeenie(c.Wcid);

            if (weenie == null)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "noweenie", ("wcid", c.Wcid.ToString())));
                return;
            }

            if (!AdminCommands.VerifyCreateWeenieType(weenie.WeenieType))
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "badtype", ("type", weenie.WeenieType.ToString())));
                return;
            }

            var guids = new List<string>();

            for (var i = 0; i < c.Count; i++)
            {
                var obj = WorldObjectFactory.CreateNewWorldObject(weenie);

                if (obj == null)
                    break;

                // The same placement /create uses: a few metres in front of the player, creatures further out.
                obj.Location = obj.WeenieType == WeenieType.Creature
                    ? Location.InFrontOf(5f, true)
                    : Location.InFrontOf(Math.Max(2, obj.UseRadius ?? 2));

                obj.Location.LandblockId = new LandblockId(obj.Location.GetCell());

                if (obj.EnterWorld())
                    guids.Add(obj.Guid.Full.ToString("X8"));
            }

            var spawnPairs = new List<(string, string)> { ("wcid", c.Wcid.ToString()), ("n", guids.Count.ToString()) };

            // name= only on the OK reply, between n and the guid list.
            if (guids.Count == c.Count)
                spawnPairs = AutoTestNames.WithName(spawnPairs, weenie.GetName()).ToList();

            SendAutoTest(AutoTestReply.Paged(c.Seq, c.Verb, guids.Count == c.Count ? AutoTestReply.Ok : AutoTestReply.Err, spawnPairs, "guids", guids));
        }

        // ---- tracker: track, assert tracked, kill, goto set -----------------------------------------------------------

        /// <summary>
        /// <c>track &lt;guideId|none&gt;</c>. The Locked and season rules /quest track applies, plus the area rule the web Track op applies (the chat command
        /// passes no landblock, so it never refuses an area guide; this verb is stricter than chat, the same as the web op). One decision
        /// (<see cref="QuestTrackerCommandService.CheckTrackable"/>: area, then Locked, then season), answered as a code instead of a sentence, then the same write (<see cref="WriteQuestTrackerPrimary"/>, which
        /// re-arms the leave check and the step observer) and the same feed resync. Exact guide id only: no title prefix, so a typo is unknownguide.
        /// </summary>
        private void AutoTestTrack(AutoTestCommand c)
        {
            // Tracking (or untracking) a guide hands indicator 0 back to the quest.
            AutoTestNav.Clear();

            if (c.None)
            {
                WriteQuestTrackerPrimary(null);
                QuestTracker?.Resync();
                SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Ok, null, ("guide", "none")));
                return;
            }

            var catalog = QuestGuideCatalog.Current;
            var guide = catalog.Get(c.GuideId);

            if (guide == null)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "unknownguide", ("id", c.GuideId)));
                return;
            }

            // The tracker's own kill switch: with it off nothing would detect, and /quest track says "turned off".
            if (!QuestTrackerReplies.IsEnabled())
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "disabled"));
                return;
            }

            // The Locked and season checks read the world quest rows the guide and the guides it requires name; a cold cache answers PEND.
            var warm = AutoTestAssert.WarmStamps(guide).ToList();

            foreach (var requiredId in guide.RequiresGuides)
                if (catalog.Get(requiredId) is QuestGuide required)
                    warm.AddRange(AutoTestAssert.WarmStamps(required));

            if (!WorldQuestStatusQuestCache.Instance.EnsureCached(warm.Distinct(StringComparer.OrdinalIgnoreCase)))
            {
                SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Pend));
                return;
            }

            var landblock = Location == null ? (ushort?)null : (ushort)(Location.Cell >> 16);
            var check = QuestTrackerCommandService.CheckTrackable(guide, catalog, AutoTestFacts(), GetProperty(PropertyString.QuestTrackerPrimary), landblock);

            if (AutoTestTrackPlan.ReasonOf(check.Kind) is string reason)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, reason, ("id", guide.Id)));
                return;
            }

            WriteQuestTrackerPrimary(QuestTrackerPrimary.Format(guide.Id));
            QuestTracker?.Resync();
            SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Ok, null, ("guide", guide.Id)));
        }

        private void AutoTestAssertTracked(AutoTestCommand c)
        {
            var primary = GetProperty(PropertyString.QuestTrackerPrimary);
            var pass = AutoTestTrackPlan.IsTracked(primary, c.None ? "none" : c.GuideId);

            SendAutoTest(AutoTestReply.Line(c.Seq, c.Verb, pass ? AutoTestReply.Pass : AutoTestReply.Fail, null, ("have", AutoTestTrackPlan.TrackedId(primary))));
        }

        /// <summary>The most times one creature is hit with its own current health before it is called unkillable (a ward can absorb a hit).</summary>
        private const int AutoTestKillAttempts = 5;

        /// <summary>
        /// Kills one creature with this player as the attacker, through the normal damage path: <c>Smite(this, useTakeDamage: true)</c> deals the
        /// creature's remaining health with <c>TakeDamage</c>, which records this player in the creature's damage history and runs <c>OnDeath</c> (kill
        /// tasks, the tracker kill detectors, class abilities, XP) and <c>Die</c>, exactly as a landed killing blow would. The plain Smite (no
        /// TakeDamage) records no damage and would credit nobody. Returns whether the creature is dead.
        /// </summary>
        internal bool AutoTestKillCreature(Creature creature)
        {
            for (var i = 0; i < AutoTestKillAttempts && !creature.IsDead; i++)
                creature.Smite(this, useTakeDamage: true);

            return creature.IsDead;
        }

        /// <summary>Spawns one creature five metres in front of the player (as spawn does), puts it in the world and kills it. A creature that survives every blow is destroyed, not left standing.</summary>
        private bool AutoTestSpawnAndKillOne(ACE.Entity.Models.Weenie weenie)
        {
            if (WorldObjectFactory.CreateNewWorldObject(weenie) is not Creature creature)
                return false;

            creature.Location = Location.InFrontOf(5f, true);
            creature.Location.LandblockId = new LandblockId(creature.Location.GetCell());

            if (!creature.EnterWorld())
                return false;

            if (AutoTestKillCreature(creature))
                return true;

            creature.Destroy();
            return false;
        }

        private void AutoTestKill(AutoTestCommand c)
        {
            var weenie = AutoTestWeenie(c.Wcid);

            if (weenie == null)
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "noweenie", ("wcid", c.Wcid.ToString())));
                return;
            }

            if (!AutoTestGuard.CanKill(weenie.WeenieType))
            {
                SendAutoTest(AutoTestReply.Error(c.Seq, c.Verb, "badtype", ("type", weenie.WeenieType.ToString())));
                return;
            }

            var killed = 0;

            var killOne = AutoTestHooks?.KillOne ?? AutoTestSpawnAndKillOne;

            for (var i = 0; i < c.Count; i++)
            {
                // The first creature that cannot be spawned or killed ends the run: the reply is partial with what died so far.
                if (!killOne(weenie))
                    break;

                killed++;
            }

            var pairs = AutoTestNames.WithName(new[] { ("killed", killed.ToString()) }, weenie.GetName());

            SendAutoTest(killed == c.Count
                ? AutoTestReply.Line(c.Seq, c.Verb, AutoTestReply.Ok, null, pairs)
                : AutoTestReply.Error(c.Seq, c.Verb, "partial", pairs.Append(("want", c.Count.ToString())).ToArray()));
        }

        // ---- snapshots ------------------------------------------------------------------------------------------------

        private void AutoTestSnapshotInv(AutoTestCommand c)
        {
            var items = AutoTestInvPlan.Select(AutoTestPossessions(), null).ToConsume
                .Select(i => (WorldObject)i.Tag)
                .GroupBy(i => i.WeenieClassId)
                .OrderBy(g => g.Key)
                .Select(g => AutoTestReply.Item(g.Key.ToString(), g.Sum(i => (long)(i.StackSize ?? 1))))
                .ToList();

            SendAutoTest(AutoTestReply.Paged(c.Seq, c.Verb, AutoTestReply.Ok, new[] { ("n", items.Count.ToString()) }, "items", items));
        }

        private void AutoTestSnapshotStamps(AutoTestCommand c)
        {
            var catalog = QuestGuideCatalog.Current;
            var rows = QuestManager.GetQuests().Where(q => q != null);

            if (c.Filter != null)
            {
                var guide = catalog.Get(c.Filter);

                if (guide != null)
                {
                    var names = new HashSet<string>(AutoTestResetPlan.RowsFor(guide, catalog.WrapsOf(guide).Select(w => w.Bound)), StringComparer.OrdinalIgnoreCase);
                    rows = rows.Where(q => names.Contains(q.QuestName));
                }
                else
                    rows = rows.Where(q => q.QuestName.StartsWith(c.Filter, StringComparison.OrdinalIgnoreCase));
            }

            var items = rows
                .OrderBy(q => q.QuestName, StringComparer.OrdinalIgnoreCase)
                .Select(q => AutoTestReply.Item(q.QuestName, q.NumTimesCompleted))
                .ToList();

            SendAutoTest(AutoTestReply.Paged(c.Seq, c.Verb, AutoTestReply.Ok, new[] { ("n", items.Count.ToString()) }, "stamps", items));
        }
    }
}
