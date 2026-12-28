using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Pins;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.QuestStatus;
using ACE.Server.Realms;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// Nav to (Docs/WebClient/nav-route-v1.md), player side: the snapshot the planner reads and the /navto, web and /test
    /// entry points, each answered once by <see cref="NavRequests"/>. Everything here runs on this player's own thread unless it says otherwise.
    /// </summary>
    partial class Player : INavHost
    {
        private static readonly ConcurrentDictionary<uint, float> lifestoneSecondsByMotionTable = new ConcurrentDictionary<uint, float>();

        /// <summary>What the lifestone recall costs when the motion table cannot be read: the same 14 s the other recalls cast for.</summary>
        private const float LifestoneSecondsFallback = NavRecalls.HubCastSeconds;

        /// <summary>
        /// What the planner needs to know about this player, built on the player thread (it reads the pack and the properties,
        /// which are not thread-safe) and handed to a background task. The recalls are the ones the server would accept from
        /// right now (<see cref="NavRecalls.For"/>).
        /// </summary>
        public NavPlayerSnapshot BuildNavSnapshot()
        {
            var location = new Position(Location);
            var personal = PropertyManager.GetBool("nav_personal_travel_enabled").Item;
            var academyOrTimer = RecallsDisabled || PKTimerActive;

            var facts = new NavRecallFacts(
                location,
                IsOlthoiPlayer,
                RecallsDisabled,
                Sanctuary,
                NavMarketDrop(),
                RealmManager.GetRealm(NavRecalls.DriftNetworkRealmId),
                NavLifestoneSeconds(),
                PKTimerActive,
                Personal: academyOrTimer ? Array.Empty<NavPersonalOption>() : NavPersonalOptions(personal),
                PersonalTravelEnabled: personal);

            return new NavPlayerSnapshot(location, location.RealmID, Level ?? 1, HomeRealm, NavRecalls.For(facts));
        }

        /// <summary>
        /// Which portal quest gates this player passes, by the server's own rule (Portal.CheckUseRequirements): HasQuest and not CanSolve, or
        /// every gate when IgnorePortalRestrictions is set. Player thread; read-only.
        /// </summary>
        NavGateFacts INavHost.NavPassedGates(IReadOnlyCollection<string> gateNames) =>
            NavGateRule.Facts(NavDungeonComponentsEnabled, IgnorePortalRestrictions, gateNames, QuestManager.HasQuest, QuestManager.CanSolve);

        private static bool NavDungeonComponentsEnabled => PropertyManager.GetBool("nav_dungeon_components_enabled").Item;

        // ---- personal travel options ---------------------------------------------------------------------------------------

        /// <summary>Positioned PortalSending spell id -> where it lands; a null value means "not a positioned PortalSending spell".</summary>
        private static readonly ConcurrentDictionary<uint, Position> sendingDropBySpell = new ConcurrentDictionary<uint, Position>();

        private static readonly ConcurrentDictionary<(uint table, uint spell), float> spellAnimSecondsBy = new ConcurrentDictionary<(uint table, uint spell), float>();

        /// <summary>
        /// The player's own ways to travel, in the order the planner breaks ties: lifestone recall, the two portal ties, held gems
        /// (ascending wcid), then learned positioned PortalSending spells (ascending id), so the 32-option cap never drops a held Destination gem.
        /// Player thread only. Spells and ties need <paramref name="personalTravel"/>;
        /// a gem with a Destination is offered either way.
        /// </summary>
        private IReadOnlyList<NavPersonalOption> NavPersonalOptions(bool personalTravel)
        {
            var list = new List<NavPersonalOption>();

            if (personalTravel)
            {
                if (SpellIsKnown((uint)SpellId.LifestoneRecall1))
                {
                    var stone = GetPosition(PositionType.LinkedLifestone);

                    if (stone != null)
                        list.Add(new NavPersonalOption(NavPersonalSource.RecallSpell, new Spell(SpellId.LifestoneRecall1, false).Name, new Position(stone),
                            NavRecalls.SpellCastSeconds(NavPersonalSource.RecallSpell, NavSpellAnimationSeconds((uint)SpellId.LifestoneRecall1)), 0));
                }

                var user = new NavPortalUser(Level ?? 1, IgnorePortalRestrictions, PlayerKillerStatus, IsOlthoiPlayer, HasVitae,
                    Account15Days, AccountRequirements, IsAdvocate, PropertyManager.GetBool("use_portal_max_level_requirement").Item,
                    q => QuestManager.HasQuest(q) && !QuestManager.CanSolve(q));

                foreach (var (spellId, did) in new[] { (SpellId.PortalTieRecall1, LinkedPortalOneDID), (SpellId.PortalTieRecall2, LinkedPortalTwoDID) })
                {
                    if (did == null || !SpellIsKnown((uint)spellId))
                        continue;

                    var portal = GetPortal(did.Value);

                    if (portal == null || !portal.NavRecallAllowed(user))
                        continue;

                    list.Add(new NavPersonalOption(NavPersonalSource.RecallSpell, new Spell(spellId, false).Name,
                        Portal.ResolvePortalDestination(portal, this, new Position(portal.Destination)),
                        NavRecalls.SpellCastSeconds(NavPersonalSource.RecallSpell, NavSpellAnimationSeconds((uint)spellId)), 0));
                }
            }

            var level = Level ?? 1;
            var arcane = GetCreatureSkill(Skill.ArcaneLore, false)?.Current ?? 0u;

            foreach (var gem in GetInventoryItemsOfTypeWeenieType(WeenieType.Gem).GroupBy(g => g.WeenieClassId).OrderBy(g => g.Key).Select(g => g.First()))
            {
                // Class ability tokens and pick-up boon gems are handled by earlier Gem.ActOnUse branches (Gem.cs:259-270).
                if ((gem.GetProperty(PropertyInt.ClassAbilityTokenId) ?? 0) > 0 || !string.IsNullOrEmpty(gem.GetProperty(PropertyString.PickupBoonKey)))
                    continue;

                var otherLimits = gem.ItemSkillLimit != null || gem.UseRequiresSkill != null || gem.UseRequiresSkillSpec != null
                    || gem.ItemAttributeLimit != null || gem.ItemAttribute2ndLimit != null || gem.HeritageGroup != HeritageGroup.Invalid;

                if (!NavRecalls.GemUseGatePasses(gem.UseRequiresLevel, gem.ItemDifficulty, otherLimits, level, arcane))
                    continue;

                if (gem.Destination != null)
                {
                    list.Add(new NavPersonalOption(NavPersonalSource.DestinationGem, gem.Name,
                        Portal.ResolvePortalDestination(gem, this, new Position(gem.Destination)), 0f, gem.WeenieClassId));
                }
                else if (personalTravel && gem.SpellDID != null)
                {
                    var drop = NavSendingDrop(gem.SpellDID.Value);

                    if (drop != null)
                        list.Add(new NavPersonalOption(NavPersonalSource.SpellGem, gem.Name, new Position(drop), 0f, gem.WeenieClassId));
                }
            }

            // Spells come after gems so a held Destination gem is never pushed out by NavRecalls.MaxPersonalOptions.
            if (personalTravel)
            {
                // Collect the ids under the biota lock, then look the spells up outside it (a first-seen spell can hit the world DB).
                var sending = Biota.GetKnownSpellsIdsWhere(_ => true, BiotaDatabaseLock).Where(id => NavSendingDrop((uint)id) != null).ToList();
                sending.Sort();

                foreach (var id in sending)
                {
                    if (id == (int)SpellId.LifestoneRecall1 || id == (int)SpellId.PortalTieRecall1 || id == (int)SpellId.PortalTieRecall2)
                        continue;

                    list.Add(new NavPersonalOption(NavPersonalSource.SendingSpell, new Spell((uint)id, false).Name, new Position(NavSendingDrop((uint)id)),
                        NavRecalls.SpellCastSeconds(NavPersonalSource.SendingSpell, NavSpellAnimationSeconds((uint)id)), 0));
                }
            }

            return list;
        }

        /// <summary>The cast animation of a spell for this player's motion table (SpellFormula.GetCastTime), cached; the hub cast time when it cannot be read.</summary>
        private float NavSpellAnimationSeconds(uint spellId)
        {
            var key = (MotionTableId, spellId);

            if (spellAnimSecondsBy.TryGetValue(key, out var cached))
                return cached;

            try
            {
                return spellAnimSecondsBy[key] = new Spell(spellId, false).Formula.GetCastTime(MotionTableId, CastSpeed);
            }
            catch (Exception)
            {
                return NavRecalls.HubCastSeconds;
            }
        }

        /// <summary>Drops the cached spell lookups (a spell re-imported with @import-sql changes its position and cast time).</summary>
        internal static void ClearNavSpellCaches()
        {
            sendingDropBySpell.Clear();
            spellAnimSecondsBy.Clear();
        }

        /// <summary>Where a positioned PortalSending spell lands (cell != 0), else null. Cached.</summary>
        private static Position NavSendingDrop(uint spellId)
        {
            if (sendingDropBySpell.TryGetValue(spellId, out var cached))
                return cached;

            try
            {
                var spell = new Spell(spellId);

                // A spell the dat or the world DB could not give us is not a definitive answer: do not cache it.
                if (spell._spellBase == null)
                    return null;

                Position drop = null;

                if (spell._spellBase.MetaSpellType == SpellType.PortalSending)
                {
                    if (spell._spell == null)
                        return null;

                    var position = spell.Position;
                    drop = position != null && position.Cell != 0 ? position : null;
                }

                sendingDropBySpell.TryAdd(spellId, drop);
                return drop;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ---- requests -----------------------------------------------------------------------------------------------------

        /// <summary>
        /// True from the dispatch of this player's route plan until its answer: a second request meanwhile is answered TooSoon. Read and written
        /// on this player's own thread only (the web handler and /navto hand off through EnqueueAction; the job's result is posted the same way).
        /// </summary>
        private bool navPlanRunning;

        /// <summary>The environment of one request. Nothing in it outlives the answer.</summary>
        private NavEnvironment NewNavEnvironment() => NavWiring.Create(this,
            enabled: () => PropertyManager.GetBool("nav_route_enabled").Item,
            graph: () => PortalGraphService.Instance.Graph,
            graphFailed: () => PortalGraphService.Instance.LastBuildFailed,
            isDungeon: QuestPinPlanner.Shared.IsDungeon,
            model: NavCostModel.FromSettings,
            components: () => NavDungeonComponentsEnabled ? NavCellComponents.FromDat : null);

        Position INavHost.NavLocation => Location;

        NavTargetLookup INavHost.LookupNavTarget(int indicator) => NavLookupTarget(indicator);

        NavTargetLookup INavHost.LookupNavGuide(string guideId) => NavLookupKillTask(guideId);

        void INavHost.NavPost(Action work) => EnqueueAction(new ActionEventDelegate(work));

        void INavHost.NavSend(byte[] body) => Session?.Network.EnqueueSend(new GameMessageNavRoute(body));

        void INavHost.NavSay(string line) => SendMessage(line, ChatMessageType.Broadcast);

        bool INavHost.NavPlanRunning { get => navPlanRunning; set => navPlanRunning = value; }

        /// <summary>An accepted NavRequest Subscribe, on the player's action queue.</summary>
        public void NavFeedOn(ushort requestId) => NavRequests.Subscribe(NewNavEnvironment(), requestId);

        /// <summary>A web Start to indicator 0 (the quest pin) or 1-5 (a pin slot).</summary>
        public void NavAskWeb(byte indicator, ushort requestId) => NavRequests.AskWeb(NewNavEnvironment(), indicator, requestId);

        /// <summary>A web StartGuide: a route to the next person to see for one kill task.</summary>
        public void NavAskGuide(string guideId, ushort requestId) => NavRequests.AskGuide(NewNavEnvironment(), guideId, requestId);

        /// <summary>/navto: the route in chat.</summary>
        public void NavAskChat(byte indicator) => NavRequests.AskChat(NewNavEnvironment(), indicator);

        /// <summary>/test navto: the step count or the reason, to <paramref name="settled"/>.</summary>
        internal void NavAskTest(byte indicator, Action<NavSettled> settled) => NavRequests.AskTest(NewNavEnvironment(), indicator, settled);

        /// <summary>A web Stop: nothing to stop, answered all the same.</summary>
        public void NavStopRequest(byte indicator, ushort requestId) => NavRequests.Stop(NewNavEnvironment(), indicator, requestId);

        /// <summary>A web Start over the session's rate limit.</summary>
        public void NavRefuseTooSoon(byte indicator, ushort requestId) => NavRequests.TooSoon(NewNavEnvironment(), indicator, requestId);

        /// <summary>/navto off.</summary>
        public void NavNothingToStop() => SendMessage(NavRequests.NothingToStopText, ChatMessageType.Broadcast);

        /// <summary>/test navto npc with no index: which of these copies is cheapest to route to from here (<see cref="NavRequests.PickCheapest"/>). The answer arrives on this player's thread.</summary>
        internal void NavPickCheapest(IReadOnlyList<NavTarget> ranked, Action<NavPick> done, Func<bool> stale) => NavRequests.PickCheapest(NewNavEnvironment(), ranked, done, stale: stale);

        /// <summary>Where an indicator points now (player thread): a pin slot, or the tracked quest's current step.</summary>
        private NavTargetLookup NavLookupTarget(int indicator)
        {
            // /test navto: a test target set on this player answers indicator 0 first, while the /test gate is open (else it is dropped and the quest answers).
            if (indicator == 0 && autoTestNav != null && autoTestNav.Active && autoTestNav.TryLookup(AutoTestGateOpenNow, out var forced))
                return forced;

            if (indicator >= 1 && indicator <= PinBook.SlotCount)
                return NavTargets.ForPin(GetPin(indicator), indicator, PropertyManager.GetBool("world_pins_enabled").Item, PinsDisabledMessage);

            if (!QuestTrackerReplies.IsEnabled())
                return NavTargetLookup.Gone("The quest tracker is turned off.");

            var guide = QuestTrackerPrimaryGuide(out var latched, out var catalog);

            if (guide != null)
            {
                if (guide.WarmStamps.Count > 0)
                    WorldQuestStatusQuestCache.Instance.EnsureCached(guide.WarmStamps);
            }

            return NavTargets.ForQuest(guide, latched, new PlayerQuestStatusFacts(this, WorldQuestStatusQuestCache.Instance), Location, QuestPinPlanner.Shared, catalog);
        }

        /// <summary>Where a StartGuide leads now (player thread): the facts are read here, against world quest rows that are loaded.</summary>
        private NavTargetLookup NavLookupKillTask(string guideId)
        {
            if (!QuestTrackerReplies.IsEnabled())
                return NavTargetLookup.Gone("The quest tracker is turned off.");

            var cache = WorldQuestStatusQuestCache.Instance;

            return NavTargets.ForGuide(guideId, QuestGuideCatalog.Current, cache.EnsureCached, new PlayerQuestStatusFacts(this, cache), Location, QuestPinPlanner.Shared);
        }

        private static Position NavMarketDrop()
        {
            try
            {
                return MarketplaceRecall.TryResolve(out var drop, out _) ? drop : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private float NavLifestoneSeconds()
        {
            var table = MotionTableId;

            if (lifestoneSecondsByMotionTable.TryGetValue(table, out var cached))
                return cached;

            try
            {
                var seconds = DatManager.PortalDat.ReadFromDat<MotionTable>(table).GetAnimationLength(MotionCommand.LifestoneRecall);

                return lifestoneSecondsByMotionTable[table] = seconds > 0 ? seconds : LifestoneSecondsFallback;
            }
            catch (Exception)
            {
                return LifestoneSecondsFallback;
            }
        }
    }
}
