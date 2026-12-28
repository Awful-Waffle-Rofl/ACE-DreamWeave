using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using ACE.Database.Models.Auth;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fixtures shared by the fighting-mule test classes: a bare Player (no session, no landblock), the combat mule base weenie as the
    /// content file authors it (in miniature), and a mule built from it the way production builds one (Shape, then the constructor).
    /// </summary>
    internal static class FightingMuleTestKit
    {
        private static uint nextPlayerGuid = 0x50000B00;
        private static uint nextGuid = 0x7E200000;

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Guid>k__BackingField")]
        private static extern ref ObjectGuid GuidField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Biota>k__BackingField")]
        private static extern ref ACE.Entity.Models.Biota BiotaField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "BiotaDatabaseLock")]
        private static extern ref ReaderWriterLockSlim BiotaLockField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<PositionType, Position> PositionCacheField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<PositionType, Position> EphemeralPositionsField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "Vitals")]
        private static extern ref Dictionary<PropertyAttribute2nd, ACE.Server.WorldObjects.Entity.CreatureVital> VitalsField(Creature creature);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Account>k__BackingField")]
        private static extern ref Account AccountField(Player player);

        internal static void EnsureReady()
        {
            TestGameTables.EnsureInitialized();
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();
        }

        internal static Player BarePlayer(uint accountId = 9501, string name = "Danie")
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            GuidField(player) = new ObjectGuid(nextPlayerGuid++);
            BiotaField(player) = new ACE.Entity.Models.Biota
            {
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, name } },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, ACE.Entity.Models.PropertiesAttribute2nd>(),
            };
            BiotaLockField(player) = new ReaderWriterLockSlim();
            PositionCacheField(player) = new Dictionary<PositionType, Position>();
            EphemeralPositionsField(player) = new Dictionary<PositionType, Position>();
            AccountField(player) = new Account { AccountId = accountId };

            // a living player: IsDead reads Health.Current, so give it the vital (100 of 100) the real constructor would build
            VitalsField(player) = new Dictionary<PropertyAttribute2nd, ACE.Server.WorldObjects.Entity.CreatureVital>();
            var health = new ACE.Server.WorldObjects.Entity.CreatureVital(player, PropertyAttribute2nd.MaxHealth);
            health.Current = 100;
            VitalsField(player)[PropertyAttribute2nd.MaxHealth] = health;
            player.Location = new Position(0x00900001, 50.0f, 50.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0);
            return player;
        }

        internal static PropertiesBodyPart Part(int dval, int armor) =>
            new PropertiesBodyPart { DType = DamageType.Bludgeon, DVal = dval, DVar = 0.4f, BaseArmor = armor };

        /// <summary>The combat mule base weenie in miniature: type 71, the opt-in bool, vitals, two body parts.</summary>
        internal static Weenie MuleBase() => new Weenie
        {
            WeenieClassId = FightingMule.CombatMuleWcid,
            ClassName = "ace1003160-combatmule",
            WeenieType = WeenieType.CombatPet,
            PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Mule" } },
            PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.FightingMule] = true },
            PropertiesInt = new Dictionary<PropertyInt, int>(),
            PropertiesDID = new Dictionary<PropertyDataId, uint> { [PropertyDataId.Setup] = 0x02000A0B },
            PropertiesFloat = new Dictionary<PropertyFloat, double> { [PropertyFloat.DefaultScale] = 0.5 },
            PropertiesBodyPart = new Dictionary<CombatBodyPart, PropertiesBodyPart>
            {
                [CombatBodyPart.Head] = Part(0, 450),
                [CombatBodyPart.Hand] = Part(150, 450),
            },
            PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
            {
                [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 },
                [PropertyAttribute2nd.MaxStamina] = new PropertiesAttribute2nd { InitLevel = 100 },
                [PropertyAttribute2nd.MaxMana] = new PropertiesAttribute2nd { InitLevel = 100 },
            },
        };

        /// <summary>A mule built as production builds it: the shaped weenie through the constructor. Not placed in a world.</summary>
        internal static FightingMule MuleOf(Player owner, MuleArchetype? archetype = MuleArchetype.Melee)
        {
            var shaped = FightingMuleWeenie.Shape(MuleBase(), null, archetype, null, null, System.Array.Empty<int>());

            var mule = new FightingMule(shaped, new ObjectGuid(nextGuid++));
            mule.P_PetOwner = owner;
            return mule;
        }

        /// <summary>A mule built from a weenie already shaped by the caller (a donor's body, a stand-in), owned by <paramref name="owner"/>. Not placed in a world.</summary>
        internal static FightingMule MuleFrom(Player owner, Weenie shaped)
        {
            var mule = new FightingMule(shaped, new ObjectGuid(nextGuid++));
            mule.P_PetOwner = owner;
            return mule;
        }

        /// <summary>A plain combat pet owned by <paramref name="owner"/> (what Pet.Init leaves in a pet slot).</summary>
        internal static CombatPet PetOf(Player owner)
        {
            var weenie = new Weenie
            {
                WeenieClassId = 993900 + nextGuid % 1000,
                WeenieType = WeenieType.CombatPet,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Danie's Pet" } },
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } },
            };

            var pet = new CombatPet(weenie, new ObjectGuid(nextGuid++));
            pet.P_PetOwner = owner;
            return pet;
        }
    }
}
