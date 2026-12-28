using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Tests.ThreadDungeons;

namespace ACE.Server.Tests
{
    /// <summary>
    /// World Events Battle P2: wiring pins the runtime tests cannot hold. The retarget sites and FindNextTarget need a live
    /// landblock to run for real, so these read the COMMENT-STRIPPED code (PooledLootSourceText.Read) and pin where the Battle
    /// hook and lock sit. Each pin was mutation-proved: delete the call, watch the pin fail.
    /// </summary>
    [TestClass]
    public class WorldEventBattleDuelSourcePinTests
    {
        private const string Server = "Source/ACE.Server/";

        private static string Body(string file, string signature) => PooledLootSourceText.MethodBody(PooledLootSourceText.Read(Server + file), signature);

        private static readonly Regex AttackTargetWrite = new Regex(@"\.AttackTarget\s*=[^=]", RegexOptions.Compiled);

        // ---- FindNextTarget: the Battle hook sits above the Taunt block ------------------------------------------------

        [TestMethod]
        public void FindNextTarget_AsksTheBattleHook_AboveTheTauntBlock_AndAboveTheHoldHook()
        {
            var body = Body("WorldObjects/Monster_Awareness.cs", "public virtual bool FindNextTarget()");

            var battle = body.IndexOf("WorldEventHooks.TrySelectBattleTarget(this)", StringComparison.Ordinal);
            var taunt = body.IndexOf("if (TauntTarget != null)", StringComparison.Ordinal);
            var hold = body.IndexOf("WorldEventHooks.TrySelectHoldTarget(this)", StringComparison.Ordinal);
            var setNext = body.IndexOf("SetNextTargetTime();", StringComparison.Ordinal);

            Assert.IsTrue(battle > 0, "FindNextTarget must ask the Battle hook");
            Assert.IsTrue(taunt > 0, "sanity: the Taunt block is still in FindNextTarget");
            Assert.IsTrue(hold > 0, "sanity: the Hold hook is still in FindNextTarget");
            Assert.IsTrue(setNext > 0 && setNext < battle, "after SetNextTargetTime: the hook pulls NextFindTarget up to the duel's end, and SetNextTargetTime would overwrite that");
            Assert.IsTrue(battle < taunt, "the Battle hook must be ABOVE the Taunt block, or a taunt pulls a duelling boss off its rival");
            Assert.IsTrue(Regex.IsMatch(body.Substring(battle), @"^WorldEventHooks\.TrySelectBattleTarget\(this\)\)\s*return true;"),
                "a duelling boss returns at once: nothing below (taunt, tactic, boss targeting) may run");
        }

        // ---- the four retarget sites -----------------------------------------------------------------------------------

        [DataTestMethod]
        [DataRow("WorldObjects/Creature_Combat.cs", "public bool AlertMonster(Creature monster)")]
        [DataRow("WorldObjects/Creature_Combat.cs", "public void MonsterOnAttackMonster(Creature monster)")]
        [DataRow("WorldObjects/Monster_Awareness.cs", "public void AlertFriendly()")]
        [DataRow("WorldObjects/Player_Monster.cs", "public void OnAttackMonster(Creature monster, bool primaryTarget = true)")]
        [DataRow("WorldObjects/Pet_Monster.cs", "private bool PetAlertMonster(Creature monster)")]
        [DataRow("WorldObjects/Pet_Monster.cs", "public void PetOnAttackMonster(Creature monster)")]
        [DataRow("WorldObjects/Player.cs", "public void OnAppraisal(WorldObject obj, bool success)")]
        public void RetargetSite_AsksTheDuelLock_BeforeItWritesAnAttackTarget(string file, string signature)
        {
            var body = Body(file, signature);

            var lockAt = body.IndexOf("WorldEventHooks.KeepsBattleDuelLock(", StringComparison.Ordinal);
            Assert.IsTrue(lockAt > 0, $"{signature} must ask KeepsBattleDuelLock");
            Assert.AreEqual(lockAt, body.LastIndexOf("WorldEventHooks.KeepsBattleDuelLock(", StringComparison.Ordinal), "asked once");

            var writes = AttackTargetWrite.Matches(body).Cast<Match>().Select(m => m.Index).ToList();
            Assert.IsTrue(writes.Count > 0, "sanity: the site still writes an AttackTarget");
            Assert.IsTrue(writes.All(w => w > lockAt), "every AttackTarget write in the site comes AFTER the lock check, or the write already pulled the boss");

            // The four original sites sit beside the Hold seeker lock, after it; the pet and appraisal writers have no Hold lock.
            var holdAt = body.IndexOf("WorldEventHooks.KeepsHoldSeekerLock(", StringComparison.Ordinal);

            if (holdAt >= 0)
                Assert.IsTrue(holdAt < lockAt, "sits beside the Hold seeker lock, after it");
        }

