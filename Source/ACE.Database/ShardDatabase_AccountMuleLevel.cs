using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.EntityFrameworkCore;

using ACE.Common.Extensions;
using ACE.Database.Models.Shard;

namespace ACE.Database
{
    /// <summary>Which stat a mule leaderboard ranks by: a kill counter, or the mule level. Append new members; existing values are stable.</summary>
    public enum MuleBoard
    {
        MonsterKills,
        DuelKills,
        Level,
    }

    /// <summary>
    /// Fighting Mules - the account_mule_level table
    /// (Docs/MuleVendor/2026-12-17-fighting-mules-design.md).
    ///
    /// An index operation, not a biota operation, so like ShardDatabase_AccountMuleForm it deliberately
    /// does not run through SerializedShardDatabase's worker thread. The caller serializes per store.
    ///
    /// NOTHING in this file may open a user-initiated EF transaction. ShardDbContext.OnConfiguring
    /// enables EnableRetryOnFailure and MySqlRetryingExecutionStrategy refuses one outright. Every
    /// statement here is a single LINQ read or a single ExecuteSqlRaw, each its own implicit
    /// transaction.
    ///
    /// READ FAILURE CONTRACT. Reads return a two-channel answer: Ok=true with an empty list is the
    /// ordinary state of an account that has never levelled a mule, while Ok=false means the read
    /// FAILED and must be logged and never cached as "no progress".
    /// </summary>
    public partial class ShardDatabase
    {
        /// <summary>
        /// Writes one (account, form) row with ABSOLUTE values, creating it if absent. A single
        /// INSERT ... ON DUPLICATE KEY UPDATE against the composite PRIMARY KEY, atomic at the row.
        /// </summary>
        private const string UpsertAccountMuleLevelSql =
            "INSERT INTO `account_mule_level` (`account_Id`, `form_Wcid`, `level`, `total_Xp`, `monster_Kills`, `duel_Kills`, " +
            "`last_Character_Guid`, `last_Character_Name`, `updated_Unix_Time`) " +
            "VALUES ({0}, {1}, {2}, {3}, {4}, {5}, {6}, {7}, {8}) " +
            "ON DUPLICATE KEY UPDATE `level` = VALUES(`level`), `total_Xp` = VALUES(`total_Xp`), " +
            "`monster_Kills` = VALUES(`monster_Kills`), `duel_Kills` = VALUES(`duel_Kills`), " +
            "`last_Character_Guid` = VALUES(`last_Character_Guid`), `last_Character_Name` = VALUES(`last_Character_Name`), " +
            "`updated_Unix_Time` = VALUES(`updated_Unix_Time`)";

        /// <summary>
        /// Every form row for one account. <c>(true, empty)</c> when the account has none;
        /// <c>(false, null)</c> when the READ FAILED.
        /// </summary>
        public (bool Ok, List<AccountMuleLevel> Rows) GetAccountMuleLevels(uint accountId)
        {
            try
            {
                using (var context = new ShardDbContext())
                {
                    context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;

                    var rows = context.AccountMuleLevel
                        .Where(r => r.AccountId == accountId)
                        .OrderBy(r => r.FormWcid)
                        .ToList();

                    return (true, rows);
                }
            }
            catch (Exception ex)
            {
                log.Error($"[MULELEVEL] GetAccountMuleLevels failed for account {accountId}: {ex.GetFullMessage()}");
                return (false, null);
            }
        }

        /// <summary>
        /// Saves or replaces one (account, form) row with the absolute values given. Returns false if
        /// the write failed, in which case the caller must keep its in-memory progress dirty and retry.
        /// </summary>
        public bool UpsertAccountMuleLevel(AccountMuleLevel row)
        {
            if (row == null)
            {
                log.Error("[MULELEVEL] UpsertAccountMuleLevel called with a null row.");
                return false;
            }

            try
            {
                using (var context = new ShardDbContext())
                {
                    context.Database.ExecuteSqlRaw(
                        UpsertAccountMuleLevelSql,
                        row.AccountId,
                        row.FormWcid,
                        row.Level,
                        row.TotalXp,
                        row.MonsterKills,
                        row.DuelKills,
                        row.LastCharacterGuid,
                        row.LastCharacterName ?? string.Empty,
                        row.UpdatedUnixTime);
                }

                return true;
            }
            catch (Exception ex)
            {
                log.Error($"[MULELEVEL] UpsertAccountMuleLevel failed for account {row.AccountId}, wcid {row.FormWcid}: {ex.GetFullMessage()}");
                return false;
            }
        }

        /// <summary>
        /// The top rows by the chosen board: rows whose counter (or Level, for MuleBoard.Level) is 0 are excluded, ordered by the
        /// counter descending (Level: then TotalXp descending) then account_Id ascending (and form_Wcid ascending, so the order is total),
        /// at most <paramref name="limit"/> rows. Rows are per (account, form), so an account with
        /// several forms can appear more than once; callers that want one line per account collapse it.
        /// <c>(false, null)</c> when the READ FAILED.
        /// </summary>
        public (bool Ok, List<AccountMuleLevel> Rows) GetTopAccountMuleLevels(MuleBoard board, int limit)
        {
            try
            {
                if (limit <= 0)
                    return (true, new List<AccountMuleLevel>());

                using (var context = new ShardDbContext())
                {
                    context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;

                    IQueryable<AccountMuleLevel> query;

                    switch (board)
                    {
                        case MuleBoard.MonsterKills:
                            query = context.AccountMuleLevel
                                .Where(r => r.MonsterKills > 0)
                                .OrderByDescending(r => r.MonsterKills);
                            break;
                        case MuleBoard.DuelKills:
                            query = context.AccountMuleLevel
                                .Where(r => r.DuelKills > 0)
                                .OrderByDescending(r => r.DuelKills);
                            break;
                        case MuleBoard.Level:
                            query = context.AccountMuleLevel
                                .Where(r => r.Level > 0)
                                .OrderByDescending(r => r.Level)
                                .ThenByDescending(r => r.TotalXp);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(board), board, "unknown MuleBoard");
                    }

                    var rows = ((IOrderedQueryable<AccountMuleLevel>)query)
                        .ThenBy(r => r.AccountId)
                        .ThenBy(r => r.FormWcid)
                        .Take(limit)
                        .ToList();

                    return (true, rows);
                }
            }
            catch (Exception ex)
            {
                log.Error($"[MULELEVEL] GetTopAccountMuleLevels({board}, {limit}) failed: {ex.GetFullMessage()}");
                return (false, null);
            }
        }
    }
}
