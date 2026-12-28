using System;
using System.Collections.Generic;
using System.Linq;

using log4net;

using ACE.Common.Extensions;
using ACE.Database;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.EquipmentMods;
using ACE.Server.Managers;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

using Biota = ACE.Database.Models.Shard.Biota;
using LandblockInstance = ACE.Database.Models.World.LandblockInstance;

namespace ACE.Server.Factories
{
    public static class WorldObjectFactory
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>
        /// Reports (once per wcid) a Setup DID that will not read back as a SetupModel.
        ///
        /// This is diagnostic only - it deliberately does not fail the construction. The object still has to
        /// exist for inventory, equipment and container loads, which do not run it through physics at all;
        /// what it must never do is reach a landblock, and Landblock.AddWorldObjectInternal refuses it there
        /// off the same check. Returning null here instead would push the failure into callers that do not
        /// tolerate it (House.LoadLinkedHouses/GetHouse, Hook.GetHookReference, Creature_Equipment and
        /// Container's inventory loads all dereference the result immediately), trading a contained fault
        /// for an uncontained one.
        /// </summary>
        private static void ReportBadSetupId(uint wcid, uint guid, string name, uint setupId)
        {
            // ERROR once per wcid, Debug thereafter - the memo is shared with Landblock.AddWorldObjectInternal
            // (WorldObject.ShouldReportBadSetupId), which dedupes per site so each still reports once.
            var message = $"CreateWorldObject: {name} (0x{guid:X8}:{wcid}) - PropertyDataId.Setup 0x{setupId:X8} is not a valid setup model. This object will not be spawned into a landblock.";

            if (WorldObject.ShouldReportBadSetupId("CreateWorldObject", wcid))
                log.Error(message);
            else if (log.IsDebugEnabled)
                log.Debug(message);
        }

