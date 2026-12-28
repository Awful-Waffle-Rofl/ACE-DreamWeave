/* Six retail weapons deal Fire damage (DamageType, PropertyInt 45 = 16) but carried the wrong UiEffects
   (PropertyInt 18), which makes the DreamWeave web client light them as the wrong element (owner ruling
   2026-12-04):
     wcids 23656, 23657, 23658, 23659 (Fire Throwing Club): UiEffects 128 (Frost) -> 32 (Fire)
     wcids 23706, 23707 (Fire Tachi):                       UiEffects 64 (Lightning) -> 32 (Fire)

   The same PR changes the weenie templates through Content/sql/patches/fire_weapon_uieffects.sql, which fixes
   every item created FROM NOW ON. An existing item was persisted as a biota with its own copy of the template's
   property rows (a biota is built from a full copy of the weenie's rows,
   Source/ACE.Entity/Adapter/WeenieConverter.cs:33-34), and the shard loads a biota's properties from ace_shard,
   not from ace_world. So every such weapon a player already owns keeps the old UiEffects until the row is
   written here.

   Only a row that still carries the exact old template value is rewritten, so a UiEffects changed by a player
   or by code is never touched.

   Idempotent with no ledger beyond the filename the updater already records: after the first run no row
   matches the old value, so a second run changes nothing.

   Applies at the next server boot on the new image; do NOT apply it to a live shard, because a running server's
   saves would write the old rows back. Ship the image and the weenie content together. */

UPDATE `biota_properties_int` bi INNER JOIN `biota` b ON b.`id` = bi.`object_Id`
SET bi.`value` = 32
WHERE bi.`type` = 18 AND b.`weenie_Class_Id` IN (23656, 23657, 23658, 23659) AND bi.`value` = 128;

UPDATE `biota_properties_int` bi INNER JOIN `biota` b ON b.`id` = bi.`object_Id`
SET bi.`value` = 32
WHERE bi.`type` = 18 AND b.`weenie_Class_Id` IN (23706, 23707) AND bi.`value` = 64;
