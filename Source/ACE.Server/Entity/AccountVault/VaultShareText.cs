namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// The chat lines of /mule grant, revoke and access. A grant covers every character on the named
    /// character's account, and each line says so. Each takes only the name the player typed (or the one
    /// stored on the row): no other character name of an account is ever shown.
    /// </summary>
    internal static class VaultShareText
    {
        internal const string AccessHeader = "Your vault is shared with these players. Each one covers every character on that account:";

        /// <summary>One /mule access line. <paramref name="characterGone"/>: the named character no longer exists.</summary>
        internal static string AccessLine(string granteeName, bool canWithdraw, bool characterGone)
        {
            var level = canWithdraw ? "deposit and withdraw" : "deposit only";
            var gone = characterGone ? " (character no longer exists, gives no access)" : "";

            return $"  {granteeName} ({level}){gone}";
        }

        internal static string GrantConfirmation(string granteeName, bool canWithdraw) => canWithdraw
            ? $"Every character on {granteeName}'s account can now see, deposit to and withdraw from your vault."
            : $"Every character on {granteeName}'s account can now see and deposit to your vault. They cannot take anything out.";

        internal static string GrantNotice(string ownerName, string openCommand, bool canWithdraw)
        {
            var level = canWithdraw ? "deposit and withdraw" : "deposit, but not withdraw";

            return $"{ownerName} has shared their vault with your account - use {openCommand} to open it. Every character on your account may {level}.";
        }

        /// <summary><paramref name="accountWide"/> is false when the named character's account is not known.</summary>
        internal static string RevokeConfirmation(string granteeName, bool accountWide) => accountWide
            ? $"No character on {granteeName}'s account can see your vault now."
            : $"{granteeName} no longer has access to your vault.";
    }
}
