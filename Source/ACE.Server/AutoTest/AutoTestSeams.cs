using System;
using System.Collections.Generic;

using ACE.Entity.Models;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.WorldObjects;

namespace ACE.Server.AutoTest
{
    /// <summary>
    /// Test seams for the /test verbs that reach the world database, the object factory or the player's pack: each member, when set, replaces the
    /// production call named in its comment. All null in production (<c>Player.AutoTestHooks</c> is null), so a unit test with no world can drive the
    /// real handlers and their reply lines.
    /// </summary>
    internal sealed class AutoTestSeams
    {
        /// <summary>Replaces <c>DatabaseManager.World.GetCachedWeenie</c>.</summary>
        public Func<uint, Weenie> Weenie;

        /// <summary>Replaces <c>WorldObjectFactory.CreateNewWorldObject(weenie)</c> in give.</summary>
        public Func<Weenie, WorldObject> Create;

        /// <summary>Replaces <c>TryCreateInInventoryWithNetworking</c> in give.</summary>
        public Func<WorldObject, bool> Place;

        /// <summary>Replaces <c>GetFreeInventorySlots()</c> in give.</summary>
        public Func<int> FreeSlots;

        /// <summary>Replaces <c>WorldWcidPlacements.Instance</c> in goto npc.</summary>
        public IWcidPlacements Placements;

        /// <summary>Replaces <c>QuestGuideCatalog.Current.Get</c> in goto step.</summary>
        public Func<string, QuestGuide> Guide;

        /// <summary>Replaces <c>QuestPinPlanner.Shared</c> in goto step.</summary>
        public QuestPinPlanner Planner;

        /// <summary>Replaces the whole "spawn one creature, put it in the world, kill it" step of kill; true when it died.</summary>
        public Func<Weenie, bool> KillOne;

        /// <summary>Replaces the landblock standing-place lookup of goto set (its cache included).</summary>
        public AutoTestSpotLookup Spots;

        /// <summary>Replaces <c>AutoTestItemSource.Live</c> (the loaded-landblock scan) in the item verbs.</summary>
        public Func<uint, IReadOnlyList<AutoTestItemCandidate>> LiveItems;

        /// <summary>Replaces the static world-database answer (<c>AutoTestItemSource.TryGetStatic</c>) in the item verbs; false while loading.</summary>
        public AutoTestItemLookup Items;

        /// <summary>Replaces <c>AutoTestItemSource.Regen</c>: respawn the item of a candidate (wcid), then call back with the outcome.</summary>
        public Action<AutoTestItemCandidate, uint, Action<AutoTestRegenOutcome>> Regen;

        /// <summary>Replaces asking for the Nav route in navto: takes the answer callback in place of <c>NavRequests.AskTest</c>.</summary>
        public Action<Action<NavSettled>> NavStart;

        /// <summary>Replaces <c>NavRequests.PickCheapest</c> in navto npc with no index: takes the ranked candidates, the callback for the answer and the stale check.</summary>
        public Action<IReadOnlyList<NavTarget>, Action<NavPick>, Func<bool>> NavPickCheapest;

        /// <summary>Replaces <c>AutoTestReloadLive.Run</c> (the loaded-landblock lookup and the reload itself) in reload lb: takes the ids and the completion callback.</summary>
        public Action<IReadOnlyList<ushort>, Action<AutoTestReloadOutcome>> Reload;

        /// <summary>Replaces <c>AutoTestGate.IsOpenLive</c> where the nav override is consulted.</summary>
        public Func<bool> GateOpen;
    }
}
