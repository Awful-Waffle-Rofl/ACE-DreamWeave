using System;

using log4net;

using ACE.Server.Managers;

namespace ACE.Server.Entity
{
    /// <summary>
    /// The server property behind the burden half of EmoteType.InqPackSpace (Player.PackSpaceRewardsFit).
    ///
    /// InqPackSpace counts free slots only, while Player.GiveFromEmote also drops a reward on burden - after
    /// the emote set has already paid, stamped or erased. When the slot test passes, the rewards of the
    /// TestSuccess set are forecast as well, and a player who could not carry them gets TestFailure instead.
    ///
    /// Separate from <see cref="EmoteGivePreflight"/> (the item hand-in gate, off by default) so that either
    /// can be switched without the other. Free of Player state so it can be unit tested.
    /// </summary>
    public static class EmotePackSpaceBurdenCheck
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>ON by default. While it is off InqPackSpace tests slots only and no forecast is built.</summary>
        public const string PropertyKey = "emote_packspace_burden_check";

        /// <summary>The tag this check's log lines carry.</summary>
        public const string LogTag = "[PACKSPACE BURDEN]";

        /// <summary>
        /// The forecast limits for this check, past the hand-in gate's 8 and 64. A walk that hits either one
        /// leaves the trade unchecked. The deepest shipped chain is the Proving Grounds tier ladder, where each
        /// tier pays, stamps and goes on to the next tier's own InqPackSpace, so the nested steps have to be
        /// expanded: a give is queued, and the next tier's check can run before it has arrived.
        /// </summary>
        public const int ForecastMaxDepth = 32;
        public const int ForecastMaxPaths = 256;

        /// <summary>Test seam for the flag read. A test that reassigns it must restore it.</summary>
        internal static Func<bool> EnabledSource = ReadEnabledFromProperties;

        public static bool Enabled => (EnabledSource ?? ReadEnabledFromProperties)();

        /// <summary>
        /// The production flag read. PropertyManager.GetBool dereferences DatabaseManager.ShardConfig on a
        /// cache miss, which throws in a unit test host. An unreadable flag reads as its default, TRUE: the
        /// check can only run after it, and everything the check does fails open on its own.
        /// </summary>
        internal static bool ReadEnabledFromProperties()
        {
            try
            {
                return PropertyManager.GetBool(PropertyKey, true).Item;
            }
            catch (Exception ex)
            {
                log.Error($"{LogTag} could not read the {PropertyKey} property; treating the check as on", ex);

                return true;
            }
        }
    }
}
