/* The eleven Encounter Lures (wcids 1008700-1008710) were typed ItemType 4096 (SpellComponents) so the Raw
   Fragment's TargetType 0x1010 would let the client target them. The retail client crashes on login for any
   held item with ItemType bit 0x1000 whose wcid is not a known spell component (ComponentTracker::AddComponent
   @ 00586a20), so lures are now ItemType 128 (Misc) and the 17 Raw Fragment weenies target 0x1090
   (SpellComponents | Misc | Creature) = 4240, keeping retail spell components loadable.

   The same PR changes the weenie templates under Content/sql/weenies, which fixes every item created FROM NOW ON.
   A biota carries its own copy of the template's property rows, and the shard loads those from ace_shard, so
   every lure and fragment a player already owns keeps the old value until the row is written here:
     PropertyInt 1  (ItemType):   4096 -> 128   for lure wcids 1008700-1008710
     PropertyInt 94 (TargetType): 4112 -> 4240  for Raw Fragment wcids (17, listed below)

   Only a row that still carries the exact old value is rewritten. Idempotent: after the first run no row
   matches the old value.

   Applies at the next server boot on the new image; do NOT apply it to a live shard, because a running server's
   saves would write the old rows back. Ship the image and the weenie content together. */

UPDATE `biota_properties_int` bi INNER JOIN `biota` b ON b.`id` = bi.`object_Id`
SET bi.`value` = 128
WHERE bi.`type` = 1 AND b.`weenie_Class_Id` BETWEEN 1008700 AND 1008710 AND bi.`value` = 4096;

UPDATE `biota_properties_int` bi INNER JOIN `biota` b ON b.`id` = bi.`object_Id`
SET bi.`value` = 4240
WHERE bi.`type` = 94 AND b.`weenie_Class_Id` IN (1003615, 1003616, 1003617, 1003618, 1003619, 1003620, 1003621, 1003622, 1003623, 1003624, 1003626, 1003627, 1003628, 1003629, 1003630, 1003631, 1003632) AND bi.`value` = 4112;
