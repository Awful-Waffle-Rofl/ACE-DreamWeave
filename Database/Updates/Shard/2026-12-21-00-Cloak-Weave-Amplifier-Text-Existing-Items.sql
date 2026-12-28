/* Cloak Weave Amplifier gem text (owner approval 2026-12-21). The amplifier now makes a Shroud of Darkness proc last
   longer instead of cutting deeper, and Content/sql/weenies/1007901 carries new Use (PropertyString 14) and LongDesc
   (PropertyString 16) text. A gem a player already holds was persisted as a biota with its own copy of those strings, so
   it keeps the old text until a row is written here. The server never recomposes them.

   Targets: biotas of wcid 1007901 whose Use or LongDesc equals the text the weenie carried before this change. A string
   with any other wording is left alone.

   A gem collapsed into the account vault's counted ledger (account_vault_stack) has no biota and no stored strings; it
   is rebuilt from the weenie when withdrawn, so it needs nothing here. A gem held as its own biota, in the vault or
   anywhere else, is covered by these two statements.

   Idempotent: each statement selects on the exact old text, which no migrated row carries, so a second run changes
   nothing.

   Applies at the next server boot on the new image; do NOT apply it to a live shard, because a running server's saves
   would write the old rows back. Ship the image and the weenie content together. */

/* 1. Use */
UPDATE `biota_properties_string` s
INNER JOIN `biota` b ON b.`id` = s.`object_Id`
SET s.`value` = 'Use on a cloak to amplify its proc by 100% to 200%. Shroud of Darkness lasts longer instead of growing stronger.'
WHERE b.`weenie_Class_Id` = 1007901
  AND s.`type` = 14
  AND s.`value` = 'Use on a cloak to strengthen its proc by 100% to 200%.';

/* 2. LongDesc */
UPDATE `biota_properties_string` s
INNER JOIN `biota` b ON b.`id` = s.`object_Id`
SET s.`value` = 'Use on a cloak to amplify its proc by 100% to 200%. Shroud of Darkness lasts longer instead of growing stronger. Applying it is an imbue: it requires trained Item Tinkering, succeeds 33% of the time (38% with the imbue augmentation), and a failure destroys the cloak. A cloak can hold only one Weave Amplifier.'
WHERE b.`weenie_Class_Id` = 1007901
  AND s.`type` = 16
  AND s.`value` = 'Use on a cloak to strengthen its proc by 100% to 200%. Applying it is an imbue: it requires trained Item Tinkering, succeeds 33% of the time (38% with the imbue augmentation), and a failure destroys the cloak. A cloak can hold only one Weave Amplifier.';
