using System;
using System.Text.RegularExpressions;

using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A cast that is wound up but never released must still return the creature to Ready. CastSpell and Ready are both
    /// substates, so the client holds the wind-up pose until another substate arrives, and an idle pet sends no further
    /// motion: the owner saw a caster mule freeze at the end of its cast animation. The wind-up callbacks in MagicAttack and
    /// TryStartExplicitCast had early returns that skipped PostCastMotion (the target died; a harmful pet cast at a monster not
    /// engaged with the owner's side). Also pins the fighting mule's exemption from that engagement drop (design rule 16: the mule
    /// starts its own fights), which the by-design exemption never covered because the mule's never-initiates flag starts false.
    ///
    /// Both callbacks need a live world to run, so the decisions live in internal static functions tested here, and the
    /// live wiring is pinned in the comment-stripped source.
    /// </summary>
    [TestClass]
    public class CasterWindUpPoseReleaseTests
    {
        private const string MagicFile = "Source/ACE.Server/WorldObjects/Monster_Magic.cs";

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            ACE.Server.Managers.DefaultPropertyManager.LoadDefaultProperties();
        }

        private static string Body(string signature) => PooledLootSourceText.MethodBody(PooledLootSourceText.Read(MagicFile), signature);

        // ---- the pure decisions ----------------------------------------------------------------------------

        [TestMethod]
        public void EveryWindUpExitReleasesThePose_ExceptTheCastersOwnDeath()
        {
            Assert.IsFalse(Creature.WindUpExitReleasesPose(Creature.WindUpExit.CasterDead), "the death motion stays");

            foreach (Creature.WindUpExit exit in Enum.GetValues(typeof(Creature.WindUpExit)))
            {
                if (exit == Creature.WindUpExit.CasterDead)
                    continue;

                Assert.IsTrue(Creature.WindUpExitReleasesPose(exit), $"{exit} must send Ready");
            }
        }

        [TestMethod]
        public void ReadyIsSkipped_WhenANewerMotionAlreadyStarted_ButStillSentWhenIdle()
        {
            foreach (var exit in new[] { Creature.WindUpExit.TargetGone, Creature.WindUpExit.HarmfulNotEngaged })
            {
                Assert.IsTrue(Creature.WindUpReleaseNeedsReady(exit, false, false, false), $"{exit}: an idle creature must send Ready");
                Assert.IsFalse(Creature.WindUpReleaseNeedsReady(exit, true, false, false), $"{exit}: a MoveTo started during the wind-up");
                Assert.IsFalse(Creature.WindUpReleaseNeedsReady(exit, false, true, false), $"{exit}: a turn started during the wind-up");
                Assert.IsFalse(Creature.WindUpReleaseNeedsReady(exit, false, false, true), $"{exit}: the creature is running home");
            }

            Assert.IsFalse(Creature.WindUpReleaseNeedsReady(Creature.WindUpExit.CasterDead, false, false, false), "the death motion stays");
        }

        [TestMethod]
        public void WindUpExit_HasExactlyTheThreeKnownReasons()
        {
            // a new reason must be classified here on purpose, not inherit the release by default
            CollectionAssert.AreEquivalent(
                new[] { "CasterDead", "TargetGone", "HarmfulNotEngaged" },
                Enum.GetNames(typeof(Creature.WindUpExit)));
        }

        [TestMethod]
        public void HarmfulCastNeedsEngagement_TruthTable()
        {
            // friendly: never
            Assert.IsFalse(Creature.HarmfulCastNeedsEngagement(true, false, true, true));
            Assert.IsFalse(Creature.HarmfulCastNeedsEngagement(true, false, false, false));

            // an ordinary harmful pet cast, and a by-design never-initiates pet whose owner left aggro off: needs it
            Assert.IsTrue(Creature.HarmfulCastNeedsEngagement(false, false, false, false));
            Assert.IsTrue(Creature.HarmfulCastNeedsEngagement(false, false, true, true));

            // by design, owner turned /summonaggro on (NeverInitiates false): exempt
            Assert.IsFalse(Creature.HarmfulCastNeedsEngagement(false, false, true, false));

            // the fighting mule: exempt whatever its flags say
            Assert.IsFalse(Creature.HarmfulCastNeedsEngagement(false, true, false, false));
            Assert.IsFalse(Creature.HarmfulCastNeedsEngagement(false, true, true, true));
        }

        [TestMethod]
        public void FightingMuleCaster_HarmfulOpenerOnAnUnengagedMonster_IsNotDropped_ButACasterPetsStillIs()
        {
            var mule = FightingMuleTestKit.MuleOf(null);
            mule.MarkCasterPet(false);

            var casterPet = FightingMuleTestKit.PetOf(null);
            casterPet.MarkCasterPet(true);

            // the inputs as the live call reads them, from real objects
            Assert.IsFalse(mule.NeverInitiatesByDesign, "the mule's brain flag is off, so the by-design exemption never covered it");
            Assert.IsFalse(Creature.HarmfulCastNeedsEngagement(false, mule is FightingMule, mule.NeverInitiatesByDesign, mule.NeverInitiates),
                "a fighting mule opens fights: its harmful cast is not dropped");

            Assert.IsTrue(casterPet.NeverInitiatesByDesign);
            Assert.IsTrue(Creature.HarmfulCastNeedsEngagement(false, casterPet is FightingMule, casterPet.NeverInitiatesByDesign, casterPet.NeverInitiates),
                "any other caster pet still drops a harmful cast at an unengaged monster");
        }

        // ---- the live wiring -------------------------------------------------------------------------------

        [TestMethod]
        public void AbandonWindUp_SendsReadyAndFreesTheCooldownOnlyWhenAsked()
        {
            var body = Body("private void AbandonWindUp(");

            Assert.IsTrue(Regex.IsMatch(body, @"if\s*\(\s*!WindUpExitReleasesPose\(exit\)\s*\)\s*return;"), "gated by the pure decision");
            Assert.IsTrue(Regex.IsMatch(body, @"if\s*\(\s*freeCooldown\s*\)\s*NextMoveTime\s*=\s*NextAttackTime\s*=\s*Timers\.RunningTime;"), "cooldown reset on request");
            Assert.IsTrue(Regex.IsMatch(body,
                @"if\s*\(\s*!WindUpReleaseNeedsReady\(exit,\s*IsMoving,\s*IsTurning,\s*MonsterState\s*==\s*State\.Return\)\s*\)\s*return;\s*PostCastMotion\(\);"),
                "Ready is sent only when no newer motion started, and is the last statement");
        }

        [TestMethod]
        public void MagicAttack_TargetGone_ReleasesThePose_AfterTheCasterDeathReturn()
        {
            var body = Body("private void MagicAttack(");

            Assert.IsTrue(Regex.IsMatch(body, @"if\s*\(\s*IsDead\s*\)\s*return;"), "the caster's death keeps its own bare return");
            Assert.IsTrue(Regex.IsMatch(body,
                @"if\s*\(\s*AttackTarget\s*==\s*null\s*\|\|\s*target\.IsDead\s*\)\s*\{\s*AbandonWindUp\(WindUpExit\.TargetGone,\s*freeCooldown:\s*false\);\s*return;\s*\}"),
                "a target that died during the wind-up releases the pose");
            Assert.IsFalse(Regex.IsMatch(body, @"IsDead\s*\|\|\s*AttackTarget\s*==\s*null"), "the death return is not merged with the target check again");
        }

        [TestMethod]
        public void TryStartExplicitCast_EveryDropReleasesThePoseAndTheCooldown()
        {
            var body = Body("internal bool TryStartExplicitCast(");

            Assert.IsTrue(Regex.IsMatch(body, @"if\s*\(\s*IsDead\s*\)\s*return;"), "the caster's death keeps its own bare return");
            Assert.IsTrue(Regex.IsMatch(body,
                @"if\s*\(\s*target\.IsDestroyed\s*\|\|\s*\(target is Creature c && c\.IsDead\)\s*\)\s*\{\s*AbandonWindUp\(WindUpExit\.TargetGone,\s*freeCooldown:\s*true\);\s*return;\s*\}"),
                "a target gone during the wind-up releases the pose");
            Assert.IsTrue(Regex.IsMatch(body,
                @"PetEngagement\.IsFightingOwnersSide\(engaged,\s*pet\.P_PetOwner\)\)\s*\)\s*\{\s*AbandonWindUp\(WindUpExit\.HarmfulNotEngaged,\s*freeCooldown:\s*true\);\s*return;\s*\}"),
                "a dropped harmful cast releases the pose");
        }

        [TestMethod]
        public void NoBareEarlyReturn_RemainsInTheWindUpCallbacks()
        {
            // every `return;` inside the two release callbacks is the caster-death return, or follows an
            // AbandonWindUp / PostCastMotion call
            foreach (var signature in new[] { "private void MagicAttack(", "internal bool TryStartExplicitCast(" })
            {
                var body = Body(signature);
                var start = body.IndexOf("actionChain.AddAction(this, () =>", StringComparison.Ordinal);
                Assert.IsTrue(start >= 0, signature);
                var callback = body.Substring(start, body.IndexOf("actionChain.EnqueueChain();", start, StringComparison.Ordinal) - start);

                foreach (Match m in Regex.Matches(callback, @"return;"))
                {
                    var from = Math.Max(0, m.Index - 120);
                    var before = callback.Substring(from, m.Index - from);
                    var ok = Regex.IsMatch(before, @"if\s*\(\s*IsDead\s*\)\s*$")
                        || Regex.IsMatch(before, @"(AbandonWindUp\([^;]*\);|PostCastMotion\(\);)\s*$");
                    Assert.IsTrue(ok, $"a return in {signature}'s wind-up callback skips the Ready motion: ...{before.Trim()} return;");
                }
            }
        }

        [TestMethod]
        public void TheMuleExemption_IsWiredIntoTheLiveGate()
        {
            var body = Body("internal bool TryStartExplicitCast(");

            Assert.IsTrue(Regex.IsMatch(body, @"HarmfulCastNeedsEngagement\(friendly,\s*pet is FightingMule,\s*pet\.NeverInitiatesByDesign,\s*pet\.NeverInitiates\)"));
        }
    }
}
