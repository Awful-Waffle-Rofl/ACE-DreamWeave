using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;

using log4net;

namespace ACE.Server.QuestTracker.Portals.Nav
{
    /// <summary>
    /// How a test request (<see cref="NavRequests.AskTest"/>) was answered: <see cref="Reason"/> is <see cref="NavClearReason.None"/> with the
    /// route's step count, or the reason there is no route.
    /// </summary>
    public readonly record struct NavSettled(NavClearReason Reason, int Steps);

    /// <summary>
    /// The one answer to a route request: <see cref="Reason"/> None with the steps, or why there is no route. <see cref="Message"/> is the chat
    /// line for a refusal that has its own words (a target that is gone); null for the generic one.
    /// </summary>
    public readonly record struct NavAnswer(NavClearReason Reason, IReadOnlyList<NavStep> Steps, string Message = null)
    {
        public static NavAnswer No(NavClearReason reason, string message = null) => new NavAnswer(reason, Array.Empty<NavStep>(), message);
    }

    /// <summary>Everything <see cref="NavRequests"/> reads or does outside itself, so it runs without a Player. Built per request; production wiring: <see cref="NavWiring"/>.</summary>
    public sealed class NavEnvironment
    {
        /// <summary>The nav_route_enabled kill switch.</summary>
        public Func<bool> Enabled { get; init; } = () => true;

        /// <summary>The player's position, or null when unknown. Player thread.</summary>
        public Func<Position> Location { get; init; }

        /// <summary>The planner's view of the player. Player thread (it reads the pack).</summary>
        public Func<NavPlayerSnapshot> BuildSnapshot { get; init; }

        /// <summary>Which of these portal quest gates the player passes (player thread). Null = not asked: every quest-gated portal is penalised.</summary>
        public Func<IReadOnlyCollection<string>, NavGateFacts> PassedGates { get; init; }

        /// <summary>Where an indicator (0 = the quest pin, 1-5 = pin slots) points now. Player thread.</summary>
        public Func<int, NavTargetLookup> LookupTarget { get; init; }

        /// <summary>Where a StartGuide for this guide id points now. Player thread.</summary>
        public Func<string, NavTargetLookup> LookupGuide { get; init; }

        /// <summary>The portal graph, or null while it builds or after a failed build.</summary>
        public Func<PortalGraph> Graph { get; init; }

        /// <summary>The graph's last build failed and nothing is building.</summary>
        public Func<bool> GraphFailed { get; init; } = () => false;

        public Func<ushort, bool> IsDungeon { get; init; }

        /// <summary>
        /// The cell -> component provider for the planner's dungeons (<see cref="NavCellComponents.FromDat"/>), or null when
        /// nav_dungeon_components_enabled is off. Read at each plan, so the setting applies to the next route.
        /// </summary>
        public Func<Func<ushort, IReadOnlyDictionary<uint, int>>> Components { get; init; } = () => null;

        /// <summary>The live cost model (nav_walk_break_even_m, nav_portal_hop_m).</summary>
        public Func<NavCostModel> Model { get; init; } = () => NavCostModel.Default;

        /// <summary>Runs a planning job off the player's thread.</summary>
        public Action<Action> RunBackground { get; init; } = work => System.Threading.Tasks.Task.Run(work);

        /// <summary>Hands a result back to the player's own thread (production: EnqueueAction).</summary>
        public Action<Action> PostToPlayer { get; init; }

        /// <summary>The player's "a plan is running" flag. Read and written on the player's own thread only.</summary>
        public Func<bool> PlanRunning { get; init; } = () => false;

        /// <inheritdoc cref="PlanRunning"/>
        public Action<bool> SetPlanRunning { get; init; } = _ => { };

        /// <summary>Sends one nav-route-v1 body to the web session.</summary>
        public Action<byte[]> Send { get; init; }

        /// <summary>One chat line to the player.</summary>
        public Action<string> Say { get; init; }

        public Func<uint> NowUnix { get; init; } = () => (uint)ACE.Common.Time.GetUnixTime();
    }

