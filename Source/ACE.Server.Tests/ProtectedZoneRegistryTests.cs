using System;

using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Coverage for <see cref="ProtectedZoneRegistry"/> (Test Your Might): the death-protection zones a
    /// post-event contest registers, and their wiring into <see cref="WorldEventManager.ProtectsDeathAt"/>.
    /// Fixture geometry mirrors WorldEventDeathProtectionTests.
    /// </summary>
    [TestClass]
    public class ProtectedZoneRegistryTests
    {
        private const uint OutdoorCell = 0x016C0025;

        private const float AnchorX = 96f;
        private const float AnchorY = 96f;
        private const float AnchorZ = 42f;

        private const uint TestInstance = 7u;
        private const uint OtherInstance = 9u;

        private const float TestRadius = 30f;

        private static Position Anchor()
        {
            return new Position(OutdoorCell, AnchorX, AnchorY, AnchorZ, 0f, 0f, 0f, 1f, TestInstance);
        }

        private static Position At(float metersNorth, uint instance = TestInstance)
        {
            return new Position(OutdoorCell, AnchorX, AnchorY + metersNorth, AnchorZ, 0f, 0f, 0f, 1f, instance);
        }

        [ClassInitialize]
        public static void TestSetup(TestContext context)
        {
            // GetBool otherwise falls through to the (absent) shard config database.
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestCleanup]
        public void Cleanup()
        {
            ProtectedZoneRegistry.ClearForTest();
        }

        // ---- pure core -----------------------------------------------------------------------------------

        [TestMethod]
        public void Core_InsideRadius_SameInstance_NotExpired_Protects()
        {
            Assert.IsTrue(ProtectedZoneRegistry.ProtectsCore(true, At(10f), Anchor(), TestRadius, 1000, 500));
        }

        [TestMethod]
        public void Core_OtherInstance_DoesNot()
        {
            Assert.IsFalse(ProtectedZoneRegistry.ProtectsCore(true, At(10f, OtherInstance), Anchor(), TestRadius, 1000, 500));
        }

        [TestMethod]
        public void Core_PastExpiry_DoesNot()
        {
            Assert.IsFalse(ProtectedZoneRegistry.ProtectsCore(true, At(10f), Anchor(), TestRadius, 1000, 1001));
        }

        [TestMethod]
        public void Core_ExactlyAtExpiry_StillProtects()
        {
            Assert.IsTrue(ProtectedZoneRegistry.ProtectsCore(true, At(10f), Anchor(), TestRadius, 1000, 1000));
        }

        [TestMethod]
        public void Core_DeathProtectionOff_DoesNot()
        {
            Assert.IsFalse(ProtectedZoneRegistry.ProtectsCore(false, At(10f), Anchor(), TestRadius, 1000, 500));
        }

        [TestMethod]
        public void Core_ExactlyAtRadius_Protects()
        {
            Assert.IsTrue(ProtectedZoneRegistry.ProtectsCore(true, At(TestRadius), Anchor(), TestRadius, 1000, 500));
        }

        [TestMethod]
        public void Core_BeyondRadius_DoesNot()
        {
            Assert.IsFalse(ProtectedZoneRegistry.ProtectsCore(true, At(TestRadius + 1f), Anchor(), TestRadius, 1000, 500));
        }

        [TestMethod]
        public void Core_Cylinder_UsesGroundDistanceAndAHeightBand()
        {
            // Radius 30 on the ground plane, 50 m up, 10 m down.
            bool In(float north, float up) => ProtectedZoneRegistry.ProtectsCore(true,
                new Position(OutdoorCell, AnchorX, AnchorY + north, AnchorZ + up, 0f, 0f, 0f, 1f, TestInstance), Anchor(), 30f, 1000, 500, 50f, 10f);

            Assert.IsTrue(In(30f, 49f), "tall, at the horizontal limit (the 3D distance is about 57 m, so a sphere of 30 would refuse it)");
            Assert.IsFalse(In(31f, 0f), "beyond the horizontal radius");
            Assert.IsFalse(In(0f, 51f), "above the band");
            Assert.IsTrue(In(0f, -10f), "exactly the depth below");
            Assert.IsFalse(In(0f, -11f), "below the band");
        }

        [TestMethod]
        public void Register_Cylinder_CarriesAboveAndBelow_AndProtects()
        {
            var zone = ProtectedZoneRegistry.Register(Anchor(), 30f, 50f, 10f, DateTime.UtcNow.AddMinutes(5));

            Assert.AreEqual(50f, zone.Above);
            Assert.AreEqual(10f, zone.Below);
            Assert.AreEqual(0f, ProtectedZoneRegistry.Register(Anchor(), 30f, DateTime.UtcNow.AddMinutes(5)).Above, "the old overload is a sphere");
        }

        [TestMethod]
        public void Core_ZeroOrNegativeRadius_DoesNot()
        {
            Assert.IsFalse(ProtectedZoneRegistry.ProtectsCore(true, Anchor(), Anchor(), 0f, 1000, 500));
            Assert.IsFalse(ProtectedZoneRegistry.ProtectsCore(true, Anchor(), Anchor(), -5f, 1000, 500));
        }

        [TestMethod]
        public void Core_NullPositions_DoNot()
        {
            Assert.IsFalse(ProtectedZoneRegistry.ProtectsCore(true, null, Anchor(), TestRadius, 1000, 500));
            Assert.IsFalse(ProtectedZoneRegistry.ProtectsCore(true, At(1f), null, TestRadius, 1000, 500));
        }

        // ---- registry ------------------------------------------------------------------------------------

        [TestMethod]
        public void Register_Remove_IsIdempotent_AndNullSafe()
        {
            var z = ProtectedZoneRegistry.Register(Anchor(), TestRadius, DateTime.UtcNow.AddMinutes(5));

            Assert.AreEqual(1, ProtectedZoneRegistry.Zones.Count);

            ProtectedZoneRegistry.Remove(z);
            ProtectedZoneRegistry.Remove(z);
            ProtectedZoneRegistry.Remove(null);

            Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count);
        }

        [TestMethod]
        public void Register_CopiesTheCentre_LaterMutationOfTheCallersPositionDoesNotDriftTheZone()
        {
            WithSettings(true, true, () =>
            {
                var centre = Anchor();

                var z = ProtectedZoneRegistry.Register(centre, TestRadius, DateTime.UtcNow.AddMinutes(5));

                Assert.AreNotSame(centre, z.Centre);

                centre.Instance = OtherInstance;
                centre.PositionY += 500f;

                Assert.IsTrue(ProtectedZoneRegistry.Protects(At(10f), DateTime.UtcNow),
                    "the zone must still cover the original spot after the caller mutated its own Position");
                Assert.IsFalse(ProtectedZoneRegistry.Protects(At(10f, OtherInstance), DateTime.UtcNow),
                    "the zone must not follow the caller's Instance change");
            });
        }

        [TestMethod]
        public void Register_NullCentre_NeverProtects()
        {
            WithSettings(true, true, () =>
            {
                ProtectedZoneRegistry.Register(null, TestRadius, DateTime.UtcNow.AddMinutes(5));

                Assert.IsFalse(ProtectedZoneRegistry.Protects(At(10f), DateTime.UtcNow));
            });
        }

        [TestMethod]
        public void Register_AssignsDistinctIds()
        {
            var a = ProtectedZoneRegistry.Register(Anchor(), TestRadius, DateTime.UtcNow.AddMinutes(5));
            var b = ProtectedZoneRegistry.Register(Anchor(), TestRadius, DateTime.UtcNow.AddMinutes(5));

            Assert.AreNotEqual(a.Id, b.Id);
        }

        [TestMethod]
        public void Remove_OneOfTwo_LeavesTheOther()
        {
            var a = ProtectedZoneRegistry.Register(Anchor(), TestRadius, DateTime.UtcNow.AddMinutes(5));
            var b = ProtectedZoneRegistry.Register(Anchor(), TestRadius, DateTime.UtcNow.AddMinutes(5));

            ProtectedZoneRegistry.Remove(a);

            Assert.AreEqual(1, ProtectedZoneRegistry.Zones.Count);
            Assert.AreEqual(b.Id, ProtectedZoneRegistry.Zones[0].Id);
        }

        [TestMethod]
        public void Register_PrunesExpiredZones()
        {
            var now = DateTime.UtcNow;

            ProtectedZoneRegistry.Register(Anchor(), TestRadius, now.AddMinutes(-1));
            var live = ProtectedZoneRegistry.Register(Anchor(), TestRadius, now.AddMinutes(5));

            Assert.AreEqual(1, ProtectedZoneRegistry.Zones.Count);
            Assert.AreEqual(live.Id, ProtectedZoneRegistry.Zones[0].Id);
        }

        [TestMethod]
        public void ExpiredZone_NoLongerProtects()
        {
            WithSettings(true, true, () =>
            {
                var expires = DateTime.UtcNow.AddMinutes(5);
                ProtectedZoneRegistry.Register(Anchor(), TestRadius, expires);

                Assert.IsTrue(ProtectedZoneRegistry.Protects(At(10f), expires.AddSeconds(-1)));
                Assert.IsFalse(ProtectedZoneRegistry.Protects(At(10f), expires.AddSeconds(1)),
                    "an expired zone must stop protecting even if its removal was missed");
            });
        }

        [TestMethod]
        public void Protects_NoZones_IsFalse()
        {
            WithSettings(true, true, () =>
                Assert.IsFalse(ProtectedZoneRegistry.Protects(At(10f), DateTime.UtcNow)));
        }

        [TestMethod]
        public void Protects_ReadsDeathProtectionSetting()
        {
            WithSettings(true, true, () =>
            {
                ProtectedZoneRegistry.Register(Anchor(), TestRadius, DateTime.UtcNow.AddMinutes(5));
                Assert.IsTrue(ProtectedZoneRegistry.Protects(At(10f), DateTime.UtcNow));
            });

            WithSettings(true, false, () =>
                Assert.IsFalse(ProtectedZoneRegistry.Protects(At(10f), DateTime.UtcNow)));
        }

        // ---- ProtectsDeathAt wiring ----------------------------------------------------------------------

        [TestMethod]
        public void ProtectsDeathAt_ContestZone_WaivesPenalty_AndStopsWhenZoneRemoved()
        {
            WithSettings(false, true, () =>
            {
                if (WorldEventManager.Current != null)
                    Assert.Inconclusive("a world event is running in this process; the zone half cannot be isolated");

                var z = ProtectedZoneRegistry.Register(Anchor(), TestRadius, DateTime.UtcNow.AddMinutes(5));

                Assert.IsTrue(WorldEventManager.ProtectsDeathAt(At(10f)),
                    "a death inside a registered contest zone must be protected even with world_events_enabled off");

                Assert.IsFalse(WorldEventManager.ProtectsDeathAt(At(10f, OtherInstance)),
                    "another instance must not be protected");
                Assert.IsFalse(WorldEventManager.ProtectsDeathAt(At(TestRadius + 5f)),
                    "outside the radius must not be protected");

                ProtectedZoneRegistry.Remove(z);

                Assert.IsFalse(WorldEventManager.ProtectsDeathAt(At(10f)),
                    "protection must end when the zone is removed");
            });
        }

        [TestMethod]
        public void ProtectsDeathAt_DeathProtectionOff_ZoneDoesNotProtect()
        {
            WithSettings(false, false, () =>
            {
                if (WorldEventManager.Current != null)
                    Assert.Inconclusive("a world event is running in this process");

                ProtectedZoneRegistry.Register(Anchor(), TestRadius, DateTime.UtcNow.AddMinutes(5));

                Assert.IsFalse(WorldEventManager.ProtectsDeathAt(At(10f)));
            });
        }

        [TestMethod]
        public void ProtectsDeathAt_NullLocation_DoesNotThrow_NorProtect()
        {
            WithSettings(false, true, () =>
            {
                ProtectedZoneRegistry.Register(Anchor(), TestRadius, DateTime.UtcNow.AddMinutes(5));

                Assert.IsFalse(WorldEventManager.ProtectsDeathAt(null));
            });
        }

        private static void WithSettings(bool worldEventsEnabled, bool deathProtection, Action body)
        {
            var priorEnabled = PropertyManager.GetBool("world_events_enabled").Item;
            var priorProtection = PropertyManager.GetBool("world_event_death_protection").Item;

            PropertyManager.ModifyBool("world_events_enabled", worldEventsEnabled);
            PropertyManager.ModifyBool("world_event_death_protection", deathProtection);

            try
            {
                body();
            }
            finally
            {
                PropertyManager.ModifyBool("world_events_enabled", priorEnabled);
                PropertyManager.ModifyBool("world_event_death_protection", priorProtection);
                ProtectedZoneRegistry.ClearForTest();
            }
        }
    }
}
