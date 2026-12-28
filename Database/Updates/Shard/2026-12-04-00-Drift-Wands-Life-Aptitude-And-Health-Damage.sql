/* Two Rynthid wand fixes (owner feedback 2026-12-04) reach items players already hold.

   1. Drift Rynthid Tentacle Summoner Wand (wcid 1008804): spell 6075 Legendary War Magic Aptitude becomes 6060 Legendary Life Magic Aptitude.
   2. Life-attuned Rynthid Tentacle Wand (wcid 51990): DamageType (PropertyInt 45) 16 Fire becomes 128 Health.

   The same PR changes the weenie templates (Content/sql/weenies/1008804, Content/sql/patches/drift_life_attuned_wand_health.sql), which fixes every
   item created FROM NOW ON. An existing item was persisted as a biota with its own copy of the template's property rows (a biota is built from a full
   copy of the weenie's rows, Source/ACE.Entity/Adapter/WeenieConverter.cs:33-34), and the shard loads a biota's properties from ace_shard, not
   from ace_world. So every wand a player already owns keeps the old rows until they are rewritten here. The Drift Rynthid Stone transforms a wand in
   place and keeps its wcid, so stoned wands are matched by the same weenie_Class_Id filters.

   Never overwrites a value it did not put there: the damage type is rewritten only where it is still exactly 16, and the spell only where the biota
   has 6075 and does not already have 6060 (a spell_book row is unique per biota and spell, so a swap onto an existing 6060 would collide; the guard is a self-join anti-join, not a subquery on the target table).

   Idempotent with no ledger beyond the filename the updater already records: after the first run no row matches the old value, so a second run
   changes nothing.

   A wand that is WORN when this runs loses its 6075 buff here and gains no 6060 until it is re-wielded: re-wield the wand after the update to gain 6060.

   Applies at the next server boot on the new image; do NOT apply it to a live shard, because a running server's saves would write the old rows
   back. Ship the image and the weenie content together. */

UPDATE `biota_properties_spell_book` sb
INNER JOIN `biota` b ON b.`id` = sb.`object_Id`
LEFT JOIN `biota_properties_spell_book` ex ON ex.`object_Id` = sb.`object_Id` AND ex.`spell` = 6060
SET sb.`spell` = 6060
WHERE b.`weenie_Class_Id` = 1008804 AND sb.`spell` = 6075 AND ex.`object_Id` IS NULL;

/* A wand worn through the update: the wield-time buff lives in the wielder's enchantment registry with the wand as caster, not in the wand's own
   spell book, so the swap above does not touch it. The login audit (Player_Spells.AuditItemSpells, Player_Networking.cs:187) only removes item
   enchantments whose item is no longer equipped; it neither drops 6075 for a still-equipped wand nor applies 6060. So the stale 6075 buff is deleted
   here, and the wielder re-wields the wand after the update to gain 6060. Idempotent: after the first run no 6075 row has a 1008804 caster. */
DELETE er FROM `biota_properties_enchantment_registry` er
INNER JOIN `biota` c ON c.`id` = er.`caster_Object_Id`
WHERE er.`spell_Id` = 6075 AND er.`duration` = -1 AND c.`weenie_Class_Id` = 1008804;

UPDATE `biota_properties_int` bi INNER JOIN `biota` b ON b.`id` = bi.`object_Id`
SET bi.`value` = 128
WHERE bi.`type` = 45 AND b.`weenie_Class_Id` = 51990 AND bi.`value` = 16;