    /// <summary>
    /// Nav to, server side: one request gets one answer, and nothing is kept afterwards. The client follows the route itself and asks again when
    /// the trip goes wrong. Every member runs on the player's own thread; the one thing that does not is the planner, which runs on a background
    /// task and posts its result back through <see cref="NavEnvironment.PostToPlayer"/>. Between a request and its answer there are only the
    /// job's own variables and the player's "a plan is running" flag.
    /// </summary>
    public static class NavRequests
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const string DisabledText = "Navigation is turned off.";

        /// <summary>The last line of a /navto route.</summary>
        public const string AskAgainText = "Type /navto again for a new route from where you stand.";

        /// <summary>What /navto off answers.</summary>
        public const string NothingToStopText = "There is nothing to stop: /navto prints a route once and does not follow you.";

        // ---- the requests (player thread) ----------------------------------------------------------------------------------

        /// <summary>The web client's login-complete Subscribe: answered only when the feature is off.</summary>
        public static void Subscribe(NavEnvironment env, ushort requestId)
        {
            if (!env.Enabled())
                env.Send(NavRouteWire.EncodeDisabled(env.NowUnix(), requestId));
        }

        /// <summary>
        /// A web client's Stop: there is nothing to stop on the server, and it is answered with a Snapshot of no steps. An older client sends Stop
        /// with indicator 0 and drops a Cleared for any other indicator than the route it has drawn, but clears on an empty Snapshot whatever the
        /// indicator. So the reply clears the route without the server knowing which one it was.
        /// </summary>
        public static void Stop(NavEnvironment env, byte indicator, ushort requestId) =>
            env.Send(NavRouteWire.EncodeSnapshot(env.NowUnix(), indicator, 0, Array.Empty<NavStepView>(), requestId));

        /// <summary>The answer to a web Start over the session's rate limit.</summary>
        public static void TooSoon(NavEnvironment env, byte indicator, ushort requestId) =>
            env.Send(NavRouteWire.EncodeCleared(env.NowUnix(), indicator, NavClearReason.TooSoon, requestId));

        /// <summary>A web client's Start: one Snapshot, Cleared or Disabled carrying <paramref name="requestId"/>.</summary>
        public static void AskWeb(NavEnvironment env, byte indicator, ushort requestId) => Ask(env, indicator, true, WebAnswer(env, indicator, requestId));

        /// <summary>
        /// A web client's StartGuide: answered like a Start, on indicator 6, and it takes the same one-plan flag. The guide id is the client's and
        /// is only ever looked up: it is not logged and not said to anyone.
        /// </summary>
        public static void AskGuide(NavEnvironment env, string guideId, ushort requestId) =>
            Ask(env, () => env.LookupGuide(guideId), true, WebAnswer(env, NavRouteWire.GuideIndicator, requestId));

        private static Action<NavAnswer> WebAnswer(NavEnvironment env, byte indicator, ushort requestId) => answer =>
        {
            switch (answer.Reason)
            {
                case NavClearReason.None:
                    env.Send(NavRouteWire.EncodeSnapshot(env.NowUnix(), indicator, 0, answer.Steps.Select(ViewOf).ToList(), requestId));
                    return;

                case NavClearReason.Disabled:
                    env.Send(NavRouteWire.EncodeDisabled(env.NowUnix(), requestId));
                    return;

                default:
                    env.Send(NavRouteWire.EncodeCleared(env.NowUnix(), indicator, answer.Reason, requestId));
                    return;
            }
        };

        /// <summary>/navto: the whole route once, then <see cref="AskAgainText"/>; or one line saying why there is none.</summary>
        public static void AskChat(NavEnvironment env, byte indicator) => Ask(env, indicator, true, answer =>
        {
            if (answer.Reason != NavClearReason.None)
            {
                env.Say(answer.Message ?? TextOf(answer.Reason));
                return;
            }

            for (var i = 0; i < answer.Steps.Count; i++)
                env.Say(LineOf(answer.Steps, i));

            env.Say(AskAgainText);
        });

