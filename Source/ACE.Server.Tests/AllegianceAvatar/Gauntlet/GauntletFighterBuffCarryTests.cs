using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Server.Avatars.Gauntlet;
using ACE.Server.WorldObjects;

using static ACE.Server.Tests.Avatars.Gauntlet.GauntletFighterFixtures;

namespace ACE.Server.Tests.Avatars.Gauntlet
{
    /// <summary>
    /// Owner ruling 2026-12-17 (Discord 1582034006466367578 follow-up): the Avatar fighter keeps its members' buffs through a death
    /// and its return, in the Gauntlet run (the real LiveGauntletFighterHooks behind its seams, on the run harness's stepped clock).
    /// The pins read what the REPLACEMENT body holds: its registry rows, their remaining time, its maximum and current health.
    /// The private event's host has the same pins in AvatarEventFighterHostTests. No PropertyManager key is read.
    /// </summary>
    [TestClass]
    public class GauntletFighterBuffCarryTests
    {
        private const uint NotAPlayer = 0x80000001;

        [ClassInitialize]
        public static void Init(TestContext _) => EnsureInitialized();

        [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "<IsDestroyed>k__BackingField")]
        private static extern ref bool IsDestroyedField(WorldObject wo);

        private static (FighterRunHarness H, GauntletRun Run, GauntletAvatarFighter First) ActiveRun()
        {
            var h = new FighterRunHarness();
            var run = h.StartActive();
            return (h, run, h.Placed.Single());
        }

        private static GauntletAvatarFighter FallAndReturn(FighterRunHarness h, GauntletAvatarFighter fallen, int priorDeaths = 0)
        {
            var before = h.Placed.Count;
            fallen.OnDeath(null, DamageType.Slash);
            // the hold grows with each fall (60 s, then 20 s more each)
            h.Advance(new GauntletRules(h.Tuning).FighterRespawnSeconds(priorDeaths) + 1.5);
            Assert.AreEqual(before + 1, h.Placed.Count, "fixture: the fighter returned");
            return h.Placed.Last();
        }

        [TestMethod]
        public void AMemberBuff_ComesBackWithTheTimeItHadLeft_TheTimeSpentDeadCounted()
        {
            var (h, _, first) = ActiveRun();
            Buff(first, 3001, MemberCaster, duration: 1800, elapsed: 300);   // 1500 s left at the fall

            var second = FallAndReturn(h, first);

            var rows = Rows(second, 3001);
            Assert.AreEqual(1, rows.Count, "the buff is on the new body, once");
            var row = rows[0];
            Assert.AreEqual(MemberCaster, row.CasterObjectId, "still the member's");
            Assert.AreEqual(1, row.LayerId);
            Assert.AreEqual(6u, row.PowerLevel);
            Assert.AreEqual(20f, row.StatModValue);
            Assert.AreEqual(1800d, row.Duration, "the spell's own duration is unchanged");
            Assert.IsTrue(row.StatModType.HasFlag(EnchantmentTypeFlags.Beneficial));

            // the respawn hold (60 s) was spent dead and counts: the rest is 1500 less the hold and the placement's small lag,
            // never the 1500 a frozen clock would hand back
            var left = Remaining(second, 3001);
            Assert.IsTrue(left <= 1500 - h.Tuning.FighterRespawnSeconds, $"time spent dead counts against the buff (left {left})");
            Assert.IsTrue(left >= 1500 - h.Tuning.FighterRespawnSeconds - 3, $"and nothing else is lost (left {left})");
            Assert.IsNotNull(second.EnchantmentManager.GetEnchantment(3001), "the manager finds it by spell");
        }

        [TestMethod]
        public void OnlyWhatMembersCastToHelpCarries()
        {
            var (h, _, first) = ActiveRun();
            Buff(first, 3101, MemberCaster, 1800);                                  // carried
            Buff(first, 3102, MemberCaster, 1800, beneficial: false);               // a debuff
            Buff(first, 3103, first.Guid.Full, 1800);                               // the fighter's own spell
            Buff(first, 3104, NotAPlayer, 1800);                                    // a pet or monster's
            Buff(first, 3105, MemberCaster, duration: -1);                          // untimed (an item spell)
            Buff(first, 3106, MemberCaster, duration: 1800, elapsed: 1800);         // already spent

            var second = FallAndReturn(h, first);

            Assert.IsTrue(HasEnchantment(second, 3101), "a member's beneficial buff carries");
            Assert.IsFalse(HasEnchantment(second, 3102), "a debuff does not");
            Assert.IsFalse(HasEnchantment(second, 3103), "the fighter's own spells do not");
            Assert.IsFalse(HasEnchantment(second, 3104), "a non-player's buff does not");
            Assert.IsFalse(HasEnchantment(second, 3105), "an untimed row does not");
            Assert.IsFalse(HasEnchantment(second, 3106), "a spent row does not");
        }

        [TestMethod]
        public void ABuffThatRanOutWhileTheFighterWasDown_IsNotWrittenBack()
        {
            var (h, _, first) = ActiveRun();
            var hold = h.Tuning.FighterRespawnSeconds;
            Buff(first, 3201, MemberCaster, 1800, elapsed: 1800 - (hold - 30));      // runs out 30 s before it returns
            Buff(first, 3202, MemberCaster, 1800, elapsed: 1800 - (hold + 120));     // has two minutes left when it returns

            var second = FallAndReturn(h, first);

            Assert.IsFalse(HasEnchantment(second, 3201), "a buff that expired while dead stays expired");
            Assert.IsTrue(HasEnchantment(second, 3202));
            Assert.IsTrue(Remaining(second, 3202) > 0 && Remaining(second, 3202) <= 120, "the long one carries what it has left");
        }

