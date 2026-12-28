using System;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.DatLoader;
using ACE.Entity.Enum;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Lugian spell casters (Obsidian Chanter 1008452, Deepvein Chanter 1008456) share motion table 0x09000006, which has no Magic
    /// stance and no CastSpell animation, so Monster_Magic.PreCastMotion broadcast a motion that plays nothing and returned a wind-up
    /// length of 0: the caster stood still. MonsterCastGesture maps that table to a gesture it does have.
    ///
    /// The dat-backed pair pins the dat facts the map rests on. The selection tests are dat-free. The source pin is what sees
    /// PreCastMotion consult the map at all (a live Monster needs a landblock, out of reach in this project), so it is the guard
    /// against the map existing while nothing reads it.
    /// </summary>
    [TestClass]
    public class MonsterCastGestureTests
    {
        private const uint LugianTable = 0x09000006;

        // the stances a Chanter casts from: it wields nothing, so Melee combat mode resolves to HandCombat; NonCombat covers a pre-combat cast
        private static readonly MotionStance[] CastingStances = { MotionStance.HandCombat, MotionStance.NonCombat };

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void Lugian_table_has_no_CastSpell_in_the_stances_a_Chanter_casts_from()
        {
            RequireDats();

            foreach (var stance in CastingStances)
                Assert.AreEqual(0.0f, ACE.Server.Physics.Animation.MotionTable.GetAnimationLength(LugianTable, stance, MotionCommand.CastSpell, 2.0f), $"{stance}: CastSpell length");
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void Lugian_fallback_gesture_exists_in_the_casting_stances_with_a_positive_length()
        {
            RequireDats();

            var gesture = MonsterCastGesture.Fallbacks[LugianTable];

            foreach (var stance in CastingStances)
            {
                var length = ACE.Server.Physics.Animation.MotionTable.GetAnimationLength(LugianTable, stance, gesture, 2.0f);
                Assert.IsTrue(length > 0.0f, $"{stance}: {gesture} length {length}");
            }
        }

        [TestMethod]
        public void A_table_with_CastSpell_keeps_CastSpell()
        {
            Assert.AreEqual(MotionCommand.CastSpell, MonsterCastGesture.Select(LugianTable, 1.2f), "even a mapped table keeps CastSpell when it has one");
            Assert.AreEqual(MotionCommand.CastSpell, MonsterCastGesture.Select(0x09000001, 1.2f));
        }

        [TestMethod]
        public void A_mapped_table_without_CastSpell_gets_its_fallback()
        {
            Assert.AreEqual(MotionCommand.Twitch1, MonsterCastGesture.Select(LugianTable, 0.0f));
        }

        [TestMethod]
        public void An_unmapped_table_without_CastSpell_is_unchanged()
        {
            Assert.AreEqual(MotionCommand.CastSpell, MonsterCastGesture.Select(0x09000001, 0.0f));
            Assert.AreEqual(MotionCommand.CastSpell, MonsterCastGesture.Select(0, 0.0f));
        }

        [TestMethod]
        public void PreCastLength_for_the_fallback_is_the_fallback_gestures_length()
        {
            var asked = MotionCommand.Invalid;
            var length = MonsterCastGesture.PreCastLength(MotionCommand.Twitch1, 0.0f, m => { asked = m; return 1.13f; });

            Assert.AreEqual(1.13f, length);
            Assert.AreEqual(MotionCommand.Twitch1, asked);
        }

        [TestMethod]
        public void PreCastLength_for_CastSpell_is_the_CastSpell_length_and_never_consults_the_lookup()
        {
            var length = MonsterCastGesture.PreCastLength(MotionCommand.CastSpell, 1.5f, m => throw new AssertFailedException("lookup must not run for CastSpell"));

            Assert.AreEqual(1.5f, length);
        }

        [TestMethod]
        public void PreCastMotion_broadcasts_the_selected_motion_and_returns_the_helpers_length()
        {
            var text = File.ReadAllText(Path.Combine(FindSourceDir(), "ACE.Server", "WorldObjects", "Monster_Magic.cs")).Replace("\r\n", "\n");

            var start = text.IndexOf("public float PreCastMotion(", StringComparison.Ordinal);
            Assert.IsTrue(start >= 0, "PreCastMotion not found");
            var end = text.IndexOf("private float PreCastMotion_Human", start, StringComparison.Ordinal);
            Assert.IsTrue(end > start, "PreCastMotion_Human not found after PreCastMotion");

            // comment lines out first, so a commented-out statement cannot satisfy a pin
            var body = string.Join("\n", text.Substring(start, end - start).Split('\n').Where(l => !l.TrimStart().StartsWith("//")));

            foreach (var statement in new[]
            {
                "var castMotion = MonsterCastGesture.Resolve(MotionTableId, castSpellLength,",
                "m => MotionTable.GetAnimationLength(MotionTableId, CurrentMotionState.Stance, m, PreCastSpeed));",
                "var motion = new Motion(this, castMotion, PreCastSpeed);",
                "CurrentMotionState = motion;",
                "EnqueueBroadcastMotion(motion);",
                "return MonsterCastGesture.PreCastLength(castMotion, castSpellLength,",
                "m => MotionTable.GetAnimationLength(MotionTableId, CurrentMotionState.Stance, m, PreCastSpeed));",
            })
                StringAssert.Contains(body, statement);
        }

        // ---- talisman layer: a table that has the stance but no CastSpell in it (Aun Hivebound Shaman, Magic stance, 0x090000C0) ----

        private const uint TumerokTable = 0x090000C0;

        // tables whose Magic stance has no CastSpell but does carry the talisman gestures (measured from client_portal.dat, 2026-12-10)
        private static readonly uint[] MagicStanceTablesWithoutCastSpell = { 0x0900000A, 0x0900008D, 0x090000C0, 0x090000F7 };

        [TestMethod]
        public void Resolve_keeps_CastSpell_when_the_stance_plays_it()
        {
            Assert.AreEqual(MotionCommand.CastSpell, MonsterCastGesture.Resolve(TumerokTable, 1.04f, m => throw new AssertFailedException("lookup must not run when CastSpell plays")));
        }

        [TestMethod]
        public void Resolve_borrows_the_first_talisman_gesture_the_stance_can_play()
        {
            var playable = new[] { MotionCommand.MagicClap, MotionCommand.MagicPray };

            var picked = MonsterCastGesture.Resolve(TumerokTable, 0.0f, m => playable.Contains(m) ? 0.4f : 0.0f);

            Assert.AreEqual(MotionCommand.MagicClap, picked, "MagicClap precedes MagicPray in the preference order");
        }

        [TestMethod]
        public void Resolve_prefers_MagicHarm_when_the_stance_has_every_talisman_gesture()
        {
            Assert.AreEqual(MotionCommand.MagicHarm, MonsterCastGesture.Resolve(TumerokTable, 0.0f, m => 0.4f));
        }

        [TestMethod]
        public void Resolve_with_no_playable_gesture_is_CastSpell_as_before()
        {
            Assert.AreEqual(MotionCommand.CastSpell, MonsterCastGesture.Resolve(TumerokTable, 0.0f, m => 0.0f));
        }

        [TestMethod]
        public void Resolve_hand_mapped_table_wins_over_the_talisman_layer()
        {
            Assert.AreEqual(MotionCommand.Twitch1, MonsterCastGesture.Resolve(LugianTable, 0.0f, m => 0.4f));
        }

        [TestMethod]
        public void TalismanGestures_are_the_dat_talismans_with_no_duplicates()
        {
            // the 14 talisman gestures of SpellComponentsTable (probe 2026-12-10); the 15th distinct value in the dat, 0x80000000, is "no gesture"
            Assert.AreEqual(14, MonsterCastGesture.TalismanGestures.Count);
            Assert.AreEqual(14, MonsterCastGesture.TalismanGestures.Distinct().Count());
        }

        [TestMethod]
        public void PlayableWindups_drops_the_windups_the_stance_cannot_play_and_keeps_order()
        {
            var windups = new[] { MotionCommand.MagicPowerUp08Purple, MotionCommand.MagicPowerUp06, MotionCommand.MagicPowerUp04 };

            var kept = MonsterCastGesture.PlayableWindups(windups, m => m == MotionCommand.MagicPowerUp08Purple ? 0.0f : 0.5f);

            CollectionAssert.AreEqual(new[] { MotionCommand.MagicPowerUp06, MotionCommand.MagicPowerUp04 }, kept);
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void Magic_stance_tables_without_CastSpell_resolve_to_a_gesture_that_plays()
        {
            RequireDats();

            foreach (var table in MagicStanceTablesWithoutCastSpell)
            {
                var castLength = ACE.Server.Physics.Animation.MotionTable.GetAnimationLength(table, MotionStance.Magic, MotionCommand.CastSpell, 2.0f);
                Assert.AreEqual(0.0f, castLength, $"{table:X8} Magic: CastSpell length (the premise of the fix)");

                var picked = MonsterCastGesture.Resolve(table, castLength, m => ACE.Server.Physics.Animation.MotionTable.GetAnimationLength(table, MotionStance.Magic, m, 2.0f));

                Assert.AreNotEqual(MotionCommand.CastSpell, picked, $"{table:X8} Magic: still CastSpell, so the caster plays nothing");
                Assert.IsTrue(ACE.Server.Physics.Animation.MotionTable.GetAnimationLength(table, MotionStance.Magic, picked, 2.0f) > 0.0f, $"{table:X8} Magic: {picked} length");
            }
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void Tumerok_Magic_stance_cannot_play_the_Purple_windup_but_can_play_a_talisman_gesture()
        {
            RequireDats();

            Assert.AreEqual(0.0f, ACE.Server.Physics.Animation.MotionTable.GetAnimationLength(TumerokTable, MotionStance.Magic, MotionCommand.MagicPowerUp08Purple, 2.0f), "Purple windup");
            Assert.IsTrue(ACE.Server.Physics.Animation.MotionTable.GetAnimationLength(TumerokTable, MotionStance.Magic, MotionCommand.MagicRecoilMissile, 2.0f) > 0.0f, "MagicRecoilMissile");
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void Tables_with_CastSpell_in_Magic_stance_are_unchanged()
        {
            RequireDats();

            // the newer Aun tables: CastSpell plays in Magic, so the resolver must hand back CastSpell untouched
            foreach (var table in new uint[] { 0x09000213, 0x09000214, 0x09000001 })
            {
                var castLength = ACE.Server.Physics.Animation.MotionTable.GetAnimationLength(table, MotionStance.Magic, MotionCommand.CastSpell, 2.0f);
                Assert.IsTrue(castLength > 0.0f, $"{table:X8} Magic: CastSpell length");
                Assert.AreEqual(MotionCommand.CastSpell, MonsterCastGesture.Resolve(table, castLength, m => 1.0f), $"{table:X8}");
            }
        }

        [TestMethod]
        public void PreCastMotion_Human_sends_only_the_windups_the_table_can_play()
        {
            var text = File.ReadAllText(Path.Combine(FindSourceDir(), "ACE.Server", "WorldObjects", "Monster_Magic.cs")).Replace("\r\n", "\n");

            var start = text.IndexOf("private float PreCastMotion_Human", StringComparison.Ordinal);
            Assert.IsTrue(start >= 0, "PreCastMotion_Human not found");
            var end = text.IndexOf("public void CastSpell(Spell spell)", start, StringComparison.Ordinal);
            Assert.IsTrue(end > start, "CastSpell not found after PreCastMotion_Human");

            var body = string.Join("\n", text.Substring(start, end - start).Split('\n').Where(l => !l.TrimStart().StartsWith("//")));

            StringAssert.Contains(body, "var windups = MonsterCastGesture.PlayableWindups(CurrentSpell.Formula.WindupGestures,");
            StringAssert.Contains(body, "foreach (var windupGesture in windups)");
            Assert.IsFalse(body.Contains("foreach (var windupGesture in CurrentSpell.Formula.WindupGestures)"), "the raw windup list must not be broadcast");
        }

        private static string FindSourceDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "property-registry.tsv")))
                dir = dir.Parent;
            Assert.IsNotNull(dir, "Source/ not found by walking up from " + AppContext.BaseDirectory);
            return dir.FullName;
        }

        private static void RequireDats()
        {
            if (DatManager.PortalDat != null)
                return;

            var datDir = new[] { Environment.GetEnvironmentVariable("ACE_DAT_PATH"), @"C:\ACE\Dats\", @"C:\Turbine\Asheron's Call\" }
                .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d) && File.Exists(Path.Combine(d, "client_portal.dat")));

            if (datDir == null)
                Assert.Inconclusive("client_portal.dat not found (set ACE_DAT_PATH to the directory holding the client .dat files).");

            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            DatManager.Initialize(datDir, true, false);
        }
    }
}
