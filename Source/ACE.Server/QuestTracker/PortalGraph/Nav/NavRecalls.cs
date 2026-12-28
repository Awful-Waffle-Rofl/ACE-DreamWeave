using System.Collections.Generic;

using ACE.Entity;
using ACE.Server.Realms;

namespace ACE.Server.QuestTracker.Portals.Nav
{
    /// <summary>
    /// Everything <see cref="NavRecalls.For"/> needs to know about a player, as plain values so the eligibility rules run
    /// without a Player. Built on the player thread by Player.BuildNavSnapshot.
    /// </summary>
    /// <param name="Location">Where the player stands now.</param>
    /// <param name="Olthoi">An Olthoi player may recall to a lifestone only (Player_Location.cs, the "OlthoiCanOnlyRecallToLifestone" refusals).</param>
    /// <param name="RecallsDisabled">The Training Academy switch; every recall is refused while it is on.</param>
    /// <param name="Sanctuary">The lifestone bind, or null when the player has none.</param>
    /// <param name="MarketDrop">Where the Marketplace recall lands (MarketplaceRecall.TryResolve), or null when it cannot be resolved.</param>
    /// <param name="DriftRealm">The Drift Network's realm, or null when this world does not register it.</param>
    /// <param name="LifestoneSeconds">The lifestone recall's cast time (its motion-table animation length).</param>
    /// <param name="PkTimerActive">The player fought a PK battle recently: every recall and the gem are refused (YouHaveBeenInPKBattleTooRecently).</param>
    /// <param name="Personal">The player's own ways, found on the player thread (spells known, ties set, gems held); null for none.</param>
    /// <param name="PersonalTravelEnabled">The server switch; off keeps only <see cref="NavPersonalSource.DestinationGem"/> (the pre-change option set).</param>
    public sealed record NavRecallFacts(
        Position Location, bool Olthoi, bool RecallsDisabled, Position Sanctuary, Position MarketDrop, WorldRealm DriftRealm,
        float LifestoneSeconds, bool PkTimerActive = false,
        IReadOnlyList<NavPersonalOption> Personal = null, bool PersonalTravelEnabled = true);

    /// <summary>
    /// The recalls and gems the server would accept from where the player stands right now (route step 0 only). Pure: it
    /// mirrors the refusals in Player_Location.cs (the lifestone, Marketplace, Town Network and Drift Network recalls) and
    /// Gem.UsePortalGem, so the planner never offers a step the server would turn down.
    ///
    /// The option NAMES are the text after "Recall: " in <see cref="NavStepText.Label"/>, and a gem's name is the gem's own
    /// (labelled "Use ..."). The drop realm of a recall is the realm it binds to: a lifestone is the bind's own realm, the
    /// Marketplace its resolved drop's realm, /tn realm 0, /dn the Drift realm; a personal option's is its realm-resolved drop's.
    /// </summary>
    public static class NavRecalls
    {
        /// <summary>The Town Network and Drift Network hall; both /tn and /dn are refused while the player is inside it.</summary>
        public const ushort NetworkHubLandblock = 0x0007;

        /// <summary>The Marketplace, Town Network and Drift Network recalls cast for 14 s (the break-even is defined for it).</summary>
        public const float HubCastSeconds = 14f;

        /// <summary>
        /// The Drift Network arrival, 0x00070145 (70, -85, 0.005): inside the hub room, 15 m clear of the fountain. Player_Location.cs
        /// reads this same instance for /dn; the instance is left 0 and re-bound to the realm's default at teleport time.
        /// </summary>
        public static readonly Position DriftNetworkDrop = new Position(0x00070145, 70f, -85f, 0.005f, 0, 0, 1f, 0, 0);

        /// <summary>The Town Network arrival, 0x00070145 (70, -80, 0.005), realm 0 (where retail's own portal to the town network drops players).</summary>
        public static readonly Position TownNetworkDrop = new Position(0x00070145, 70f, -80f, 0.005f, 0, 0, 0, 1f, 0);

        /// <summary>Realm 1, "Weave Content 1": the realm the Drift Network's content lives in.</summary>
        public const ushort DriftNetworkRealmId = 1;

        public const string LifestoneName = "/ls Lifestone";
        public const string MarketplaceName = "/mp Marketplace";
        public const string TownNetworkName = "/tn Town Network";
        public const string DriftNetworkName = "/dn Drift Network";

        public const int MaxPersonalOptions = 32;

        /// <summary>The wait a portal recall spell adds after its animation (WorldObject_Magic.cs:2627, :2667).</summary>
        public const float RecallSpellDelaySeconds = 2f;

        /// <summary>
        /// RecallSpell: animation + 2 s; SendingSpell: animation only (the delay is commented out at WorldObject_Magic.cs:2882);
        /// gems: 0. A NaN, zero or negative animation takes <see cref="HubCastSeconds"/>.
        /// </summary>
        public static float SpellCastSeconds(NavPersonalSource source, float animationSeconds)
        {
            if (source == NavPersonalSource.DestinationGem || source == NavPersonalSource.SpellGem)
                return 0f;

            var animation = float.IsNaN(animationSeconds) || animationSeconds <= 0f ? HubCastSeconds : animationSeconds;
            return source == NavPersonalSource.RecallSpell ? animation + RecallSpellDelaySeconds : animation;
        }

