using System;
using System.IO;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Locates the committed Content/quest-guides folder for tests that read the shipped guides. ACE.Server's build copies the guide
    /// json files into its own output Content/quest-guides (and PreserveNewest never prunes it, so a deleted or renamed guide lingers
    /// there), and a test bin can hold such a copy. A walk that stops at the first Content/quest-guides folder would read that copy;
    /// the README is not copied to any bin, so walking up to the folder that holds it always lands on the repo copy.
    /// </summary>
    internal static class ShippedGuides
    {
        /// <summary>The repo root (the folder holding Content/quest-guides/README.md), or null when not found.</summary>
        public static string TryRepoRoot()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Content", QuestGuideCatalog.FolderName, "README.md")))
                    return dir.FullName;
            }

            return null;
        }

        public static string RepoRoot()
        {
            var root = TryRepoRoot();
            Assert.IsNotNull(root, "Content/" + QuestGuideCatalog.FolderName + "/README.md not found walking up from " + AppContext.BaseDirectory);
            return root;
        }

        /// <summary>The repo's Content/quest-guides folder.</summary>
        public static string Folder() => Path.Combine(RepoRoot(), "Content", QuestGuideCatalog.FolderName);
    }
}
