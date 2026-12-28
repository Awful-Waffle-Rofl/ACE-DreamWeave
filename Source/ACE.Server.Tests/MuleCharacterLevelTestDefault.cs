using System.Runtime.CompilerServices;

using ACE.Server.Entity.AccountVault;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The test assembly's default for the mule level cap (MuleLevelStore.AccountCharacterMaxLevel). In production the cap is the account's
    /// highest character level, read from PlayerManager; in a unit test PlayerManager is empty, which would pin every mule to the level floor
    /// and silently change what every older mule test measures. So the assembly starts "uncapped" (an account whose best character is far
    /// above any level a test reaches), and the classes that are ABOUT the cap (MuleLevelCapTests) install their own and restore this one.
    /// </summary>
    internal static class MuleCharacterLevelTestDefault
    {
        /// <summary>A character level above every level any mule test reaches; the cap then falls to MuleLevelStore.Ceiling.</summary>
        internal const int Uncapped = 100000;

        internal static int UncappedLevel(uint accountId) => Uncapped;

        [ModuleInitializer]
        internal static void Install() => MuleLevelStore.AccountCharacterMaxLevel = UncappedLevel;
    }
}
