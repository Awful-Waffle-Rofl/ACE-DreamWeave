using System;
using System.Collections.Generic;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.WorldObjects;

namespace ACE.Server.WebCharacterSelect
{
    /// <summary>
    /// Picks and orders the in-hand items that go into PropertyString.WebHeldSnapshot. Pure apart from the item
    /// reads: it takes the equipped items and a way to get each one's ObjDesc, so tests need no Player.
    /// </summary>
    public static class WebHeldSelection
    {
        /// <summary>
        /// The hand slots, selected by CurrentWieldedLocation (the slot an item is wielded in), never by whether it is
        /// currently parented: ammo is only parented in missile combat mode and is not a hand slot here, so it never
        /// appears; worn armor and clothing are in the look already.
        /// </summary>
        private const EquipMask HandSlots = EquipMask.MeleeWeapon | EquipMask.Held | EquipMask.TwoHanded | EquipMask.Shield | EquipMask.MissileWeapon;

        /// <summary>Held items ordered by loc ascending, then setup id (ties: placement, then guid). Loc and placement come from <see cref="Creature.GetPlacementLocation"/>.</summary>
        public static List<WebHeldSource> Select(IEnumerable<WorldObject> equipped, Func<WorldObject, ObjDesc> objDescOf)
        {
            var result = new List<WebHeldSource>();

            if (equipped == null || objDescOf == null)
                return result;

            foreach (var item in equipped)
            {
                if (item == null)
                    continue;

                var slot = (EquipMask)(item.CurrentWieldedLocation ?? 0);

                // A single hand slot only: a multi-bit location is armor or clothing, not a held item.
                if (slot == 0 || (slot & HandSlots) != slot || (((uint)slot) & ((uint)slot - 1)) != 0)
                    continue;

                Creature.GetPlacementLocation(item, slot, out var placement, out var parentLocation);

                result.Add(new WebHeldSource
                {
                    Loc = (uint)parentLocation,
                    Placement = (uint)placement,
                    SetupId = item.SetupTableId,
                    Scale = item.ObjScale,
                    Guid = item.Guid.Full,
                    ObjDesc = objDescOf(item),
                });
            }

            // List.Sort is unstable and the input is a Dictionary's values, so every tie is broken down to the guid.
            result.Sort((a, b) =>
            {
                if (a.Loc != b.Loc) return a.Loc.CompareTo(b.Loc);
                if (a.SetupId != b.SetupId) return a.SetupId.CompareTo(b.SetupId);
                if (a.Placement != b.Placement) return a.Placement.CompareTo(b.Placement);
                return a.Guid.CompareTo(b.Guid);
            });

            return result;
        }
    }
}
