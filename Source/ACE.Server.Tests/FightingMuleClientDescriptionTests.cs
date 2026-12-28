using System;
using System.IO;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: the retail client refuses every spell on an object whose PublicWeenieDesc carries a pet owner
    /// (ClientMagicSystem::ObjectCompatibleWithSpellTargetType @ 00567230: "This spell cannot be cast on X"), so a FightingMule must not
    /// send WeenieHeaderFlag2.PetOwner. An ordinary pet still does. Pinned on the real wire bytes (SerializeGameDataOnly), not on the
    /// helper alone: the consumer is the object description the client receives.
    /// </summary>
    [TestClass]
    public class FightingMuleClientDescriptionTests
    {
        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            // building a creature reads PropertyManager (CreateListSelect); seed every default so the class passes when run alone
            DefaultPropertyManager.LoadDefaultProperties();

            // the wire writer's string16L encodes as cp1252, which .NET only has once the provider is registered (ACE.Server does it in Program.cs)
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        }

        private static byte[] GameData(WorldObject wo)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            wo.SerializeGameDataOnly(writer);
            writer.Flush();
            return stream.ToArray();
        }

        private static bool Contains(byte[] haystack, uint value)
        {
            var needle = BitConverter.GetBytes(value);
            for (var i = 0; i + 4 <= haystack.Length; i++)
                if (haystack[i] == needle[0] && haystack[i + 1] == needle[1] && haystack[i + 2] == needle[2] && haystack[i + 3] == needle[3])
                    return true;
            return false;
        }

        [TestMethod]
        public void A_fighting_mules_description_carries_no_pet_owner()
        {
            var owner = FightingMuleTestKit.BarePlayer(9901, "Ann");
            var mule = FightingMuleTestKit.MuleOf(owner);
            mule.PetOwner = owner.Guid.Full;

            Assert.AreEqual(owner.Guid.Full, mule.PetOwner, "fixture: the server-side property stays set (the server relies on it everywhere)");
            Assert.AreSame(owner, mule.P_PetOwner, "fixture: and so does the in-memory owner link");
            Assert.IsFalse(WorldObject.SendsPetOwnerToClient(mule));

            var bytes = GameData(mule);

            Assert.IsFalse(mule.ObjectDescriptionFlags.HasFlag(ObjectDescriptionFlag.IncludesSecondHeader), "no second header: nothing in it needs sending");
            Assert.IsFalse(Contains(bytes, owner.Guid.Full), "the owner's guid is not on the wire");
            Assert.IsTrue(mule.Attackable, "fixture: the mule is flagged Attackable, the other half of what the client's buff check needs");
            Assert.IsTrue(mule.ObjectDescriptionFlags.HasFlag(ObjectDescriptionFlag.Attackable));
        }

        [TestMethod]
        public void An_ordinary_combat_pets_description_still_carries_its_pet_owner()
        {
            // CONTROL: the same serialization for a plain pet keeps the flag and the owner's guid, so the test above can fail
            var owner = FightingMuleTestKit.BarePlayer(9902, "Bob");
            var pet = FightingMuleTestKit.PetOf(owner);
            pet.PetOwner = owner.Guid.Full;

            Assert.IsTrue(WorldObject.SendsPetOwnerToClient(pet));

            var bytes = GameData(pet);

            Assert.IsTrue(pet.ObjectDescriptionFlags.HasFlag(ObjectDescriptionFlag.IncludesSecondHeader), "the second header is sent");
            Assert.IsTrue(Contains(bytes, owner.Guid.Full), "carrying the owner's guid");
        }

        [TestMethod]
        public void An_object_with_no_pet_owner_sends_none()
        {
            var owner = FightingMuleTestKit.BarePlayer(9903, "Cy");
            var pet = FightingMuleTestKit.PetOf(owner);

            Assert.IsFalse(WorldObject.SendsPetOwnerToClient(pet), "PetOwner unset: nothing to send");
            pet.PetOwner = 0;
            Assert.IsFalse(WorldObject.SendsPetOwnerToClient(pet), "PetOwner zero: nothing to send");
        }
    }
}