        [TestMethod]
        public void TheDuelLock_IsCheckedAtExactlySevenSites_InTheEngine()
        {
            var serverRoot = Path.Combine(WorldEventHooksCallSiteTests.RepoRoot(), "Source", "ACE.Server");
            var perFile = new SortedDictionary<string, int>(StringComparer.Ordinal);

            foreach (var file in Directory.GetFiles(serverRoot, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(serverRoot, file).Replace('\\', '/');

                if (relative.StartsWith("WorldEvents/", StringComparison.Ordinal) || relative.Contains("/obj/") || relative.Contains("/bin/"))
                    continue;

                var n = Regex.Matches(WorldEventHooksCallSiteTests.StripComments(File.ReadAllText(file)), @"KeepsBattleDuelLock\(").Count;

                if (n > 0)
                    perFile[relative] = n;
            }

            CollectionAssert.AreEqual(
                new[] { "WorldObjects/Creature_Combat.cs=2", "WorldObjects/Monster_Awareness.cs=1", "WorldObjects/Pet_Monster.cs=2", "WorldObjects/Player.cs=1", "WorldObjects/Player_Monster.cs=1" },
                perFile.Select(kv => $"{kv.Key}={kv.Value}").ToArray(),
                "the duel lock at AlertMonster, MonsterOnAttackMonster, AlertFriendly, Player.OnAttackMonster, PetAlertMonster, PetOnAttackMonster and Player.OnAppraisal, and nowhere else");
        }

        [TestMethod]
        public void EverySiteThatAsksTheHoldLock_AlsoAsksTheDuelLock()
        {
            // A fifth retarget site added later beside KeepsHoldSeekerLock without the duel lock would let a hit pull a boss off.
            var serverRoot = Path.Combine(WorldEventHooksCallSiteTests.RepoRoot(), "Source", "ACE.Server");

            foreach (var file in Directory.GetFiles(serverRoot, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(serverRoot, file).Replace('\\', '/');

                if (relative.StartsWith("WorldEvents/", StringComparison.Ordinal) || relative.Contains("/obj/") || relative.Contains("/bin/"))
                    continue;

                var code = WorldEventHooksCallSiteTests.StripComments(File.ReadAllText(file));
                var hold = Regex.Matches(code, @"KeepsHoldSeekerLock\(").Count;
                var battle = Regex.Matches(code, @"KeepsBattleDuelLock\(").Count;

                Assert.IsTrue(battle >= hold, $"{relative}: every KeepsHoldSeekerLock site needs a KeepsBattleDuelLock beside it ({hold} hold, {battle} battle)");
            }
        }

        // ---- taunt ------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void ApplyTaunt_RefusesADuellingBoss_BeforeItWritesTheTaunt()
        {
            var body = Body("WorldObjects/Monster_Awareness.cs", "public bool ApplyTaunt(");

            var refuse = body.IndexOf("WorldEventHooks.RefusesBattleDuelTaunt(this)", StringComparison.Ordinal);
            var write = body.IndexOf("TauntTarget = taunter;", StringComparison.Ordinal);

            Assert.IsTrue(refuse > 0, "ApplyTaunt must ask RefusesBattleDuelTaunt");
            Assert.IsTrue(write > refuse, "and before TauntTarget is written");
            Assert.IsTrue(Regex.IsMatch(body.Substring(refuse), @"^WorldEventHooks\.RefusesBattleDuelTaunt\(this\)\)\s*return false;"), "a refusal returns false, writing nothing");
        }

        // ---- the implementation -----------------------------------------------------------------------------------------

        [TestMethod]
        public void TheBattleBoss_NeverUsesTheForceNearestPlayerPath()
        {
            // ForceNearestPlayerTarget always prefers players (Monster_BossTargeting.cs): a duelling boss must not touch it.
            var code = PooledLootSourceText.Read(Server + "WorldObjects/Creature_WorldEventBattleDuel.cs")
                     + PooledLootSourceText.Read(Server + "WorldEvents/Battle/WorldEventBattleDuel.cs");

            Assert.IsFalse(code.Contains("ForceNearestPlayerTarget"), "the duel never routes through the nearest-player boss pick");
            Assert.IsFalse(code.Contains("SelectBossTarget"));
        }

        [TestMethod]
        public void EndBattleDuel_QueuesAFindNextTarget_OnTheBossLandblock_OnlyWhenAsked()
        {
            var body = Body("WorldObjects/Creature_WorldEventBattleDuel.cs", "internal void EndBattleDuel(");

            Assert.IsTrue(Regex.IsMatch(body, @"ClearWorldEventBattleDuel\(duel\)"), "clears the tag");
            Assert.IsTrue(Regex.IsMatch(body, @"NextFindTarget\s*=\s*0"), "and makes a retarget due");
            Assert.IsTrue(Regex.IsMatch(body, @"if\s*\(\s*queueRetarget\s*&&\s*CurrentLandblock\s*!=\s*null\s*\)\s*EnqueueAction\(new ActionEventDelegate\(RetargetAfterBattleDuel\)\)"),
                "queues the retarget on the boss's own landblock when the caller is not already inside one");

            var retarget = Body("WorldObjects/Creature_WorldEventBattleDuel.cs", "internal void RetargetAfterBattleDuel()");
            Assert.IsTrue(Regex.IsMatch(retarget, @"IsDead.*IsDestroyed.*PhysicsObj\s*!=\s*null.*FindNextTarget\(\)", RegexOptions.Singleline), "and the queued body is the guarded FindNextTarget");
        }

        [TestMethod]
        public void Begin_SeedsBothBossesInOneWorldAction_AndNeverPerBossOnItsOwnLandblock()
        {
            // R1: AddVisibleTargets writes the inverse entry into the RIVAL's table unlocked, so the two seedings must share one
            // action outside the parallel landblock tick, never run on each boss's own landblock.
            var body = Body("WorldEvents/Battle/WorldEventBattleDuel.cs", "internal static bool Begin(Creature bossA, Creature bossB, double durationSeconds, Func<double> clock)");

            Assert.AreEqual(1, Regex.Matches(body, @"QueueSeeding\(").Count, "a placed pair goes through the one queued seeding");
            Assert.AreEqual(2, Regex.Matches(body, @"SeedBattleDuel\(").Count, "and only the unplaced inline branch seeds directly, both bosses together");
            Assert.IsFalse(body.Contains("RunOnWorldThread") || body.Contains("EnqueueAction"), "Begin never queues anything itself, least of all on a boss's own landblock");

            var queue = Body("WorldEvents/Battle/WorldEventBattleDuel.cs", "internal static bool QueueSeeding(");
            Assert.AreEqual(1, Regex.Matches(queue, @"RunOnWorldThread\(").Count, "one world action for the pair");
            Assert.IsTrue(Regex.IsMatch(queue, @"RunOnWorldThread\(\(\)\s*=>\s*\{\s*tagA\.Gate\.Leave\(\);\s*bossA\.SeedBattleDuel\(tagA\);\s*bossB\.SeedBattleDuel\(tagB\);\s*\}\);"),
                "both bosses are seeded inside that same action");
            Assert.IsTrue(queue.Contains("tagA.Gate.TryEnter()"), "deduped per duel");
            Assert.IsFalse(queue.Contains("EnqueueAction"), "never on a boss's own landblock queue");

            var code = PooledLootSourceText.Read(Server + "WorldObjects/Creature_WorldEventBattleDuel.cs");
            Assert.IsFalse(code.Contains("StartBattleDuel"), "the per-boss queued seeding is gone");
            Assert.IsTrue(Regex.IsMatch(PooledLootSourceText.Read(Server + "WorldEvents/Battle/WorldEventBattleDuel.cs"),
                @"RunOnWorldThread\s*=\s*action\s*=>\s*WorldManager\.EnqueueAction\("), "the world action is WorldManager's action queue (run before LandblockManager.Tick)");
        }

        [TestMethod]
        public void TheCrossLandblockHeal_NeverWritesTheRivalsTable_FromTheBossesOwnThread()
        {
            // F2: EnsureBattleVisibleTarget reaches AddVisibleTargets (which also writes the RIVAL's table, unlocked) only for
            // a same-landblock pair, or from the world action (direct: true).
            var code = PooledLootSourceText.Read(Server + "WorldObjects/Creature_WorldEventBattleDuel.cs");
            var body = Body("WorldObjects/Creature_WorldEventBattleDuel.cs", "private bool EnsureBattleVisibleTarget(Creature rival, bool direct = false)");

            Assert.AreEqual(1, Regex.Matches(code, @"AddVisibleTargets\(").Count, "the only visible-target write in the duel code");

            var guard = body.IndexOf("if (!direct && ACE.Server.WorldEvents.Battle.WorldEventBattleDuel.OnDifferentLandblocks(this, rival))", StringComparison.Ordinal);
            var write = body.IndexOf("AddVisibleTargets(", StringComparison.Ordinal);
            Assert.IsTrue(guard > 0, "the cross-landblock branch exists");
            Assert.IsTrue(write > guard, "and sits before the write");
            Assert.IsTrue(Regex.IsMatch(body.Substring(guard, write - guard), @"QueueSeeding\(this, duel, rival, rivalDuel\);.*return false;", RegexOptions.Singleline),
                "it queues the one world action and returns false without writing");

            var seed = Body("WorldObjects/Creature_WorldEventBattleDuel.cs", "internal void SeedBattleDuel(");
            Assert.IsTrue(seed.Contains("TrySelectBattleDuelTarget(direct: true)"), "the world action is the direct caller");
            Assert.AreEqual(1, Regex.Matches(code, @"direct:\s*true").Count, "and the only one");
        }

        [TestMethod]
        public void SeedBattleDuel_WarnsAboutFactions_OnlyForADuelStillLive()
        {
            var seed = Body("WorldObjects/Creature_WorldEventBattleDuel.cs", "internal void SeedBattleDuel(");

            Assert.IsTrue(Regex.IsMatch(seed, @"if\s*\(\s*ReferenceEquals\(WorldEventBattleDuel, tag\)\s*&&\s*tag\.Evaluate\(\)\s*==\s*BattleDuelStatus\.Active\s*\)\s*log\.Warn\("),
                "a duel that ended before the queued seeding ran is silent");
        }

        [TestMethod]
        public void TheHookInsideFindNextTarget_DoesNotQueueItself()
        {
            // TrySelectBattleDuelTarget runs INSIDE FindNextTarget, so ending there must not enqueue another one.
            var body = Body("WorldObjects/Creature_WorldEventBattleDuel.cs", "internal bool TrySelectBattleDuelTarget(bool direct = false)");

            Assert.IsTrue(body.Contains("EndBattleDuel(duel, queueRetarget: false)"));
            Assert.IsFalse(body.Contains("queueRetarget: true"));
        }

        [DataTestMethod]
        [DataRow("public static bool TrySelectBattleTarget(Creature monster)")]
        [DataRow("public static bool KeepsBattleDuelLock(Creature monster, WorldObject disturbedBy)")]
        [DataRow("public static bool RefusesBattleDuelTaunt(Creature monster)")]
        public void EveryBattleHook_LeavesAfterOneNullCheck_OnTheTag(string signature)
        {
            var body = Regex.Replace(PooledLootSourceText.MethodBody(PooledLootSourceText.Read(Server + "WorldEvents/WorldEventHooks.cs"), signature), @"\s+", " ");

            Assert.IsTrue(Regex.IsMatch(body, @"^\{ if \(monster\.WorldEventBattleDuel == null\) return false; return monster\.\w+\(.*\); \}$"),
                "one volatile field read, then out: it runs on every monster tick. Body was: " + body);
        }
    }
}
