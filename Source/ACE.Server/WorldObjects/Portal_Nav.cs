using System;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// The player values a portal's standing use gates read, captured on the player thread.
    /// QuestRestrictionMet must return QuestManager.HasQuest(q) and not QuestManager.CanSolve(q), mirroring
    /// Portal.cs (~336-339); it must not call HandlePortalQuestError or send anything.
    /// </summary>
    internal readonly record struct NavPortalUser(
        int Level, bool IgnoreRestrictions, PlayerKillerStatus PkStatus, bool Olthoi, bool HasVitae,
        bool Account15Days, SubscriptionStatus AccountRequirements, bool IsAdvocate,
        bool MaxLevelRule, Func<string, bool> QuestRestrictionMet);

    partial class Portal
    {
        /// <summary>
        /// True when Portal Recall of this portal would pass every STANDING gate of HandleCastSpell_PortalRecall
        /// and CheckUseRequirements. Sends nothing, writes nothing. Transient gates (Teleporting, pending
        /// teleport, teleported-too-recently, PK timer) are deliberately not here. Mirrors Portal.cs:252-345.
        /// </summary>
        internal bool NavRecallAllowed(in NavPortalUser user)
        {
            // WorldObject_Magic.cs:2637 - the recall handler refuses NoRecall or a missing Destination.
            if (NoRecall || Destination == null)
                return false;

            // Gates that need the full Player (Portal.cs ladder, rare-gem and speed-challenge checks):
            // never offered, the safe side.
            if (GetProperty(PropertyInt.BluespireLadderRung) != null
                || GetProperty(PropertyBool.PortalBlocksRareGems) == true
                || GetProperty(PropertyBool.SpeedChallengeEntry) == true)
                return false;

            if (user.IgnoreRestrictions)
                return true;

            if (user.Level < MinLevel)                                                          // Portal.cs:254
                return false;

            if (user.MaxLevelRule && user.Level > MaxLevel && MaxLevel != 0)                    // Portal.cs:260
                return false;

            if (PortalRestrictions == PortalBitmask.Undef)                                      // Portal.cs:273
                return false;

            if (PortalRestrictions.HasFlag(PortalBitmask.NoPk) && user.PkStatus == PlayerKillerStatus.PK)          // :279
                return false;

            if (PortalRestrictions.HasFlag(PortalBitmask.NoPKLite) && user.PkStatus == PlayerKillerStatus.PKLite)  // :285
                return false;

            if (PortalRestrictions.HasFlag(PortalBitmask.NoNPK) && user.PkStatus == PlayerKillerStatus.NPK)        // :291
                return false;

            if (PortalRestrictions.HasFlag(PortalBitmask.OnlyOlthoiPCs) && !user.Olthoi)        // Portal.cs:297
                return false;

            if ((PortalRestrictions.HasFlag(PortalBitmask.NoOlthoiPCs) || IsGateway) && user.Olthoi)   // :303
                return false;

            if (PortalRestrictions.HasFlag(PortalBitmask.NoVitae) && user.HasVitae)             // Portal.cs:309
                return false;

            if (PortalRestrictions.HasFlag(PortalBitmask.NoNewAccounts) && !user.Account15Days) // Portal.cs:315
                return false;

            if (user.AccountRequirements < AccountRequirements)                                 // Portal.cs:321
                return false;

            if ((AdvocateQuest ?? false) && !user.IsAdvocate)                                   // Portal.cs:327
                return false;

            if (QuestRestriction != null && !user.QuestRestrictionMet(QuestRestriction))        // Portal.cs:334-345
                return false;

            return true;
        }
    }
}
