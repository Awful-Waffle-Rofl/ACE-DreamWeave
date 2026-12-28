using ACE.Entity;
using ACE.Server.Pins;

namespace ACE.Server.QuestTracker.Portals.Nav
{
    /// <summary>Where a route goes: the position, its realm and the label of the final Walk step.</summary>
    public sealed record NavTarget(Position Position, ushort Realm, string Label);

    public enum NavLookupState : byte { Found, Gone, Pending }

    /// <summary>The answer to "where does this indicator point now". <see cref="Message"/> is the chat line for a Gone answer (null for the generic one).</summary>
    public readonly record struct NavTargetLookup(NavLookupState State, NavTarget Target, string Message = null)
    {
        public static NavTargetLookup Found(NavTarget target) => new NavTargetLookup(NavLookupState.Found, target);
        public static NavTargetLookup Gone(string message = null) => new NavTargetLookup(NavLookupState.Gone, null, message);
        public static NavTargetLookup Pending() => new NavTargetLookup(NavLookupState.Pending, null);
    }

    /// <summary>
    /// Where an indicator points, as pure functions over plain values (no Player), so the lookup a route request makes is tested
    /// as it runs. Player_Nav.cs gathers the inputs on the player thread and calls these.
    /// </summary>
    public static class NavTargets
    {
        /// <summary>What /navto quest says with no tracked quest.</summary>
        public const string NoQuestMessage = "Track a quest first (/quest track <id or title>).";

        /// <summary>The name a pin goes by in a step label and in chat: its label, or "pin N".</summary>
        public static string PinName(PinRecord r, int slot) => string.IsNullOrEmpty(r?.Label) ? $"pin {slot}" : r.Label;

        /// <summary>
        /// Indicators 1-5. Gone when pins are off (<paramref name="disabledMessage"/>) or the slot is empty. A hidden pin is still a target (hiding
        /// only stops it being drawn).
        /// </summary>
        public static NavTargetLookup ForPin(PinRecord pin, int slot, bool pinsEnabled, string disabledMessage)
        {
            if (!pinsEnabled)
                return NavTargetLookup.Gone(disabledMessage);

            if (pin == null)
                return NavTargetLookup.Gone($"Pin {slot} is empty.");

            var at = new Position(pin.CellId, pin.X, pin.Y, pin.Z, 0, 0, 0, 1, Position.InstanceIDFromVars(pin.RealmId, 0, false));
            return NavTargetLookup.Found(new NavTarget(at, pin.RealmId, PinName(pin, slot)));
        }

        /// <summary>
        /// Indicator 0: the current step of the tracked guide, evaluated on demand against the player's facts, the way /quest next does it, so it
        /// needs no web subscription. <paramref name="guide"/> is null with no tracked quest. The place is the step's own pin, resolved from
        /// <paramref name="location"/> by the quest pin's rules (<see cref="QuestPinPlanner.LocateTarget"/>). The step is the focus
        /// (<see cref="QuestTrackerFocus"/>): the current sub-step of a wrapped step, or the current part of a step with parts.
        /// </summary>
        public static NavTargetLookup ForQuest(QuestGuide guide, bool latched, IQuestTrackerFacts facts, Position location, QuestPinPlanner planner, QuestGuideCatalog catalog)
        {
            if (guide == null)
                return NavTargetLookup.Gone(NoQuestMessage);

            if (location == null)
                return NavTargetLookup.Pending();

            var ev = QuestTrackerEvaluator.Evaluate(guide, facts, latched, includeEarnsStamp: false);
            var focus = QuestTrackerFocus.Of(ev, catalog, facts, includeEarnsStamp: false);
            var step = focus.Step;

            if (step == null)
                return NavTargetLookup.Gone(ev.Complete ? $"{guide.Title} is complete." : "Your tracked quest has no step to go to.");

            var position = planner.LocateTarget(focus.Guide, step, location, out var pending);

            if (pending)
                return NavTargetLookup.Pending();

            if (position == null)
                return NavTargetLookup.Gone("Your quest step has no place to go to.");

            return NavTargetLookup.Found(new NavTarget(position, position.RealmID, QuestPinPlanner.DirectLabel(focus.Guide, step) ?? guide.Title));
        }

        public const string NotAKillTaskMessage = "That is not a kill task.";

        public const string NoKillTaskPlaceMessage = "That kill task has no place to go to.";

        /// <summary>
        /// A StartGuide: only a kill task of <paramref name="catalog"/> is routed to, so this is no way to get a route to any other quest.
        /// <paramref name="ensureCached"/> warms world quest rows and answers false while any is loading; a state is never judged from a cold row
        /// (<see cref="KillTaskEvaluator"/>), so that is Pending and the client asks again.
        /// </summary>
        public static NavTargetLookup ForGuide(string guideId, QuestGuideCatalog catalog, System.Func<System.Collections.Generic.IEnumerable<string>, bool> ensureCached,
            IQuestTrackerFacts facts, Position location, QuestPinPlanner planner)
        {
            var task = KillTaskCatalog.Of(catalog).Get(guideId);

            if (task == null)
                return NavTargetLookup.Gone(NotAKillTaskMessage);

            if (!ensureCached(task.WorldStamps))
                return NavTargetLookup.Pending();

            return ForKillTask(task, facts, location, planner);
        }

