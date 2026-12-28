using System;
using System.Reflection;

using ACE.Server.Factories;
using ACE.Server.WorldEvents;
using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.TestYourMight
{
    /// <summary>How one crate grant ended. Anything but Pack or Ground means the player got nothing.</summary>
    public enum TymGrantOutcome { Refused, NoCrate, Pack, Ground, Lost }

    /// <summary>
    /// The contest crate: the reward profile's World Event crate, stamped with the place's multiplier (1st 2.0, 2nd 1.0 from
    /// tuning). Given to the pack, else dropped at the player's feet, else destroyed and logged at Error. Run it on the player's
    /// own action queue (<see cref="LiveTymWorld.GrantCrate"/> does). A crate handed to a player is a normal item, NOT transient.
    /// </summary>
    public static class TymRewards
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>Test seam: builds a crate by wcid. A test must restore it in a finally block.</summary>
        internal static Func<uint, WorldObject> CrateFactory = WorldObjectFactory.CreateNewWorldObject;

        /// <summary>Test seam: whether a profile can open (default <see cref="WorldEventHooks.RewardProfileOpens"/>). Restore in finally.</summary>
        internal static Func<string, bool> ProfileOpens = WorldEventHooks.RewardProfileOpens;

        /// <summary>Test seam: the profile's crate wcid, 0 when none (default: the loaded profile's SuccessCrateWcid). Restore in finally.</summary>
        internal static Func<string, uint> CrateWcidOf = p => WorldEventHooks.TryGetRewardProfile(p)?.SuccessCrateWcid ?? 0;

        /// <summary>
        /// Refuses (creating nothing) when the profile cannot open: a crate stamped with it would be a dead item.
        /// </summary>
        public static TymGrantOutcome Grant(Player player, string profile, double multiplier)
        {
            if (player == null)
            {
                log.Error($"[TYM] crate refused: no player (profile '{profile}')");
                return TymGrantOutcome.Refused;
            }

            var outcome = GrantCore(profile, multiplier, player.Name,
                crate => player.TryCreateInInventoryWithNetworking(crate),
                crate => TryDropAtFeet(player, crate));

            switch (outcome)
            {
                case TymGrantOutcome.Pack:
                    player.SendMessage("Test Your Might: your prize has been placed in your pack.");
                    break;
                case TymGrantOutcome.Ground:
                    player.SendMessage("Test Your Might: your pack is full, so your prize lies at your feet. Pick it up before you leave.");
                    break;
            }

            if (outcome == TymGrantOutcome.Pack || outcome == TymGrantOutcome.Ground)
                log.Info($"[TYM] {player.Name} 0x{player.Guid.Full:X8} given a crate, profile {profile} x{multiplier:0.##} ({outcome})");

            return outcome;
        }

        /// <summary>The grant without a Player: profile check, create, stamp, deliver. <paramref name="who"/> is for the log only.</summary>
        internal static TymGrantOutcome GrantCore(string profile, double multiplier, string who,
            Func<WorldObject, bool> toPack, Func<WorldObject, bool> toGround)
        {
            if (!ProfileOpens(profile))
            {
                log.Error($"[TYM] crate refused: reward profile '{profile}' is not loaded or cannot open (player {who})");
                return TymGrantOutcome.Refused;
            }

            var wcid = CrateWcidOf(profile);

            if (wcid == 0)
            {
                log.Error($"[TYM] crate refused: reward profile '{profile}' has no crate wcid (player {who})");
                return TymGrantOutcome.Refused;
            }

            var outcome = Deliver(
                () => CrateFactory(wcid),
                crate => WorldEventHooks.StampRewardCrate(crate, profile, multiplier),
                toPack,
                toGround,
                crate => crate.Destroy());

            if (outcome == TymGrantOutcome.NoCrate)
                log.Error($"[TYM] crate wcid {wcid} failed to create for {who}");
            else if (outcome == TymGrantOutcome.Lost)
                log.Error($"[TYM] {who}'s crate (profile {profile} x{multiplier:0.##}) could be neither given nor dropped; it is lost");

            return outcome;
        }

        /// <summary>
        /// The pure delivery order: create, stamp, then the pack; failing that the ground; failing both destroy. The stamp always
        /// precedes the give, so the object a player receives already carries what its roll reads.
        /// </summary>
        internal static TymGrantOutcome Deliver<T>(Func<T> create, Action<T> stamp, Func<T, bool> toPack, Func<T, bool> toGround, Action<T> destroy)
            where T : class
        {
            var crate = create();

            if (crate == null)
                return TymGrantOutcome.NoCrate;

            stamp(crate);

            if (toPack(crate))
                return TymGrantOutcome.Pack;

            if (toGround(crate))
                return TymGrantOutcome.Ground;

            destroy(crate);
            return TymGrantOutcome.Lost;
        }

        /// <summary>
        /// Copied from BluespireLadderRewards.TryDropAtFeet (not extracted: the extraction cannot be golden-pinned without a live
        /// landblock, and its log tag differs): the three writes the corpse decay pass uses to put an item on the landblock.
        /// False when there is no landblock, the caller's signal to destroy the crate instead of orphaning it.
        /// </summary>
        private static bool TryDropAtFeet(Player player, WorldObject item)
        {
            var landblock = player.CurrentLandblock;

            if (landblock == null || player.Location == null)
                return false;

            try
            {
                item.Location = new ACE.Entity.Position(player.Location);
                item.Placement = ACE.Entity.Enum.Placement.Resting;

                if (!landblock.AddWorldObject(item))
                    return false;

                item.SaveBiotaToDatabase();

                return true;
            }
            catch (Exception ex)
            {
                log.Error($"[TYM] dropping {player.Name}'s crate at their feet threw", ex);
                return false;
            }
        }
    }
}
