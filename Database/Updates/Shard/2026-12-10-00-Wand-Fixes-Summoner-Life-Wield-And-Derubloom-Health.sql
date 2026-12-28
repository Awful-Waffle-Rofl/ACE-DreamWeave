/* Two wand fixes (owner rulings 2026-12-10) reach items players already hold.

   1. Rynthid Tentacle Summoner Wand (wcid 1008804, also after a Drift Rynthid Stone, which keeps the wcid): WieldSkillType (PropertyInt 159) 34 War Magic
      becomes 33 Life Magic, and ElementalDamageMod (PropertyFloat 152) 1.0 becomes 1.16, the value of the War 51989 and Nether-attuned 51991 Rynthid Tentacle wands.
   2. Derubloom Wand (wcids 53331 and 53333): DamageType (PropertyInt 45) 64 Electric becomes 128 Health.

   The same PR changes the weenie templates (Content/sql/weenies/1008804, Content/sql/patches/derubloom_wand_health.sql), which fixes every item created FROM
   NOW ON. An existing item was persisted as a biota with its own copy of the template's property rows (a biota is built from a full copy of the weenie's rows,
   Source/ACE.Entity/Adapter/WeenieConverter.cs:33-34), and the shard loads a biota's properties from ace_shard, not from ace_world. So every wand a player
   already owns keeps the old rows until they are rewritten here.

   Never overwrites a value it did not put there: each row is rewritten only where it still holds exactly the old value (34, 1, 64). A summoner wand whose
   ElementalDamageMod was raised by a loot mutation or tinkering is no longer exactly 1 and keeps its value.

   Idempotent with no ledger beyond the filename the updater already records: after the first run no row matches the old value, so a second run changes
   nothing.

   Applies at the next server boot on the new image; do NOT apply it to a live shard, because a running server's saves would write the old rows back. Ship
   the image and the weenie content together. */

UPDATE `biota_properties_int` bi INNER JOIN `biota` b ON b.`id` = bi.`object_Id`
SET bi.`value` = 33
WHERE bi.`type` = 159 AND b.`weenie_Class_Id` = 1008804 AND bi.`value` = 34;

UPDATE `biota_properties_float` bf INNER JOIN `biota` b ON b.`id` = bf.`object_Id`
SET bf.`value` = 1.16
WHERE bf.`type` = 152 AND b.`weenie_Class_Id` = 1008804 AND bf.`value` = 1;

UPDATE `biota_properties_int` bi INNER JOIN `biota` b ON b.`id` = bi.`object_Id`
SET bi.`value` = 128
WHERE bi.`type` = 45 AND b.`weenie_Class_Id` IN (53331, 53333) AND bi.`value` = 64;