        /// <summary>
        /// The Gem.CheckUseRequirements gates a portal gem can carry (WorldObject_Use.cs:313-318 Arcane Lore vs ItemDifficulty,
        /// :371-376 UseRequiresLevel). <paramref name="hasOtherUseLimits"/> (skill, attribute, vital or heritage limits) is not
        /// mirrored, so such a gem is never offered. It deliberately does not mirror the facet-spell waiver (WorldObject_Use.cs ~310), erring conservative.
        /// </summary>
        public static bool GemUseGatePasses(int? useRequiresLevel, int? itemDifficulty, bool hasOtherUseLimits, int playerLevel, uint arcaneLoreCurrent)
        {
            if (hasOtherUseLimits)
                return false;
            if (useRequiresLevel.HasValue && playerLevel < useRequiresLevel.Value)
                return false;
            if (itemDifficulty.HasValue && itemDifficulty.Value > 0 && arcaneLoreCurrent < (uint)itemDifficulty.Value)
                return false;
            return true;
        }

        public static IReadOnlyList<NavRecallOption> For(NavRecallFacts f)
        {
            var list = new List<NavRecallOption>();

            // Academy: HandleActionTeleToLifestone and every other recall refuse while RecallsDisabled is on. A gem has no
            // such check in Gem.UsePortalGem, but a player held in the Academy is not routed anywhere by recall or gem.
            // PK timer: HandleActionTeleToLifestone, ...ToMarketPlace, the /tn /dn handler and Gem.UsePortalGem all refuse while it runs, so
            // nothing is offered; a plain walk and the placed portals still plan.
            if (f == null || f.Location == null || f.RecallsDisabled || f.PkTimerActive)
                return list;

            var inHub = (ushort)(f.Location.Cell >> 16) == NetworkHubLandblock;

            // Lifestone: the only recall an Olthoi may use. Refused when it would hop between two realm copies of the
            // landblock the player stands in.
            if (f.Sanctuary != null && !InstanceRouting.IsPersistentSameLandblockRealmHop(f.Location, f.Sanctuary))
                list.Add(new NavRecallOption(NavStepKind.Recall, LifestoneName, f.Sanctuary, f.Sanctuary.RealmID, f.LifestoneSeconds, 0));

            if (!f.Olthoi)
            {
                if (f.MarketDrop != null && !InstanceRouting.IsPersistentSameLandblockRealmHop(f.Location, f.MarketDrop))
                    list.Add(new NavRecallOption(NavStepKind.Recall, MarketplaceName, f.MarketDrop, f.MarketDrop.RealmID, HubCastSeconds, 0));

                // HandleActionTeleToNetworkHub refuses when the player already stands in the hub landblock.
                if (!inHub)
                {
                    list.Add(new NavRecallOption(NavStepKind.Recall, TownNetworkName, TownNetworkDrop, 0, HubCastSeconds, 0));

                    if (f.DriftRealm != null)
                        list.Add(new NavRecallOption(NavStepKind.Recall, DriftNetworkName, DriftNetworkDrop, f.DriftRealm.Id, HubCastSeconds, 0));
                }
            }

            if (f.Personal != null)
            {
                var emitted = 0;
                foreach (var p in f.Personal)
                {
                    if (emitted >= MaxPersonalOptions)
                        break;
                    if (p == null || p.Drop == null)
                        continue;
                    if (!f.PersonalTravelEnabled && p.Source != NavPersonalSource.DestinationGem)
                        continue;

                    var realmHop = InstanceRouting.IsPersistentSameLandblockRealmHop(f.Location, p.Drop);

                    switch (p.Source)
                    {
                        case NavPersonalSource.RecallSpell:
                            if (f.Olthoi || realmHop) continue;
                            break;
                        case NavPersonalSource.SendingSpell:
                            // no Olthoi check at WorldObject_Magic.cs:2868-2894; a realm hop still renders as a blend
                            if (realmHop) continue;
                            break;
                        case NavPersonalSource.DestinationGem:
                            // not from the Town Network's mirrored halls; any-instance same-landblock hop refused (Gem.cs:465)
                            if (f.Olthoi || inHub || InstanceRouting.IsSameLandblockCrossInstanceHop(f.Location, p.Drop)) continue;
                            break;
                        case NavPersonalSource.SpellGem:
                            if (f.Olthoi || realmHop) continue;
                            break;
                        default:
                            continue;
                    }

                    var gem = p.Source == NavPersonalSource.DestinationGem || p.Source == NavPersonalSource.SpellGem;
                    list.Add(new NavRecallOption(gem ? NavStepKind.Gem : NavStepKind.Recall, p.Name, p.Drop, p.Drop.RealmID, gem ? 0f : p.CastSeconds, gem ? p.GemWcid : 0u));
                    emitted++;
                }
            }

            return list;
        }
    }
}
