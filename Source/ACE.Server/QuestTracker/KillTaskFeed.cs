using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using ACE.Server.Pvp.Templates;
using ACE.Server.QuestTracker.Portals.Nav;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// The kill task rows of ONE v8 session (Docs/WebClient/quest-tracker-v8.md, kind 8): what the client holds, what changed, and when a row
    /// changes by itself. <see cref="QuestTrackerFeed"/> owns it and only a v8 session has one.
    ///
    /// Threading: the Note* methods run on ANY thread and only mark (an array write per task that reads the stamp or item; nothing is evaluated
    /// and, but for a kill no guide reads, nothing is allocated). Everything else is the flushing thread's.
    ///
    /// Cost: a flush that finds nothing marked and nothing due compares a few values, at most every 250 ms. A task is evaluated when it is marked,
    /// when its own next change comes, or when a whole list is owed (Subscribe, reload, kill switch back on, names arriving, the mule or PvP
    /// template state changing).
    ///
    /// A list is never built over world quest rows that are still loading: it waits, looking every
    /// <see cref="QuestTrackerFeed.WorldQuestWarmRetryMs"/>, and after <see cref="QuestTrackerFeed.LogWarmGiveUpMs"/> only every
    /// <see cref="QuestTrackerFeed.FailureRetryMs"/>.
    /// </summary>
    internal sealed class KillTaskFeed
    {
        /// <summary>What the hooks write: published as one reference so a hook never pairs one catalog's index with another's flags.</summary>
        private sealed class Marks
        {
            public Marks(KillTaskCatalog tasks)
            {
                Tasks = tasks;
                Index = new Dictionary<KillTask, int>(ReferenceEqualityComparer.Instance);

                for (var i = 0; i < tasks.Tasks.Count; i++)
                    Index[tasks.Tasks[i]] = i;

                Flags = new int[tasks.Tasks.Count];
                ReadingItems = tasks.Tasks.Where(t => t.Guide.ReferencedItemWcids.Count > 0).ToArray();
            }

            public readonly KillTaskCatalog Tasks;
            public readonly Dictionary<KillTask, int> Index;
            public readonly int[] Flags;
            public readonly KillTask[] ReadingItems;
            public int Any;

            public void Mark(KillTask task)
            {
                Volatile.Write(ref Flags[Index[task]], 1);
                Volatile.Write(ref Any, 1);
            }
        }

        private sealed class Row
        {
            public KillTask Task;

            /// <summary>The row's bytes as the client holds them; null when the client has no such row.</summary>
            public byte[] Sent;

            public uint NextChangeUnix;

            /// <summary>CounterCleared: the character was Ready this session and the turn-in has not been seen yet.</summary>
            public bool WasReady;

            public uint ClearedAtUnix;
            public uint TurnedInAtUnix;

            /// <summary>Asked for by Track: on the list for the rest of the session, shown even when not taken.</summary>
            public bool Tracked;

            /// <summary>Put on the list by Random, until the next one: shown even when not taken.</summary>
            public bool Picked;

            /// <summary>A Track or a Random waits for its answer: the next change carries the row whatever it is, marked Asked.</summary>
            public bool Answer;
        }

        /// <summary>A counter no guide knows, as the kills of this session reported it.</summary>
        private sealed class Loose
        {
            public string Name;
            public int Have;
            public int Need;
            public uint TouchedAtUnix;
            public byte[] Sent;
        }

        private readonly QuestTrackerFeedEnvironment env;
        private readonly Func<uint> wireVersion;

        // ---- any thread ----
        private volatile Marks marks;
        private readonly ConcurrentDictionary<string, (string Name, int Have, int Need)> looseKills = new(StringComparer.OrdinalIgnoreCase);
        private int looseKilled;
        private readonly ConcurrentDictionary<string, byte> looseStamps = new(StringComparer.OrdinalIgnoreCase);
        private int looseDirty;

        // ---- the flushing thread ----
        private readonly Dictionary<string, Row> rows = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Loose> loose = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<KillTask> due = new();
        private QuestGuideCatalog builtFor;
        private IKillTaskNames names;
        private KillTaskDirections directions;
        private int placesSeen;
        private string pickedId;
        private bool listOwed = true;
        private bool listHasNames;
        private bool sendNow = true;
        private bool blocked;
        private int seenEpoch;
        private long nextCheckMs;
        private long giveUpAtMs;
        private uint nextDueUnix;

        /// <summary>Tasks evaluated so far. For tests: proves hooks do not evaluate and marks are honoured.</summary>
        internal int EvaluationCount;

        public KillTaskFeed(QuestTrackerFeedEnvironment env, Func<uint> wireVersion)
        {
            this.env = env;
            this.wireVersion = wireVersion;
            seenEpoch = env.ReloadEpoch();
        }

        // ------------------------------------------------------------------ hooks (any thread: mark only)

        public void NoteQuest(string questName)
        {
            var m = marks;

            if (m == null || string.IsNullOrEmpty(questName))
                return;

            var readers = m.Tasks.ReadersOfStamp(questName);

            for (var i = 0; i < readers.Count; i++)
                m.Mark(readers[i]);

            if (looseStamps.ContainsKey(questName))
                Volatile.Write(ref looseDirty, 1);
        }

        public void NoteItem(uint wcid)
        {
            var m = marks;

            if (m == null || wcid > int.MaxValue)
                return;

            var readers = m.Tasks.ReadersOfItem((int)wcid);

            for (var i = 0; i < readers.Count; i++)
                m.Mark(readers[i]);
        }

        /// <summary>A container moved, which changes the counts of everything inside it.</summary>
        public void NoteContainer()
        {
            var m = marks;

            if (m == null)
                return;

            for (var i = 0; i < m.ReadingItems.Length; i++)
                m.Mark(m.ReadingItems[i]);
        }

        /// <summary>A kill was credited to <paramref name="stamp"/>. Kept only when no guide reads it and its quest has a limit.</summary>
        public void NoteLooseKill(string stamp, string creatureName, int have, int need)
        {
            if (string.IsNullOrEmpty(stamp) || need <= 0 || env.Catalog().GuideIdsForStamp(stamp).Count > 0)
                return;

            looseKills[stamp] = (creatureName ?? "", have, need);
            looseStamps[stamp] = 1;
            Volatile.Write(ref looseKilled, 1);
        }

        // ------------------------------------------------------------------ the flushing thread

        /// <summary>A Subscribe: the whole list follows the tracker.</summary>
        public void Resubscribe()
        {
            listOwed = true;
            sendNow = true;
        }

        /// <summary>The kill switch is off: Disabled cleared the client's rows.</summary>
        public void Cleared()
        {
            foreach (var row in rows.Values)
                row.Sent = null;

            foreach (var l in loose.Values)
                l.Sent = null;

            listOwed = true;
            sendNow = true;
        }

        /// <summary>Track of a kill task: its row joins the list for the session and is sent whatever it is.</summary>
        public void ShowTracked(KillTask task)
        {
            var row = RowOf(task);
            row.Tracked = true;
            Answer(task, row);
        }

        /// <summary>Random picked a kill task: its row is on the list until the next Random, or for good once taken or tracked.</summary>
        public void ShowPicked(KillTask task)
        {
            var row = RowOf(task);
            row.Picked = true;
            pickedId = task.Guide.Id;
            Answer(task, row);
        }

        /// <summary>A new Random: the last pick's row goes unless something else keeps it.</summary>
        public void DropPick()
        {
            if (pickedId != null && rows.TryGetValue(pickedId, out var row))
            {
                row.Picked = false;
                row.Answer &= row.Tracked;
                Show(row.Task);
            }

            pickedId = null;
        }

        private void Answer(KillTask task, Row row)
        {
            row.Answer = true;
            Show(task);
        }

        private void Show(KillTask task)
        {

            var m = marks;

            if (m != null && m.Index.ContainsKey(task))
                m.Mark(task);

            sendNow = true;
        }

        /// <summary>Why this character has no kill tasks (a mule or a PvP template makes no quest progress), as a chat line; null when it has them.</summary>
        public static string NoProgressLine(IQuestTrackerFacts facts)
            => facts.IsMule ? MuleLine : facts.IsPvpTemplate ? PvpTemplateText.ProgressionLocked : null;

        /// <summary>The words of <c>Player.GetMuleRefusal(AdvanceQuest)</c>, not called so that no rule here runs Player's type initializer.</summary>
        private const string MuleLine = "A mule cannot make quest progress.";

        public void Flush(long now)
        {
            if (!sendNow && now < nextCheckMs)
                return;

            sendNow = false;
            nextCheckMs = now + QuestTrackerFeed.CoalesceMs;

            var catalog = env.Catalog();
            var m = marks;

            if (m == null || !ReferenceEquals(catalog, builtFor))
                m = Rebind(catalog);

            var epoch = env.ReloadEpoch();

            if (epoch != seenEpoch)
            {
                seenEpoch = epoch;
                directions = KillTaskDirections.For(m.Tasks, env.Pins, epoch);
                listOwed = true;
            }

            var makesNoProgress = NoProgressLine(env.Facts) != null;

            if (makesNoProgress != blocked)
            {
                blocked = makesNoProgress;
                listOwed = true;
            }

            // The list that went out had no names, or places still loading: send it again with them.
            if (!listHasNames && names.Ready)
                listOwed = true;

            var answers = directions.Resolve(now, env.RunBackground);

            try
            {
                if (listOwed)
                    SendList(m, now);
                else
                    SendChanges(m, answers);
            }
            catch
            {
                // Marks may be spent and rows half updated: the next try sends the whole list.
                listOwed = true;
                throw;
            }
        }

        private Marks Rebind(QuestGuideCatalog catalog)
        {
            var m = new Marks(KillTaskCatalog.Of(catalog));
            builtFor = catalog;
            names = env.KillTaskNameSource(m.Tasks);
            directions = KillTaskDirections.For(m.Tasks, env.Pins, seenEpoch);
            listOwed = true;

            // Session memory (tracked, last turn-in) follows the quest id into the new catalog.
            foreach (var (id, row) in rows.ToList())
            {
                var task = m.Tasks.Get(id);

                if (task == null)
                    rows.Remove(id);
                else
                    row.Task = task;
            }

            // A counter that now has a guide is that guide's row.
            foreach (var stamp in loose.Keys.Concat(looseKills.Keys).Where(s => catalog.GuideIdsForStamp(s).Count > 0).ToList())
            {
                looseKills.TryRemove(stamp, out _);
                Forget(stamp);
            }

            // Published before anything is read, so a hook from here on is not lost.
            marks = m;
            return m;
        }

        private Row RowOf(KillTask task)
        {
            if (!rows.TryGetValue(task.Guide.Id, out var row))
                rows[task.Guide.Id] = row = new Row { Task = task };

            row.Task = task;
            return row;
        }

        private void SendList(Marks m, long now)
        {
            if (!blocked && !env.EnsureWorldQuests(m.Tasks.WorldStamps))
            {
                if (giveUpAtMs == 0)
                    giveUpAtMs = now + QuestTrackerFeed.LogWarmGiveUpMs;

                nextCheckMs = now + (now < giveUpAtMs ? QuestTrackerFeed.WorldQuestWarmRetryMs : QuestTrackerFeed.FailureRetryMs);
                return;
            }

            giveUpAtMs = 0;

            // Cleared before anything is read, so a hook that fires meanwhile asks again.
            Interlocked.Exchange(ref m.Any, 0);

            for (var i = 0; i < m.Flags.Length; i++)
                Interlocked.Exchange(ref m.Flags[i], 0);

            var list = new List<byte[]>();
            var answered = new List<byte[]>();
            var withNames = names.Ready;
            var answers = directions.Answers;

            if (!blocked)
            {
                var facts = env.Facts.BatchView();

                foreach (var task in m.Tasks.Tasks)
                {
                    rows.TryGetValue(task.Guide.Id, out var row);
                    var view = Look(task, ref row, facts);

                    if (row == null)
                        continue;

                    row.Sent = view == null ? null : QuestTrackerWire.EncodeKillTaskRow(view);

                    if (row.Sent != null)
                        list.Add(row.Sent);

                    // A full list carries no Asked: the answer follows it as a change.
                    if (row.Answer && view != null)
                        answered.Add(AsAnswer(view));

                    row.Answer = false;
                }

                TakeLooseKills(facts);
                Interlocked.Exchange(ref looseDirty, 0);

                foreach (var (stamp, l) in loose.ToList())
                {
                    l.Sent = LooseRow(stamp, l, facts);

                    if (l.Sent == null)
                        Forget(stamp);
                    else
                        list.Add(l.Sent);
                }
            }

            foreach (var message in QuestTrackerWire.PackKillTasks(env.NowUnix(), list, wireVersion(), list: true))
                env.Send(message);

            if (blocked)
                NoAnswer();
            else
                SendRows(answered);

            listOwed = false;
            listHasNames = withNames;
            placesSeen = answers;
            ScheduleNext();
        }

        private void SendChanges(Marks m, int answers)
        {
            due.Clear();

            if (Interlocked.Exchange(ref m.Any, 0) != 0)
                for (var i = 0; i < m.Flags.Length; i++)
                    if (Interlocked.Exchange(ref m.Flags[i], 0) != 0)
                        due.Add(m.Tasks.Tasks[i]);

            if (nextDueUnix != 0 && env.Facts.NowUnix >= nextDueUnix)
                foreach (var row in rows.Values)
                    if (row.NextChangeUnix != 0 && row.NextChangeUnix <= env.Facts.NowUnix && !due.Contains(row.Task))
                        due.Add(row.Task);

            // More places are known: the rows the client holds are read again, and those whose flag changed go out together.
            if (answers != placesSeen)
            {
                placesSeen = answers;

                foreach (var row in rows.Values)
                    if (row.Sent != null && !due.Contains(row.Task))
                        due.Add(row.Task);
            }

            var looseWork = Volatile.Read(ref looseKilled) != 0 || Volatile.Read(ref looseDirty) != 0;

            if (due.Count == 0 && !looseWork)
                return;

            // Blocked: the empty list stands until the state flips back.
            if (blocked)
            {
                NoAnswer();
                return;
            }

            var facts = due.Count > 1 ? env.Facts.BatchView() : env.Facts;
            var changed = new List<byte[]>();

            foreach (var task in due)
            {
                if (!env.EnsureWorldQuests(task.WorldStamps))
                {
                    m.Mark(task);
                    continue;
                }

                rows.TryGetValue(task.Guide.Id, out var row);
                var view = Look(task, ref row, facts);

                if (row == null)
                    continue;

                var answer = row.Answer;
                row.Answer = false;

                // What is remembered never carries Asked, so losing it is not a change.
                var bytes = view == null ? null : QuestTrackerWire.EncodeKillTaskRow(view);

                if (bytes != null)
                {
                    if (answer)
                        changed.Add(AsAnswer(view));
                    else if (row.Sent == null || !bytes.AsSpan().SequenceEqual(row.Sent))
                        changed.Add(bytes);
                }
                else if (row.Sent != null || answer)
                    changed.Add(GoneRow(task.Guide.Id));

                row.Sent = bytes;
            }

            if (looseWork)
            {
                Interlocked.Exchange(ref looseDirty, 0);
                TakeLooseKills(facts);

                foreach (var (stamp, l) in loose.ToList())
                {
                    var bytes = LooseRow(stamp, l, facts);

                    if (bytes == null)
                    {
                        if (l.Sent != null)
                            changed.Add(GoneRow(LooseId(stamp)));

                        Forget(stamp);
                    }
                    else if (l.Sent == null || !bytes.AsSpan().SequenceEqual(l.Sent))
                    {
                        changed.Add(bytes);
                        l.Sent = bytes;
                    }
                }
            }

            ScheduleNext();
            SendRows(changed);
        }

        private void SendRows(List<byte[]> changed)
        {
            if (changed.Count == 0)
                return;

            foreach (var message in QuestTrackerWire.PackKillTasks(env.NowUnix(), changed, wireVersion(), list: false))
                env.Send(message);
        }

        private void NoAnswer()
        {
            foreach (var row in rows.Values)
                row.Answer = false;
        }

        private static byte[] AsAnswer(KillTaskRowView view)
            => QuestTrackerWire.EncodeKillTaskRow(view with { Flags = view.Flags | KillTaskRowFlags.Asked });

        private void ScheduleNext()
        {
            uint next = 0;

            foreach (var row in rows.Values)
                if (row.NextChangeUnix != 0 && (next == 0 || row.NextChangeUnix < next))
                    next = row.NextChangeUnix;

            nextDueUnix = next;
        }

        /// <summary>
        /// Evaluates one task and returns its row, or null when the client should not have the row. <paramref name="row"/> stays null for
        /// a task the session has never had a reason to remember.
        /// </summary>
        private KillTaskRowView Look(KillTask task, ref Row row, IQuestTrackerFacts facts)
        {
            EvaluationCount++;

            uint cleared = 0;

            if (task.End == KillTaskEnd.CounterCleared && row != null)
            {
                if (AnyCounterHeld(task, facts))
                    row.ClearedAtUnix = 0;
                else if (row.WasReady)
                {
                    row.ClearedAtUnix = (uint)facts.NowUnix;
                    row.WasReady = false;
                }

                cleared = row.ClearedAtUnix;
            }

            var status = KillTaskEvaluator.Evaluate(task, facts, cleared);

            if (row == null)
            {
                if (status.State is KillTaskState.Gone or KillTaskState.NotTaken)
                    return null;

                row = RowOf(task);
            }

            if (status.State == KillTaskState.Ready)
                row.WasReady = true;

            // Asked for by Track or Random: one that can be taken again is on the list.
            var asked = row.Tracked || row.Picked;

            if (asked)
                status = KillTaskEvaluator.AsAsked(status, task.Guide, facts);

            if (status.TurnedInAtUnix > row.TurnedInAtUnix)
                row.TurnedInAtUnix = status.TurnedInAtUnix;

            row.NextChangeUnix = KillTaskEvaluator.NextChangeUnix(status);

            if (status.State == KillTaskState.Gone || (status.State == KillTaskState.NotTaken && !asked))
                return null;

            var hasPlace = directions.Has(task, status.StepIndex, NavTargets.TakesTask(status.State));
            return View(task, status, row.TurnedInAtUnix, names, hasPlace);
        }

        private static bool AnyCounterHeld(KillTask task, IQuestTrackerFacts facts)
        {
            for (var i = 0; i < task.Counters.Count; i++)
                if (facts.HasQuest(task.Counters[i].Stamp))
                    return true;

            return false;
        }

        /// <summary>The wire row of an evaluated task (not a Gone one).</summary>
        internal static KillTaskRowView View(KillTask task, KillTaskStatus status, uint turnedInAtUnix, IKillTaskNames names, bool hasPlace)
        {
            var guide = task.Guide;
            var first = KillTaskEvaluator.FirstRequired(guide);
            var index = status.StepIndex;
            var step = index >= 0 && index < guide.Steps.Count ? guide.Steps[index] : null;
            var inProgress = status.State == KillTaskState.InProgress;

            // The giver stands in for a first step that names nobody and has no place of its own.
            var giverStandsIn = index == first && step != null && step.Npc == null && step.EffectivePin == null && guide.Giver != null;
            var npc = inProgress ? NameOf(guide, task.LastStep, task.LastStep == first && giverStandsIn, names) : NameOf(guide, index, giverStandsIn, names);

            var text = "";

            if (step != null)
            {
                if (inProgress)
                    text = index == task.CounterStep ? "" : step.Text;
                else if (step.Npc == null && !giverStandsIn)
                    text = step.Text;
            }

            var flags = (KillTaskRowFlags)0;

            if (task.AnyCounter)
                flags |= KillTaskRowFlags.AnyCounter;

            if (hasPlace)
                flags |= KillTaskRowFlags.Directions;

            var counters = new KillTaskCounterView[Math.Min(status.Counters.Count, QuestTrackerWire.MaxKillTaskCounters)];

            for (var i = 0; i < counters.Length; i++)
            {
                var (stamp, have, need) = status.Counters[i];
                counters[i] = new KillTaskCounterView(Clamp(have), Clamp(need), names.Creature(stamp) ?? "");
            }

            return new KillTaskRowView(status.State, flags, status.TouchedAtUnix, turnedInAtUnix, status.AvailableAtUnix, guide.Id, guide.Title,
                npc, text ?? "", counters);
        }

        private static string NameOf(QuestGuide guide, int stepIndex, bool giverStandsIn, IKillTaskNames names)
        {
            if (stepIndex < 0 || stepIndex >= guide.Steps.Count)
                return "";

            if (guide.Steps[stepIndex].Npc is int npc && npc > 0)
                return (guide.Giver != null && guide.Giver.Wcid == npc ? guide.Giver.Name : names.Npc(npc)) ?? "";

            return giverStandsIn ? guide.Giver.Name ?? "" : "";
        }

        private static ushort Clamp(int n) => (ushort)Math.Clamp(n, 0, ushort.MaxValue);

        // ------------------------------------------------------------------ counters no guide knows

        private static string LooseId(string stamp) => "#" + stamp;

        private void TakeLooseKills(IQuestTrackerFacts facts)
        {
            if (Interlocked.Exchange(ref looseKilled, 0) == 0)
                return;

            foreach (var stamp in looseKills.Keys)
            {
                if (!looseKills.TryRemove(stamp, out var kill))
                    continue;

                if (!loose.TryGetValue(stamp, out var l))
                    loose[stamp] = l = new Loose();

                l.Name = kill.Name;
                l.Have = kill.Have;
                l.Need = kill.Need;
                l.TouchedAtUnix = (uint)facts.NowUnix;
            }
        }

        /// <summary>The row of a loose counter, or null once its registry row is gone.</summary>
        private byte[] LooseRow(string stamp, Loose l, IQuestTrackerFacts facts)
        {
            if (!facts.HasQuest(stamp))
                return null;

            l.Have = Math.Max(0, facts.GetQuestSolves(stamp));

            return QuestTrackerWire.EncodeKillTaskRow(new KillTaskRowView(
                l.Have >= l.Need ? KillTaskState.Ready : KillTaskState.InProgress, KillTaskRowFlags.NoGuide, l.TouchedAtUnix, 0, 0,
                LooseId(stamp), l.Name, "", "", new[] { new KillTaskCounterView(Clamp(l.Have), Clamp(l.Need), l.Name) }));
        }

        private void Forget(string stamp)
        {
            loose.Remove(stamp);
            looseStamps.TryRemove(stamp, out _);
        }

        private static byte[] GoneRow(string id) => QuestTrackerWire.EncodeKillTaskRow(
            new KillTaskRowView(KillTaskState.Gone, 0, 0, 0, 0, id, "", "", "", Array.Empty<KillTaskCounterView>()));
    }
}
