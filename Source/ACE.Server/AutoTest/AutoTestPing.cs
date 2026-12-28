using ACE.Server.QuestTracker;

namespace ACE.Server.AutoTest
{
    /// <summary>The key/value pairs of the <c>/test ping</c> OK reply. Pure over the catalog; reads cached fields only (no hashing, no file access).</summary>
    internal static class AutoTestPing
    {
        /// <summary>Shown for guidesSha and guidesDir when the live catalog was not loaded from a folder (none found, or the fingerprint failed).</summary>
        public const string None = "none";

        /// <summary>
        /// <c>v=1 guides=&lt;n&gt;</c> (unchanged), then <c>guidesSha=</c> (the <see cref="QuestGuideCatalog.ContentSha"/> of the folder the live catalog loaded, taken when it
        /// loaded) and <c>guidesDir=</c> (that folder). The reply encodes the values.
        /// </summary>
        public static (string, string)[] Pairs(QuestGuideCatalog catalog) => new[]
        {
            ("v", "1"),
            ("guides", catalog.Guides.Count.ToString()),
            ("guidesSha", string.IsNullOrEmpty(catalog.ContentShaAtLoad) ? None : catalog.ContentShaAtLoad),
            ("guidesDir", string.IsNullOrEmpty(catalog.Folder) ? None : catalog.Folder),
        };
    }
}
