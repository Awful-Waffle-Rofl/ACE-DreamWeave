/* Beast Effigy needs 50 kills instead of 100 (owner request 2026-12-18). Content/sql/weenies/1003152 and the pre-filled
   1003154, 1003155, 1003156 and 1003903 now carry MaxStructure (PropertyInt 91) = 50. The server reads the kill target off
   the token's own MaxStructure (MuleFormToken.GetMaxStructure), and a token a player already holds was persisted as a
   biota with its own property rows, so it keeps MaxStructure 100 until a row is written here.

   Targets: every biota of the five effigy wcids whose MaxStructure row is still 100.

   The token's Name (PropertyString 1) and LongDesc (PropertyString 16) are stored on the biota and rewritten only on
   attune and on a kill (Gem.HandleMuleFormTokenUseOnTarget, Player.ApplyMuleFormTokenCreatureDeath). Nothing recomposes
   them on read (AppraiseInfo only appends the mule level line for the examiner), so a held token would keep saying
   "37 of 100 slain" and "blow on 100 of its kind" until its next kill. This script therefore rewrites the strings too,
   with the same text MuleFormToken.ComposeLongDesc / ComposeName produce:
     - unattuned (no MuleFormWcid 9059 row), or filling and still under 50: only the two "100" phrases become "50";
     - filling at 50 or more (it is complete now): LongDesc becomes "Attuned to <donor>. Complete. Use in the Marketplace to
       change the look of your /mule." and Name becomes "<base> of the <donor>" (the donor name is read back out of the
       stored LongDesc, between "Attuned to " and the ". <n> of 100 slain." status);
     - already complete (pre-filled or finished): the strings already say "Complete" with no count, so they are untouched.
   The completion chat line ("has taken all it will hold") is not replayed for a token this script completes.

   Then Structure becomes LEAST(Structure, 50) and MaxStructure becomes 50. The string statements run first because they
   key on the old Structure and MaxStructure = 100.

   Idempotent: every statement selects on MaxStructure = 100 or on text that only a not-yet-migrated row carries; after the
   first run no target row has MaxStructure 100 and none carries the old phrases, so a second run changes nothing.

   Applies at the next server boot on the new image; do NOT apply it to a live shard, because a running server's saves
   would write the old rows back. Ship the image and the weenie content together. */

/* 1a. Filling tokens that are now complete (attuned, Structure 50..99): rename first, while the LongDesc still holds the
   donor name. These are two statements because a multi-table UPDATE does not guarantee the order of its assignments. */
UPDATE `biota_properties_string` nm
INNER JOIN `biota` b ON b.`id` = nm.`object_Id`
INNER JOIN `biota_properties_int` mx ON mx.`object_Id` = b.`id` AND mx.`type` = 91
INNER JOIN `biota_properties_int` st ON st.`object_Id` = b.`id` AND st.`type` = 92
INNER JOIN `biota_properties_string` ld ON ld.`object_Id` = b.`id` AND ld.`type` = 16
SET nm.`value` = CONCAT(SUBSTRING_INDEX(nm.`value`, ' (', 1), ' of the ',
                        SUBSTRING(ld.`value`, 12, LOCATE(CONCAT('. ', st.`value`, ' of 100 slain.'), ld.`value`) - 12))
WHERE b.`weenie_Class_Id` IN (1003152, 1003154, 1003155, 1003156, 1003903)
  AND nm.`type` = 1
  AND mx.`value` = 100
  AND st.`value` BETWEEN 50 AND 99
  AND ld.`value` LIKE 'Attuned to %'
  AND LOCATE(CONCAT('. ', st.`value`, ' of 100 slain.'), ld.`value`) > 12
  AND nm.`value` LIKE '% (%)';

/* 1b. The same tokens' LongDesc becomes the completed text. */
UPDATE `biota_properties_string` ld
INNER JOIN `biota` b ON b.`id` = ld.`object_Id`
INNER JOIN `biota_properties_int` mx ON mx.`object_Id` = b.`id` AND mx.`type` = 91
INNER JOIN `biota_properties_int` st ON st.`object_Id` = b.`id` AND st.`type` = 92
SET ld.`value` = CONCAT('Attuned to ',
                        SUBSTRING(ld.`value`, 12, LOCATE(CONCAT('. ', st.`value`, ' of 100 slain.'), ld.`value`) - 12),
                        '. Complete. Use in the Marketplace to change the look of your /mule.')
WHERE b.`weenie_Class_Id` IN (1003152, 1003154, 1003155, 1003156, 1003903)
  AND ld.`type` = 16
  AND mx.`value` = 100
  AND st.`value` BETWEEN 50 AND 99
  AND ld.`value` LIKE 'Attuned to %'
  AND LOCATE(CONCAT('. ', st.`value`, ' of 100 slain.'), ld.`value`) > 12;

/* 2. Every other token still carrying the old count in its LongDesc (unattuned, or filling under 50). Joined on Structure so a token whose
   stored text disagrees with its Structure (50 or more) is never half-rewritten here and then completed by step 3. */
UPDATE `biota_properties_string` ld
INNER JOIN `biota` b ON b.`id` = ld.`object_Id`
INNER JOIN `biota_properties_int` mx ON mx.`object_Id` = b.`id` AND mx.`type` = 91
LEFT JOIN `biota_properties_int` st ON st.`object_Id` = b.`id` AND st.`type` = 92
SET ld.`value` = REPLACE(REPLACE(ld.`value`, ' of 100 slain.', ' of 50 slain.'),
                         'Strike the killing blow on 100 of ', 'Strike the killing blow on 50 of ')
WHERE b.`weenie_Class_Id` IN (1003152, 1003154, 1003155, 1003156, 1003903)
  AND ld.`type` = 16
  AND mx.`value` = 100
  AND (st.`value` IS NULL OR st.`value` < 50)
  AND (ld.`value` LIKE '% of 100 slain.%' OR ld.`value` LIKE '%Strike the killing blow on 100 of %');

/* 3. Cap the kill count at the new target, then lower the target. */
UPDATE `biota_properties_int` st
INNER JOIN `biota` b ON b.`id` = st.`object_Id`
INNER JOIN `biota_properties_int` mx ON mx.`object_Id` = b.`id` AND mx.`type` = 91
SET st.`value` = LEAST(st.`value`, 50)
WHERE b.`weenie_Class_Id` IN (1003152, 1003154, 1003155, 1003156, 1003903)
  AND st.`type` = 92
  AND mx.`value` = 100;

UPDATE `biota_properties_int` mx
INNER JOIN `biota` b ON b.`id` = mx.`object_Id`
SET mx.`value` = 50
WHERE b.`weenie_Class_Id` IN (1003152, 1003154, 1003155, 1003156, 1003903)
  AND mx.`type` = 91
  AND mx.`value` = 100;