        /// <summary>
        /// A new biota be created taking all of its values from weenie.
        /// </summary>
        public static WorldObject CreateWorldObject(Weenie weenie, ObjectGuid guid)
        {
            if (weenie == null)
                return null;

            var weenieSetupId = weenie.GetProperty(PropertyDataId.Setup) ?? 0;
            if (!WorldObject.IsValidSetupId(weenieSetupId))
                ReportBadSetupId(weenie.WeenieClassId, guid.Full, weenie.GetName(), weenieSetupId);

            // Salvage Roller (Docs/SalvageRoller/DESIGN.md 5.1): the shared station, keyed on the PropertyBool opt-in
            // and NOT on WeenieType, ahead of the type switch. The station weenie stays type 10 (Creature) so an older
            // image, which only knows the Creature dispatch, never builds it as a retail Vendor (which would destroy
            // every sold item for a coin). Read at construction only.
            if (weenie.GetProperty(PropertyBool.SalvageRollerStation) == true)
                return new SalvageRollerVendor(weenie, guid);

            // Thread Encounters Wandering Peddler: the same opt-in shape as the Salvage Roller station above, keyed on
            // the PropertyBool and NOT on WeenieType, ahead of the type switch. The peddler weenie stays type 10
            // (Creature) so an older image, which only knows the Creature dispatch, never builds it as a retail Vendor.
            // Read at construction only.
            if (weenie.GetProperty(PropertyBool.ThreadPeddlerVendor) == true)
                return new ThreadPeddlerVendor(weenie, guid);

            // Allegiance Avatar NPC: the same opt-in shape, keyed on the PropertyBool and NOT on WeenieType. The Avatar weenie
            // stays type 10 so an image without this arm builds a plain Creature that sells nothing, never a retail Vendor.
            if (weenie.GetProperty(PropertyBool.AllegianceAvatarVendor) == true)
                return new ACE.Server.Avatars.AvatarVendor(weenie, guid);

            // Allegiance Gauntlet: the Avatar's in-fight body (wcid 1008504), the same opt-in shape. Its weenie is type 71
            // (CombatPet), so an image without this arm builds a plain, ownerless CombatPet.
            if (weenie.GetProperty(PropertyBool.AllegianceGauntletFighter) == true)
                return new ACE.Server.Avatars.Gauntlet.GauntletAvatarFighter(weenie, guid);

            // Fighting Mules: the summoned combat mule (wcid 1003160), the same opt-in shape. Its weenie is type 71 (CombatPet), so an
            // image without this arm builds a plain, ownerless CombatPet that fights for nobody.
            if (weenie.GetProperty(PropertyBool.FightingMule) == true)
                return new FightingMule(weenie, guid);

            var objWeenieType = weenie.WeenieType;

            switch (objWeenieType)
            {
                case WeenieType.Undef:
                    log.Warn($"CreateWorldObject: {weenie.GetName()} (0x{guid}:{weenie.WeenieClassId}) - WeenieType is Undef, Object cannot be created.");
                    return null;
                case WeenieType.LifeStone:
                    return new Lifestone(weenie, guid);
                case WeenieType.Door:
                    return new Door(weenie, guid);
                case WeenieType.Portal:
                    return new Portal(weenie, guid);
                case WeenieType.Book:
                    return new Book(weenie, guid);
                case WeenieType.PKModifier:
                    return new PKModifier(weenie, guid);
                case WeenieType.Cow:
                    return new Cow(weenie, guid);
                case WeenieType.Creature:
                    return new Creature(weenie, guid);
                case WeenieType.Container:
                    return new Container(weenie, guid);
                case WeenieType.Scroll:
                    return new Scroll(weenie, guid);
                case WeenieType.Vendor:
                    // Mule Vendor: a PropertyBool opt-in rather than a new WeenieType, matching the
                    // fork's static-handler extension pattern and avoiding an enum allocation
                    // (DESIGN section 9). Read at construction only.
                    if (weenie.GetProperty(PropertyBool.PersonalVendor) == true)
                        return new PersonalVendor(weenie, guid);
                    // (The Salvage Roller station is built above the switch, whatever its WeenieType.)
                    return new Vendor(weenie, guid);
                case WeenieType.Coin:
                    return new Coin(weenie, guid);
                case WeenieType.Key:
                    return new Key(weenie, guid);
                case WeenieType.Food:
                    return new Food(weenie, guid);
                case WeenieType.Gem:
                    return new Gem(weenie, guid);
                case WeenieType.Game:
                    return new Game(weenie, guid);
                case WeenieType.GamePiece:
                    return new GamePiece(weenie, guid);
                case WeenieType.AllegianceBindstone:
                    return new Bindstone(weenie, guid);
                case WeenieType.Clothing:
                    return new Clothing(weenie, guid);
                case WeenieType.MeleeWeapon:
                    return new MeleeWeapon(weenie, guid);
                case WeenieType.MissileLauncher:
                    return new MissileLauncher(weenie, guid);
                case WeenieType.Ammunition:
                    return new Ammunition(weenie, guid);
                case WeenieType.Missile:
                    return new Missile(weenie, guid);
                case WeenieType.Corpse:
                    return new Corpse(weenie, guid);
                case WeenieType.Chest:
                    return new Chest(weenie, guid);
                case WeenieType.Stackable:
                    return new Stackable(weenie, guid);
                case WeenieType.SpellComponent:
                    return new SpellComponent(weenie, guid);
                case WeenieType.Switch:
                    return new Switch(weenie, guid);
                case WeenieType.AdvocateFane:
                    return new AdvocateFane(weenie, guid);
                case WeenieType.AdvocateItem:
                    return new AdvocateItem(weenie, guid);
                case WeenieType.Healer:
                    return new Healer(weenie, guid);
                case WeenieType.Lockpick:
                    return new Lockpick(weenie, guid);
                case WeenieType.Caster:
                    return new Caster(weenie, guid);
                case WeenieType.ProjectileSpell:
                    return new SpellProjectile(weenie, guid);
                case WeenieType.HotSpot:
                    return new Hotspot(weenie, guid);
                case WeenieType.ManaStone:
                    return new ManaStone(weenie, guid);
                case WeenieType.House:
                    return new House(weenie, guid);
                case WeenieType.SlumLord:
                    return new SlumLord(weenie, guid);
                case WeenieType.Storage:
                    return new Storage(weenie, guid);
                case WeenieType.Hook:
                    return new Hook(weenie, guid);
                case WeenieType.Hooker:
                    return new Hooker(weenie, guid);
                case WeenieType.HousePortal:
                    return new HousePortal(weenie, guid);
                case WeenieType.SkillAlterationDevice:
                    return new SkillAlterationDevice(weenie, guid);
                case WeenieType.PressurePlate:
                    return new PressurePlate(weenie, guid);
                case WeenieType.PetDevice:
                    return new PetDevice(weenie, guid);
                case WeenieType.Pet:
                    return new Pet(weenie, guid);
                case WeenieType.CombatPet:
                    return new CombatPet(weenie, guid);
                case WeenieType.Allegiance:
                    return new Allegiance(weenie, guid);
                case WeenieType.AugmentationDevice:
                    return new AugmentationDevice(weenie, guid);
                case WeenieType.AttributeTransferDevice:
                    return new AttributeTransferDevice(weenie, guid);
                case WeenieType.CraftTool:
                    return new CraftTool(weenie, guid);
                case WeenieType.LightSource:
                    return new LightSource(weenie, guid);
                default:
                    return new GenericObject(weenie, guid);
            }
        }

