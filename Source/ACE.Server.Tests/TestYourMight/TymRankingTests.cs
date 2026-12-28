using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ACE.Server.TestYourMight;

namespace ACE.Server.Tests.TestYourMight
{
    [TestClass]
    public class TymRankingTests
    {
        private const uint A = 1, B = 2, C = 3;
        private static bool AllOnline(uint _) => true;

        private static string Show(IReadOnlyList<TymPlace> p) => string.Join(",", p.Select(x => $"{x.Guid}={x.Place}"));

        [TestMethod]
        public void PowerTie_EarlierReachWins()
        {
            var r = TymRanking.RankPower(new[] { new PowerScore(A, 500, 10, 0), new PowerScore(B, 500, 8, 1) }, AllOnline);
            Assert.AreEqual("2=1,1=2", Show(r));
        }

        [TestMethod]
        public void Power_TieOnTotalAndReach_AdmitOrderDecides()
        {
            var r = TymRanking.RankPower(new[] { new PowerScore(A, 500, 8, 1), new PowerScore(B, 500, 8, 0) }, AllOnline);
            Assert.AreEqual("2=1,1=2", Show(r));
        }

        [TestMethod]
        public void Power_ZeroDamage_NeverPlaces()
        {
            var r = TymRanking.RankPower(new[] { new PowerScore(A, 300, 5, 0), new PowerScore(B, 0, 0, 1) }, AllOnline);
            Assert.AreEqual("1=1", Show(r));
        }

        [TestMethod]
        public void OfflineFirst_PassesDown()
        {
            var r = TymRanking.RankPower(new[]
            {
                new PowerScore(A, 900, 1, 0), new PowerScore(B, 800, 1, 1), new PowerScore(C, 700, 1, 2),
            }, g => g != A);
            Assert.AreEqual("2=1,3=2", Show(r));
        }

        [TestMethod]
        public void Offline_ZeroDamageStillNotPromoted()
        {
            var r = TymRanking.RankPower(new[]
            {
                new PowerScore(A, 900, 1, 0), new PowerScore(B, 0, 0, 1),
            }, g => g != A);
            Assert.AreEqual(0, r.Count);
        }

        [TestMethod]
        public void Speed_CapRanksByPassedThenTime()
        {
            var r = TymRanking.RankSpeed(new[]
            {
                new SpeedScore(A, 5, 40, 0), new SpeedScore(B, 5, 38, 1), new SpeedScore(C, 7, 90, 2),
            }, AllOnline);
            Assert.AreEqual("3=1,2=2", Show(r));
        }

        [TestMethod]
        public void Speed_NoCirclePassed_NoPlace()
        {
            var r = TymRanking.RankSpeed(new[] { new SpeedScore(A, 0, 0, 0), new SpeedScore(B, 1, 20, 1) }, AllOnline);
            Assert.AreEqual("2=1", Show(r));
        }

        [TestMethod]
        public void Speed_OfflinePassesDown()
        {
            var r = TymRanking.RankSpeed(new[]
            {
                new SpeedScore(A, 8, 30, 0), new SpeedScore(B, 8, 40, 1), new SpeedScore(C, 3, 50, 2),
            }, g => g != A);
            Assert.AreEqual("2=1,3=2", Show(r));
        }

        private static JumpRound R(int n, params uint[] order) => new JumpRound(n, order);

        [TestMethod]
        public void Jump_SecondFromPreviousRound()
        {
            var r = TymRanking.RankJump(new[] { R(1, A, B, C), R(2, A) }, AllOnline);
            Assert.AreEqual("1=1,2=2", Show(r));
        }

        [TestMethod]
        public void Jump_TwoInLastRound()
        {
            var r = TymRanking.RankJump(new[] { R(1, A, B), R(2, B, A) }, AllOnline);
            Assert.AreEqual("2=1,1=2", Show(r));
        }

        [TestMethod]
        public void Jump_NobodyStoodAnywhere_NoPlaces()
        {
            Assert.AreEqual(0, TymRanking.RankJump(new[] { R(1) }, AllOnline).Count);
        }

        [TestMethod]
        public void Jump_SameGuidNotTwice()
        {
            var r = TymRanking.RankJump(new[] { R(1, A), R(2, A) }, AllOnline);
            Assert.AreEqual("1=1", Show(r));
        }

        private static JumpRound R(int n, uint[] order, params JumpClimb[] climbs) => new JumpRound(n, order, climbs);

        private static JumpClimb Climb(uint guid, int pad, double at = 10, int admit = 0) => new JumpClimb(guid, pad, at, admit);

        [TestMethod]
        public void Jump_NobodyTops_TheHigherPadWins()
        {
            // the owner's example (2026-12-27): player 1 gets up 2 minor steps, player 2 gets up 4; player 2 wins
            var r = TymRanking.RankJump(new[] { R(1, new uint[0], Climb(A, 1, 5, 0), Climb(B, 3, 20, 1)) }, AllOnline);
            Assert.AreEqual("2=1,1=2", Show(r));
        }

        [TestMethod]
        public void Jump_SamePad_WhoeverGotThereFirst_ThenAdmitOrder()
        {
            var r = TymRanking.RankJump(new[] { R(1, new uint[0], Climb(A, 3, 20, 0), Climb(B, 3, 12, 1)) }, AllOnline);
            Assert.AreEqual("2=1,1=2", Show(r), "earlier first, though admitted later");

            r = TymRanking.RankJump(new[] { R(1, new uint[0], Climb(B, 3, 12, 1), Climb(A, 3, 12, 0)) }, AllOnline);
            Assert.AreEqual("1=1,2=2", Show(r), "same instant: admit order");
        }

