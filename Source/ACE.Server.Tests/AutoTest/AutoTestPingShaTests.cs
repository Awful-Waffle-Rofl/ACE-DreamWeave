using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;

using ACE.Server.AutoTest;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoTest
{
    /// <summary>/test ping reports the fingerprint of the quest-guides folder the live catalog loaded, taken at load and never per ping.</summary>
    [TestClass]
    public class AutoTestPingShaTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Dispatch")]
        private static extern void Dispatch(Player player, AutoTestCommand cmd);

        private static string Ping(Player p, List<string> replies, string seq)
        {
            Dispatch(p, AutoTestArgs.Parse(new[] { "#" + seq, "ping" }).Command);
            return replies[replies.Count - 1];
        }

        private static string RepoGuide(string name)
        {
            var dir = AppContext.BaseDirectory;

            while (dir != null && !File.Exists(Path.Combine(dir, "Content", "quest-guides", name)))
                dir = Path.GetDirectoryName(dir);

            Assert.IsNotNull(dir, "Content/quest-guides/" + name + " not found walking up from the test directory");
            return Path.Combine(dir, "Content", "quest-guides", name);
        }

        [TestMethod]
        public void Pairs_OfACatalogNotLoadedFromAFolder_SayNone_AndKeepTheOldKeysFirst()
        {
            var line = AutoTestReply.Line("1", "ping", AutoTestReply.Ok, null, AutoTestPing.Pairs(QuestGuideCatalog.Empty));

            Assert.AreEqual("@@T1 1 ping OK v=1 guides=0 guidesSha=none guidesDir=none", line);
        }

        [TestMethod]
        public void Ping_ReportsTheShaOfTheLoadedFolder_CachesIt_AndAReloadUpdatesIt()
        {
            var root = Path.Combine(Path.GetTempPath(), "autotest-ping-" + Guid.NewGuid().ToString("N"));
            var folder = Path.Combine(root, QuestGuideCatalog.FolderName);
            Directory.CreateDirectory(folder);

            var priorCatalog = QuestGuideCatalog.Current;
            var priorFolder = PropertyManager.GetString("content_folder").Item;

            try
            {
                var file = Path.Combine(folder, "AbandonedShops.json");
                File.Copy(RepoGuide("AbandonedShops.json"), file);
                PropertyManager.ModifyString("content_folder", root);

                var replies = new List<string>();
                var p = QuestStatusPlayerKit.BarePlayer();
                p.AutoTestReplyHook = replies.Add;

                QuestGuideCatalog.Reload();
                var shaA = QuestGuideCatalog.ContentSha(folder);

                Assert.AreEqual($"@@T1 1 ping OK v=1 guides=1 guidesSha={shaA} guidesDir={AutoTestReply.Encode(folder)}", Ping(p, replies, "1"));

                // Not hashed per ping: the file changes on disk, the cached value does not.
                File.AppendAllText(file, "\n");
                var shaB = QuestGuideCatalog.ContentSha(folder);
                Assert.AreNotEqual(shaA, shaB, "positive control: the edit changes the fingerprint");
                StringAssert.Contains(Ping(p, replies, "2"), "guidesSha=" + shaA + " ");

                // A reload takes the new one.
                QuestGuideCatalog.Reload();
                StringAssert.Contains(Ping(p, replies, "3"), "guidesSha=" + shaB + " ");
            }
            finally
            {
                PropertyManager.ModifyString("content_folder", priorFolder);
                QuestGuideCatalog.SetCurrent(priorCatalog);

                try { Directory.Delete(root, true); } catch (IOException) { }
            }
        }
    }
}
