using System;
using System.Collections.Generic;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WeaponMods;
using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.Entity
{
    public class Tailoring
    {
        // http://acpedia.org/wiki/Tailoring
        // https://asheron.fandom.com/wiki/Tailoring

        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        // tailoring kits
        public const uint ArmorTailoringKit = 41956;
        public const uint WeaponTailoringKit = 51445;

        public const uint ArmorMainReductionTool = 42622;
        public const uint ArmorLowerReductionTool = 44879;
        public const uint ArmorMiddleReductionTool = 44880;

        public const uint ArmorLayeringToolTop = 42724;
        public const uint ArmorLayeringToolBottom = 42726;

        // Marae Lassel / Tegao Wavecounter vendor clones of the retail tailoring kits above.
        // These are separate wcids (own SQL, own price) whose in-game function must be identical
        // to the retail kit they were cloned from, so every source-item identity check below
        // resolves a clone wcid to its retail counterpart via ResolveKitWcid before switching on it.
        private static readonly Dictionary<uint, uint> KitAliases = new Dictionary<uint, uint>
        {
            { 1004312, ArmorLayeringToolTop },      // Armor Layering Tool (Top)
            { 1004313, ArmorLayeringToolBottom },   // Armor Layering Tool (Bottom)
            { 1004314, WeaponTailoringKit },         // Weapon Tailoring Kit
            { 1004315, ArmorTailoringKit },          // Armor Tailoring Kit
            { 1004316, ArmorMainReductionTool },     // Armor Main Reduction Tool
            { 1004317, ArmorMiddleReductionTool },   // Armor Middle Reduction Tool
            { 1004318, ArmorLowerReductionTool },    // Armor Lower Reduction Tool
        };

        /// <summary>
        /// Returns the retail tailoring kit wcid for a cloned vendor kit (see KitAliases),
        /// or wcid unchanged if it is not a known clone.
        /// </summary>
        public static uint ResolveKitWcid(uint wcid)
        {
            return KitAliases.TryGetValue(wcid, out var retailWcid) ? retailWcid : wcid;
        }

        // Some WCIDs have Overlay Icons that need to be removed (e.g. Olthoi Alduressa Gauntlets or Boots)
        // There are other examples not here, like some stamped shields that might need to be added, as well.
        private static Dictionary<uint, int> ArmorOverlayIcons = new Dictionary<uint, int>{
            // These are from cache.bin 
            {22551, 100673784}, // Atlatl Tattoo
            {22552, 100673758}, // Axe Tattoo
            {22553, 100673759}, // Bow Tattoo
            {22554, 100673762}, // Crossbow Tattoo
            {22555, 100673763}, // Dagger Tattoo
            {22556, 100673774}, // Mace Tattoo
            {22557, 100673775}, // Magic Defense Tattoo
            {22558, 100673777}, // Mana Conversion Tattoo
            {22559, 100673778}, // Melee Defense Tattoo
            {22560, 100673779}, // Missile Defense Tattoo
            {22561, 100673781}, // Spear Tattoo
            {22562, 100673782}, // Staff Tattoo
            {22563, 100673783}, // Sword Tattoo
            {22564, 100673785}, // Unarmed Tattoo
            {31394, 100691319}, // Circle of Raven Might

            // These items were stampable and could have had a number of different icons
            {25811, 0}, // Shield of Power
            {25843, 0}, // Nefane Shield

            // From pcaps
            {37187, 100690144}, // Olthoi Alduressa Gauntlets
            {37207, 100690146}, // Olthoi Alduressa Boots
            {41198, 100690144}, // Gauntlets of Darkness
            {41201, 100690146}, // Sollerets of Darkness
        };

        // thanks for phenyl naphthylamine for a lot the initial work here!
        public static void UseObjectOnTarget(Player player, WorldObject source, WorldObject target)
        {
            //Console.WriteLine($"Tailoring.UseObjectOnTarget({player.Name}, {source.Name}, {target.Name})");

            // verify use requirements
            var useError = VerifyUseRequirements(player, source, target);
            if (useError != WeenieError.None)
            {
                player.SendUseDoneEvent(useError);
                return;
            }

            var animTime = 0.0f;

            var actionChain = new ActionChain();

            // handle switching to peace mode
            if (player.CombatMode != CombatMode.NonCombat)
            {
                var stanceTime = player.SetCombatMode(CombatMode.NonCombat);
                actionChain.AddDelaySeconds(stanceTime);

                animTime += stanceTime;
            }

            // perform clapping motion
            animTime += player.EnqueueMotion(actionChain, MotionCommand.ClapHands);

            actionChain.AddAction(player, () =>
            {
                // re-verify
                var useError = VerifyUseRequirements(player, source, target);
                if (useError != WeenieError.None)
                {
                    player.SendUseDoneEvent(useError);
                    return;
                }

                DoTailoring(player, source, target);
            });

            actionChain.EnqueueChain();

            player.NextUseTime = DateTime.UtcNow.AddSeconds(animTime);
        }

        public static WeenieError VerifyUseRequirements(Player player, WorldObject source, WorldObject target)
        {
            if (source == target)
                return WeenieError.YouDoNotPassCraftingRequirements;

            // ensure both source and target are in player's inventory
            if (player.FindObject(source.Guid.Full, Player.SearchLocations.MyInventory) == null)
                return WeenieError.YouDoNotPassCraftingRequirements;

            if (player.FindObject(target.Guid.Full, Player.SearchLocations.MyInventory) == null)
                return WeenieError.YouDoNotPassCraftingRequirements;

            // verify not retained item
            if (target.Retained)
            {
                player.Session.Network.EnqueueSend(new GameMessageSystemChat("You must use Sandstone Salvage to remove the retained property before tailoring.", ChatMessageType.Craft));
                return WeenieError.YouDoNotPassCraftingRequirements;
            }

            // society armor takes look kits only
            if (RefusesSocietyArmor(source, target))
                return WeenieError.YouDoNotPassCraftingRequirements;

            return WeenieError.None;
        }

        /// <summary>
        /// Society armor can give and take a look (IsLookKit), but the reduction and layering tools stay refused on it.
        /// Internal for ACE.Server.Tests.
        /// </summary>
        internal static bool RefusesSocietyArmor(WorldObject source, WorldObject target)
        {
            return (source.IsSocietyArmor || target.IsSocietyArmor) && !IsLookKit(source.WeenieClassId);
        }

        public static void DoTailoring(Player player, WorldObject source, WorldObject target)
        {
            switch (ResolveKitWcid(source.WeenieClassId))
            {
                case ArmorTailoringKit:

                    TailorArmor(player, source, target);
                    return;

                case WeaponTailoringKit:

                    TailorWeapon(player, source, target);
                    return;

                case ArmorMainReductionTool:
                case ArmorLowerReductionTool:
                case ArmorMiddleReductionTool:

                    TailorReduceArmor(player, source, target);
                    return;

                case ArmorLayeringToolTop:
                case ArmorLayeringToolBottom:
                    TailorLayerArmor(player, source, target);
                    return;

                // intermediates
                case Heaume:             // helm
                case PlatemailGauntlets: // gauntlets
                case LeatherBoots:       // boots
                case LeatherVest:        // breastplate
                case YoroiGirth:         // girth
                case YoroiPauldrons:     // pauldrons
                case CeldonSleeves:      // vambraces
                case YoroiGreaves:       // tassets
                case YoroiLeggings:      // greaves
                case AmuliLeggings:      // lower-body multislot
                case WingedCoat:         // upper-body multislot
                case Tentacles:          // clothing or shield

                    ArmorApply(player, source, target);
                    return;

                case DarkHeart:

                    WeaponApply(player, source, target);
                    return;
            }

            player.SendUseDoneEvent(WeenieError.YouDoNotPassCraftingRequirements);
            return;
        }

        /// <summary>
        /// Consumes the source armor, and creates an intermediate tailoring kit
        /// to apply to the destination armor
        /// </summary>
        public static void TailorArmor(Player player, WorldObject source, WorldObject target)
        {
            //Console.WriteLine($"TailorArmor({player.Name}, {source.Name}, {target.Name})");

            var wcid = GetArmorWCID(target.ValidLocations ?? 0);
            if (wcid == null)
            {
                player.SendUseDoneEvent(WeenieError.YouDoNotPassCraftingRequirements);
                return;
            }

            if (!HasAvailableSpace(player, source.WeenieClassId, target.WeenieClassId, wcid.Value))
            {
                player.SendUseDoneEvent(WeenieError.YouDoNotPassCraftingRequirements);
                return;
            }

            var wo = WorldObjectFactory.CreateNewWorldObject(wcid.Value);

            SetArmorProperties(target, wo);

            player.Session.Network.EnqueueSend(new GameMessageSystemChat("You tailor the appearance off an existing piece of armor.", ChatMessageType.Broadcast));

            Finalize(player, source, target, wo);
        }

        public static void SetCommonProperties(WorldObject source, WorldObject target)
        {
            // a lot of this was probably done with recipes and mutations in the original
            // here a lot is done directly in code..

            target.PaletteTemplate = source.PaletteTemplate;
            if (PropertyManager.GetBool("tailoring_intermediate_uieffects").Item)
                target.UiEffects = source.UiEffects;
            target.MaterialType = source.MaterialType;

            target.ObjScale = source.ObjScale;

            target.Shade = source.Shade;
            target.DyeShellShade = source.DyeShellShade;

            // This might not even be needed, but we'll do it anyways
            target.Shade2 = source.Shade2;
            target.Shade3 = source.Shade3;
            target.Shade4 = source.Shade4;

            target.LightsStatus = source.LightsStatus;
            target.Translucency = source.Translucency;

            target.SetupTableId = source.SetupTableId;
            target.PaletteBaseId = source.PaletteBaseId;
            target.ClothingBase = source.ClothingBase;

            target.PhysicsTableId = source.PhysicsTableId;
            target.SoundTableId = source.SoundTableId;

            target.Name = source.Name;
            target.LongDesc = LootGenerationFactory.GetLongDesc(target);

            target.IgnoreCloIcons = source.IgnoreCloIcons;
            target.IconId = source.IconId;

            // Part of the look lives outside the property copies above: instance-level texture_map /
            // palette rows, and the persistent particle script. Without these a tailored copy of a
            // fork item came out grey-textured and inert, because everything the copies do cover
            // (ClothingBase / PaletteTemplate / Shade / Setup) describes only the retail half of it.
            CopyObjDescRows(source, target);

            CopyWornModelProperties(source, target);

            BindPrestigeIntermediate(source, target);

            // Assigned directly rather than through Player.UpdateProperty: this is a fork-allocated
            // PropertyDataId (9000) and the two shipped writers - /vfxprop and WeaponModManager - both
            // set it without emitting a property update to the client, which has no notion of it.
            // A weapon-quality aura (Exceptional/Elite/God) belongs to the weapon it was earned on, not to
            // the look, so the intermediate never carries one; see IntermediateScript.
            target.VisualEffectScript = IntermediateScript(source.VisualEffectScript);
        }

        /// <summary>
        /// The VisualEffectScript a tailoring intermediate (kit) takes from its source: the source's script,
        /// unless it is a weapon-quality tier aura, in which case none. Internal for ACE.Server.Tests.
        /// </summary>
        internal static uint? IntermediateScript(uint? sourceScript) =>
            WeaponQualityTiers.IsTierScript(sourceScript) ? null : sourceScript;

        /// <summary>
        /// The VisualEffectScript a tailoring target ends with. A non-zero kit script that is not a tier
        /// aura is look-owned and wins (one slot; reachable only via admin /vfxprop or preview content).
        /// Otherwise the target keeps the aura it has earned from its own specials, or none. That also
        /// strips tier scripts off kits already in the wild. The native effect of the tailored look comes
        /// from the copied Setup and layers additively with this script. Internal for ACE.Server.Tests.
        /// </summary>
        internal static uint? ResolveTailoredScript(WorldObject kit, WorldObject target)
        {
            var kitScript = kit.VisualEffectScript;

            if (kitScript.HasValue && kitScript.Value != 0 && !WeaponQualityTiers.IsTierScript(kitScript))
                return kitScript;

            return WeaponQualityTiers.ScriptFor(WeaponQualityTiers.Evaluate(target));
        }

        /// <summary>
        /// Carries the two fork worn-look strings, PropertyString.WornModelOverrides (9020) and
        /// PropertyString.ClothingPartExclusions (9019), from the source onto the target. Both are part
        /// of the worn look just as much as ClothingBase is: without them a tailored copy of an override
        /// item (Asheron's Regalia, a prestige suit) lost its whole body swap, and a normal look tailored
        /// onto such an item kept the old override on top of the new ClothingBase.
        ///
        /// Replacement, not merge, like CopyObjDescRows: a source WITHOUT the property CLEARS it on the
        /// target, so tailoring a normal look onto an override item removes the override and the normal
        /// look shows.
        ///
        /// Set directly (SetProperty / RemoveProperty), never through Player.UpdateProperty: both ids are
        /// fork-allocated and the client has no notion of them. Internal for ACE.Server.Tests.
        /// </summary>
        internal static void CopyWornModelProperties(WorldObject source, WorldObject target)
        {
            CopyStringOrClear(source, target, PropertyString.WornModelOverrides);
            CopyStringOrClear(source, target, PropertyString.ClothingPartExclusions);
        }

        /// <summary>
        /// A PvP prestige look (source carries PropertyBool.PvpPrestigeGated = true, e.g. Guise of the Hopeslayer 1006654)
        /// must not become a tradeable tailoring kit, or a qualified buyer could tailor the suit off and sell the look to
        /// someone who never met the purchase gate. So the intermediate created from such a source is made Attuned and
        /// Bonded. Every other source is left exactly as before: retail attuned items keep tradeable intermediates.
        ///
        /// Called from SetCommonProperties, where the source is the piece being tailored and the target is the new
        /// intermediate (TailorArmor / TailorWeapon pass them in that order). Internal for ACE.Server.Tests.
        /// </summary>
        internal static void BindPrestigeIntermediate(WorldObject source, WorldObject intermediate)
        {
            if (source?.GetProperty(PropertyBool.PvpPrestigeGated) != true || intermediate == null)
                return;

            intermediate.SetProperty(PropertyInt.Attuned, (int)AttunedStatus.Attuned);
            intermediate.SetProperty(PropertyInt.Bonded, (int)BondedStatus.Bonded);

            // The flag travels with the look, so applying this kit binds whatever it lands on (BindPrestigeTarget).
            intermediate.SetProperty(PropertyBool.PvpPrestigeGated, true);
        }

        /// <summary>The message sent when a prestige look binds itself to the piece it was tailored onto.</summary>
        internal const string PrestigeBindMessage = "The Hopeslayer's likeness binds itself to your armor. It can no longer be traded.";

        /// <summary>
        /// The prestige look stays with the character who earned it. Applying a kit that carries PropertyBool.PvpPrestigeGated
        /// makes the target piece Attuned, Bonded and PvpPrestigeGated too, so re-tailoring it later yields a gated kit
        /// (BindPrestigeIntermediate) and the look can never land on a tradeable item. A kit WITHOUT the flag clears the flag on
        /// the target (a normal look tailored over a prestige piece removes it) but deliberately leaves Attuned and Bonded alone:
        /// once bound, the piece stays bound.
        ///
        /// The flag on a player's own piece never reaches the vendor purchase gate: that gate reads only a vendor's
        /// DefaultItemsForSale / UniqueItemsForSale, and an attuned item can be neither sold nor stored (Player_Commerce's
        /// IsAttunedOrContainsAttuned refusal) nor resold (Vendor.ProcessItemsForPurchase).
        ///
        /// NEITHER STATUS OVERWRITES A DELIBERATE ONE (same guards as PrismaticDriftStone): Attuned is only RAISED, because
        /// Sticky outranks Attuned; Bonded is set only FROM Normal (or absent), because Destroy (-2) and Slippery (-1) are the
        /// opposite intent of Bonded, not weaker forms of it, and Sticky outranks it. The flag is set either way.
        ///
        /// Properties are set directly on the object; the caller (UpdateCommonProps) sends Attuned and Bonded to the client
        /// with Player.UpdateProperty. Returns true only when the piece was NOT already Attuned (or Sticky) before this call,
        /// i.e. when it has just become untradeable, which is when the player is told. Internal for ACE.Server.Tests.
        /// </summary>
        internal static bool BindPrestigeTarget(WorldObject kit, WorldObject target)
        {
            if (kit == null || target == null)
                return false;

            if (kit.GetProperty(PropertyBool.PvpPrestigeGated) != true)
            {
                target.RemoveProperty(PropertyBool.PvpPrestigeGated);
                return false;
            }

            var wasUntradeable = (target.Attuned ?? AttunedStatus.Normal) >= AttunedStatus.Attuned;

            if (!wasUntradeable)
                target.Attuned = AttunedStatus.Attuned;

            if ((target.Bonded ?? BondedStatus.Normal) == BondedStatus.Normal)
                target.Bonded = BondedStatus.Bonded;

            target.SetProperty(PropertyBool.PvpPrestigeGated, true);
            return !wasUntradeable;
        }

        private static void CopyStringOrClear(WorldObject source, WorldObject target, PropertyString property)
        {
            var value = source.GetProperty(property);

            if (value == null)
                target.RemoveProperty(property);
            else
                target.SetProperty(property, value);
        }

        /// <summary>
        /// Replaces the target's instance-level ObjDesc rows (texture map, palette, anim part) with the source's.
        ///
        /// Replacement, not merge: tailoring means "wear this other thing's appearance", so a target
        /// that had rows of its own and a source that has none must end up with none. Assigning null
        /// is how that is expressed - BiotaUpdater removes any surplus child rows on the next save.
        ///
        /// AnimPart rows are carried too. They are model swaps keyed to a part index of the Setup, and
        /// tailoring copies SetupTableId, so the part list belongs to the look: without it a kit taken
        /// from an item that swaps part 0 to another mesh (the Harbinger Eyes) would lose the swap, and
        /// a look applied onto such an item would keep a stale swap on a different Setup. The client
        /// sees the rows through CalculateObjDesc, which both callers' GameMessageUpdateObject re-runs.
        ///
        /// Internal rather than private so the test assembly can exercise it directly: the two
        /// callers around it need a live Player and a world database, this does not.
        /// </summary>
        internal static void CopyObjDescRows(WorldObject source, WorldObject target)
        {
            var textures = source.Biota.PropertiesTextureMap.Clone(source.BiotaDatabaseLock);
            target.Biota.PropertiesTextureMap = textures?.ConvertAll(row => row.Clone());

            var palettes = source.Biota.PropertiesPalette.Clone(source.BiotaDatabaseLock);
            target.Biota.PropertiesPalette = palettes?.ConvertAll(row => row.Clone());

            var animParts = source.Biota.PropertiesAnimPart.Clone(source.BiotaDatabaseLock);
            target.Biota.PropertiesAnimPart = animParts?.ConvertAll(row => row.Clone());

            target.ChangesDetected = true;
        }

        public static void SetArmorProperties(WorldObject source, WorldObject target)
        {
            SetCommonProperties(source, target);

            // ensure armor/clothing that covers head/hands/feet are cross-compatible
            // for something like shirt/breastplate, this will still be be prevented with ClothingPriority / CoverageMask check
            // (Outerwear vs. Underwear)
            target.TargetType = ItemType.Armor | ItemType.Clothing;

            target.ClothingPriority = source.ClothingPriority;
            target.Dyable = source.Dyable;

            // If this source item is one of the icons that contains an icon overlay as part of it, we will stash that icon in the
            // IconOverlaySecondary slot (it is unused) to be applied on the next step.
            if (ArmorOverlayIcons.ContainsKey(source.WeenieClassId) && source.IconOverlayId.HasValue)
                target.SetProperty(PropertyDataId.IconOverlaySecondary, (uint)source.IconOverlayId);

            // ObjDescOverride.Clear()
        }

        /// <summary>
        /// Applies the weapon properties to an in-between tailoring item, ready to be applied to a new weapon.
        /// </summary>
        public static void SetWeaponProperties(WorldObject source, WorldObject target)
        {
            SetCommonProperties(source, target);

            target.TargetType = source.ItemType;

            target.HookType = source.HookType;
            target.HookPlacement = source.HookPlacement;

            // These values are all set just for verification purposes. Likely originally handled by unique WCID and recipe system.
            if (source is MeleeWeapon)
            {
                target.DefaultCombatStyle = source.DefaultCombatStyle;  // unused currently, keeping this around in case its needed..
                target.W_AttackType = source.W_AttackType;
                target.W_WeaponType = TailoringWeaponType.Resolve(source);   // worked out from the weapon when it has none
                target.WeaponSkill = source.WeaponSkill;
            }
            else if (source is MissileLauncher)
                target.DefaultCombatStyle = TailoringWeaponType.ResolveMissileStyle(source);

            target.W_DamageType = source.W_DamageType;
        }

        public static bool HasAvailableSpace(Player player, uint sourceWCID, uint targetWCID, uint resultWCID)
        {
            // ensure player has enough free inventory slots / container slots / available burden to mutate items
            var itemsToReceive = new ItemsToReceive(player);

            itemsToReceive.Remove(sourceWCID, 1);
            itemsToReceive.Remove(targetWCID, 1);
            itemsToReceive.Add(resultWCID, 1);

            if (itemsToReceive.PlayerExceedsLimits)
            {
                if (itemsToReceive.PlayerExceedsAvailableBurden)
                    player.Session.Network.EnqueueSend(new GameEventCommunicationTransientString(player.Session, "You are too encumbered to tailor that!"));
                else if (itemsToReceive.PlayerOutOfInventorySlots)
                    player.Session.Network.EnqueueSend(new GameEventCommunicationTransientString(player.Session, "You do not have enough pack space to tailor that!"));
                else if (itemsToReceive.PlayerOutOfContainerSlots)
                    player.Session.Network.EnqueueSend(new GameEventCommunicationTransientString(player.Session, "You do not have enough container slots to tailor that!"));

                return false;
            }

            return true;
        }

        public static void Finalize(Player player, WorldObject source, WorldObject target, WorldObject result)
        {
            player.TryConsumeFromInventoryWithNetworking(source, 1);
            player.TryConsumeFromInventoryWithNetworking(target, 1);

            // errors shouldn't be possible here, since the items were pre-validated, but just in case...
            if (!player.TryCreateInInventoryWithNetworking(result))
            {
                log.Error($"[TAILORING] Tailoring.Finalize({player.Name} (0x{player.Guid}), {source.Name} (0x{source.Guid}), {target.Name} (0x{target.Guid}), {result.Name}) - couldn't add {result.Name} ({result.Guid}) to player inventory after validation, this shouldn't happen!");
                result.Destroy();  // cleanup for guid manager
            }

            if (PropertyManager.GetBool("player_receive_immediate_save").Item)
                player.RushNextPlayerSave(5);

            player.SendUseDoneEvent();
        }

        /// <summary>
        /// Consumes the source weapon, and creates an intermediate tailoring kit
        /// to apply to the destination weapon
        /// </summary>
        public static void TailorWeapon(Player player, WorldObject source, WorldObject target)
        {
            //Console.WriteLine($"TailorWeapon({player.Name}, {source.Name}, {target.Name})");

            // ensure target is valid weapon
            if (!(target is MeleeWeapon) && !(target is MissileLauncher) && !(target is Caster))
            {
                player.SendUseDoneEvent(WeenieError.YouDoNotPassCraftingRequirements);
                return;
            }

            if (!HasAvailableSpace(player, source.WeenieClassId, target.WeenieClassId, DarkHeart))
            {
                player.SendUseDoneEvent(WeenieError.YouDoNotPassCraftingRequirements);
                return;
            }

            // create intermediate weapon tailoring kit
            var wo = WorldObjectFactory.CreateNewWorldObject(DarkHeart);
            SetWeaponProperties(target, wo);

            player.Session.Network.EnqueueSend(new GameMessageSystemChat("You tailor the appearance off the weapon.", ChatMessageType.Broadcast));

            Finalize(player, source, target, wo);
        }

        /// <summary>The three armor reduction tools, independent of which vendor/retail wcid supplies them.</summary>
        internal enum ReductionTool
        {
            Main,
            Lower,
            Middle,
        }

        /// <summary>Maps a RESOLVED (retail) kit wcid to its reduction tool, or null when it is not one.</summary>
        internal static ReductionTool? ToolForWcid(uint resolvedKitWcid)
        {
            switch (resolvedKitWcid)
            {
                case ArmorMainReductionTool: return ReductionTool.Main;
                case ArmorLowerReductionTool: return ReductionTool.Lower;
                case ArmorMiddleReductionTool: return ReductionTool.Middle;
                default: return null;
            }
        }

        /// <summary>
        /// The single decision of what a reduction tool does to an armor piece, shared by TailorReduceArmor
        /// (the in-game action) and the suit API (SuitItemProjector). PURE: it reads the target only and
        /// writes nothing. Returns the new ValidLocations and ClothingPriority, or null when the tool would
        /// be refused. Only those two properties are ever rewritten.
        /// Target-only eligibility: it must carry an item workmanship (loot-generated armor only), must not
        /// be Retained, and must not be society armor.
        /// </summary>
        internal static (EquipMask validLocations, CoverageMask clothingPriority)? ReductionResult(WorldObject target, ReductionTool tool)
        {
            if (target == null)
                return null;

            // Verify requirements - Can only reduce LootGen Armor
            if (target.ItemWorkmanship == null)
                return null;

            if (target.Retained || target.IsSocietyArmor)
                return null;

            var validLocations = target.ValidLocations ?? EquipMask.None;

            switch (tool)
            {
                case ReductionTool.Main:

                    if (validLocations.HasFlag(EquipMask.ChestArmor))
                        return (EquipMask.ChestArmor, CoverageMask.OuterwearChest);

                    if (validLocations.HasFlag(EquipMask.UpperArmArmor))
                        return (EquipMask.UpperArmArmor, CoverageMask.OuterwearUpperArms);

                    if (validLocations.HasFlag(EquipMask.AbdomenArmor))
                        return (EquipMask.AbdomenArmor, CoverageMask.OuterwearAbdomen);

                    return null;

                case ReductionTool.Lower:
                    // Can't reduce Chest Armor to anything but chest!
                    if (validLocations.HasFlag(EquipMask.ChestArmor))
                        return null;

                    if (validLocations.HasFlag(EquipMask.UpperArmArmor))
                        return (EquipMask.LowerArmArmor, CoverageMask.OuterwearLowerArms);

                    if (validLocations.HasFlag(EquipMask.UpperLegArmor))
                        return (EquipMask.LowerLegArmor, CoverageMask.OuterwearLowerLegs);

                    if (validLocations.HasFlag(EquipMask.LowerLegArmor | EquipMask.FootWear))
                        return (EquipMask.FootWear, CoverageMask.Feet);

                    return null;

                case ReductionTool.Middle:

                    if (validLocations.HasFlag(EquipMask.UpperLegArmor))
                        return (EquipMask.UpperLegArmor, CoverageMask.OuterwearUpperLegs);

                    return null;
            }

            return null;
        }

        /// <summary>
        /// Reduces the coverage for a piece of armor
        /// </summary>
        public static void TailorReduceArmor(Player player, WorldObject source, WorldObject target)
        {
            //Console.WriteLine($"TailorReduceArmor({player.Name}, {source.Name}, {target.Name})");

            // The decision (workmanship gate, retained / society refusals, and the per-tool branch) lives in
            // ReductionResult so the market's suit API reports exactly what this method does. The Retained and
            // society checks on the target are redundant here (VerifyUseRequirements already refused those,
            // with its own chat message, before DoTailoring ran); the player-dependent messaging and the
            // society check on the SOURCE tool stay in VerifyUseRequirements.
            var tool = ToolForWcid(ResolveKitWcid(source.WeenieClassId));
            var result = tool == null ? null : ReductionResult(target, tool.Value);

            if (result == null)
            {
                player.SendUseDoneEvent(WeenieError.YouDoNotPassCraftingRequirements);
                return;
            }

            var (newLocations, clothingPriority) = result.Value;

            player.UpdateProperty(target, PropertyInt.ValidLocations, (int)newLocations);

            player.Session.Network.EnqueueSend(new GameMessageSystemChat("You modify your armor.", ChatMessageType.Broadcast));
            
            player.UpdateProperty(target, PropertyInt.ClothingPriority, (int)clothingPriority);
            player.TryConsumeFromInventoryWithNetworking(source, 1);

            target.SaveBiotaToDatabase();

            player.SendUseDoneEvent();
        }

        /// <summary>
        /// Adjusts the layering priority for a piece of armor
        /// </summary>
        public static void TailorLayerArmor(Player player, WorldObject source, WorldObject target)
        {
            //Console.WriteLine($"TailorLayerArmor({player.Name}, {source.Name}, {target.Name})");

            var topLayer = ResolveKitWcid(source.WeenieClassId) == ArmorLayeringToolTop;
            player.UpdateProperty(target, PropertyBool.TopLayerPriority, topLayer);

            player.TryConsumeFromInventoryWithNetworking(source, 1);

            target.SaveBiotaToDatabase();

            player.SendUseDoneEvent();
        }

        /// <summary>
        /// Applies an intermediate tailoring kit to a destination piece of armor
        /// </summary>
        public static void ArmorApply(Player player, WorldObject source, WorldObject target)
        {
            //Console.WriteLine($"ArmorApply({player.Name}, {source.Name}, {target.Name})");

            // verify armor type
            if (source.ClothingPriority != target.ClothingPriority)
            {
                player.SendUseDoneEvent(WeenieError.YouDoNotPassCraftingRequirements);
                return;
            }

            player.Session.Network.EnqueueSend(new GameMessageSystemChat("You tailor the appearance onto a different piece of armor.", ChatMessageType.Broadcast));

            // update properties
            UpdateArmorProps(player, source, target);

            // Send UpdateObject, mostly for the client to register the new name.
            player.Session.Network.EnqueueSend(new GameMessageUpdateObject(target));

            player.TryConsumeFromInventoryWithNetworking(source, 1);

            target.SaveBiotaToDatabase();

            player.SendUseDoneEvent();
        }

        /// <summary>
        /// Whether a melee look kit fits a target: same damage type, same weapon type, and light to light, heavy to heavy and
        /// finesse to finesse (TailoringWeaponType.SkillsFit). A weapon without a type gets one from
        /// TailoringWeaponType. In the few cases where that fails, the weapon skill, combat style and attack type must match
        /// instead. None of these values are copied to the target, so the weapon fights as before. Internal for ACE.Server.Tests.
        /// </summary>
        internal static bool MeleeWeaponsMatch(WorldObject kit, WorldObject target)
        {
            if (kit.W_DamageType != target.W_DamageType)
                return false;

            if (!TailoringWeaponType.SkillsFit(kit.WeaponSkill, target.WeaponSkill))
                return false;

            var targetType = TailoringWeaponType.Resolve(target);

            if (kit.W_WeaponType != WeaponType.Undef && targetType != WeaponType.Undef)
                return kit.W_WeaponType == targetType;

            return kit.WeaponSkill == target.WeaponSkill && kit.DefaultCombatStyle == target.DefaultCombatStyle
                && kit.W_AttackType == target.W_AttackType;
        }

        /// <summary>
        /// The LongDesc a target ends with: the look's, except on a 'tough to master' weapon. WorldObject.IsMasterable reads
        /// that line from LongDesc, so replacing it would give the weapon the heritage bonus. Internal for ACE.Server.Tests.
        /// </summary>
        internal static string ResolveTailoredLongDesc(WorldObject kit, WorldObject target)
        {
            return target.IsMasterable ? kit.LongDesc : target.LongDesc;
        }

        /// <summary>
        /// Applies an intermediate tailoring kit to a destination weapon
        /// </summary>
        public static void WeaponApply(Player player, WorldObject source, WorldObject target)
        {
            //Console.WriteLine($"WeaponApply({player.Name}, {source.Name}, {target.Name})");

            // verify weapon type
            switch (source.TargetType)
            {
                case ItemType.MeleeWeapon:

                    if (!MeleeWeaponsMatch(source, target))
                    {
                        player.SendUseDoneEvent(WeenieError.YouDoNotPassCraftingRequirements);
                        return;
                    }
                    break;

                case ItemType.MissileWeapon:

                    if (source.DefaultCombatStyle != TailoringWeaponType.ResolveMissileStyle(target) ||
                        source.W_DamageType != DamageType.Undef && source.W_DamageType != target.W_DamageType)
                    {
                        player.SendUseDoneEvent(WeenieError.YouDoNotPassCraftingRequirements);
                        return;
                    }
                    break;

                case ItemType.Caster:

                    if (source.W_DamageType != DamageType.Undef && source.W_DamageType != target.W_DamageType)
                    {
                        player.SendUseDoneEvent(WeenieError.YouDoNotPassCraftingRequirements);
                        return;
                    }
                    break;

                default:
                    player.SendUseDoneEvent(WeenieError.YouDoNotPassCraftingRequirements);
                    return;
            }

            player.Session.Network.EnqueueSend(new GameMessageSystemChat("You tailor the appearance onto a different weapon.", ChatMessageType.Broadcast));

            // Update all of the relevant properties
            UpdateWeaponProps(player, source, target);

            // Send UpdateObject, mostly for the client to register the new name.
            player.Session.Network.EnqueueSend(new GameMessageUpdateObject(target));

            player.TryConsumeFromInventoryWithNetworking(source, 1);

            target.SaveBiotaToDatabase();

            player.SendUseDoneEvent();
        }

        public static void UpdateCommonProps(Player player, WorldObject source, WorldObject target)
        {
            player.UpdateProperty(target, PropertyInt.PaletteTemplate, source.PaletteTemplate);
            //player.UpdateProperty(target, PropertyInt.UiEffects, (int?)source.UiEffects);
            if (source.MaterialType.HasValue)
                player.UpdateProperty(target, PropertyInt.MaterialType, (int?)source.MaterialType);

            player.UpdateProperty(target, PropertyFloat.DefaultScale, source.ObjScale);

            player.UpdateProperty(target, PropertyFloat.Shade, source.Shade);
            player.UpdateProperty(target, PropertyFloat.DyeShellShade, source.DyeShellShade);
            player.UpdateProperty(target, PropertyFloat.Shade2, source.Shade2);
            player.UpdateProperty(target, PropertyFloat.Shade3, source.Shade3);
            player.UpdateProperty(target, PropertyFloat.Shade4, source.Shade4);

            player.UpdateProperty(target, PropertyBool.LightsStatus, source.LightsStatus);
            player.UpdateProperty(target, PropertyFloat.Translucency, source.Translucency);

            player.UpdateProperty(target, PropertyDataId.Setup, source.SetupTableId);
            player.UpdateProperty(target, PropertyDataId.ClothingBase, source.ClothingBase);
            player.UpdateProperty(target, PropertyDataId.PaletteBase, source.PaletteBaseId);

            player.UpdateProperty(target, PropertyString.Name, source.Name);
            player.UpdateProperty(target, PropertyString.LongDesc, ResolveTailoredLongDesc(source, target));

            player.UpdateProperty(target, PropertyBool.IgnoreCloIcons, source.IgnoreCloIcons);
            player.UpdateProperty(target, PropertyDataId.Icon, source.IconId);

            // See SetCommonProperties for why these two are carried and why the script is assigned
            // directly. Rows are not client-visible properties, so nothing needs sending for them
            // here: both callers (ArmorApply / WeaponApply) follow this with a GameMessageUpdateObject,
            // whose SerializeModelData re-runs CalculateObjDesc and picks the new rows up. The target
            // is inventory-only by construction - VerifyUseRequirements looks it up with
            // SearchLocations.MyInventory alone - so no wearer's ObjDesc can be stale as a result.
            CopyObjDescRows(source, target);

            // Fork-allocated strings the client has no notion of: set directly, never through
            // Player.UpdateProperty, for the same reason as VisualEffectScript just below. The
            // GameMessageUpdateObject both callers send next re-runs CalculateObjDesc.
            CopyWornModelProperties(source, target);

            // A prestige look binds the piece it lands on (and a normal look clears the prestige flag); see BindPrestigeTarget.
            // GameMessageUpdateObject does not carry Attuned or Bonded, so both are sent here as property updates, like the
            // neighbouring lines. 9076 is a fork id the client has no notion of, so it is never sent.
            var newlyBound = BindPrestigeTarget(source, target);

            if (source.GetProperty(PropertyBool.PvpPrestigeGated) == true)
            {
                player.UpdateProperty(target, PropertyInt.Attuned, target.GetProperty(PropertyInt.Attuned));
                player.UpdateProperty(target, PropertyInt.Bonded, target.GetProperty(PropertyInt.Bonded));
            }

            if (newlyBound)
                player.Session.Network.EnqueueSend(new GameMessageSystemChat(PrestigeBindMessage, ChatMessageType.Broadcast));

            // The target keeps its own earned quality aura; the kit's script only wins when it is a look-owned
            // (non-tier) effect. See ResolveTailoredScript.
            var scriptBefore = target.VisualEffectScript;
            target.VisualEffectScript = ResolveTailoredScript(source, target);

            // Only on an actual change, and deliberately a Forget rather than a send. The item is in
            // the pack right now, where the client knows it but does not draw it; sending there
            // attaches the script to nothing AND spends the one send that equipping later depends on.
            // Clearing the record instead means the effect arrives when the piece is first worn.
            // This mirrors WeaponModManager.ResetAuraForRebuild, which documents the same trap.
            if (target.VisualEffectScript != scriptBefore)
                VisualEffectManager.Forget(player.Session, target);
        }

        public static void UpdateArmorProps(Player player, WorldObject source, WorldObject target)
        {
            UpdateCommonProps(player, source, target);

            player.UpdateProperty(target, PropertyBool.Dyable, source.Dyable);

            // If the item we are replacing is one of our preset icons with an overlay, we need to remove it.
            if (ArmorOverlayIcons.ContainsKey(target.WeenieClassId))
                player.UpdateProperty(target, PropertyDataId.IconOverlay, null);

            // If the source item has an icon stashed in the Secondary Overlay, it's because we put it there!
            // Apply this overlay if the target does not already have one.
            if (source.GetProperty(PropertyDataId.IconOverlaySecondary).HasValue && !target.IconOverlayId.HasValue)
                player.UpdateProperty(target, PropertyDataId.IconOverlay, source.GetProperty(PropertyDataId.IconOverlaySecondary));

            // ObjDescOverride.Clear()
        }

        public static void UpdateWeaponProps(Player player, WorldObject source, WorldObject target)
        {
            UpdateCommonProps(player, source, target);

            player.UpdateProperty(target, PropertyInt.HookType, source.HookType);
            player.UpdateProperty(target, PropertyInt.HookPlacement, source.HookPlacement);
        }

        public static uint? GetArmorWCID(EquipMask validLocations)
        {
            switch (validLocations)
            {
                case EquipMask.HeadWear:
                    return Heaume;
                case EquipMask.HandWear:
                    return PlatemailGauntlets;
                case EquipMask.FootWear:
                case EquipMask.FootWear | EquipMask.LowerLegWear:
                    return LeatherBoots;
                case EquipMask.ChestArmor:
                    return LeatherVest;
                case EquipMask.AbdomenArmor:
                    return YoroiGirth;
                case EquipMask.UpperArmArmor:
                    return YoroiPauldrons;
                case EquipMask.LowerArmArmor:
                    return CeldonSleeves;
                case EquipMask.UpperLegArmor:
                    return YoroiGreaves;
                case EquipMask.LowerLegArmor:
                    return YoroiLeggings;
            }

            if (validLocations.HasFlag(EquipMask.ChestArmor) || validLocations.HasFlag(EquipMask.UpperArmArmor))
                return WingedCoat;
            if (validLocations.HasFlag(EquipMask.AbdomenArmor) || validLocations.HasFlag(EquipMask.UpperLegArmor))
                return AmuliLeggings;

            if (validLocations.HasFlag(EquipMask.Armor) || validLocations == EquipMask.Cloak || validLocations == EquipMask.Shield ||
                validLocations.HasFlag(EquipMask.ChestWear) || validLocations.HasFlag(EquipMask.AbdomenWear))
                return Tentacles;

            return null;
        }

        // intermediates
        public const uint LeatherVest = 42403;
        public const uint WingedCoat = 42405;
        public const uint PlatemailGauntlets = 42407;
        public const uint YoroiGirth = 42409;
        public const uint YoroiGreaves = 42411;
        public const uint Heaume = 42414;
        public const uint YoroiLeggings = 42416;
        public const uint AmuliLeggings = 42417;
        public const uint YoroiPauldrons = 42418;
        public const uint CeldonSleeves = 42421;
        public const uint LeatherBoots = 42422;
        public const uint Tentacles = 44863;
        public const uint DarkHeart = 51451;

        /// <summary>
        /// Returns TRUE if the input wcid is a kit that only moves a look: the armor and weapon tailoring kits
        /// (vendor clones included) and the intermediates they create. FALSE for the reduction and layering tools,
        /// which change the item itself. TinkerLock lets these through the TinkerLocked and Drift Atlan rules.
        /// </summary>
        public static bool IsLookKit(uint wcid)
        {
            switch (ResolveKitWcid(wcid))
            {
                case ArmorMainReductionTool:
                case ArmorLowerReductionTool:
                case ArmorMiddleReductionTool:
                case ArmorLayeringToolTop:
                case ArmorLayeringToolBottom:

                    return false;

                default:

                    return IsTailoringKit(wcid);
            }
        }

        /// <summary>
        /// Returns TRUE if the input wcid is a tailoring kit
        /// </summary>
        public static bool IsTailoringKit(uint wcid)
        {
            // ...
            switch (ResolveKitWcid(wcid))
            {
                case ArmorTailoringKit:
                case WeaponTailoringKit:
                case ArmorMainReductionTool:
                case ArmorLowerReductionTool:
                case ArmorMiddleReductionTool:
                case ArmorLayeringToolTop:
                case ArmorLayeringToolBottom:
                case Heaume:
                case PlatemailGauntlets:
                case LeatherBoots:
                case LeatherVest:
                case YoroiGirth:
                case YoroiPauldrons:
                case CeldonSleeves:
                case YoroiGreaves:
                case YoroiLeggings:
                case AmuliLeggings:
                case WingedCoat:
                case Tentacles:
                case DarkHeart:

                    return true;

                default:

                    return false;
            }
        }
    }
}
