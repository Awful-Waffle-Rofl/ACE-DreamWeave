using System.Collections.Generic;

using ACE.Server.WorldObjects;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Fighting Mules: which form wcid a LOOK's progress is stored under.
    ///
    /// A mule that never took a form is stored under <see cref="Default"/> (1003150). The effigy sold to put that look back
    /// (Content/sql/weenies/1003154) is attuned to the Bokrok Lugian, 35132, the donor of the stock body, so the same mule had
    /// two keys and the bought-back look started again at the level floor. The two are ONE form for progress:
    /// level, XP, kill counts, mastery and the leaderboard. A 35132 form earned by kills is that same wcid, so it
    /// shares too.
    ///
    /// ONLY PROGRESS IS SHARED. The look keeps its own wcid: account_mule_form, the effigy, the donor body, its archetype,
    /// its worn pieces and its saved buffs (<see cref="MuleBuffStore"/>) all read the raw wcid (<see cref="ACE.Server.WorldObjects.FightingMule.LookWcid"/>).
    ///
    /// NO MIGRATION. account_mule_level rows stored under 35132 are left where they are and folded into 1003150 when read
    /// (<see cref="MuleLevelStore.MergeForms"/>), keeping the higher of each value, so there is no half-applied state.
    /// </summary>
    internal static class MuleFormKey
    {
        /// <summary>The key of the default look.</summary>
        public const uint Default = FightingMule.DefaultFormWcid;

        /// <summary>The Bokrok Lugian: the stock body's donor, and what the pre-filled Lugian effigy (1003154) is attuned to.</summary>
        public const uint BokrokLugianWcid = 35132;

        private static readonly IReadOnlyList<uint> DefaultAliases = new[] { Default, BokrokLugianWcid };

        /// <summary>The wcid the progress of the look <paramref name="formWcid"/> is stored under.</summary>
        public static uint Of(uint formWcid) => formWcid == BokrokLugianWcid ? Default : formWcid;

        /// <summary>Every wcid that shares <paramref name="formWcid"/>'s progress, its key first: what older data may be stored under.</summary>
        public static IReadOnlyList<uint> AliasesOf(uint formWcid) => Of(formWcid) == Default ? DefaultAliases : new[] { formWcid };
    }
}
