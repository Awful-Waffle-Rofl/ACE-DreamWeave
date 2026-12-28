using ACE.Entity.Enum.Properties;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.QuestTracker
{
    /// <summary>Academy auto-assign (design 2.7): which primary quest a newly created character starts with.</summary>
    public static class QuestTrackerAcademy
    {
        public const string GuideId = "TrainingAcademy";

        public const string OlthoiStarterArea = "OlthoiLair";

        /// <summary>
        /// The PropertyString 9044 value a new character gets, or null for none: the setting is on, the starter area is not the
        /// Olthoi lair (it has no academy) and the catalog holds the guide.
        /// </summary>
        public static string PrimaryFor(string starterAreaName, bool settingOn, QuestGuideCatalog catalog)
        {
            if (!settingOn || starterAreaName == OlthoiStarterArea || catalog?.Get(GuideId) == null)
                return null;

            return QuestTrackerPrimary.Format(GuideId);
        }

        /// <summary>
        /// The one call PlayerFactory.Create makes: reads the setting and the current catalog and, when <see cref="PrimaryFor"/> says so,
        /// writes PropertyString QuestTrackerPrimary on the new character.
        /// </summary>
        public static void Apply(Player player, string starterAreaName)
        {
            var value = PrimaryFor(starterAreaName, PropertyManager.GetBool("quest_tracker_academy_autoassign").Item, QuestGuideCatalog.Current);

            if (value != null)
                player.SetProperty(PropertyString.QuestTrackerPrimary, value);
        }
    }
}
