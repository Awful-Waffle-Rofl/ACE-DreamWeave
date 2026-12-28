using System;
using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Avatars;

namespace ACE.Server.Tests.Avatars
{
    /// <summary>The pure Seat and summon rules. No world, no PropertyManager.</summary>
    [TestClass]
    public class AvatarSeatRulesTests
    {
        private static readonly AvatarTuning T = AvatarTuning.Defaults;
        private static readonly DateTime Now = new DateTime(2027, 1, 15, 8, 0, 0, DateTimeKind.Utc);

        private const uint Monarch = 1000;
        private const uint Keeper = 1001;
        private const uint Other = 1002;

        // The four surface buildings of the retail mansion lot on landblock 0xE42C (ace_world landblock_instance).
        private static Position At(uint cell, float x, float y, float z = 138f, uint instance = 0) =>
            new Position(cell, x, y, z, 0, 0, 0, 1, instance);

        private static readonly Position Owned = At(0xE42C012B, 109.43f, 159.94f);

        private static readonly Position[] Lot =
        {
            Owned,
            At(0xE42C0104, 103.21f, 181.20f),
            At(0xE42C0131, 84.85f, 184.19f),
            At(0xE42C0175, 82.52f, 150.33f),
        };

        [TestMethod]
        public void OnGrounds_HouseProperty_AlwaysCounts()
        {
            Assert.IsTrue(AvatarSeatRules.OnGrounds(At(0x12340001, 1f, 1f), Lot, onHouseProperty: true), "OnProperty (e.g. the house dungeon) still counts");
        }

        [TestMethod]
        public void OnGrounds_RoofIndoorsAndYard_AcrossTheWholeLot_Count()
        {
            // Each spot is outside every anchor's 24 m landcell, so House.OnProperty refuses all of them.
            Assert.IsTrue(AvatarSeatRules.OnGrounds(At(0xE42C0029, 70f, 192f - 3f, 162f), Lot, false), "roof past the far (0x0131) building, 49 m from the owned one");
            Assert.IsTrue(AvatarSeatRules.OnGrounds(At(0xE42C0140, 70f, 160f, 150f), Lot, false), "indoors, west wing");
            Assert.IsTrue(AvatarSeatRules.OnGrounds(At(0xE42C0018, 70f, 135f), Lot, false), "yard south-west of the 0x0175 building");
            Assert.IsTrue(AvatarSeatRules.OnGrounds(At(0xE42D0001, 90f, 10f), Lot, false), "across the landblock edge to the north (18.5 m from 0x0131)");
        }

        [TestMethod]
        public void OnGrounds_OneAnchorAlone_WouldRefuseTheFarBuilding()
        {
            // Discriminates the lot-wide check from a single owned-anchor radius.
            var farRoof = At(0xE42C0029, 70f, 189f, 162f);
            Assert.IsFalse(AvatarSeatRules.OnGrounds(farRoof, new[] { Owned }, false));
            Assert.IsTrue(AvatarSeatRules.OnGrounds(farRoof, Lot, false));
        }

        [TestMethod]
        public void OnGrounds_Boundary_And_Beyond()
        {
            var lone = new[] { Owned };
            Assert.IsTrue(AvatarSeatRules.OnGrounds(At(0xE42C0020, 109.43f + 31.9f, 159.94f), lone, false), "just inside the radius");
            Assert.IsFalse(AvatarSeatRules.OnGrounds(At(0xE42C0020, 109.43f + 32.1f, 159.94f), lone, false), "just outside the radius");
            Assert.IsFalse(AvatarSeatRules.OnGrounds(At(0xE42C0001, 10f, 10f), Lot, false), "same landblock, far corner");
        }

        [TestMethod]
        public void OnGrounds_IndoorCellInANeighbouringLandblock_DoesNotCount()
        {
            // 18.5 m from 0x0131 by coordinates, but an interior of landblock 0xE42D has its own frame.
            Assert.IsFalse(AvatarSeatRules.OnGrounds(At(0xE42D0105, 90f, 10f), Lot, false));
            Assert.IsTrue(AvatarSeatRules.OnGrounds(At(0xE42D0001, 90f, 10f), Lot, false), "the outdoor cell at the same spot counts");
        }

