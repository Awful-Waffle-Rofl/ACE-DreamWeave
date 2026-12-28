using System;

using ACE.Entity;
using ACE.Server.Avatars;
using ACE.Server.Avatars.Gauntlet;
using ACE.Server.BalanceTrials;
using ACE.Server.Managers;
using ACE.Server.Pvp;
using ACE.Server.Realms;
using ACE.Server.SpeedCourses;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Where a fighting mule may NOT fight (Fighting Mules, design rules 4 and 27). A position is refused when its
    /// landblock is on <c>mule_combat_denylist</c>, or when it is inside a LIVE run of an activity that must stay
    /// mule-free: a PvP arena or battleground match, the Allegiance Gauntlet, a Balance Trial, a speed course.
    ///
    /// EACH ACTIVITY IS REFUSED BY ITS OWN "is this instance a live run" LOOKUP, never by refusing every ephemeral
    /// instance (owner ruling): a Threads or Knots dungeon is an ephemeral instance too and allows mules, so no seam
    /// below may answer "true" for an instance merely because it is ephemeral.
    ///
    /// The lookups, and where each comes from:
    /// <list type="bullet">
    /// <item>Gauntlet: <see cref="AvatarNpcs.InLiveGauntletArena"/> over <see cref="GauntletManager.ForInstance"/> (a
    /// non-terminal run owns the instance; never instance 0).</item>
    /// <item>Balance Trials: <see cref="TrialManager.TryGetByInstance"/> (a registered trial room; never instance 0).</item>
    /// <item>Speed courses: <see cref="SpeedCourseManager.GetRun"/> (a live course run for the instance).</item>
    /// <item>PvP arenas and battlegrounds: the arena and battleground maps' landblocks (<see cref="PvpMatchLandblocks"/>)
    /// on a non-zero instance. The coordinator's match list is a plain List owned by its tick thread, so it cannot be read
    /// from a landblock thread (this runs from the mule's tick); and a match instance is the ONLY use of an arena or
    /// battleground landblock's ephemeral copies (EphemeralMatchSpaceProvider allocates nothing else there), so the
    /// landblock-on-an-ephemeral-instance test is the match test. The arena landblocks 0066 and 0067 are also on the
    /// default denylist, which refuses them in every instance.</item>
    /// </list>
    ///
    /// Every seam is a delegate so a test can answer "live run" for one activity without standing the whole subsystem up.
    /// </summary>
    internal static class MuleCombatArea
    {
        internal const string DenylistConfigKey = "mule_combat_denylist";

        /// <summary>Test seam: the live Gauntlet run whose arena copy is this instance, or null.</summary>
        internal static Func<uint, GauntletRun> GauntletRunInInstance = instance => GauntletManager.ForInstance(instance);

        /// <summary>Test seam: whether a Balance Trial room is registered for this instance.</summary>
        internal static Func<uint, bool> TrialInInstance = instance => TrialManager.TryGetByInstance(instance, out _);

        /// <summary>Test seam: whether a speed course run is live in this instance.</summary>
        internal static Func<uint, bool> SpeedCourseInInstance = instance => instance != 0 && SpeedCourseManager.GetRun(instance) != null;

        /// <summary>Test seam: whether this position is a PvP arena or battleground match instance.</summary>
        internal static Func<Position, bool> PvpMatchAt = position =>
            position.Instance != 0 && PvpMatchLandblocks.IsPvpMapLandblock(position.LandblockId.Landblock);

        internal static void ResetSeams()
        {
            GauntletRunInInstance = instance => GauntletManager.ForInstance(instance);
            TrialInInstance = instance => TrialManager.TryGetByInstance(instance, out _);
            SpeedCourseInInstance = instance => instance != 0 && SpeedCourseManager.GetRun(instance) != null;
            PvpMatchAt = position => position.Instance != 0 && PvpMatchLandblocks.IsPvpMapLandblock(position.LandblockId.Landblock);
        }

        /// <summary>True when a fighting mule may not fight at <paramref name="position"/>. A null position is not refused.</summary>
        internal static bool IsRefused(Position position)
        {
            if (position == null)
                return false;

            if (GetDenylist().Contains(position))
                return true;

            if (position.Instance != 0 && (TrialInInstance(position.Instance) || SpeedCourseInInstance(position.Instance)))
                return true;

            return AvatarNpcs.InLiveGauntletArena(position, GauntletRunInInstance) || PvpMatchAt(position);
        }

        /// <summary>
        /// <c>mule_combat_denylist</c> in the account_vault_denylist format (LLLL, or LLLL@R for one realm), parsed by the
        /// shared <see cref="LandblockRealmList"/>. A bare entry also matches an ephemeral instance of that landblock,
        /// exactly as the vault lists do. A malformed entry is skipped with a logged warning, never thrown.
        /// </summary>
        internal static LandblockRealmList GetDenylist() =>
            ParsedLandblockListCache.Get(DenylistConfigKey, PropertyManager.GetString(DenylistConfigKey).Item, MuleSummonHandler.BareMatchesEphemeral);
    }
}
