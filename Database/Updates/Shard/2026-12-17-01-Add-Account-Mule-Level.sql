/* Fighting Mules - the account_mule_level table.
 *
 * Owned by Docs/MuleVendor/2026-12-17-fighting-mules-design.md. One row per (ACCOUNT, mule FORM)
 * recording how far that account's fighting mule has levelled while wearing that form: its level,
 * total experience, and the two kill counters the leaderboards rank by. The default form (no earned
 * look) uses form_Wcid 1003150.
 *
 * The primary key is the composite (account_Id, form_Wcid) with no surrogate id and no
 * AUTO_INCREMENT: the pair IS the identity of the row. Writes are a single
 * INSERT ... ON DUPLICATE KEY UPDATE carrying ABSOLUTE values, so the row is replaced atomically
 * and no read-modify-write is needed at the database.
 *
 * `level` carries a plain index because the leaderboards and the capacity bonus both ask for the
 * highest level per account.
 *
 * `last_Character_Guid` and `last_Character_Name` are SNAPSHOTS taken at write time, so a
 * leaderboard can show who last levelled the mule without a join. Nothing keys on them.
 *
 * No FK to `character` or `account`, deliberate and load-bearing, following account_mule_form and
 * the account_vault* tables: earned mule levels must survive the character that last wrote the
 * row being deleted, and the leaderboards must not lose an account's standing when that happens.
 *
 * `updated_Unix_Time` is a double holding seconds since the Unix epoch, matching ACE's own biota
 * timestamps. It is written explicitly by the server and carries no default.
 *
 * Column casing intentionally matches ACE's existing shard tables (e.g. `biota_Id`).
 *
 * Idempotent: safe to re-run. Shard updates are tracked by FILENAME against
 * DatabaseSetupScripts/Updates/Shard/applied_updates.txt, with no ledger table, which is exactly why
 * re-runnability is mandatory rather than polite.
 *
 * Apply via the server boot patcher (AutoApplyDatabaseUpdates) - the only path that runs
 * Database/Updates/*.
 */

CREATE TABLE IF NOT EXISTS `account_mule_level` (
  `account_Id`            int unsigned    NOT NULL,
  `form_Wcid`             int unsigned    NOT NULL COMMENT 'Mule form this progress belongs to; 1003150 is the default form',
  `level`                 int             NOT NULL COMMENT 'Current mule level on this form',
  `total_Xp`              bigint unsigned NOT NULL COMMENT 'Total experience earned by the mule on this form',
  `monster_Kills`         int unsigned    NOT NULL COMMENT 'Monster kills credited to the mule on this form. Leaderboard counter',
  `duel_Kills`            int unsigned    NOT NULL COMMENT 'Duel kills credited to the mule on this form. Leaderboard counter',
  `last_Character_Guid`   int unsigned    NOT NULL COMMENT 'Snapshot of the character that last wrote the row. Display only, no FK',
  `last_Character_Name`   varchar(255)    NOT NULL COMMENT 'Snapshot of that character name at write time. Display only',
  `updated_Unix_Time`     double          NOT NULL COMMENT 'Seconds since the Unix epoch, written explicitly by the server',
  PRIMARY KEY (`account_Id`, `form_Wcid`),
  KEY `idx_account_mule_level_level` (`level`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COMMENT='Per-account, per-form mule level progress. No FK to character by design';
