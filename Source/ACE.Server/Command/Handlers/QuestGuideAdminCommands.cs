using System.Linq;

using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Network;
using ACE.Server.QuestTracker;

namespace ACE.Server.Command.Handlers
{
    /// <summary>
    /// @questguides reload: re-reads Content/quest-guides and swaps the live Quest Tracker guide catalog atomically. Prints how many
    /// guides loaded and how many files were dropped; the per-file reasons go to the server log ([QUESTGUIDE]).
    /// </summary>
    public static class QuestGuideAdminCommands
    {
        internal const string UsageText = "Usage: @questguides reload";

        [CommandHandler("questguides", AccessLevel.Admin, CommandHandlerFlag.None, 0,
            "Quest Tracker guides: reload Content/quest-guides.",
            "reload")]
        public static void HandleQuestGuides(Session session, params string[] parameters)
        {
            if (parameters == null || parameters.Length != 1 || !parameters[0].Equals("reload", System.StringComparison.OrdinalIgnoreCase))
            {
                CommandHandlerHelper.WriteOutputInfo(session, UsageText);
                return;
            }

            var catalog = QuestGuideCatalog.Reload();

            // New portal content, cached routes and every live tracker's view of the old catalog must not outlive this reload.
            QuestTrackerReload.OnCatalogReloaded();

            var milestoneCount = QuestStampMilestones.Reload(out var milestoneErrors);

            CommandHandlerHelper.WriteOutputInfo(session,
                $"Quest guides reloaded from {catalog.Folder ?? "(no folder found)"}: {catalog.Guides.Count} loaded, {catalog.DroppedFiles} dropped.");

            CommandHandlerHelper.WriteOutputInfo(session, milestoneErrors.Count == 0
                ? $"Quest stamp milestones reloaded: {milestoneCount} rows."
                : $"Quest stamp milestones NOT reloaded ({milestoneCount} rows still live): {string.Join("; ", milestoneErrors.Take(3))}");

            const int MaxLines = 10;

            foreach (var d in catalog.Diagnostics.Take(MaxLines))
                CommandHandlerHelper.WriteOutputInfo(session, d);

            if (catalog.Diagnostics.Count > MaxLines)
                CommandHandlerHelper.WriteOutputInfo(session, $"... {catalog.Diagnostics.Count - MaxLines} more in the server log");
        }
    }
}
