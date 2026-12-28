namespace ACE.Server.Entity.AccountVault
{
    /// <summary>Where a bare <c>/mule</c> goes (Fighting Mules, Docs/MuleVendor/2026-12-17-fighting-mules-design.md rules 3 to 5).</summary>
    internal enum MuleSummonRoute
    {
        /// <summary>The vault vendor, exactly as before this feature.</summary>
        Vendor,

        /// <summary>The fighting mule.</summary>
        Combat,

        /// <summary>Neither: the summon is refused.</summary>
        Refuse,
    }

    /// <summary>
    /// The one rule that sends a <c>/mule</c> to the vault vendor, the combat mule or a refusal. Pure over its
    /// arguments, so the whole truth table is testable without a Player.
    ///
    /// ORDER, which is the point:
    /// <list type="number">
    /// <item>A vault-denylisted landblock is refused outright, as it always was (the emergency lever outranks everything,
    /// combat included).</item>
    /// <item>A permitted location is the vendor: an allowlisted landblock, a housing settlement (both read as
    /// <see cref="MuleSummonHandler.SummonAreaVerdict.Permitted"/>), and a server with no allowlist configured at all
    /// (today's behaviour: the vendor is summonable everywhere there).</item>
    /// <item>Only a location OUTSIDE a configured allowlist can host the combat mule, and only for the summoner's OWN
    /// account (rule 5: a shared vault stays a vendor and is refused outside peaceful areas), with combat switched on and
    /// the area not refused for combat (<see cref="MuleCombatArea"/>).</item>
    /// </list>
    /// </summary>
    internal static class MuleSummonRouting
    {
        internal static MuleSummonRoute Decide(MuleSummonHandler.SummonAreaVerdict verdict, bool allowlistConfigured, bool combatAreaRefused, bool combatEnabled, bool ownAccount)
        {
            if (verdict == MuleSummonHandler.SummonAreaVerdict.Denylisted)
                return MuleSummonRoute.Refuse;

            if (verdict == MuleSummonHandler.SummonAreaVerdict.Permitted || !allowlistConfigured)
                return MuleSummonRoute.Vendor;

            return ownAccount && combatEnabled && !combatAreaRefused ? MuleSummonRoute.Combat : MuleSummonRoute.Refuse;
        }

        /// <summary>
        /// Whether a vault vendor that just opened should say that housing is why (a player near houses expects the fighter): a bare
        /// /mule on the player's own account, combat mules switched on, and the location permitted ONLY by the housing settlement rule.
        /// <paramref name="verdictWithoutHousing"/> is the same location rule asked with the settlement exemption switched off, so an
        /// allowlisted landblock and an empty allowlist both still read Permitted there and say nothing. Routing is not touched.
        /// </summary>
        internal static bool OpenedOnlyBecauseOfHousing(bool bare, bool ownAccount, bool combatEnabled,
            MuleSummonHandler.SummonAreaVerdict verdict, MuleSummonHandler.SummonAreaVerdict verdictWithoutHousing) =>
            bare && ownAccount && combatEnabled
            && verdict == MuleSummonHandler.SummonAreaVerdict.Permitted
            && verdictWithoutHousing == MuleSummonHandler.SummonAreaVerdict.OutsideAllowlist;
    }
}
