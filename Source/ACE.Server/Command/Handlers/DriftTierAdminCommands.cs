using System;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.DriftTiers;
using ACE.Server.Network;

namespace ACE.Server.Command.Handlers
{
    internal enum DriftTierAdminVerb
    {
        Status,
        Reload,
        Arm,
        End,
        Summoners,
        ResetSite,
        Defense,
    }

    /// <summary>
    /// /drifttier status | reload | arm &lt;tier&gt; | defense &lt;tier&gt; here | end &lt;tier&gt; &lt;success|fail|abort&gt; | summoners |
    /// resetsite &lt;tier&gt; &lt;site&gt;. Developer testing tool. defense starts the tier's defense at the caller's position with no
    /// turn-in (draft tiers too, and ignoring the drift_tiers_enabled switch): it arms like arm and goes Active on the next tick.
    /// arm arms an enabled tier at the caller's position with no turn-in NPC and no tomes taken (it goes Active on the next tick, ignoring the
    /// drift_tiers_enabled switch); end ends it with the given outcome (abort also runs the refund, which has nothing to return
    /// for an admin arm). summoners lists every summoner site (live set, cooldown left); resetsite clears one site's cooldown
    /// and despawns its live set.
    /// </summary>
    public static class DriftTierAdminCommands
    {
        internal const string UsageText = "Usage: /drifttier status | reload | arm <tier> | defense <tier> here | end <tier> <success|fail|abort> | summoners | resetsite <tier> <site>";

        /// <summary>Pure parse. Error is the usage (null when the line is valid).</summary>
        internal static (DriftTierAdminVerb Verb, string TierId, DriftTierEndReason Reason, string Error, string SiteId) Parse(string[] parameters)
        {
            if (parameters == null || parameters.Length == 0)
                return (DriftTierAdminVerb.Status, null, default, null, null);

            switch (parameters[0].ToLowerInvariant())
            {
                case "status":
                    return (DriftTierAdminVerb.Status, null, default, parameters.Length == 1 ? null : UsageText, null);

                case "reload":
                    return (DriftTierAdminVerb.Reload, null, default, parameters.Length == 1 ? null : UsageText, null);

                case "arm":
                    return parameters.Length == 2
                        ? (DriftTierAdminVerb.Arm, parameters[1], default, null, null)
                        : (DriftTierAdminVerb.Arm, null, default, UsageText, null);

                case "defense":
                    return parameters.Length == 3 && parameters[2].Equals("here", StringComparison.OrdinalIgnoreCase)
                        ? (DriftTierAdminVerb.Defense, parameters[1], default, null, null)
                        : (DriftTierAdminVerb.Defense, null, default, UsageText, null);

                case "end":
                    if (parameters.Length != 3)
                        return (DriftTierAdminVerb.End, null, default, UsageText, null);

                    switch (parameters[2].ToLowerInvariant())
                    {
                        case "success": return (DriftTierAdminVerb.End, parameters[1], DriftTierEndReason.Success, null, null);
                        case "fail": return (DriftTierAdminVerb.End, parameters[1], DriftTierEndReason.Fail, null, null);
                        case "abort": return (DriftTierAdminVerb.End, parameters[1], DriftTierEndReason.Abort, null, null);
                        default: return (DriftTierAdminVerb.End, null, default, UsageText, null);
                    }

                case "summoners":
                    return (DriftTierAdminVerb.Summoners, null, default, parameters.Length == 1 ? null : UsageText, null);

                case "resetsite":
                    return parameters.Length == 3
                        ? (DriftTierAdminVerb.ResetSite, parameters[1], default, null, parameters[2])
                        : (DriftTierAdminVerb.ResetSite, null, default, UsageText, null);

                default:
                    return (DriftTierAdminVerb.Status, null, default, UsageText, null);
            }
        }

        /// <summary>Test seam: where a reply line goes.</summary>
        internal static Action<Session, string> Output = (session, text) => CommandHandlerHelper.WriteOutputInfo(session, text);