        /// <summary>Whether a kill task in this state has its next person take the task (rather than take the turn-in or the next part).</summary>
        public static bool TakesTask(KillTaskState state) => state != KillTaskState.InProgress && state != KillTaskState.Ready;

        /// <summary>
        /// Where the next person of a kill task stands for step <paramref name="stepIndex"/>: the step's own place (its pin, its NPC's placement
        /// or the coordinates in its text), else, for a step that takes the task, the guide's giver. Null with <paramref name="pending"/> false
        /// means nowhere; <paramref name="step"/> is the step that was placed. Whether there is a place does not depend on who asks, only which
        /// copy of it does, so this one rule answers both op 3 and the row's Directions flag (<see cref="KillTaskDirections"/>).
        /// </summary>
        public static Position LocateKillTaskStep(QuestGuide guide, int stepIndex, bool takes, Position location, QuestPinPlanner planner,
            out QuestGuideStep step, out bool pending)
        {
            step = guide.Steps[stepIndex];
            var position = planner.LocateTarget(guide, step, location, out pending);

            // A place still loading is not "no place": the giver stands in only once the step's own answer is in.
            if (position == null && !pending && takes && guide.Giver != null)
            {
                step = step with { Npc = guide.Giver.Wcid, Pin = new ByWcidLocation(guide.Giver.Wcid) };
                position = planner.LocateTarget(guide, step, location, out pending);
            }

            return position;
        }

        /// <summary>
        /// The next person to see for one kill task, by its state now: the step <see cref="KillTaskStatus.StepIndex"/> names (the last step when
        /// Ready, the current step when InProgress, else the step that takes the task). A step that takes the task and has no place is stood in
        /// for by the guide's giver. The place is resolved by the quest pin's rules (<see cref="QuestPinPlanner.LocateTarget"/>).
        /// </summary>
        public static NavTargetLookup ForKillTask(KillTask task, IQuestTrackerFacts facts, Position location, QuestPinPlanner planner)
        {
            if (location == null)
                return NavTargetLookup.Pending();

            var status = KillTaskEvaluator.AsAsked(KillTaskEvaluator.Evaluate(task, facts), task.Guide, facts);

            // Gone: turned in and never to be taken again: there is no next person to see.
            if (status.StepIndex < 0)
                return NavTargetLookup.Gone(NoKillTaskPlaceMessage);

            var guide = task.Guide;
            var position = LocateKillTaskStep(guide, status.StepIndex, TakesTask(status.State), location, planner, out var step, out var pending);

            if (pending)
                return NavTargetLookup.Pending();

            if (position == null)
                return NavTargetLookup.Gone(NoKillTaskPlaceMessage);

            return NavTargetLookup.Found(new NavTarget(position, position.RealmID, QuestPinPlanner.DirectLabel(guide, step) ?? guide.Title));
        }
    }

    /// <summary>What <see cref="NavRequests"/> needs from the player it answers. Player implements it; a test implements it with fakes.</summary>
    public interface INavHost
    {
        /// <summary>The player's position, or null.</summary>
        Position NavLocation { get; }

        NavPlayerSnapshot BuildNavSnapshot();

        /// <summary>Which of these portal quest gates the player passes right now. Player thread. The default passes none.</summary>
        NavGateFacts NavPassedGates(System.Collections.Generic.IReadOnlyCollection<string> gateNames) => NavGateFacts.None;

        NavTargetLookup LookupNavTarget(int indicator);

        /// <summary>Where a StartGuide for this id points now. Player thread.</summary>
        NavTargetLookup LookupNavGuide(string guideId);

        /// <summary>Runs on the player's own thread (production: EnqueueAction).</summary>
        void NavPost(System.Action work);

        /// <summary>One nav-route-v1 body to the player's web session.</summary>
        void NavSend(byte[] body);

        void NavSay(string line);

        /// <summary>A plan is running for this player. Player thread only.</summary>
        bool NavPlanRunning { get; set; }
    }

    /// <summary>The one place a request's environment is wired: every lambda <see cref="NavRequests"/> calls is built here, so a test can build it over a fake host.</summary>
    public static class NavWiring
    {
        public static NavEnvironment Create(INavHost host, System.Func<bool> enabled, System.Func<PortalGraph> graph, System.Func<bool> graphFailed,
            System.Func<ushort, bool> isDungeon, System.Func<NavCostModel> model,
            System.Action<System.Action> runBackground = null, System.Func<uint> nowUnix = null,
            System.Func<System.Func<ushort, System.Collections.Generic.IReadOnlyDictionary<uint, int>>> components = null)
        {
            return new NavEnvironment
            {
                Enabled = enabled,
                Location = () => host.NavLocation,
                BuildSnapshot = host.BuildNavSnapshot,
                PassedGates = host.NavPassedGates,
                LookupTarget = host.LookupNavTarget,
                LookupGuide = host.LookupNavGuide,
                Graph = graph,
                GraphFailed = graphFailed,
                IsDungeon = isDungeon,
                Components = components ?? (() => null),
                Model = model,
                PostToPlayer = host.NavPost,
                PlanRunning = () => host.NavPlanRunning,
                SetPlanRunning = value => host.NavPlanRunning = value,
                Send = host.NavSend,
                Say = host.NavSay,
                RunBackground = runBackground ?? (work => System.Threading.Tasks.Task.Run(work)),
                NowUnix = nowUnix ?? (() => (uint)ACE.Common.Time.GetUnixTime()),
            };
        }
    }
}