        /// <summary>
        /// Restore a WorldObject from the database.
        /// Any properties tagged as Ephemeral will be removed from the biota.
        /// </summary>
        public static WorldObject CreateWorldObject(ACE.Entity.Models.Biota biota)
        {
            uint biotaSetupId = 0;
            biota.PropertiesDID?.TryGetValue(PropertyDataId.Setup, out biotaSetupId);

            if (!WorldObject.IsValidSetupId(biotaSetupId))
            {
                string biotaName = null;
                biota.PropertiesString?.TryGetValue(PropertyString.Name, out biotaName);

                ReportBadSetupId(biota.WeenieClassId, biota.Id, biotaName ?? "", biotaSetupId);
            }

            // Salvage Roller: the same opt-in ahead of the type switch as the weenie arm. The station is a static
            // placement and excluded from shard persistence; handled anyway so a stray row never comes back as a plain
            // Creature or retail Vendor.
            if (biota.PropertiesBool != null && biota.PropertiesBool.TryGetValue(PropertyBool.SalvageRollerStation, out var isRollerStation) && isRollerStation)
                return new SalvageRollerVendor(biota);

            // Thread Encounters Wandering Peddler: the same opt-in ahead of the type switch as the weenie arm, so a stray
            // shard row never comes back as a plain Creature or retail Vendor.
            if (biota.PropertiesBool != null && biota.PropertiesBool.TryGetValue(PropertyBool.ThreadPeddlerVendor, out var isThreadPeddler) && isThreadPeddler)
                return new ThreadPeddlerVendor(biota);

            // Allegiance Avatar NPC: the same opt-in ahead of the type switch as the weenie arm.
            if (biota.PropertiesBool != null && biota.PropertiesBool.TryGetValue(PropertyBool.AllegianceAvatarVendor, out var isAllegianceAvatar) && isAllegianceAvatar)
                return new ACE.Server.Avatars.AvatarVendor(biota);

            // Allegiance Gauntlet fighter: the same opt-in ahead of the type switch as the weenie arm. The fighter is never
            // persisted (CombatPet), so this arm only matters for a biota built in memory.
            if (biota.PropertiesBool != null && biota.PropertiesBool.TryGetValue(PropertyBool.AllegianceGauntletFighter, out var isGauntletFighter) && isGauntletFighter)
                return new ACE.Server.Avatars.Gauntlet.GauntletAvatarFighter(biota);

            switch (biota.WeenieType)
            {
                case WeenieType.Undef:
                    return null;
                case WeenieType.LifeStone:
                    return new Lifestone(biota);
                case WeenieType.Door:
                    return new Door(biota);
                case WeenieType.Portal:
                    return new Portal(biota);
                case WeenieType.Book:
                    return new Book(biota);
                case WeenieType.PKModifier:
                    return new PKModifier(biota);
                case WeenieType.Cow:
                    return new Cow(biota);
                case WeenieType.Creature:
                    return new Creature(biota);
                case WeenieType.Container:
                    return new Container(biota);
                case WeenieType.Scroll:
                    return new Scroll(biota);
                case WeenieType.Vendor:
                    // The biota arm should be unreachable in practice (a summoned mule is excluded
                    // from shard persistence - DESIGN 11.5, R9), but is handled anyway: silently
                    // downgrading a persisted mule to a plain Vendor here would hand a store's
                    // contents to the retail rot-and-destroy path.
                    if (biota.PropertiesBool != null && biota.PropertiesBool.TryGetValue(PropertyBool.PersonalVendor, out var isPersonal) && isPersonal)
                        return new PersonalVendor(biota);
                    return new Vendor(biota);
                case WeenieType.Coin:
                    return new Coin(biota);
                case WeenieType.Key:
                    return new Key(biota);
                case WeenieType.Food:
                    return new Food(biota);
                case WeenieType.Gem:
                    return new Gem(biota);
                case WeenieType.Game:
                    return new Game(biota);
                case WeenieType.GamePiece:
                    return new GamePiece(biota);
                case WeenieType.AllegianceBindstone:
                    return new Bindstone(biota);
                case WeenieType.Clothing:
                    return new Clothing(biota);
                case WeenieType.MeleeWeapon:
                    return new MeleeWeapon(biota);
                case WeenieType.MissileLauncher:
                    return new MissileLauncher(biota);
                case WeenieType.Ammunition:
                    return new Ammunition(biota);
                case WeenieType.Missile:
                    return new Missile(biota);
                case WeenieType.Corpse:
                    return new Corpse(biota);
                case WeenieType.Chest:
                    return new Chest(biota);
                case WeenieType.Stackable:
                    return new Stackable(biota);
                case WeenieType.SpellComponent:
                    return new SpellComponent(biota);
                case WeenieType.Switch:
                    return new Switch(biota);
                case WeenieType.AdvocateFane:
                    return new AdvocateFane(biota);
                case WeenieType.AdvocateItem:
                    return new AdvocateItem(biota);
                case WeenieType.Healer:
                    return new Healer(biota);
                case WeenieType.Lockpick:
                    return new Lockpick(biota);
                case WeenieType.Caster:
                    return new Caster(biota);
                case WeenieType.HotSpot:
                    return new Hotspot(biota);
                case WeenieType.ManaStone:
                    return new ManaStone(biota);
                case WeenieType.House:
                    return new House(biota);
                case WeenieType.SlumLord:
                    return new SlumLord(biota);
                case WeenieType.Storage:
                    return new Storage(biota);
                case WeenieType.Hook:
                    return new Hook(biota);
                case WeenieType.Hooker:
                    return new Hooker(biota);
                case WeenieType.HousePortal:
                    return new HousePortal(biota);
                case WeenieType.SkillAlterationDevice:
                    return new SkillAlterationDevice(biota);
                case WeenieType.PressurePlate:
                    return new PressurePlate(biota);
                case WeenieType.PetDevice:
                    return new PetDevice(biota);
                case WeenieType.Pet:
                    return new Pet(biota);
                case WeenieType.CombatPet:
                    return new CombatPet(biota);
                case WeenieType.Allegiance:
                    return new Allegiance(biota);
                case WeenieType.AugmentationDevice:
                    return new AugmentationDevice(biota);
                case WeenieType.AttributeTransferDevice:
                    return new AttributeTransferDevice(biota);
                case WeenieType.CraftTool:
                    return new CraftTool(biota);
                case WeenieType.LightSource:
                    return new LightSource(biota);
                default:
                    return new GenericObject(biota);
            }
        }

