using System;
using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Realms;
using ACE.Server.WorldObjects;

using RuntimeBiota = ACE.Entity.Models.Biota;

namespace ACE.Server.Tests.Nav
{
    /// <summary>
    /// Pins Portal.NavRecallAllowed, the side-effect-free mirror of the standing gates of
    /// HandleCastSpell_PortalRecall / Portal.CheckUseRequirements. No PropertyManager key is read;
    /// RealmPortalRecallTunables.AllowlistSource is pinned to the shipped defaults and restored.
    /// </summary>
    [TestClass]
    public class NavPortalGateTests
    {
        private static uint nextId = 0x7F400000;

        private Func<IReadOnlySet<uint>> savedAllowlistSource;

        [TestInitialize]
        public void PinShippedAllowlist()
        {
            savedAllowlistSource = RealmPortalRecallTunables.AllowlistSource;
            RealmPortalRecallTunables.AllowlistSource = () => RealmPortalRecallTunables.Defaults;
        }

        [TestCleanup]
        public void RestoreAllowlistSource()
        {
            RealmPortalRecallTunables.AllowlistSource = savedAllowlistSource;
        }

        private static Portal CreatePortal(PortalBitmask bitmask, bool destination = true, uint wcid = 1)
        {
            var biota = new RuntimeBiota
            {
                Id = ++nextId,
                WeenieClassId = wcid,
                WeenieType = WeenieType.Portal,
            };

            var portal = new Portal(biota);
            portal.SetProperty(PropertyInt.PortalBitmask, (int)bitmask);
            if (destination)
                portal.Destination = new Position(0xA9B40001, 84f, 7.1f, 94f, 0, 0, 0, 1, 0);
            return portal;
        }

        private static NavPortalUser User(int level = 1, bool ignore = false, PlayerKillerStatus pk = PlayerKillerStatus.NPK,
            bool maxLevelRule = true, Func<string, bool> quest = null)
        {
            return new NavPortalUser(level, ignore, pk, false, false, true, SubscriptionStatus.ThroneOfDestiny_Subscription,
                false, maxLevelRule, quest ?? (_ => true));
        }

        [TestMethod]
        public void Plain_unrestricted_portal_is_allowed()
        {
            Assert.IsTrue(CreatePortal(PortalBitmask.Unrestricted).NavRecallAllowed(User()));
        }

        [TestMethod]
        public void NoRecall_bit_or_missing_destination_refuses()
        {
            Assert.IsFalse(CreatePortal(PortalBitmask.NoRecall).NavRecallAllowed(User()));
            Assert.IsFalse(CreatePortal(PortalBitmask.Unrestricted, destination: false).NavRecallAllowed(User()));
        }

        [TestMethod]
        public void Realm_routed_portal_refuses()
        {
            var portal = CreatePortal(PortalBitmask.Unrestricted);
            portal.SetProperty(PropertyInt.PortalRealm, 1);
            Assert.IsFalse(portal.NavRecallAllowed(User()));
        }

        [TestMethod]
        public void Min_level_and_max_level_rule()
        {
            var min = CreatePortal(PortalBitmask.Unrestricted);
            min.SetProperty(PropertyInt.MinLevel, 50);
            Assert.IsFalse(min.NavRecallAllowed(User(level: 49)));
            Assert.IsTrue(min.NavRecallAllowed(User(level: 50)));

            var max = CreatePortal(PortalBitmask.Unrestricted);
            max.SetProperty(PropertyInt.MaxLevel, 30);
            Assert.IsFalse(max.NavRecallAllowed(User(level: 31, maxLevelRule: true)));
            Assert.IsTrue(max.NavRecallAllowed(User(level: 31, maxLevelRule: false)));
            Assert.IsTrue(max.NavRecallAllowed(User(level: 30, maxLevelRule: true)));
        }

        [TestMethod]
        public void Pk_status_bits()
        {
            var noPk = CreatePortal(PortalBitmask.NoPk);
            Assert.IsFalse(noPk.NavRecallAllowed(User(pk: PlayerKillerStatus.PK)));
            Assert.IsTrue(noPk.NavRecallAllowed(User(pk: PlayerKillerStatus.NPK)));

            var noNpk = CreatePortal(PortalBitmask.NoNPK);
            Assert.IsFalse(noNpk.NavRecallAllowed(User(pk: PlayerKillerStatus.NPK)));
        }

        [TestMethod]
        public void Quest_restriction_uses_the_callback()
        {
            var portal = CreatePortal(PortalBitmask.Unrestricted);
            portal.QuestRestriction = "q";

            var seen = new List<string>();
            Assert.IsFalse(portal.NavRecallAllowed(User(quest: q => { seen.Add(q); return false; })));
            Assert.IsTrue(portal.NavRecallAllowed(User(quest: q => { seen.Add(q); return true; })));
            CollectionAssert.AreEqual(new[] { "q", "q" }, seen);
        }

