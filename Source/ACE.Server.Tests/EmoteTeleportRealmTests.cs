using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.Realms;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Managers;

using Position = ACE.Entity.Position;
using RuntimeBiota = ACE.Entity.Models.Biota;

namespace ACE.Server.Tests
{
    /// <summary>
    /// EmoteType.TeleportTarget honours PortalRealm (PropertyInt 9022) on the EMOTING object, exactly as a
    /// portal does (Portal.ApplyPortalRealm). Cloned statues in a realm-1 copy depend on it to keep players
    /// in realm 1; without it the emote builds the destination in instance 0 (realm 0).
    ///
    /// Two layers: the helper (EmoteManager.ResolveTeleportTargetDestination), and the CONSUMER - a
    /// TeleportTarget emote executed through EmoteManager.ExecuteEmote, asserting the Position handed to the
    /// teleport seam (EmoteManager.TeleportTargetArrival). The consumer tests are the ones that fail when the
    /// call is removed from the emote case.
    ///
    /// The realm registry (RealmManager's private static dictionary) is seeded by reflection and restored in
    /// TestCleanup; no PropertyManager key is read.
    /// </summary>
    [TestClass]
    public class EmoteTeleportRealmTests
    {
        private const uint DestCell = 0xB44A0010;
        private static uint nextId = 0x7F500000;

        private static readonly FieldInfo RealmsField =
            typeof(RealmManager).GetField("realms", BindingFlags.NonPublic | BindingFlags.Static);

        private object savedRealms;
        private Action<Player, Position, string> savedArrival;

        [TestInitialize]
        public void SeedRealmRegistry()
        {
            savedRealms = RealmsField.GetValue(null);
            savedArrival = EmoteManager.TeleportTargetArrival;

            RealmsField.SetValue(null, new Dictionary<ushort, WorldRealm>
            {
                [0] = RealmManager.BaseRealm,
                [1] = new WorldRealm(1, "Weave Content 1", RealmType.Realm),
            });
        }

        [TestCleanup]
        public void RestoreRealmRegistry()
        {
            RealmsField.SetValue(null, savedRealms);
            EmoteManager.TeleportTargetArrival = savedArrival;
        }

        private static Portal CreateSource(int? portalRealm)
        {
            var biota = new RuntimeBiota
            {
                Id = ++nextId,
                WeenieClassId = 1,
                WeenieType = WeenieType.Portal,
            };

            var source = new Portal(biota);

            if (portalRealm.HasValue)
                source.SetProperty(PropertyInt.PortalRealm, portalRealm.Value);

            return source;
        }

        private static Position Dest() => new Position(DestCell, 10f, 20f, 30f, 0f, 0f, 0f, 1f, 0);

        private static void AssertSameSpot(Position expected, Position actual)
        {
            Assert.AreEqual(expected.Cell, actual.Cell);
            Assert.AreEqual(expected.PositionX, actual.PositionX);
            Assert.AreEqual(expected.PositionY, actual.PositionY);
            Assert.AreEqual(expected.PositionZ, actual.PositionZ);
        }

        // ---------------- helper ----------------

        [TestMethod]
        public void No_PortalRealm_leaves_instance_0()
        {
            var result = EmoteManager.ResolveTeleportTargetDestination(CreateSource(null), Dest());

            Assert.AreEqual(0u, result.Instance);
            AssertSameSpot(Dest(), result);
        }

        [TestMethod]
        public void PortalRealm_1_rebinds_to_realm_1_default_instance()
        {
            var result = EmoteManager.ResolveTeleportTargetDestination(CreateSource(1), Dest());

            Assert.AreEqual(RealmManager.GetRealm(1).DefaultInstanceID, result.Instance);
            Assert.AreNotEqual(0u, result.Instance, "control: realm 1's default instance must differ from realm 0's");
            AssertSameSpot(Dest(), result);
        }

        [TestMethod]
        public void Unknown_PortalRealm_leaves_destination()
        {
            var result = EmoteManager.ResolveTeleportTargetDestination(CreateSource(999), Dest());

            Assert.AreEqual(0u, result.Instance);
            AssertSameSpot(Dest(), result);
        }

        // ---------------- consumer: the TeleportTarget emote case ----------------

        private static PropertiesEmote EmoteSet() => new PropertiesEmote { Category = EmoteCategory.Use, Probability = 1 };

        private static PropertiesEmoteAction Absolute() => new PropertiesEmoteAction
        {
            Type = (uint)EmoteType.TeleportTarget,
            ObjCellId = DestCell,
            OriginX = 10f, OriginY = 20f, OriginZ = 30f,
            AnglesX = 0f, AnglesY = 0f, AnglesZ = 0f, AnglesW = 1f,
        };

        private static PropertiesEmoteAction Relative() => new PropertiesEmoteAction
        {
            Type = (uint)EmoteType.TeleportTarget,
            ObjCellId = 0,
            OriginX = 1f, OriginY = 2f, OriginZ = 3f,
            AnglesX = 0f, AnglesY = 0f, AnglesZ = 0f, AnglesW = 1f,
        };

        /// <summary>Runs the emote through ExecuteEmote and returns the Position the teleport seam received.</summary>
        private static Position RunEmote(Portal source, PropertiesEmoteAction action)
        {
            // an uninitialised Player: the TeleportTarget case only null-checks it and hands it to the seam
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));

            Position received = null;
            var calls = 0;
            EmoteManager.TeleportTargetArrival = (p, pos, src) =>
            {
                Assert.AreSame(player, p);
                Assert.AreEqual(ACE.Server.Entity.TeleportSource.Emote, src, "the [TELEPORT] src= label must stay 'emote'");
                received = pos;
                calls++;
            };

            new EmoteManager(source).ExecuteEmote(EmoteSet(), action, player);

            Assert.AreEqual(1, calls, "the teleport seam must be called exactly once");
            return received;
        }

        [TestMethod]
        public void Emote_Absolute_without_PortalRealm_teleports_into_instance_0()
        {
            var received = RunEmote(CreateSource(null), Absolute());

            Assert.AreEqual(0u, received.Instance);
            AssertSameSpot(Dest(), received);
        }

        [TestMethod]
        public void Emote_Absolute_with_PortalRealm_1_teleports_into_realm_1()
        {
            var received = RunEmote(CreateSource(1), Absolute());

            Assert.AreEqual(RealmManager.GetRealm(1).DefaultInstanceID, received.Instance);
            AssertSameSpot(Dest(), received);
        }

        [TestMethod]
        public void Emote_Relative_with_PortalRealm_1_teleports_into_realm_1()
        {
            var source = CreateSource(1);
            source.Location = new Position(DestCell, 100f, 100f, 50f, 0f, 0f, 0f, 1f, 0);

            var received = RunEmote(source, Relative());

            Assert.AreEqual(RealmManager.GetRealm(1).DefaultInstanceID, received.Instance);
            Assert.AreEqual(101f, received.PositionX);
            Assert.AreEqual(102f, received.PositionY);
            Assert.AreEqual(53f, received.PositionZ);
        }

        [TestMethod]
        public void Emote_Relative_without_PortalRealm_keeps_the_source_instance()
        {
            var source = CreateSource(null);
            source.Location = new Position(DestCell, 100f, 100f, 50f, 0f, 0f, 0f, 1f, 0);

            var received = RunEmote(source, Relative());

            Assert.AreEqual(0u, received.Instance);
        }
    }
}