        /// <summary>
        /// Restore a WorldObject from the database.
        /// Any properties tagged as Ephemeral will be removed from the biota.
        /// </summary>
        public static WorldObject CreateWorldObject(Biota databaseBiota)
        {
            var biota = ACE.Database.Adapter.BiotaConverter.ConvertToEntityBiota(databaseBiota);

            return CreateWorldObject(biota);
        }

        /// <summary>
        /// This will create a list of WorldObjects, all with new GUIDs and for every position provided.
        /// </summary>
        public static List<WorldObject> CreateNewWorldObjects(List<LandblockInstance> sourceObjects, List<Biota> biotas, uint? restrict_wcid = null)
        {
            var results = new List<WorldObject>();

            // spawn direct landblock objects
            foreach (var instance in sourceObjects.Where(x => x.IsLinkChild == false))
            {
                if (restrict_wcid != null && restrict_wcid.Value != instance.WeenieClassId)
                    continue;

                var weenie = DatabaseManager.World.GetCachedWeenie(instance.WeenieClassId);

                if (weenie == null)
                {
                    log.Warn($"CreateNewWorldObjects: Database does not contain weenie {instance.WeenieClassId} for instance 0x{instance.Guid:X8} at {new Position(instance.ObjCellId, instance.OriginX, instance.OriginY, instance.OriginZ, instance.AnglesX, instance.AnglesY, instance.AnglesZ, instance.AnglesW, 0).ToLOCString()}");
                    continue;
                }

                var guid = new ObjectGuid(instance.Guid);

                WorldObject worldObject;

                var biota = biotas.FirstOrDefault(b => b.Id == instance.Guid);
                if (biota == null)
                {
                    worldObject = CreateWorldObject(weenie, guid);

                    worldObject.Location = new Position(instance.ObjCellId, instance.OriginX, instance.OriginY, instance.OriginZ, instance.AnglesX, instance.AnglesY, instance.AnglesZ, instance.AnglesW, 0);
                }
                else
                {
                    worldObject = CreateWorldObject(biota);

                    if (worldObject.Location == null)
                    {
                        log.Warn($"CreateNewWorldObjects: {worldObject.Name} (0x{worldObject.Guid}) Location was null. CreationTimestamp = {worldObject.CreationTimestamp} ({Common.Time.GetDateTimeFromTimestamp(worldObject.CreationTimestamp ?? 0).ToLocalTime().ToCommonString()}) | Location restored from world db instance.");
                        worldObject.Location = new Position(instance.ObjCellId, instance.OriginX, instance.OriginY, instance.OriginZ, instance.AnglesX, instance.AnglesY, instance.AnglesZ, instance.AnglesW, 0);
                    }
                }

                if (worldObject != null)
                {
                    // queue linked child objects
                    foreach (var link in instance.LandblockInstanceLink)
                    {
                        var linkInstance = sourceObjects.FirstOrDefault(x => x.Guid == link.ChildGuid);

                        if (linkInstance != null)
                            worldObject.LinkedInstances.Add(linkInstance);
                    }

                    results.Add(worldObject);
                }
            }
            return results;
        }

