using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Network;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Guards the facet-switch client desync for gear worn on BOTH facets: the strip's PickupEvent
    /// (SmartboxQueue) lands after the restore's wield messages (UIQueue), so the client ends up believing the
    /// item was picked up. The fix re-sends one CreateObject plus the rebuilt visual effect after the restore.
    /// There is no Player/Session harness in ACE.Server.Tests, so the wiring is pinned by source order, the
    /// same instrument FacetVaultRestoreOrderingTests uses; only the live check proves the client is happy.
    /// </summary>
    [TestClass]
    public class FacetSharedItemResyncTests
    {
        private const string FacetsPath = "Source/ACE.Server/WorldObjects/Player_Facets.cs";

        #region Pure selection

        [TestMethod]
        public void Select_ReturnsItemsStrippedAndWornAgain()
        {
            var r = Player.SelectFacetItemsToResync(new uint[] { 1, 2, 3 }, new uint[] { 2, 3, 4 });
            CollectionAssert.AreEqual(new uint[] { 2, 3 }, r);
        }

        [TestMethod]
        public void Select_ExcludesStripOnlyAndRestoreOnly()
        {
            Assert.AreEqual(0, Player.SelectFacetItemsToResync(new uint[] { 1, 2 }, new uint[] { 3, 4 }).Count);
        }

        [TestMethod]
        public void Select_EmptyInputs()
        {
            Assert.AreEqual(0, Player.SelectFacetItemsToResync(new uint[0], new uint[] { 1 }).Count);
            Assert.AreEqual(0, Player.SelectFacetItemsToResync(new uint[] { 1 }, new uint[0]).Count);
            Assert.AreEqual(0, Player.SelectFacetItemsToResync(new uint[0], new uint[0]).Count);
        }

        [TestMethod]
        public void Select_DoesNotDuplicate()
        {
            CollectionAssert.AreEqual(new uint[] { 5 }, Player.SelectFacetItemsToResync(new uint[] { 5, 5 }, new uint[] { 5 }));
        }

        #endregion

        #region Premise: message groups

        [TestMethod]
        public void PickupEventAndCreateObject_AreSmartbox_WieldItemIsUI()
        {
            // Constructing these needs a WorldObject / Session the test project cannot build, so read the ctors.
            AssertContains("Source/ACE.Server/Network/GameMessages/Messages/GameMessagePickupEvent.cs", "GameMessageGroup.SmartboxQueue");
            AssertContains("Source/ACE.Server/Network/GameMessages/Messages/GameMessageCreateObject.cs", "GameMessageGroup.SmartboxQueue");
            AssertContains("Source/ACE.Server/Network/GameEvent/Events/GameEventWieldItem.cs", "GameMessageGroup.UIQueue");
            Assert.IsTrue((int)GameMessageGroup.UIQueue < (int)GameMessageGroup.SmartboxQueue);
        }

        #endregion

        #region Structure

        [TestMethod]
        public void TrySwitchFacet_SnapshotsBeforeStrip_AndResyncsInFinallyAfterRestore()
        {
            var body = Body(Facets(), "public bool TrySwitchFacet(");

            var iSnap = body.IndexOf("wornBeforeStrip =", StringComparison.Ordinal);
            var iStrip = body.IndexOf("TryStripForFacetSwitch(out refusal)", StringComparison.Ordinal);
            var iRestore = body.IndexOf("RestoreFacetEquip(incomingEquip", StringComparison.Ordinal);
            var iFinally = body.IndexOf("finally", iRestore, StringComparison.Ordinal);
            var iResync = body.IndexOf("ResyncFacetSharedItems(wornBeforeStrip)", StringComparison.Ordinal);

            Assert.IsTrue(iSnap >= 0 && iStrip > iSnap, "The worn-guid snapshot must be taken before the strip.");
            Assert.IsTrue(iRestore > iStrip && iFinally > iRestore, "The restore must follow the strip and be followed by a finally.");
            Assert.IsTrue(iResync > iFinally, "ResyncFacetSharedItems must sit inside the finally after the restore, so it runs even when the restore throws.");
            Assert.IsTrue(Regex.IsMatch(body.Substring(iFinally, iResync - iFinally), @"^finally\s*\{\s*$"),
                "Only '{' and whitespace may sit between the finally keyword and the ResyncFacetSharedItems call: the call must be the finally block's first statement, not after the block.");

            // Not reachable on a strip refusal: the strip's refusal returns before the restore try begins.
            Assert.IsTrue(Regex.IsMatch(body.Substring(iStrip, iRestore - iStrip), @"TryStripForFacetSwitch\(out refusal\)\)\s*return false;"));
        }

        [TestMethod]
        public void Resync_SendsCreateThenRebuiltEffect_LikeTheVaultPath()
        {
            var body = Body(Facets(), "internal void ResyncFacetSharedItems(");

            var iCreate = body.IndexOf("new GameMessageCreateObject(item)", StringComparison.Ordinal);
            var iFx = body.IndexOf("VisualEffectManager.SendTo(Session, item, rebuilt: true)", StringComparison.Ordinal);

            Assert.IsTrue(iCreate >= 0 && iFx > iCreate, "The create must be enqueued before the rebuilt visual effect re-send.");
        }

        #endregion

        private static void AssertContains(string rel, string needle)
        {
            StringAssert.Contains(AccountVaultPurgeTests.StripComments(File.ReadAllText(Find(rel))), needle, rel + " no longer declares " + needle + "; re-derive the facet resync.");
        }

        #region PvP template apply-failure path (same race)

        private const string PvpPath = "Source/ACE.Server/WorldObjects/Player_PvpTemplate.cs";

        [TestMethod]
        public void PvpTemplate_SnapshotsBeforeTheStrip_AndEveryFailureFromTheStripOnwardCarriesIt()
        {
            var code = Strip(PvpPath);
            var iSnap = code.IndexOf("wornBeforeStrip = EquippedObjects", StringComparison.Ordinal);
            var iStrip = code.IndexOf("TryStripForFacetSwitch(out var stripRefusal)", StringComparison.Ordinal);
            Assert.IsTrue(iSnap >= 0 && iStrip > iSnap, "The worn-guid snapshot must be taken immediately before the template strip.");

            // Only the build-write failure (before the strip) carries no snapshot. A strip refusal carries it too: the
            // post-loop refusal fires after some items already moved and queued their PickupEvents.
            Assert.IsTrue(code.IndexOf("FailAfterStart(matchId, \"build write threw\")", StringComparison.Ordinal) is var iBuild && iBuild >= 0 && iBuild < iSnap,
                "The build-write failure precedes the strip and must call FailAfterStart without the snapshot.");

            var iRefuse = iSnap;
            foreach (var why in new[] { "strip failed", "kit issue failed", "personal gear still worn", "kit or buffs threw" })
            {
                var i = code.IndexOf("FailAfterStart(matchId, \"" + why + "\", wornBeforeStrip)", StringComparison.Ordinal);
                Assert.IsTrue(i > iRefuse, "'" + why + "' fails after a successful strip and must pass wornBeforeStrip.");
            }
        }

        [TestMethod]
        public void PvpTemplate_FailAfterStart_ResyncsInAFinallyAfterTheRestore()
        {
            var body = Body(Strip(PvpPath), "private PvpTemplateApplyResult FailAfterStart(");
            var iRestore = body.IndexOf("RestorePvpTemplateNow(", StringComparison.Ordinal);
            var iFinally = body.IndexOf("finally", StringComparison.Ordinal);
            var iResync = body.IndexOf("ResyncFacetSharedItems(wornBeforeStrip)", StringComparison.Ordinal);

            Assert.IsTrue(iRestore >= 0 && iFinally > iRestore && iResync > iFinally, "Resync must follow the restore, inside a finally.");
            Assert.IsTrue(Regex.IsMatch(body.Substring(iFinally, iResync - iFinally), @"^finally\s*\{\s*if \(wornBeforeStrip != null\)\s*$"),
                "The resync must be the first (null-guarded) statement of the finally.");
        }

        #endregion

        private static string Facets() => Strip(FacetsPath);

        private static string Strip(string rel) => AccountVaultPurgeTests.StripComments(File.ReadAllText(Find(rel)));

        /// <summary>The method's text from its signature to its matching closing brace (comment-stripped source).</summary>
        private static string Body(string code, string signature)
        {
            var s = code.IndexOf(signature, StringComparison.Ordinal);
            Assert.IsTrue(s >= 0, "'" + signature + "' not found.");
            var open = code.IndexOf('{', s);
            var depth = 0;
            for (var i = open; i < code.Length; i++)
            {
                if (code[i] == '{') depth++;
                else if (code[i] == '}' && --depth == 0) return code.Substring(s, i - s + 1);
            }
            Assert.Fail("No balanced closing brace for '" + signature + "'.");
            return null;
        }

        private static string Find(string rel)
        {
            var native = rel.Replace('/', Path.DirectorySeparatorChar);
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                var c = Path.Combine(d.FullName, native);
                if (File.Exists(c)) return c;
            }
            Assert.Fail("Could not find " + rel + " by walking up from " + AppContext.BaseDirectory);
            return null;
        }
    }
}
