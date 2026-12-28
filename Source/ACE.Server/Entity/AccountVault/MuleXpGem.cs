using System;
using System.Globalization;

using ACE.Entity.Enum.Properties;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>Why a Mule's Gem of Knowledge use is refused. A refused use keeps the gem.</summary>
    internal enum MuleXpGemRefusal
    {
        None,

        /// <summary>The gem's amount is not above zero (a content error).</summary>
        NoExperience,

        /// <summary>No live summoned fighting mule.</summary>
        NoMule,

        /// <summary>The account's mule progress cannot be read, so MuleLevelStore.AddXp would drop the award.</summary>
        ProgressUnavailable,

        /// <summary>The mule is at its level limit, so MuleLevelStore.AddXp would discard the award.</summary>
        AtLimit,
    }

    /// <summary>A refusal, or <see cref="MuleXpGemRefusal.None"/> and the XP the mule will really gain (less than the gem's when the limit cuts it short).</summary>
    internal readonly record struct MuleXpGemDecision(MuleXpGemRefusal Refusal, ulong Gain = 0);

    /// <summary>
    /// The rules of a Mule's Gem of Knowledge: a Gem carrying PropertyInt64.MuleXpGemAmount grants that much XP to the player's live
    /// summoned fighting mule. Pure and off Player; Player.UseMuleXpGem is the wiring.
    /// </summary>
    internal static class MuleXpGem
    {
        public const string NoExperienceText = "This gem holds no experience.";
        public const string NoMuleText = "Summon your fighting mule first. The gem has no effect without it.";
        public const string AtLimitText = "Your mule is at its level limit, so the gem would be wasted. Raise your best character's level to raise the limit.";
        public const string ProgressUnavailableText = "Your mule's progress is unavailable right now. Try again in a moment.";

        /// <summary>The presence of the amount marks the gem, whatever its wcid.</summary>
        public static bool IsGem(WorldObject wo) => wo?.GetProperty(PropertyInt64.MuleXpGemAmount) != null;

        /// <summary>
        /// Judges a use. <paramref name="snapshot"/> and <paramref name="cap"/> are one MuleLevelStore.TryGet read (ignored unless
        /// <paramref name="progressRead"/>); <paramref name="totalFor"/> is the store's XP curve, read only below the cap. The gain is
        /// what MuleProgress.Add will add under that cap.
        /// </summary>
        public static MuleXpGemDecision Decide(long amount, bool hasLiveMule, bool progressRead, MuleLevelSnapshot snapshot, int cap, Func<int, ulong> totalFor)
        {
            if (amount <= 0)
                return new MuleXpGemDecision(MuleXpGemRefusal.NoExperience);

            if (!hasLiveMule)
                return new MuleXpGemDecision(MuleXpGemRefusal.NoMule);

            if (!progressRead)
                return new MuleXpGemDecision(MuleXpGemRefusal.ProgressUnavailable);

            if (snapshot.Level >= cap)
                return new MuleXpGemDecision(MuleXpGemRefusal.AtLimit);

            var limit = totalFor(cap);
            var room = limit > snapshot.TotalXp ? limit - snapshot.TotalXp : 0;

            return new MuleXpGemDecision(MuleXpGemRefusal.None, Math.Min((ulong)amount, room));
        }

        public static string RefusalText(MuleXpGemRefusal refusal) => refusal switch
        {
            MuleXpGemRefusal.NoExperience => NoExperienceText,
            MuleXpGemRefusal.NoMule => NoMuleText,
            MuleXpGemRefusal.ProgressUnavailable => ProgressUnavailableText,
            MuleXpGemRefusal.AtLimit => AtLimitText,
            _ => null,
        };

        public static string SuccessText(ulong gain) => $"Your mule gains {gain.ToString("N0", CultureInfo.InvariantCulture)} experience.";
    }
}
