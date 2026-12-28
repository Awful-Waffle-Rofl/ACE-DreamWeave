using System;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// The player-facing sentences of mule kill: the /mk toggle (<see cref="MuleKillProtection"/>) and the Marks of the Hopeslayer a duel
    /// kill pays. Pure, so the commands, the death notice and the tests cannot drift apart.
    /// </summary>
    internal static class MuleKillText
    {
        /// <summary>The window as the setting states it: "1 hour" for 60 minutes, otherwise "N minutes" ("1 minute" for one).</summary>
        internal static string WindowPhrase(TimeSpan window)
        {
            var minutes = Math.Max(1, (int)Math.Round(window.TotalMinutes));

            if (minutes == 60)
                return "1 hour";

            return minutes == 1 ? "1 minute" : $"{minutes} minutes";
        }

        /// <summary>Time left as whole minutes, rounded up, never below 1.</summary>
        internal static string LeftPhrase(TimeSpan left)
        {
            var minutes = Math.Max(1, (int)Math.Ceiling(left.TotalMinutes));

            return minutes == 1 ? "1 minute" : $"{minutes} minutes";
        }

        internal static string DeathNotice(TimeSpan window) =>
            $"Your mule was slain by another player's mule. Mule kill is OFF for {WindowPhrase(window)}: your mule will not fight other players' mules. Type /mk on to fight again sooner.";

        internal static string OffInside(TimeSpan left, TimeSpan window) =>
            $"Mule kill OFF for {LeftPhrase(left)} more: your mule will not fight other players' mules. This only lasts until {WindowPhrase(window)} after your mule was killed by another mule, then mule kill turns back on.";

        internal static string OffOutside(TimeSpan window) =>
            $"You can only turn mule kill off for {WindowPhrase(window)} after your mule is killed by another player's mule. Mule kill stays ON.";

        internal const string OnInside = "Mule kill ON: your mule will fight other players' mules again.";

        internal const string OnOutside = "Mule kill is already ON.";

        internal const string StatusOn = "Mule kill is ON: your mule fights other players' mules.";

        internal static string StatusOff(TimeSpan left) => $"Mule kill is OFF for {LeftPhrase(left)} more. Type /mk on to fight sooner.";

        /// <summary>/mk off and the /mk status while mule_kill_protection_minutes is 0 or less.</summary>
        internal const string Disabled = "Mule kill protection is turned off on this server.";

        internal const string Usage = "Usage: /mk [on|off]";

        internal static string MarksNoun(int n) => n == 1 ? "Mark" : "Marks";

        /// <summary>The kill paid <paramref name="earned"/> marks, <paramref name="banked"/> of which went to the bank because the pack could not hold them.</summary>
        internal static string MarksEarned(int earned, int banked)
        {
            var text = $"Your mule's kill earned you {earned} {MarksNoun(earned)} of the Hopeslayer.";

            if (banked > 0)
                text += $" ({banked} sent to your bank: your pack is full.)";

            return text;
        }

        internal static string CapReached(long cap) =>
            $"Your account has reached today's limit of {cap} Marks of the Hopeslayer from mule kills.";
    }
}