        /// <summary>
        /// /test navto: the step count or the reason, to <paramref name="settled"/> only (nothing reaches the page or chat). Exempt from the
        /// one-plan-at-a-time limit: it neither reads nor sets the flag.
        /// </summary>
        public static void AskTest(NavEnvironment env, byte indicator, Action<NavSettled> settled) =>
            Ask(env, indicator, false, answer => settled(new NavSettled(answer.Reason, answer.Steps.Count)));

        // ---- planning --------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Plans a route to indicator 0 (the quest pin) or 1-5 (a pin slot) and calls <paramref name="answer"/> exactly once on the player's
        /// thread: before this returns when no plan is needed or possible, else from the job's posted result. <paramref name="oneAtATime"/>
        /// takes the player's plan flag for the length of the job; a request that finds it taken is answered TooSoon.
        /// </summary>
        public static void Ask(NavEnvironment env, byte indicator, bool oneAtATime, Action<NavAnswer> answer) =>
            Ask(env, indicator > NavRouteWire.MaxIndicator ? null : () => env.LookupTarget(indicator), oneAtATime, answer);

        /// <summary><see cref="Ask(NavEnvironment, byte, bool, Action{NavAnswer})"/> over any target; a null <paramref name="target"/> is an indicator there is none of.</summary>
        private static void Ask(NavEnvironment env, Func<NavTargetLookup> target, bool oneAtATime, Action<NavAnswer> answer)
        {
            NavAnswer refused;
            Func<NavAnswer> job;

            try
            {
                job = Prepare(env, target, oneAtATime, out refused);
            }
            catch (Exception ex)
            {
                log.Error("Nav request failed", ex);
                job = null;
                refused = NavAnswer.No(NavClearReason.GraphFailed);
            }

            if (job == null)
            {
                answer(refused);
                return;
            }

            if (oneAtATime)
                env.SetPlanRunning(true);

            env.RunBackground(() =>
            {
                NavAnswer result;

                try
                {
                    result = job();
                }
                catch (Exception ex)
                {
                    log.Error("Nav plan failed", ex);
                    result = NavAnswer.No(NavClearReason.GraphFailed);
                }

                env.PostToPlayer(() =>
                {
                    // Freed before the answer, so an answer that cannot be sent does not leave the player unable to ask again.
                    if (oneAtATime)
                        env.SetPlanRunning(false);

                    answer(result);
                });
            });
        }

        /// <summary>
        /// The player-thread half of <see cref="Ask"/>: reads everything the planner needs and returns the background job, or null with the
        /// reason there is nothing to plan.
        /// </summary>
        private static Func<NavAnswer> Prepare(NavEnvironment env, Func<NavTargetLookup> target, bool oneAtATime, out NavAnswer refused)
        {
            refused = default;

            if (!env.Enabled())
            {
                refused = NavAnswer.No(NavClearReason.Disabled, DisabledText);
                return null;
            }

            if (target == null)
            {
                refused = NavAnswer.No(NavClearReason.NoRoute);
                return null;
            }

            if (oneAtATime && env.PlanRunning())
            {
                refused = NavAnswer.No(NavClearReason.TooSoon);
                return null;
            }

            var lookup = target();

            if (lookup.State == NavLookupState.Gone)
            {
                refused = NavAnswer.No(NavClearReason.TargetGone, lookup.Message);
                return null;
            }

            if (lookup.State == NavLookupState.Pending)
            {
                refused = NavAnswer.No(NavClearReason.NotReady);
                return null;
            }

            var graph = env.Graph();

            if (graph == null)
            {
                refused = NavAnswer.No(env.GraphFailed() ? NavClearReason.GraphFailed : NavClearReason.NotReady);
                return null;
            }

            var here = env.Location();

            if (here == null)
            {
                refused = NavAnswer.No(NavClearReason.NotReady);
                return null;
            }

            if (here.IsEphemeralRealm)
            {
                refused = NavAnswer.No(NavClearReason.NotHere);
                return null;
            }

            var goal = lookup.Target;
            var snapshot = SnapshotFor(env, graph, out var gates);
            var model = env.Model();
            var dungeon = env.IsDungeon;
            var components = env.Components();

            return () =>
            {
                var plan = NavPlanner.Plan(GraphFor(graph, dungeon, components, snapshot?.Location), snapshot, goal.Position, goal.Realm, goal.Label, model);

                if (plan.Outcome != NavClearReason.None)
                    return NavAnswer.No(plan.Outcome);

                if (plan.Steps.Count == 0 || plan.Steps.Count > NavRouteWire.MaxSteps)
                    return NavAnswer.No(NavClearReason.NoRoute);

                LogLockedGates(plan.Steps, gates);
                return new NavAnswer(NavClearReason.None, plan.Steps);
            };
        }

