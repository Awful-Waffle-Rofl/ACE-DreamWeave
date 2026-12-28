/* Meridian jewelry becomes compatible with Ivory salvage (owner-approved Discord triage 2026-12-16, suggestion thread
   1557833934631608430). Content/sql/weenies/1001100..1001105 now carry PropertyBool 99 (Ivoryable) = true, and
   RecipeManager_New refuses Ivory (21055) and Rare Eternal Ivory (30092) on a target without it. These pieces are not
   TinkerLocked and carry no ModSalvageAllowMask, so TinkerLock has nothing to admit; Ivoryable alone is the gate (the same
   shape #2568 used for the Drift Rynthid weapons, minus the TinkerLock rules). A piece a player already holds was persisted
   as a biota with its own property rows, and the shard loads a biota's properties from ace_shard, so it keeps no Ivoryable
   row until one is written here.

   Targets: every biota of the six Meridian jewelry wcids: 1001100 Sigil of the Six, 1001101 Bulwark Signet, 1001102
   Warder's Band, 1001103 Ring of the Line, 1001104 Collar of Seven Arts, 1001105 Keystone.

   Only inserts where no row of type 99 exists, so an existing value (including an explicit 0) is never overwritten.
   Idempotent: after the first run every target has a type 99 row, so a second run inserts nothing.

   Applies at the next server boot on the new image; do NOT apply it to a live shard, because a running server's saves
   would write the old rows back. Ship the image and the weenie content together. */

INSERT INTO `biota_properties_bool` (`object_Id`, `type`, `value`)
SELECT b.`id`, 99, b'1'
FROM `biota` b
WHERE b.`weenie_Class_Id` IN (1001100, 1001101, 1001102, 1001103, 1001104, 1001105)
  AND NOT EXISTS (SELECT 1 FROM `biota_properties_bool` iv WHERE iv.`object_Id` = b.`id` AND iv.`type` = 99);
