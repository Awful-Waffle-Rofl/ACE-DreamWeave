using Microsoft.EntityFrameworkCore;

namespace ACE.Database.Models.Shard
{
    // Fighting Mules: the account_mule_level table created by
    // Database/Updates/Shard/2026-12-17-01-Add-Account-Mule-Level.sql.
    //
    // Hand-written partial rather than Scaffold-DbContext output, following AccountMuleFormPartial.cs.

    /// <summary>
    /// One account's mule progress on one form, keyed by (account_Id, form_Wcid). The default form
    /// (no earned look) uses form_Wcid 1003150, and so does the Bokrok Lugian look: an older row under
    /// form_Wcid 35132 is folded into it when read (MuleLevelStore.MergeForms). Writes carry absolute
    /// values; the row is replaced by an upsert, never incremented at the database.
    /// </summary>
    public partial class AccountMuleLevel
    {
        public uint AccountId { get; set; }

        public uint FormWcid { get; set; }

        public int Level { get; set; }

        public ulong TotalXp { get; set; }

        public uint MonsterKills { get; set; }

        public uint DuelKills { get; set; }

        /// <summary>Snapshot of the character that last wrote the row. Display only, no FK.</summary>
        public uint LastCharacterGuid { get; set; }

        /// <summary>Snapshot of that character's name at write time. Display only.</summary>
        public string LastCharacterName { get; set; }

        /// <summary>Seconds since the Unix epoch. Written explicitly; the column carries no default.</summary>
        public double UpdatedUnixTime { get; set; }
    }

    public partial class ShardDbContext
    {
        public virtual DbSet<AccountMuleLevel> AccountMuleLevel { get; set; }

        internal static void ConfigureAccountMuleLevel(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<AccountMuleLevel>(entity =>
            {
                entity.ToTable("account_mule_level");
                entity.HasKey(e => new { e.AccountId, e.FormWcid });

                entity.HasIndex(e => e.Level, "idx_account_mule_level_level");

                // ValueGeneratedNever on both key parts: the caller supplies them and the table has
                // no AUTO_INCREMENT; an inferred store-generated key would be omitted from an INSERT.
                entity.Property(e => e.AccountId).HasColumnName("account_Id").ValueGeneratedNever();
                entity.Property(e => e.FormWcid).HasColumnName("form_Wcid").ValueGeneratedNever();
                entity.Property(e => e.Level).HasColumnName("level");
                entity.Property(e => e.TotalXp).HasColumnName("total_Xp");
                entity.Property(e => e.MonsterKills).HasColumnName("monster_Kills");
                entity.Property(e => e.DuelKills).HasColumnName("duel_Kills");
                entity.Property(e => e.LastCharacterGuid).HasColumnName("last_Character_Guid");
                entity.Property(e => e.LastCharacterName).HasColumnName("last_Character_Name").HasMaxLength(255);
                entity.Property(e => e.UpdatedUnixTime).HasColumnName("updated_Unix_Time");
            });
        }
    }
}