        [CommandHandler("drifttier", AccessLevel.Developer, CommandHandlerFlag.RequiresWorld, 0,
            "Drift Tiers testing: show each tier's state, reload Content/drift-tiers, arm a tier or start its defense at your position, end it, list summoner sites, or reset one.",
            "status | reload | arm <tier> | defense <tier> here | end <tier> <success|fail|abort> | summoners | resetsite <tier> <site>")]
        public static void HandleDriftTier(Session session, params string[] parameters)
        {
            var (verb, tierId, reason, error, siteId) = Parse(parameters);

            if (error != null)
            {
                Output(session, error);
                return;
            }

            var manager = DriftTierManager.Live;

            if (manager == null)
            {
                Output(session, "Drift Tiers are not initialized.");
                return;
            }

            switch (verb)
            {
                case DriftTierAdminVerb.Status:
                    var lines = manager.StatusLines();

                    Output(session, $"Drift Tiers: {(manager.MasterSwitch() ? "enabled" : "DISABLED (drift_tiers_enabled)")}, {manager.Store.Tiers.Count} tier(s) loaded.");

                    foreach (var line in lines)
                        Output(session, "  " + line);

                    foreach (var d in manager.Store.Diagnostics)
                        Output(session, "  dropped: " + d);
                    return;

                case DriftTierAdminVerb.Reload:
                    var store = DriftTierManager.ReloadLive();

                    Output(session, $"Reloaded {store.Tiers.Count} tier(s) from {store.Folder ?? "(no folder)"}; {store.Diagnostics.Count} dropped.");

                    foreach (var d in store.Diagnostics)
                        Output(session, "  dropped: " + d);
                    return;

                case DriftTierAdminVerb.Arm:
                case DriftTierAdminVerb.Defense:
                    var player = session?.Player;

                    if (player == null)
                    {
                        Output(session, $"/drifttier {(verb == DriftTierAdminVerb.Arm ? "arm" : "defense")} needs a character: it starts at your position.");
                        return;
                    }

                    var request = new DriftTierArmRequest
                    {
                        NpcGuid = 0,
                        NpcHandle = null,
                        Position = new Position(player.Location),
                        Starter = new DriftTierStarter(player.Guid.Full, player.Name),
                    };

                    var refusal = manager.Arm(tierId, request, out var run, ignoreMasterSwitch: true, allowDraft: verb == DriftTierAdminVerb.Defense);

                    Output(session, refusal == DriftTierArmRefusal.None
                        ? $"{run.Tier.Id} armed (run {run.RunId}); it goes Active and its defense starts on the next tick. /drifttier status shows the waves."
                        : refusal == DriftTierArmRefusal.SummonerOnly
                            ? $"{tierId} not armed: it is a summoner-only tier (no turnIn or defense), so there is nothing to arm."
                            : $"{tierId} not armed: {refusal}.");
                    return;

                case DriftTierAdminVerb.Summoners:
                    var siteLines = DriftSummoner.Live.SiteLines(manager.Store);

                    Output(session, $"Drift Summoner sites: {siteLines.Count}.");

                    foreach (var line in siteLines)
                        Output(session, "  " + line);
                    return;

                case DriftTierAdminVerb.ResetSite:
                    var siteTier = manager.Store.Get(tierId);

                    if (siteTier == null || !(siteTier.SummonerSites ?? new System.Collections.Generic.List<DriftTierSummonerSiteDef>()).Exists(s => string.Equals(s?.SiteId, siteId, StringComparison.OrdinalIgnoreCase)))
                    {
                        Output(session, $"No summoner site {tierId}/{siteId}. See /drifttier summoners.");
                        return;
                    }

                    var despawned = DriftSummoner.ResetLive(siteTier.Id, siteId, out var replayed);

                    Output(session, $"{siteTier.Id}/{siteId} reset: cooldown cleared, {despawned} live spawn(s) and window fixture(s) despawned, any pedestal window released ({replayed} held signal(s) replayed).");
                    return;

                case DriftTierAdminVerb.End:
                    Output(session, manager.End(tierId, reason, $"/drifttier end by {session?.Player?.Name ?? "console"}")
                        ? $"{tierId} ended {reason}."
                        : $"{tierId} is not armed or active.");
                    return;
            }
        }
    }
}