        /// <summary>The planner's view of the player now (player thread), with the portal quest gates they pass. Null when the host gave none.</summary>
        private static NavPlayerSnapshot SnapshotFor(NavEnvironment env, PortalGraph graph, out NavGateFacts gates)
        {
            var snapshot = env.BuildSnapshot();
            gates = env.PassedGates != null ? env.PassedGates(graph.QuestGateNames) : default;

            if (snapshot != null && env.PassedGates != null)
                snapshot = snapshot with { PassedGates = gates.Passed, PassesAllGates = gates.All };

            return snapshot;
        }

        /// <summary>
        /// Which of several copies of one destination is cheapest to reach from where the player stands now (/test navto npc with no index). Reads
        /// the player thread's state HERE (location, snapshot, gates), plans <paramref name="ranked"/> best first, in batches of <see cref="NavCheapestPick.MaxCandidates"/>,
        /// on ONE background job against the one nav graph a normal plan would use. The first batch that has any route decides, and a later batch is planned
        /// only while none has: at most <see cref="NavCheapestPick.MaxBatches"/> batches (40 plans), then the answer is NoRoute. The answer goes back to the player thread through
        /// <paramref name="done"/> (called synchronously, before this returns, when no planning is needed or possible).
        /// It takes no plan flag. The graph is fetched once (<see cref="GraphFor"/>), so the plans cost one search each and no graph build beyond what a plan would do,
        /// and add no cache variant of their own.
        /// </summary>
        /// <param name="ranked">The candidates, best guess first (ties go to the earlier one). One candidate is picked without planning.</param>
        /// <param name="stale">Asked on the background thread before each plan: true once the request was superseded, which ends the pick early (<see cref="NavPickKind.Stale"/>). Must be safe to call off the player thread.</param>
        /// <param name="popLimit">Passed to each <see cref="NavPlanner.Plan"/>: the most states one candidate's search may settle; 0 = the planner's own bound.</param>
        public static void PickCheapest(NavEnvironment env, IReadOnlyList<NavTarget> ranked, Action<NavPick> done, long popLimit = 0, Func<bool> stale = null)
        {
            if (done == null)
                throw new ArgumentNullException(nameof(done));

            if (!env.Enabled())
            {
                done(NavPick.Of(NavPickKind.Disabled, NavClearReason.Disabled));
                return;
            }

            if (ranked == null || ranked.Count == 0)
            {
                done(NavPick.Of(NavPickKind.NoRoute, NavClearReason.NoRoute));
                return;
            }

            if (ranked.Count == 1)
            {
                done(NavPick.Picked(0, 0));
                return;
            }

            var graph = env.Graph();

            if (graph == null)
            {
                done(env.GraphFailed() ? NavPick.Of(NavPickKind.Failed, NavClearReason.GraphFailed) : NavPick.Of(NavPickKind.Pending, NavClearReason.None));
                return;
            }

            var here = env.Location();

            if (here == null)
            {
                done(NavPick.Of(NavPickKind.Pending, NavClearReason.None));
                return;
            }

            if (here.IsEphemeralRealm)
            {
                done(NavPick.Of(NavPickKind.NotHere, NavClearReason.NotHere));
                return;
            }

            var snapshot = SnapshotFor(env, graph, out _);

            if (snapshot == null)
            {
                done(NavPick.Of(NavPickKind.Pending, NavClearReason.None));
                return;
            }

            var model = env.Model();
            var dungeon = env.IsDungeon;
            var components = env.Components();
            var candidates = ranked.ToArray();

            env.RunBackground(() =>
            {
                NavPick result;

                try
                {
                    var navGraph = GraphFor(graph, dungeon, components, snapshot.Location);

                    result = NavCheapestPick.Choose(candidates, t => NavPlanner.Plan(navGraph, snapshot, t.Position, t.Realm, t.Label, model, popLimit: popLimit), stale);
                }
                catch (Exception ex)
                {
                    log.Error("Nav pick failed", ex);
                    result = NavPick.Of(NavPickKind.Failed, NavClearReason.GraphFailed);
                }

                env.PostToPlayer(() => done(result));
            });
        }