        [TestMethod]
        public void AMaxHealthBuff_AddsOnTopOfTheStampOnTheNewBody_AtFullHealth()
        {
            var (h, _, first) = ActiveRun();
            var stampMax = first.Stamp.MaxHealth;
            Assert.AreEqual(stampMax, first.Health.MaxValue, "fixture: no buff yet, the stamp's maximum");

            MemberHealthBuff(first, 3301, 100, 1800);
            Assert.AreEqual(stampMax + 100, first.Health.MaxValue, "fixture: the buff counts on the old body");

            var second = FallAndReturn(h, first);

            Assert.AreEqual(stampMax, second.Health.GetMaxValue(false), "the unbuffed maximum is the stamp: the buff was not absorbed into it");
            Assert.AreEqual(stampMax + 100, second.Health.MaxValue, "the buff's points ride on top");
            Assert.AreEqual(second.Health.MaxValue, second.Health.Current, "and it returns at full health, buff included");

            // a later restamp keeps it on top, and the buff ending takes exactly its points back
            second.ApplyStamp(second.Stamp);
            Assert.AreEqual(stampMax + 100, second.Health.MaxValue, "a restamp keeps the carried buff on top");

            RemoveEnchantment(second, Rows(second, 3301).Single());
            Assert.AreEqual(stampMax, second.Health.MaxValue, "when it expires the maximum falls back to the stamp, no more and no less");
        }

        [TestMethod]
        public void ASecondFall_CarriesAgain_AndTheBuffOnlyShortens()
        {
            var (h, _, first) = ActiveRun();
            Buff(first, 3401, MemberCaster, 1800, elapsed: 300);

            var second = FallAndReturn(h, first);
            var afterOne = Remaining(second, 3401);

            var third = FallAndReturn(h, second, priorDeaths: 1);
            var afterTwo = Remaining(third, 3401);
            var secondHold = new GauntletRules(h.Tuning).FighterRespawnSeconds(1);

            Assert.IsTrue(secondHold > h.Tuning.FighterRespawnSeconds, "fixture: the second hold is longer");
            Assert.IsTrue(afterOne > 0 && afterTwo > 0);
            Assert.IsTrue(afterTwo <= afterOne - secondHold, $"each fall spends its own hold ({afterOne} -> {afterTwo})");
        }

        [TestMethod]
        public void AFailedPlacement_ThenARetry_NeverLengthensTheBuff()
        {
            var (h, _, first) = ActiveRun();
            Buff(first, 3501, MemberCaster, 1800, elapsed: 300);

            first.OnDeath(null, DamageType.Slash);
            h.FailPlacements = 2;
            h.Advance(h.Tuning.FighterRespawnSeconds + 3 * GauntletRun.FighterCheckSeconds + 2);

            Assert.AreEqual(2, h.Placed.Count, "fixture: the return landed on its third try");
            var left = Remaining(h.Placed[1], 3501);
            Assert.IsTrue(left <= 1500 - h.Tuning.FighterRespawnSeconds - GauntletRun.FighterCheckSeconds,
                $"the retries' wait counts too: the deadline was fixed at the fall (left {left})");
        }

        [TestMethod]
        public void AFighterLostWithoutDying_ItsReplacementCarriesTheBuffsToo()
        {
            var (h, run, first) = ActiveRun();
            Buff(first, 3601, MemberCaster, 1800, elapsed: 300);
            Buff(first, 3602, MemberCaster, 1800, beneficial: false);

            IsDestroyedField(first) = true;
            h.Advance(GauntletRun.FighterCheckSeconds + 1.5);

            Assert.AreEqual(2, h.Placed.Count, "fixture: the lost fighter was replaced");
            var second = h.Placed[1];
            Assert.IsTrue(HasEnchantment(second, 3601), "a new body is a new body, however the old one went");
            Assert.IsFalse(HasEnchantment(second, 3602));
            Assert.IsTrue(Remaining(second, 3601) <= 1500);
        }

        [TestMethod]
        public void ALostFighter_WhoseReplacementFailsToPlace_NeverGetsItsBuffDeadlineRefreshed()
        {
            // The lost fighter stays in the slot until a replacement lands, so every retry runs ReplaceIfLost -> CarryBuffsFrom again:
            // only the first read may stand, or each retry would push the deadline out by the time it spent waiting.
            var (h, _, first) = ActiveRun();
            Buff(first, 3701, MemberCaster, 1800, elapsed: 300);   // 1500 s left

            IsDestroyedField(first) = true;
            h.FailPlacements = 3;
            h.Advance(6 * GauntletRun.FighterCheckSeconds + 2);

            Assert.AreEqual(2, h.Placed.Count, "fixture: the replacement landed after the failed tries");
            var left = Remaining(h.Placed[1], 3701);
            Assert.IsTrue(left <= 1500 - 3 * GauntletRun.FighterCheckSeconds, $"the deadline was fixed at the first read, not each retry (left {left})");
        }

        [TestMethod]
        public void AFighterWithNoBuffs_ReturnsWithNone()
        {
            var (h, _, first) = ActiveRun();

            var second = FallAndReturn(h, first);

            Assert.IsTrue(second.Biota.PropertiesEnchantmentRegistry == null || second.Biota.PropertiesEnchantmentRegistry.Count == 0);
            Assert.AreEqual(second.Stamp.MaxHealth, second.Health.MaxValue);
        }
    }
}