        /// <summary>
        /// Creates a list of WorldObjects from a list of Biotas
        /// </summary>
        public static List<WorldObject> CreateWorldObjects(List<ACE.Database.Models.Shard.Biota> biotas)
        {
            var results = new List<WorldObject>();

            foreach (var biota in biotas)
            {
                var worldObject = CreateWorldObject(biota);
                //worldObject.CalculateObjDesc();

                if (worldObject != null)
                    results.Add(worldObject);
            }
            return results;
        }

        /// <summary>
        /// This will create a new WorldObject with a new GUID.
        ///
        /// <paramref name="rollNewCopy"/> false skips the per-copy CreationRoll. Only a SCRATCH REFERENCE that is compared against a real item may pass false (VaultCollapse): a
        /// reference that rolls can land on the item's own roll and make a rolled item look pristine, and a pristine
        /// item is destroyed and re-minted with a fresh roll. Anything a player can receive keeps the default.
        /// </summary>
        public static WorldObject CreateNewWorldObject(Weenie weenie)
        {
            return CreateNewWorldObject(weenie, true);
        }

        /// <summary>
        /// <see cref="CreateNewWorldObject(Weenie)"/> with control over the per-copy rolls. A separate overload with no
        /// default argument on purpose: callers pass CreateNewWorldObject as a Func method group (KnotLootService), and
        /// an optional parameter would break that conversion.
        /// </summary>
        public static WorldObject CreateNewWorldObject(Weenie weenie, bool rollNewCopy)
        {
            var guid = GuidManager.NewDynamicGuid();

            var worldObject = CreateWorldObject(weenie, guid);

            if (worldObject == null)
            {
                GuidManager.RecycleDynamicGuid(guid);
                return null;
            }

            // Per-copy creation roll (PropertyString.CreationRollSpec): roll this copy's stats and strip the spec.
            // Must run BEFORE the stamp below so a rolled gear rating is recorded as born-with.
            if (rollNewCopy)
                CreationRoll.Apply(worldObject);

            // Equipment mods: record the gear ratings this item is BORN with, while it still has no owner
            // and no history. Everything a player can be handed passes through here - vendor stock and NPC
            // emote grants (CreateNewWorldObject(PropertiesCreateList) and the wcid/name overloads all
            // delegate to this one), quest rewards, admin /create, and loot, whose rolled ratings are
            // stamped a second time by LootGenerationFactory.TryMutateGearRating after it mutates the
            // object. See EquipmentModManager.StampOriginalGearRatings for why the timing is the whole
            // point, and OriginalGearRatingProperties for what the stamps are for.
            //
            // NOT covered: an object built straight from CreateWorldObject(weenie, staticGuid), which is how
            // landblock statics are made. Verified empty rather than assumed - no landblock_instance row in
            // ace_world names any of the 14 weenies that carry an authored gear rating (checked 2026-08-26).
            // If that ever changes, this call moves down into CreateWorldObject rather than being duplicated.
            EquipmentModManager.StampOriginalGearRatings(worldObject);

            return worldObject;
        }

