/* Drift Rynthid weapons become compatible with Ivory salvage (owner ask 2026-12-06). Content/sql/recipes/DriftRynthidStone.sql
   now sets PropertyBool 99 (Ivoryable) = true on the weapon when the Drift Rynthid Stone converts it, and TinkerLock
   (Source/ACE.Server/Entity/TinkerLock.cs, IvoryAdmits) admits an Ivory source on a Drift weapon only when the target carries
   Ivoryable. A weapon a player already converted was persisted as a biota with its own property rows, and the shard loads a
   biota's properties from ace_shard, so it keeps no Ivoryable row until one is written here.

   Targets: every biota that carries PropertyBool 9080 (DriftAtlanWeapon) = 1 AND is one of the 10 Rynthid target wcids
   (retail 51965 51966 51967 51968 51988 51989 51990 51991, fork 1005168 and 1008804). The 9080 filter keeps unconverted
   Rynthid weapons and the Drift Atlan weapons (which already ship Ivoryable) out of it.

   Only inserts where no row of type 99 exists, so an existing value (including an explicit 0, e.g. a weapon already Ivoried)
   is never overwritten. Idempotent: after the first run every target has a type 99 row, so a second run inserts nothing.

   Applies at the next server boot on the new image; do NOT apply it to a live shard, because a running server's saves
   would write the old rows back. Ship the image and the recipe content together. */

INSERT INTO `biota_properties_bool` (`object_Id`, `type`, `value`)
SELECT b.`id`, 99, b'1'
FROM `biota` b
INNER JOIN `biota_properties_bool` drift ON drift.`object_Id` = b.`id` AND drift.`type` = 9080 AND drift.`value` = b'1'
WHERE b.`weenie_Class_Id` IN (51965, 51966, 51967, 51968, 51988, 51989, 51990, 51991, 1005168, 1008804)
  AND NOT EXISTS (SELECT 1 FROM `biota_properties_bool` iv WHERE iv.`object_Id` = b.`id` AND iv.`type` = 99);