        [TestMethod]
        public void OnGrounds_OtherInstance_OrMissingPositions_DoNotCount()
        {
            Assert.IsFalse(AvatarSeatRules.OnGrounds(At(0xE42C012B, 109.43f, 159.94f, instance: 1), Lot, false), "same spot, another instance");
            Assert.IsFalse(AvatarSeatRules.OnGrounds(null, Lot, false));
            Assert.IsFalse(AvatarSeatRules.OnGrounds(Owned, null, false));
            Assert.IsFalse(AvatarSeatRules.OnGrounds(Owned, new Position[] { null }, false));
        }

        [TestMethod]
        public void Mansion_OwnedByMonarch_Qualifies()
        {
            Assert.IsTrue(AvatarSeatRules.Qualifies(HouseType.Mansion, Monarch, Monarch, Monarch));
            Assert.IsTrue(AvatarSeatRules.Qualifies(HouseType.Mansion, Monarch, Monarch, Keeper), "the monarch's mansion qualifies while someone else acts as Keeper");
        }

        [TestMethod]
        public void Mansion_OwnedByActingKeeper_Qualifies()
        {
            Assert.IsTrue(AvatarSeatRules.Qualifies(HouseType.Mansion, Keeper, Monarch, Keeper));
        }

        [TestMethod]
        public void Mansion_OwnerSworeAway_DoesNotQualify()
        {
            // The owner held the Keeper's rights when it was seated; now the monarch keeps it again (or the owner left).
            Assert.IsFalse(AvatarSeatRules.Qualifies(HouseType.Mansion, Keeper, Monarch, Monarch));
            Assert.IsFalse(AvatarSeatRules.Qualifies(HouseType.Mansion, Other, Monarch, Keeper));
            Assert.IsFalse(AvatarSeatRules.Qualifies(HouseType.Mansion, null, Monarch, Monarch), "an unowned mansion never qualifies");
        }

        [TestMethod]
        public void Villa_NeverQualifies()
        {
            foreach (var type in new[] { HouseType.Villa, HouseType.Cottage, HouseType.Apartment, HouseType.Undef })
                Assert.IsFalse(AvatarSeatRules.Qualifies(type, Monarch, Monarch, Monarch), type.ToString());
        }

        [TestMethod]
        public void Reseat_InsideCooldown_Refused()
        {
            var days = 7L;
            var t7 = T with { ReseatCooldownDays = days };

            Assert.IsTrue(AvatarSeatRules.CanReseat(null, Now, t7), "never seated");
            Assert.IsFalse(AvatarSeatRules.CanReseat(Now, Now, t7), "just seated");
            Assert.IsFalse(AvatarSeatRules.CanReseat(Now.AddDays(-days).AddSeconds(1), Now, t7), "one second inside the cooldown");
            Assert.IsTrue(AvatarSeatRules.CanReseat(Now.AddDays(-days), Now, t7), "exactly the cooldown");

            Assert.AreEqual(days, AvatarSeatRules.DaysUntilReseat(Now, Now, t7));
            Assert.AreEqual(1, AvatarSeatRules.DaysUntilReseat(Now.AddDays(-days).AddSeconds(1), Now, t7), "a part day still reads as one day");
            Assert.AreEqual(0, AvatarSeatRules.DaysUntilReseat(Now.AddDays(-days), Now, t7));
        }

        [TestMethod]
        public void Reseat_ZeroCooldown_AlwaysAllowed()
        {
            Assert.AreEqual(0L, T.ReseatCooldownDays, "fixture: the default is no cooldown");
            Assert.IsTrue(AvatarSeatRules.CanReseat(null, Now, T));
            Assert.IsTrue(AvatarSeatRules.CanReseat(Now, Now, T), "just seated");
            Assert.AreEqual(0L, AvatarSeatRules.DaysUntilReseat(Now, Now, T), "never a '0 more days' refusal");
        }