        [TestMethod]
        public void Jump_SummitBeatsAnyPad()
        {
            var r = TymRanking.RankJump(new[] { R(1, new[] { A }, Climb(B, 7, 1, 1)) }, AllOnline);
            Assert.AreEqual("1=1,2=2", Show(r));
        }

        [TestMethod]
        public void Jump_TheLaterRoundBeatsAHigherPadInTheEarlierOne()
        {
            // round 1: A topped, B went out on pad 7. Round 2: A stood only on its lowest pad; C got nowhere in any list.
            var r = TymRanking.RankJump(new[] { R(1, new[] { A }, Climb(B, 7)), R(2, new uint[0], Climb(A, 0)) }, AllOnline);
            Assert.AreEqual("1=1,2=2", Show(r));
        }

        [TestMethod]
        public void Jump_ARoundNPlus1ContestantWhoStoodNowhereInIt_StillBeatsAnOutOfRoundN()
        {
            var r = TymRanking.RankJump(new[] { R(1, new[] { B, A }, Climb(C, 7, 1, 2)), R(2, new uint[0]) }, AllOnline);
            Assert.AreEqual("2=1,1=2", Show(r));
        }

        [TestMethod]
        public void Jump_TwoRounds_HeightDecidesInsideTheSecond_NotTheFirstRoundsFinishOrder()
        {
            var r = TymRanking.RankJump(new[] { R(1, new[] { A, B }), R(2, new uint[0], Climb(A, 1, 30, 0), Climb(B, 4, 40, 1)) }, AllOnline);
            Assert.AreEqual("2=1,1=2", Show(r));
        }

        [TestMethod]
        public void Jump_AnOfflineClimber_PassesThePlaceDown()
        {
            var r = TymRanking.RankJump(new[] { R(1, new uint[0], Climb(A, 5), Climb(B, 3), Climb(C, 1)) }, g => g != A);
            Assert.AreEqual("2=1,3=2", Show(r));
        }

        [TestMethod]
        public void Defense_AtIsPrimary_LaterTimeBeatsHigherTickSeq()
        {
            var r = TymRanking.RankDefense(new uint[0], new[] { new DefenseOut(A, 51, 1), new DefenseOut(B, 50, 9) },
                new Dictionary<uint, double>(), AllOnline);
            Assert.AreEqual("1=1,2=2", Show(r));
        }

        [TestMethod]
        public void Jump_EmptyLastRound_UsesLastNonEmpty()
        {
            var r = TymRanking.RankJump(new[] { R(1, A, B), R(2, B), R(3) }, AllOnline);
            Assert.AreEqual("2=1,1=2", Show(r));
        }

        [TestMethod]
        public void Jump_OfflineWinner_PassesDown()
        {
            var r = TymRanking.RankJump(new[] { R(1, A, B, C), R(2, A, B) }, g => g != A);
            Assert.AreEqual("2=1,3=2", Show(r));
        }

        [TestMethod]
        public void Defense_NoneStanding_LastOutFirst()
        {
            var r = TymRanking.RankDefense(new uint[0], new[] { new DefenseOut(A, 10, 1), new DefenseOut(B, 30, 2), new DefenseOut(C, 20, 3) },
                new Dictionary<uint, double>(), AllOnline);
            Assert.AreEqual("2=1,3=2", Show(r));
        }

        [TestMethod]
        public void DefenseSameTick_TickOrderDecides()
        {
            var r = TymRanking.RankDefense(new uint[0], new[] { new DefenseOut(A, 50, 7), new DefenseOut(B, 50, 8) },
                new Dictionary<uint, double>(), AllOnline);
            Assert.AreEqual("2=1,1=2", Show(r));
        }

        [TestMethod]
        public void Defense_CapRanksStandingByDamageTaken()
        {
            var r = TymRanking.RankDefense(new[] { A, B }, new DefenseOut[0],
                new Dictionary<uint, double> { [A] = 300, [B] = 120 }, AllOnline);
            Assert.AreEqual("2=1,1=2", Show(r));
        }

        [TestMethod]
        public void Defense_OneStanding_SecondIsLastOut()
        {
            var r = TymRanking.RankDefense(new[] { A }, new[] { new DefenseOut(B, 10, 1), new DefenseOut(C, 20, 2) },
                new Dictionary<uint, double>(), AllOnline);
            Assert.AreEqual("1=1,3=2", Show(r));
        }

        [TestMethod]
        public void Defense_StandingTie_ListOrderDecides()
        {
            var r = TymRanking.RankDefense(new[] { A, B }, new DefenseOut[0],
                new Dictionary<uint, double> { [A] = 100, [B] = 100 }, AllOnline);
            Assert.AreEqual("1=1,2=2", Show(r));
        }

        [TestMethod]
        public void Defense_OfflineWinner_PassesDown()
        {
            var r = TymRanking.RankDefense(new uint[0], new[] { new DefenseOut(A, 10, 1), new DefenseOut(B, 20, 2), new DefenseOut(C, 30, 3) },
                new Dictionary<uint, double>(), g => g != C);
            Assert.AreEqual("2=1,1=2", Show(r));
        }
    }
}
