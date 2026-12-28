/* Drift Atlan weapons become masterable (owner decision 2026-12-17). The shipped weenies
   Content/sql/weenies/1007403..1007426 (Atlan swords, maces, axes, two handed swords, bows, wands) and 1007429..1007432
   (Isparian crossbows) no longer carry the LongDesc "This weapon seems tough to master.", which is the string
   WorldObject.IsMasterable keys on to withhold the universal-mastery +5 damage rating. A piece a player already holds was
   persisted as a biota with its own LongDesc row (PropertyString 16), and the shard loads a biota's properties from
   ace_shard, so it keeps the sentence until it is removed here.

   Targets: every biota of wcids 1007403..1007426 and 1007429..1007432 (the Isparian wands 1007427 and 1007428 never carried the
   sentence and are not listed).

   Idempotent: it only touches a LongDesc row that still contains the sentence. A row that is exactly the sentence (every Drift
   Atlan weapon was shipped with just that line) is deleted; a row with other text around it keeps that text and loses only
   the sentence. After the first run no target holds the sentence, so a second run changes nothing.

   Applies at the next server boot on the new image; do NOT apply it to a live shard, because a running server's saves
   would write the old rows back. Ship the image and the weenie content together. */

DELETE s
FROM `biota_properties_string` s
JOIN `biota` b ON b.`id` = s.`object_Id`
WHERE b.`weenie_Class_Id` IN (1007403, 1007404, 1007405, 1007406, 1007407, 1007408, 1007409, 1007410, 1007411, 1007412, 1007413, 1007414, 1007415, 1007416, 1007417, 1007418, 1007419, 1007420, 1007421, 1007422, 1007423, 1007424, 1007425, 1007426, 1007429, 1007430, 1007431, 1007432)
  AND s.`type` = 16
  AND s.`value` = 'This weapon seems tough to master.';

UPDATE `biota_properties_string` s
JOIN `biota` b ON b.`id` = s.`object_Id`
SET s.`value` = TRIM(REPLACE(s.`value`, 'This weapon seems tough to master.', ''))
WHERE b.`weenie_Class_Id` IN (1007403, 1007404, 1007405, 1007406, 1007407, 1007408, 1007409, 1007410, 1007411, 1007412, 1007413, 1007414, 1007415, 1007416, 1007417, 1007418, 1007419, 1007420, 1007421, 1007422, 1007423, 1007424, 1007425, 1007426, 1007429, 1007430, 1007431, 1007432)
  AND s.`type` = 16
  AND s.`value` LIKE '%This weapon seems tough to master.%';