        [TestMethod]
        public void IgnoreRestrictions_skips_gates_but_not_NoRecall()
        {
            var gated = CreatePortal(PortalBitmask.Unrestricted);
            gated.SetProperty(PropertyInt.MinLevel, 200);
            Assert.IsFalse(gated.NavRecallAllowed(User(level: 1)));
            Assert.IsTrue(gated.NavRecallAllowed(User(level: 1, ignore: true)));

            Assert.IsFalse(CreatePortal(PortalBitmask.NoRecall).NavRecallAllowed(User(ignore: true)));
        }

        [TestMethod]
        public void Full_player_gates_are_never_offered()
        {
            var rung = CreatePortal(PortalBitmask.Unrestricted);
            rung.SetProperty(PropertyInt.BluespireLadderRung, 1);
            Assert.IsFalse(rung.NavRecallAllowed(User(ignore: true)));

            var gems = CreatePortal(PortalBitmask.Unrestricted);
            gems.SetProperty(PropertyBool.PortalBlocksRareGems, true);
            Assert.IsFalse(gems.NavRecallAllowed(User(ignore: true)));

            var speed = CreatePortal(PortalBitmask.Unrestricted);
            speed.SetProperty(PropertyBool.SpeedChallengeEntry, true);
            Assert.IsFalse(speed.NavRecallAllowed(User(ignore: true)));
        }

        [TestMethod]
        public void NoPKLite_bit()
        {
            var portal = CreatePortal(PortalBitmask.NoPKLite);
            Assert.IsFalse(portal.NavRecallAllowed(User(pk: PlayerKillerStatus.PKLite)));
            Assert.IsTrue(portal.NavRecallAllowed(User(pk: PlayerKillerStatus.NPK)));
        }

        [TestMethod]
        public void OnlyOlthoiPCs_bit()
        {
            var portal = CreatePortal(PortalBitmask.OnlyOlthoiPCs);
            Assert.IsFalse(portal.NavRecallAllowed(User() with { Olthoi = false }));
            Assert.IsTrue(portal.NavRecallAllowed(User() with { Olthoi = true }));
        }

        [TestMethod]
        public void NoOlthoiPCs_bit_and_gateway_refuse_olthoi()
        {
            var portal = CreatePortal(PortalBitmask.NoOlthoiPCs);
            Assert.IsFalse(portal.NavRecallAllowed(User() with { Olthoi = true }));
            Assert.IsTrue(portal.NavRecallAllowed(User() with { Olthoi = false }));

            var gateway = CreatePortal(PortalBitmask.Unrestricted, wcid: 1955);
            Assert.IsFalse(gateway.NavRecallAllowed(User() with { Olthoi = true }));
            Assert.IsTrue(gateway.NavRecallAllowed(User() with { Olthoi = false }));
        }

        [TestMethod]
        public void NoVitae_bit()
        {
            var portal = CreatePortal(PortalBitmask.NoVitae);
            Assert.IsFalse(portal.NavRecallAllowed(User() with { HasVitae = true }));
            Assert.IsTrue(portal.NavRecallAllowed(User() with { HasVitae = false }));
        }

        [TestMethod]
        public void NoNewAccounts_bit()
        {
            var portal = CreatePortal(PortalBitmask.NoNewAccounts);
            Assert.IsFalse(portal.NavRecallAllowed(User() with { Account15Days = false }));
            Assert.IsTrue(portal.NavRecallAllowed(User() with { Account15Days = true }));
        }

        [TestMethod]
        public void AccountRequirements_gate()
        {
            var portal = CreatePortal(PortalBitmask.Unrestricted);
            portal.AccountRequirements = SubscriptionStatus.ThroneOfDestiny_Subscription;
            Assert.IsFalse(portal.NavRecallAllowed(User() with { AccountRequirements = SubscriptionStatus.No_Subscription }));
            Assert.IsTrue(portal.NavRecallAllowed(User() with { AccountRequirements = SubscriptionStatus.ThroneOfDestiny_Subscription }));
        }

        [TestMethod]
        public void AdvocateQuest_gate()
        {
            var portal = CreatePortal(PortalBitmask.Unrestricted);
            portal.AdvocateQuest = true;
            Assert.IsFalse(portal.NavRecallAllowed(User() with { IsAdvocate = false }));
            Assert.IsTrue(portal.NavRecallAllowed(User() with { IsAdvocate = true }));
        }

        [TestMethod]
        public void Undef_restrictions_refuse()
        {
            // The bitmask property is stored as 0 (the PortalRestrictions setter would remove it and read back as Unrestricted).
            var portal = CreatePortal(PortalBitmask.Undef);
            Assert.IsFalse(portal.NavRecallAllowed(User()));
            Assert.IsTrue(portal.NavRecallAllowed(User(ignore: true)));
        }
    }
}