        /// <summary>
        /// The nav graph for one request. Components on, except when the start cell stands in a split landblock whose partition does not name it
        /// (a cell the walk graph left out): that request plans with components off, as an unsplit dungeon, instead of guessing a component.
        /// Both variants stay cached beside each other, so this costs no rebuild after the first of each.
        /// </summary>
        internal static NavGraph GraphFor(PortalGraph graph, Func<ushort, bool> dungeon, Func<ushort, IReadOnlyDictionary<uint, int>> components, Position start)
        {
            var withComponents = NavGraph.For(graph, dungeon, components);

            return components != null && start != null && withComponents.StartIsUnmapped(start.Cell) ? NavGraph.For(graph, dungeon, null) : withComponents;
        }

        // ---- text and wire ---------------------------------------------------------------------------------------------------

        public static string TextOf(NavClearReason reason) => reason switch
        {
            NavClearReason.TargetGone => "That target is gone.",
            NavClearReason.NoRoute => "No route found.",
            NavClearReason.OtherRealm => "That target is in another realm.",
            NavClearReason.NotHere => "Navigation does not work from here.",
            NavClearReason.GraphFailed => "The route planner is unavailable right now.",
            NavClearReason.Disabled => DisabledText,
            NavClearReason.NotReady => "The route planner is still starting. Try again in a few seconds.",
            NavClearReason.TooSoon => "A route is already being planned. Try again in a few seconds.",
            _ => "Navigation ended.",
        };

        /// <summary>The chat line of one step: "2/4 Take Portal to Holtburg (1.2 km)"; a step priced for a quest gate the player does not pass names it.</summary>
        private static string LineOf(IReadOnlyList<NavStep> steps, int index)
        {
            var s = steps[index];
            var line = NavStepText.Line(index, steps.Count, NavStepText.Label(s.Kind, s.Flags, s.Name), s.Distance);
            return s.Gate != null && (s.Flags & NavStepFlags.Locked) != 0 ? line + " [gate: " + s.Gate + "]" : line;
        }

        /// <summary>A route that goes through a portal priced as quest-gated says which gate, so "why this route" can be answered from the log.</summary>
        private static void LogLockedGates(IReadOnlyList<NavStep> steps, NavGateFacts gates)
        {
            foreach (var s in steps)
            {
                if ((s.Flags & NavStepFlags.Locked) != 0)
                    log.Info($"Nav route takes '{s.Name}' priced as quest-gated: gate '{s.Gate ?? "(no quest name)"}' is not passed by this player ({gates.Passed?.Count ?? 0} gate(s) passed, all={gates.All})");
            }
        }

        /// <summary>The wire view of a step. The label is the one the chat line uses, so both say the same.</summary>
        public static NavStepView ViewOf(NavStep s) => new NavStepView(
            s.Kind, s.Flags, s.At.Cell, s.At.PositionX, s.At.PositionY, s.At.PositionZ, s.Realm, s.Distance,
            s.To?.Cell ?? 0, s.To?.PositionX ?? 0f, s.To?.PositionY ?? 0f, s.To?.PositionZ ?? 0f,
            NavStepText.Label(s.Kind, s.Flags, s.Name));
    }
}
