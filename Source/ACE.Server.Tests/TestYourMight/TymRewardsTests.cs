using System.Collections.Generic;

using ACE.Server.TestYourMight;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.TestYourMight
{
    [TestClass]
    public class TymRewardsTests
    {
        [TestMethod]
        public void UnusableProfile_CreatesNothing()
        {
            var created = new List<uint>();
            var gave = 0;
            var savedFactory = TymRewards.CrateFactory;
            var savedOpens = TymRewards.ProfileOpens;
            var savedWcid = TymRewards.CrateWcidOf;

            try
            {
                TymRewards.CrateFactory = wcid => { created.Add(wcid); return null; };
                // The profile row exists and names a crate, but it cannot open (an empty pool): the one case where the wcid lookup alone would not refuse.
                TymRewards.ProfileOpens = p => false;
                TymRewards.CrateWcidOf = p => 4242;

                var outcome = TymRewards.GrantCore("standard", 2.0, "tester", c => { gave++; return true; }, c => { gave++; return true; });

                Assert.AreEqual(TymGrantOutcome.Refused, outcome);
                Assert.AreEqual(0, created.Count, "a profile that cannot open must not even create a crate");
                Assert.AreEqual(0, gave);

                // Control: the same call with a profile that opens does create the profile's crate wcid, so the refusal above is the profile's doing.
                TymRewards.ProfileOpens = p => true;

                outcome = TymRewards.GrantCore("standard", 2.0, "tester", c => true, c => true);

                CollectionAssert.AreEqual(new uint[] { 4242 }, created, "the profile's SuccessCrateWcid is what gets created");
                Assert.AreEqual(TymGrantOutcome.NoCrate, outcome, "the fake factory returned null");
            }
            finally
            {
                TymRewards.CrateFactory = savedFactory;
                TymRewards.ProfileOpens = savedOpens;
                TymRewards.CrateWcidOf = savedWcid;
            }
        }

        [TestMethod]
        public void NoPlayer_IsRefused_CreatingNothing()
        {
            var created = 0;
            var saved = TymRewards.CrateFactory;

            try
            {
                TymRewards.CrateFactory = wcid => { created++; return null; };

                Assert.AreEqual(TymGrantOutcome.Refused, TymRewards.Grant(null, "standard", 2.0));
                Assert.AreEqual(0, created);
            }
            finally
            {
                TymRewards.CrateFactory = saved;
            }
        }

        [TestMethod]
        public void Deliver_StampsBeforeTheGive_AndPackWins()
        {
            var log = new List<string>();

            var outcome = TymRewards.Deliver(
                () => "crate",
                c => log.Add("stamp"),
                c => { log.Add("pack"); return true; },
                c => { log.Add("ground"); return true; },
                c => log.Add("destroy"));

            Assert.AreEqual(TymGrantOutcome.Pack, outcome);
            CollectionAssert.AreEqual(new[] { "stamp", "pack" }, log, "stamped first, the ground is never tried when the pack takes it");
        }

        [TestMethod]
        public void Deliver_FullPack_FallsBackToTheGround()
        {
            var log = new List<string>();

            var outcome = TymRewards.Deliver(
                () => "crate",
                c => log.Add("stamp"),
                c => { log.Add("pack"); return false; },
                c => { log.Add("ground"); return true; },
                c => log.Add("destroy"));

            Assert.AreEqual(TymGrantOutcome.Ground, outcome);
            CollectionAssert.AreEqual(new[] { "stamp", "pack", "ground" }, log);
        }

        [TestMethod]
        public void Deliver_NeitherWorks_DestroysTheCrate()
        {
            var log = new List<string>();

            var outcome = TymRewards.Deliver(
                () => "crate",
                c => log.Add("stamp"),
                c => { log.Add("pack"); return false; },
                c => { log.Add("ground"); return false; },
                c => log.Add("destroy"));

            Assert.AreEqual(TymGrantOutcome.Lost, outcome);
            CollectionAssert.AreEqual(new[] { "stamp", "pack", "ground", "destroy" }, log);
        }

        [TestMethod]
        public void Deliver_CrateDidNotCreate_TouchesNothing()
        {
            var log = new List<string>();

            var outcome = TymRewards.Deliver<string>(
                () => null,
                c => log.Add("stamp"),
                c => { log.Add("pack"); return true; },
                c => { log.Add("ground"); return true; },
                c => log.Add("destroy"));

            Assert.AreEqual(TymGrantOutcome.NoCrate, outcome);
            Assert.AreEqual(0, log.Count);
        }
    }
}