        [TestMethod]
        public void SeatPrompt_CarriesTheCooldownTunable()
        {
            Assert.AreEqual("Seat the Avatar here?", AvatarSeatRules.SeatPrompt(T), "the default is no cooldown");
            Assert.AreEqual("Seat the Avatar here? You can't move it again for 7 days.", AvatarSeatRules.SeatPrompt(T with { ReseatCooldownDays = 7 }));
            Assert.AreEqual("Seat the Avatar here? You can't move it again for 3 days.", AvatarSeatRules.SeatPrompt(T with { ReseatCooldownDays = 3 }));
            Assert.AreEqual("The Avatar has left the mansion at 1.0N, 2.0E and wanders again.", AvatarSeatRules.UnseatLine("the mansion at 1.0N, 2.0E"));
        }

        [TestMethod]
        public void SeatBelongsTo_MatchesLandblockAndInstance()
        {
            var seat = new AvatarSeat(0x70090123, new Position(0x00900011, 50f, 50f, 0f, 0f, 0f, 0f, 1f, 0));

            Assert.IsTrue(AvatarSeatRules.SeatBelongsTo(seat, 0x0090, 0));
            Assert.IsFalse(AvatarSeatRules.SeatBelongsTo(seat, 0x0091, 0), "another landblock");
            Assert.IsFalse(AvatarSeatRules.SeatBelongsTo(seat, 0x0090, 1), "another instance of the same landblock");
            Assert.IsFalse(AvatarSeatRules.SeatBelongsTo(null, 0x0090, 0));
        }

        [TestMethod]
        public void OwnerAmong_FindsTheMonarchOrTheKeeper_OnlyForThatHouse()
        {
            const uint house = 0x70090123;
            var owned = new Dictionary<uint, uint?> { [Monarch] = null, [Keeper] = house, [Other] = house };
            uint? Of(uint g) => owned.TryGetValue(g, out var h) ? h : null;

            Assert.AreEqual(Keeper, AvatarSeatRules.OwnerAmong(house, Monarch, Keeper, Of));
            Assert.IsNull(AvatarSeatRules.OwnerAmong(house, Monarch, Monarch, Of), "the owner is not the monarch nor the Keeper");
            owned[Monarch] = house;
            Assert.AreEqual(Monarch, AvatarSeatRules.OwnerAmong(house, Monarch, Keeper, Of));
            Assert.IsNull(AvatarSeatRules.OwnerAmong(0x70090999, Monarch, Keeper, Of), "another house");
        }

        [TestMethod]
        public void SummonArea_OutdoorsOnly_AndTheDenylist_NoAllowlist()
        {
            var outdoors = new Position(0x00900011, 50f, 50f, 0f, 0f, 0f, 0f, 1f, 0);
            var indoors = new Position(0x00900105, 50f, 50f, 0f, 0f, 0f, 0f, 1f, 0);
            Func<Position, bool> none = p => false;
            Func<Position, bool> deny0090 = p => p.LandblockShort == 0x0090;

            Assert.IsNull(AvatarSeatRules.SummonAreaRefusal(outdoors, none), "any outdoor landblock off the denylist is allowed");
            Assert.AreEqual(AvatarSeatRules.SummonOutdoorsMessage, AvatarSeatRules.SummonAreaRefusal(indoors, none));
            Assert.AreEqual("The Avatar can only be summoned outdoors.", AvatarSeatRules.SummonOutdoorsMessage);
            Assert.AreEqual(AvatarSeatRules.SummonOutdoorsMessage, AvatarSeatRules.SummonAreaRefusal(null, none));
            Assert.AreEqual(AvatarSeatRules.SummonDenylistedMessage, AvatarSeatRules.SummonAreaRefusal(outdoors, deny0090));

            Assert.IsTrue(AvatarSeatRules.IsPlacementRungPermitted(outdoors, none));
            Assert.IsFalse(AvatarSeatRules.IsPlacementRungPermitted(indoors, none));
            Assert.IsFalse(AvatarSeatRules.IsPlacementRungPermitted(outdoors, deny0090));
        }
    }
}
