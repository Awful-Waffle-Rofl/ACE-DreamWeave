/* The 16 fork rare weapons become tailorable: Olthoi Voidclaw (1007600), the Hive Stinger/Nether/Ichor
   Batons (1007603-1007605) and the twelve Harbinger weapons (1008269-1008280). Their ModSalvageAllowMask
   (PropertyInt 9095) goes from 3 (Tourmaline, Amethyst) to 11 (adds Tailoring, bit 8).
   The same PR changes the weenie templates in Content/sql/weenies, which fixes every weapon created
   FROM NOW ON, but a weapon that already exists was persisted as a biota with its own copy of the
   property rows, and TinkerLock reads the mask from the item's own biota only, so existing weapons
   would keep refusing tailoring kits until the row is written here.

   The mask is a bit field, so the statement ORs bit 8 into an existing row (keeping the other bits)
   and inserts the template's value 11 where no row exists. The primary key of `biota_properties_int`
   is (object_Id, type), which is what ON DUPLICATE KEY keys on. A second run ORs the same bit again and
   changes nothing, so it is idempotent with no ledger beyond the filename the updater records.
   Same shape as 2026-11-21-03-Harbinger-Arm-Guard-Tailoring-Existing-Items.sql.

   Applies at the next server boot on the new image; do NOT apply it to a live shard, because a running
   server's saves would overwrite it. Ship the image and the weenie content together (deploy all prod),
   or dispatch the content deploy immediately after the image boot; until both land, existing and
   newly created weapons disagree. */

INSERT INTO `biota_properties_int` (`object_Id`, `type`, `value`)
SELECT b.`id`, 9095, 11 FROM `biota` b
WHERE b.`weenie_Class_Id` IN (1007600, 1007603, 1007604, 1007605, 1008269, 1008270, 1008271, 1008272, 1008273, 1008274, 1008275, 1008276, 1008277, 1008278, 1008279, 1008280)
ON DUPLICATE KEY UPDATE `value` = `value` | 8;