        /// <summary>
        /// This will create a new WorldObject with a new GUID.
        /// It will return null if weenieClassId was not found.
        /// </summary>
        public static WorldObject CreateNewWorldObject(uint weenieClassId)
        {
            return CreateNewWorldObject(weenieClassId, true);
        }

        /// <summary>The wcid form of <see cref="CreateNewWorldObject(Weenie, bool)"/>.</summary>
        public static WorldObject CreateNewWorldObject(uint weenieClassId, bool rollNewCopy)
        {
            var weenie = DatabaseManager.World.GetCachedWeenie(weenieClassId);

            if (weenie == null)
                return null;

            return CreateNewWorldObject(weenie, rollNewCopy);
        }

        /// <summary>
        /// This will create a new WorldObject with a new GUID.
        /// It will return null if weenieClassName was not found.
        /// </summary>
        public static WorldObject CreateNewWorldObject(string weenieClassName)
        {
            var weenie = DatabaseManager.World.GetCachedWeenie(weenieClassName);

            if (weenie == null)
                return null;

            return CreateNewWorldObject(weenie.WeenieClassId);
        }

        /// <summary>
        /// Creates a new WorldObject from a CreateList item
        /// </summary>
        public static WorldObject CreateNewWorldObject(PropertiesCreateList item)
        {
            var isTreasure = (item.DestinationType & DestinationType.Treasure) != 0;

            var wo = CreateNewWorldObject(item.WeenieClassId);

            if (wo == null) return null;

            wo.DestinationType = (DestinationType)item.DestinationType;

            if (item.StackSize > 1)
                wo.SetStackSize(item.StackSize);

            if (item.Palette > 0)
                wo.PaletteTemplate = item.Palette;

            // if treasure, this is probability instead of shade
            if (!isTreasure)
                wo.Shade = item.Shade;

            return wo;
        }
    }
}
