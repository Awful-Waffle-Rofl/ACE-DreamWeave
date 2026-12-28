using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

using MySqlConnector;

using log4net;

using ACE.Common;

namespace ACE.Server.Managers.Analytics
{
    /// <summary>
    /// Thin MySqlConnector data layer for the ace_analytics database. Deliberately not EF/scaffolded:
    /// this DB is new and its writes are simple bulk inserts, so a self-contained connector keeps
    /// analytics fully isolated from the shard DB path. All work runs on the AnalyticsManager worker
    /// thread (never a sim thread).
    /// </summary>
    internal static class AnalyticsDatabase
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        private static string connectionString;

        public readonly struct RosterRow
        {
            public readonly uint CharacterId;
            public readonly string Name;
            public readonly int Level;
            public readonly int Landblock;

            public RosterRow(uint characterId, string name, int level, int landblock)
            {
                CharacterId = characterId;
                Name = name;
                Level = level;
                Landblock = landblock;
            }
        }

        public readonly struct RateRow
        {
            public readonly uint CharacterId;
            public readonly string Name;
            public readonly long Xp;
            public readonly long Lum;

            public RateRow(uint characterId, string name, long xp, long lum)
            {
                CharacterId = characterId;
                Name = name;
                Xp = xp;
                Lum = lum;
            }
        }

        /// <summary>
        /// One banked-pyreal balance for one character at one flush. Rows are CHANGE-ONLY - the producer
        /// emits one only when the balance moved since that character's previous snapshot - so a reader
        /// carries the last value forward across the gaps. See ace_analytics.sql.
        /// </summary>
        public readonly struct BankSnapshotRow
        {
            public readonly uint CharacterId;
            public readonly string Name;
            public readonly uint AccountId;
            public readonly int Level;
            public readonly long BankedPyreals;

            public BankSnapshotRow(uint characterId, string name, uint accountId, int level, long bankedPyreals)
            {
                CharacterId = characterId;
                Name = name;
                AccountId = accountId;
                Level = level;
                BankedPyreals = bankedPyreals;
            }
        }

        /// <summary>Matches item_flow_event.kind VARCHAR(8) in ace_analytics.sql. Keep in sync.</summary>
        internal const int ItemFlowKindMaxLength = 8;

        /// <summary>Matches currency_flow_event.kind VARCHAR(16) in ace_analytics.sql. Keep in sync.</summary>
        internal const int CurrencyFlowKindMaxLength = 16;

        public sealed class ItemFlowRow
        {
            public DateTime Ts;
            public string Kind;
            public uint FromId;
            public string FromName;
            public uint ToId;
            public string ToName;
            public bool ToIsPlayer;
            public uint ItemWcid;
            public string ItemName;
            public int StackSize;
            public long Value;
        }

        public sealed class ChatRow
        {
            public DateTime Ts;
            public uint CharacterId;
            public string Name;
            public string Channel;
            public int Landblock;
            public string Message;
        }

        public sealed class CurrencyFlowRow
        {
            public DateTime Ts;
            public string Kind;
            public uint FromId;
            public string FromName;
            public uint ToId;
            public string ToName;
            public string Currency;
            public long Amount;
        }

        /// <summary>One gem modifier on one finished run (child of <see cref="DungeonRunRow"/>).</summary>
        public sealed class DungeonRunModifierRow
        {
            public string ModifierId;
            public double Magnitude;
        }

        /// <summary>
        /// One aggregated placement outcome for one finished run (child of <see cref="DungeonRunRow"/>).
        /// Aggregated on the (Reason, Wcid, Role) triple by ThreadDungeonRun's ledger, so
        /// <see cref="Attempts"/> is a count of ATTEMPTS and can exceed the number of plan entries involved.
        /// </summary>
        public sealed class DungeonRunPlacementRow
        {
            /// <summary>"plan" or "place" - part of the aggregation key, see ace_analytics.sql.</summary>
            public string Phase;

            public string Reason;
            public bool IsFailure;
            public bool EntryPlaced;
            public bool Credited;
            public uint Wcid;
            public string Role;
            public int Attempts;
        }

        /// <summary>
        /// One character's participation in one finished run (child of <see cref="DungeonRunRow"/>).
        /// A solo run writes exactly one of these (the owner); a group run writes one per roster
        /// member. See ace_analytics.sql for what each column means.
        /// </summary>
        public sealed class DungeonRunParticipantRow
        {
            public uint CharacterId;
            public string Name;
            public bool IsOwner;
            public int LevelStart;
            public int LevelEnd;
            public bool Entered;
            public int SecondsInside;
            public long XpGained;
            public long LumGained;
            public int PilesReceived;
            public int PilesForfeited;
            public bool SurveyFiled;
            public bool KeyGranted;
        }

        /// <summary>
        /// The group scaling snapshot for one finished GROUP run (child of <see cref="DungeonRunRow"/>).
        /// Null for a solo run - no row is written. See ace_analytics.sql for what each column means.
        /// </summary>
        public sealed class DungeonRunGroupRow
        {
            public int RosterSize;
            public double Effort;
            public double CountMult;
            public double CountMultTarget;
            public double HealthMult;
            public int DamageRatingBonus;
            public double RewardBonus;
            public double ShareTotal;
        }

        /// <summary>
        /// The Encounter Lure one run carried (child of <see cref="DungeonRunRow"/>). Null for an unlured run - no row
        /// is written. See ace_analytics.sql for what each column means.
        /// </summary>
        public sealed class DungeonRunLureRow
        {
            public uint LureWcid;
            public string LureKind;
            public bool Taut;
            public string Outcome;
            public string PlacedRow;
            public string PlacedKind;
            public bool? PlacedTaut;
            public string Reason;
            public int PrizeRollsPaid;

            /// <summary>Promissory Notes refunded to the owner's bank for this Lure; null when no refund was made.</summary>
            public int? RefundedNotes;
        }

        /// <summary>
        /// The plan-time facts one run's population actually drew (child of <see cref="DungeonRunRow"/>,
        /// 1:1 - exactly one of these per run, always). Every field except <see cref="Source"/> and
        /// <see cref="PlanBuilt"/> is nullable: NULL whenever <see cref="PlanBuilt"/> is false (the run's
        /// population threw before a plan was ever built), never a sentinel. See ace_analytics.sql.
        /// </summary>
        public sealed class DungeonRunDetailRow
        {
            /// <summary>'live' (written by the running server) or 'log' (written by the backfill tool).</summary>
            public string Source;

            public bool PlanBuilt;
            public double? ClearedSecs;
            public string FamilyId;
            public int? TrashPlanned;
            public int? ElitePlanned;
            public int? EntriesPlanned;
            public int? UpliftedPlanned;
            public int? NaturalBandLow;
            public int? EffectiveBandLow;
            public int? BossLevel;
            public bool? BossNormalize;
            public double? BossHealthBase;
            public uint? PoolMaxBase;
            public double? HealthMultiplier;
            public double? BossHealthMultiplier;
            public double? HealthCurveTarget;
            public double? HealthNormalizeRatio;
            public uint? TrashHealthFloor;
            public int? BandStandardSamples;
            public int? DamageRating;
            public int? CritRating;
            public int? CritDamageRating;
            public int? DamageResistRating;
            public int? BossDamageRating;
            public int? BossDamageResistRating;
            public double? RunSpeedMult;
            public double? IgnoreShield;

            /// <summary>The plan's real 0-1 hollow intensity. See DungeonRunPlanRecord.HollowIntensity.</summary>
            public double? HollowIntensity;

            public bool? StripCombatTraits;
            public double? XpMultiplier;
            public double? BossXpMultiplier;
            public double? LumMultiplier;
            public double? XpScale;
            public double? LumScale;
            public int? LootTier;
            public double? LootQuantityMult;
        }

        /// <summary>
        /// One finished Thread run, carrying its own child rows. Every value is captured by the
        /// producer (ThreadDungeonManager.EndRun) before this object is queued: it holds no run, no
        /// WorldObject and no live collection, so the writer thread can serialise it long after the run is
        /// gone. See ace_analytics.sql for what each column means.
        /// </summary>
        public sealed class DungeonRunRow
        {
            public uint RunId;

            /// <summary>
            /// Groups the runs one gem USE produced; 32 hex characters. COUNT(DISTINCT start_group) is what
            /// players did, COUNT(*) is what the server tried. See ace_analytics.sql.
            /// </summary>
            public string StartGroup;

            public DateTime StartedUtc;
            public DateTime EndedUtc;
            public double DurationSecs;
            public string EndState;
            public string EndReason;
            public bool Entered;
            public uint CharacterId;
            public string Name;

            /// <summary>The owner's level when the run OPENED. The unbiased one; see ace_analytics.sql.</summary>
            public int CharLevelStart;

            /// <summary>The owner's level at end time.</summary>
            public int CharLevel;

            public string DungeonId;
            public int GemLevel;
            public int Tier;
            public string Family;
            public int Instability;
            public int Presses;

            /// <summary>The gem's rng seed: the reproduction key for this exact population. See ace_analytics.sql.</summary>
            public int Seed;

            /// <summary>RESERVED for the gem-reroll design, no writer, always 0. See ace_analytics.sql.</summary>
            public int StartAttempts;

            /// <summary>One-shot latch: did the run ever get as far as building a plan and enqueueing placement.</summary>
            public bool PopulateReached;

            /// <summary>
            /// Milliseconds population took, or NULL when it never completed. Written as DBNull, never as a
            /// sentinel, so it drops out of AVG and percentile queries by itself.
            /// </summary>
            public int? PopulateMs;

            public int Planned;
            public int Spawned;
            public int Killed;
            public int ClearTarget;
            public uint BossWcidIntended;
            public uint BossWcidPlaced;
            public bool BossKilled;
            public double BossHealthRatio;
            public bool BossHealthClamped;
            public bool SurveyFiled;
            public int CreditedKills;
            public long XpGained;
            public long LumGained;

            public IReadOnlyList<DungeonRunModifierRow> Modifiers = new List<DungeonRunModifierRow>();
            public IReadOnlyList<DungeonRunPlacementRow> Placements = new List<DungeonRunPlacementRow>();

            /// <summary>Never null. One row for solo (the owner), N rows for a group run.</summary>
            public List<DungeonRunParticipantRow> Participants = new List<DungeonRunParticipantRow>();

            /// <summary>Null for a solo run - dungeon_run_group gets no row in that case.</summary>
            public DungeonRunGroupRow Group;

            /// <summary>Null for an unlured run - dungeon_run_lure gets no row in that case.</summary>
            public DungeonRunLureRow Lure;

            /// <summary>1:1 with this row - never null. See <see cref="DungeonRunDetailRow"/>.</summary>
            public DungeonRunDetailRow Detail;
        }

        /// <summary>Matches knot_event.kind VARCHAR(16) in ace_analytics.sql. Keep in sync.</summary>
        internal const int KnotKindMaxLength = 16;

        /// <summary>Matches knot_event.result VARCHAR(16) in ace_analytics.sql. Keep in sync.</summary>
        internal const int KnotResultMaxLength = 16;

        /// <summary>Matches knot_event.source VARCHAR(8) in ace_analytics.sql. Keep in sync.</summary>
        internal const int KnotSourceMaxLength = 8;

        /// <summary>Matches knot_event.name VARCHAR(64) in ace_analytics.sql. Keep in sync.</summary>
        internal const int KnotNameMaxLength = 64;

        /// <summary>Matches knot_event.pinnacle_key VARCHAR(32) in ace_analytics.sql. Keep in sync.</summary>
        internal const int KnotPinnacleKeyMaxLength = 32;

        /// <summary>Matches knot_event.fiber_levels VARCHAR(96) in ace_analytics.sql. Keep in sync.</summary>
        internal const int KnotFiberLevelsMaxLength = 96;

        /// <summary>Matches knot_event.reason VARCHAR(64) in ace_analytics.sql. Keep in sync.</summary>
        internal const int KnotReasonMaxLength = 64;

        /// <summary>Matches knot_event.dungeon_id VARCHAR(16) in ace_analytics.sql. Keep in sync.</summary>
        internal const int KnotDungeonIdMaxLength = 16;

        /// <summary>Matches knot_event.start_group and attempt_id CHAR(32) in ace_analytics.sql. Keep in sync.</summary>
        internal const int KnotGroupIdMaxLength = 32;

        /// <summary>
        /// One Knot-economy event (a roll, weave, bind, copy opening, entry, attempt end or Knot consumed).
        /// Every value is captured by the producer (KnotTelemetry) before this object is queued: it holds no
        /// WorldObject, Player or live collection, so the writer thread can serialise it long after the event.
        /// Nullable members are written as DBNull - NULL means not applicable, never 0. See ace_analytics.sql.
        /// </summary>
        public sealed class KnotEventRow
        {
            public DateTime TsUtc;
            public string Kind;
            public string Result;

            /// <summary>'live' (the running server) or 'log' (the backfill script).</summary>
            public string Source = "live";

            public uint CharacterId;
            public string Name;
            public uint AccountId;
            public int? CharLevel;
            public int? KnotLevel;
            public int Qty = 1;
            public uint? KnotGuid;
            public uint? ItemGuid;
            public string PinnacleKey;
            public int? EntriesLeft;
            public int? EntriesMax;
            public int? MissesBefore;
            public int? MissesAfter;
            public int? EnabledPinnacles;
            public string FiberLevels;
            public int? PhaseReached;
            public int? PhaseCount;
            public bool? Charged;
            public double? DurationSecs;
            public string Reason;
            public string DungeonId;
            public uint? InstanceId;
            public string StartGroup;
            public string AttemptId;
        }

        /// <summary>Matches trial_run.run_key / trial_uuid / trial_event.run_key CHAR(32) in ace_analytics.sql. Keep in sync.</summary>
        internal const int TrialKeyMaxLength = 32;

        /// <summary>Matches trial_run.scenario_hash, archetype_checksum and state_digest CHAR(64). Keep in sync.</summary>
        internal const int TrialHashMaxLength = 64;

        /// <summary>Matches trial_run.scenario_id, archetype_id and driver VARCHAR(64). Keep in sync.</summary>
        internal const int TrialIdMaxLength = 64;

        /// <summary>Matches trial_run.dungeon_id VARCHAR(32). Keep in sync.</summary>
        internal const int TrialDungeonIdMaxLength = 32;

        /// <summary>Matches trial_run.family VARCHAR(32). Keep in sync.</summary>
        internal const int TrialFamilyMaxLength = 32;

        /// <summary>Matches trial_run.mods_json VARCHAR(1024). Keep in sync.</summary>
        internal const int TrialModsJsonMaxLength = 1024;

        /// <summary>Matches trial_run.end_state VARCHAR(8). Keep in sync.</summary>
        internal const int TrialEndStateMaxLength = 8;

        /// <summary>Matches trial_event.kind VARCHAR(12). Keep in sync.</summary>
        internal const int TrialEventKindMaxLength = 12;

        /// <summary>Matches trial_event.dir VARCHAR(3). Keep in sync.</summary>
        internal const int TrialEventDirMaxLength = 3;

        /// <summary>Matches trial_event.actor_role and combat_type VARCHAR(8). Keep in sync.</summary>
        internal const int TrialEventRoleMaxLength = 8;

        /// <summary>Matches trial_event.damage_type VARCHAR(16). Keep in sync.</summary>
        internal const int TrialEventDamageTypeMaxLength = 16;

        /// <summary>Matches trial_event.pred_json VARCHAR(1024). Keep in sync.</summary>
        internal const int TrialEventPredJsonMaxLength = 1024;

        /// <summary>
        /// One Balance Trials run (one rep of one character). Every value is captured by the recorder before this
        /// object is queued: it holds no live object. Nullable members are written as DBNull - NULL means not
        /// applicable or not measurable, never 0. See ace_analytics.sql.
        /// </summary>
        public sealed class TrialRunRow
        {
            public string RunKey;
            public string TrialUuid;
            public int Rep;
            public string ScenarioId;
            public string ScenarioHash;
            public string ArchetypeId;
            public string ArchetypeChecksum;
            public string StateDigest;
            public bool DigestDrift;
            public string Driver;
            public int ClientCount;
            public uint CharacterId;
            public int CharLevel;
            public int GemLevel;
            public int? GemLevelPressed;
            public int Tier;
            public string DungeonId;
            public string Family;
            public int Seed;
            public string ModsJson;
            public DateTime StartedUtc;
            public DateTime EndedUtc;
            public string EndState;
            public double EngagedSecs;
            public double IdleSecs;
            public double? TtkTrashAvg;
            public double? TtkEliteAvg;
            public double? TtkBoss;
            public int KillsTrash;
            public int KillsElite;
            public bool BossKilled;
            public int Deaths;
            public long DmgDealt;
            public long DmgTaken;
            public int HitsOut;
            public int MissesOut;
            public int ResistedOut;
            public int HitsIn;
            public int EvadedIn;
            public int ResistedIn;
            public long XpEarned;
            public long LumEarned;
            public double? XpPerHour;
            public double? LumPerHour;
            public double? XpPerEngagedHour;
            public double? LumPerEngagedHour;
            public double XpMultiplier;
            public double BossXpMultiplier;
            public double LumMultiplier;
            public double? HpLowPct;
            public double? StamLowPct;
            public double? ManaLowPct;
            public int ConsumablesUsed;
            public int AbilityProcs;
            public double? PredPlayerHitsToKillBoss;
            public double? PredBossHitsToKillPlayer;
            public double? PredBossHitChance;
        }

        /// <summary>
        /// One Balance Trials combat or economy event. Same capture rules as <see cref="TrialRunRow"/>. Tied to its
        /// run by <see cref="RunKey"/>, minted in memory (no auto-increment id exists when it is queued).
        /// </summary>
        public sealed class TrialEventRow
        {
            public string RunKey;
            public int TMs;
            public string Kind;
            public string Dir;
            public uint? ActorWcid;
            public uint? TargetWcid;
            public string ActorRole;
            public string DamageType;
            public long? Amount;
            public bool? Crit;
            public string CombatType;
            public uint? SpellId;
            public uint? ItemWcid;
            public string PredJson;
            public long? Xp;
            public long? Lum;
        }

        /// <summary>Matches player_death_event.name and killer_name VARCHAR(64) in ace_analytics.sql. Keep in sync.</summary>
        internal const int DeathNameMaxLength = 64;

        /// <summary>Matches player_death_event.attack_kind VARCHAR(8). Keep in sync.</summary>
        internal const int DeathAttackKindMaxLength = 8;

        /// <summary>Matches player_death_event.damage_type VARCHAR(32). Keep in sync.</summary>
        internal const int DeathDamageTypeMaxLength = 32;

        /// <summary>Matches player_death_event.element VARCHAR(8). Keep in sync.</summary>
        internal const int DeathElementMaxLength = 8;

        /// <summary>Matches player_death_event.thread_start_group CHAR(32). Keep in sync.</summary>
        internal const int DeathStartGroupMaxLength = 32;

        /// <summary>Matches player_death_event.thread_dungeon_id VARCHAR(32). Keep in sync.</summary>
        internal const int DeathDungeonIdMaxLength = 32;

        /// <summary>Matches player_death_event.message VARCHAR(512). Keep in sync.</summary>
        internal const int DeathMessageMaxLength = 512;

        /// <summary>
        /// One player death (player_death_event). Built by DeathTelemetry from the killing DamageHistoryEntry and the dying
        /// player before this object is queued: it holds no live object. Nullable members are written as DBNull - NULL means
        /// not known or not applicable, never 0. See ace_analytics.sql.
        /// </summary>
        public sealed class PlayerDeathRow
        {
            public DateTime TsUtc;
            public uint CharacterId;
            public string Name;
            public int? Level;
            public int Landblock;
            public uint? InstanceId;
            public uint MaxHealth;
            public bool KillingBlowKnown;
            public uint? Thrown;
            public uint? HealthBefore;
            public string AttackKind;
            public string DamageType;
            public bool? IsCritical;
            public uint? SpellId;
            public uint? KillerGuid;
            public uint? KillerWcid;
            public string KillerName;
            public int? KillerLevel;
            public bool? KillerIsPlayer;
            public string Element;
            public bool? HadVulnerability;
            public uint? VulnerabilitySpellId;
            public bool? HadImperil;
            public uint? ImperilSpellId;
            public bool? HadElementProtection;
            public uint? ElementProtectionSpellId;
            public bool? HadArmorSelf;
            public uint? ArmorSelfSpellId;
            public float? ProtResistMod;
            public float? VulnResistMod;
            public int? BodyArmorMod;
            public string ThreadStartGroup;
            public string ThreadDungeonId;
            public int? ThreadGemLevel;
            public string Message;
        }

        /// <summary>
        /// Creates the database if needed and applies the (idempotent) schema. Throws on failure so
        /// the caller can disable analytics rather than run half-initialized.
        /// </summary>
        public static void Initialize(MySqlConfiguration cfg)
        {
            // Connect without a database first so we can create it if it doesn't exist.
            var serverConn = $"server={cfg.Host};port={cfg.Port};user={cfg.Username};password={cfg.Password};{cfg.ConnectionOptions}";
            using (var conn = new MySqlConnection(serverConn))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"CREATE DATABASE IF NOT EXISTS `{cfg.Database}` DEFAULT CHARACTER SET utf8mb4;";
                cmd.ExecuteNonQuery();
            }

            connectionString = $"server={cfg.Host};port={cfg.Port};database={cfg.Database};user={cfg.Username};password={cfg.Password};{cfg.ConnectionOptions}";

            using (var conn = new MySqlConnection(connectionString))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = LoadSchemaSql();
                cmd.ExecuteNonQuery();
            }
        }

        private static string LoadSchemaSql()
        {
            const string resource = "ACE.Server.Managers.Analytics.ace_analytics.sql";
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException($"Embedded analytics schema '{resource}' not found.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        /// <summary>
        /// One transactional flush: overwrite the live snapshot tables and append the interval rate rows
        /// plus any changed banked-pyreal balances.
        ///
        /// The bank snapshots ride in the SAME transaction as the roster and rate writes on purpose. The
        /// producer marks a balance as "already recorded" in its in-memory map as soon as it builds the row,
        /// so a bank row that committed while the rest of the flush rolled back would leave a balance change
        /// the producer believes was written and will never emit again.
        /// </summary>
        public static void WriteFlush(IReadOnlyList<RosterRow> roster, IReadOnlyDictionary<int, int> blockPops,
            IReadOnlyList<RateRow> rates, IReadOnlyList<BankSnapshotRow> bankSnapshots, DateTime tsUtc, double secs)
        {
            using var conn = new MySqlConnection(connectionString);
            conn.Open();
            using var tx = conn.BeginTransaction();

            ExecNonQuery(conn, tx, "DELETE FROM `live_roster`;");
            if (roster.Count > 0)
            {
                var sb = new StringBuilder("INSERT INTO `live_roster` (`character_id`,`name`,`level`,`landblock`,`updated_utc`) VALUES ");
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                for (int i = 0; i < roster.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append($"(@c{i},@n{i},@l{i},@b{i},@t)");
                    cmd.Parameters.AddWithValue($"@c{i}", roster[i].CharacterId);
                    cmd.Parameters.AddWithValue($"@n{i}", roster[i].Name);
                    cmd.Parameters.AddWithValue($"@l{i}", roster[i].Level);
                    cmd.Parameters.AddWithValue($"@b{i}", roster[i].Landblock);
                }
                cmd.Parameters.AddWithValue("@t", tsUtc);
                cmd.CommandText = sb.ToString();
                cmd.ExecuteNonQuery();
            }

            ExecNonQuery(conn, tx, "DELETE FROM `live_landblock_pop`;");
            if (blockPops.Count > 0)
            {
                var sb = new StringBuilder("INSERT INTO `live_landblock_pop` (`landblock`,`players`,`updated_utc`) VALUES ");
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                int i = 0;
                foreach (var kvp in blockPops)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append($"(@b{i},@p{i},@t)");
                    cmd.Parameters.AddWithValue($"@b{i}", kvp.Key);
                    cmd.Parameters.AddWithValue($"@p{i}", kvp.Value);
                    i++;
                }
                cmd.Parameters.AddWithValue("@t", tsUtc);
                cmd.CommandText = sb.ToString();
                cmd.ExecuteNonQuery();
            }

            if (rates.Count > 0)
            {
                var sb = new StringBuilder("INSERT INTO `char_rate_interval` (`character_id`,`name`,`ts_utc`,`secs`,`xp_gained`,`lum_gained`) VALUES ");
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                for (int i = 0; i < rates.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append($"(@c{i},@n{i},@t,@s,@x{i},@m{i})");
                    cmd.Parameters.AddWithValue($"@c{i}", rates[i].CharacterId);
                    cmd.Parameters.AddWithValue($"@n{i}", rates[i].Name);
                    cmd.Parameters.AddWithValue($"@x{i}", rates[i].Xp);
                    cmd.Parameters.AddWithValue($"@m{i}", rates[i].Lum);
                }
                cmd.Parameters.AddWithValue("@t", tsUtc);
                cmd.Parameters.AddWithValue("@s", secs);
                cmd.CommandText = sb.ToString();
                cmd.ExecuteNonQuery();
            }

            if (bankSnapshots != null && bankSnapshots.Count > 0)
            {
                var sb = new StringBuilder("INSERT INTO `char_bank_snapshot` (`character_id`,`name`,`account_id`,`level`,`ts_utc`,`banked_pyreals`) VALUES ");
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                for (int i = 0; i < bankSnapshots.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append($"(@c{i},@n{i},@a{i},@l{i},@t,@bp{i})");
                    cmd.Parameters.AddWithValue($"@c{i}", bankSnapshots[i].CharacterId);
                    cmd.Parameters.AddWithValue($"@n{i}", bankSnapshots[i].Name);
                    cmd.Parameters.AddWithValue($"@a{i}", bankSnapshots[i].AccountId);
                    cmd.Parameters.AddWithValue($"@l{i}", bankSnapshots[i].Level);
                    cmd.Parameters.AddWithValue($"@bp{i}", bankSnapshots[i].BankedPyreals);
                }
                cmd.Parameters.AddWithValue("@t", tsUtc);
                cmd.CommandText = sb.ToString();
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        // Kind values already warned about, keyed "<column>:<value>", so a hot loop of the same
        // overflowing value logs once for the process lifetime rather than once per row.
        private static readonly HashSet<string> truncatedKindWarnings = new HashSet<string>();
        private static readonly object truncatedKindWarningsLock = new object();

        /// <summary>
        /// Defensive last-ditch clamp so a future kind value that overflows its column truncates
        /// instead of throwing. A throw here takes the WHOLE batch (items + currencies, up to 5000
        /// rows each) down with it, because WriteTier2's caller dequeues before calling in and never
        /// re-enqueues on failure - see AnalyticsManager.DrainTier2. The real fix for a new kind is
        /// still to pick one that fits and update ace_analytics.sql's documented list; this only
        /// stops one bad value from silently discarding every unrelated row queued in the same tick.
        /// </summary>
        private static string Truncate(string value, int maxLength, string column)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
                return value;

            var truncated = value.Substring(0, maxLength);
            var key = $"{column}:{value}";

            bool firstTime;
            lock (truncatedKindWarningsLock)
                firstTime = truncatedKindWarnings.Add(key);

            if (firstTime)
                log.Warn($"AnalyticsDatabase: '{column}' value '{value}' is {value.Length} chars, truncated to " +
                          $"'{truncated}' to fit. This is a defensive clamp, not the fix - shorten the caller's " +
                          $"literal and update ace_analytics.sql's documented kind list.");

            return truncated;
        }

        /// <summary>Appends a batch of Tier-2 audit events (item + currency flows) in one transaction.</summary>
        public static void WriteTier2(IReadOnlyList<ItemFlowRow> items, IReadOnlyList<CurrencyFlowRow> currencies)
        {
            if (items.Count == 0 && currencies.Count == 0)
                return;

            using var conn = new MySqlConnection(connectionString);
            conn.Open();
            using var tx = conn.BeginTransaction();

            if (items.Count > 0)
            {
                var sb = new StringBuilder("INSERT INTO `item_flow_event` (`ts_utc`,`kind`,`from_id`,`from_name`,`to_id`,`to_name`,`to_is_player`,`item_wcid`,`item_name`,`stack_size`,`value`) VALUES ");
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                for (int i = 0; i < items.Count; i++)
                {
                    var r = items[i];
                    if (i > 0) sb.Append(',');
                    sb.Append($"(@ts{i},@k{i},@f{i},@fn{i},@t{i},@tn{i},@ip{i},@w{i},@in{i},@ss{i},@v{i})");
                    cmd.Parameters.AddWithValue($"@ts{i}", r.Ts);
                    cmd.Parameters.AddWithValue($"@k{i}", Truncate(r.Kind, ItemFlowKindMaxLength, "item_flow_event.kind"));
                    cmd.Parameters.AddWithValue($"@f{i}", r.FromId);
                    cmd.Parameters.AddWithValue($"@fn{i}", r.FromName);
                    cmd.Parameters.AddWithValue($"@t{i}", r.ToId);
                    cmd.Parameters.AddWithValue($"@tn{i}", r.ToName);
                    cmd.Parameters.AddWithValue($"@ip{i}", r.ToIsPlayer ? 1 : 0);
                    cmd.Parameters.AddWithValue($"@w{i}", r.ItemWcid);
                    cmd.Parameters.AddWithValue($"@in{i}", r.ItemName);
                    cmd.Parameters.AddWithValue($"@ss{i}", r.StackSize);
                    cmd.Parameters.AddWithValue($"@v{i}", r.Value);
                }
                cmd.CommandText = sb.ToString();
                cmd.ExecuteNonQuery();
            }

            if (currencies.Count > 0)
            {
                var sb = new StringBuilder("INSERT INTO `currency_flow_event` (`ts_utc`,`kind`,`from_id`,`from_name`,`to_id`,`to_name`,`currency`,`amount`) VALUES ");
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                for (int i = 0; i < currencies.Count; i++)
                {
                    var r = currencies[i];
                    if (i > 0) sb.Append(',');
                    sb.Append($"(@ts{i},@k{i},@f{i},@fn{i},@t{i},@tn{i},@cu{i},@am{i})");
                    cmd.Parameters.AddWithValue($"@ts{i}", r.Ts);
                    cmd.Parameters.AddWithValue($"@k{i}", Truncate(r.Kind, CurrencyFlowKindMaxLength, "currency_flow_event.kind"));
                    cmd.Parameters.AddWithValue($"@f{i}", r.FromId);
                    cmd.Parameters.AddWithValue($"@fn{i}", r.FromName);
                    cmd.Parameters.AddWithValue($"@t{i}", r.ToId);
                    cmd.Parameters.AddWithValue($"@tn{i}", r.ToName);
                    cmd.Parameters.AddWithValue($"@cu{i}", r.Currency);
                    cmd.Parameters.AddWithValue($"@am{i}", r.Amount);
                }
                cmd.CommandText = sb.ToString();
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        /// <summary>
        /// Appends public chat rows. Kept out of WriteTier2's transaction on purpose: chat volume is
        /// unbounded by online count, and a large chat batch must never delay or roll back the
        /// item/currency audit, which is the more valuable of the two.
        /// </summary>
        public static void WriteChat(IReadOnlyList<ChatRow> rows)
        {
            if (rows.Count == 0)
                return;

            using var conn = new MySqlConnection(connectionString);
            conn.Open();

            var sb = new StringBuilder("INSERT INTO `chat_event` (`ts_utc`,`character_id`,`name`,`channel`,`landblock`,`message`) VALUES ");
            using var cmd = conn.CreateCommand();
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (i > 0) sb.Append(',');
                sb.Append($"(@ts{i},@c{i},@n{i},@ch{i},@lb{i},@m{i})");
                cmd.Parameters.AddWithValue($"@ts{i}", r.Ts);
                cmd.Parameters.AddWithValue($"@c{i}", r.CharacterId);
                cmd.Parameters.AddWithValue($"@n{i}", r.Name);
                cmd.Parameters.AddWithValue($"@ch{i}", r.Channel);
                cmd.Parameters.AddWithValue($"@lb{i}", r.Landblock);
                cmd.Parameters.AddWithValue($"@m{i}", r.Message);
            }
            cmd.CommandText = sb.ToString();
            cmd.ExecuteNonQuery();
        }

        /// <summary>
        /// Appends finished Thread runs and their children in ONE transaction.
        ///
        /// The parents go in one at a time rather than as a single multi-row INSERT, and that is not an
        /// oversight: MySQL's LAST_INSERT_ID() returns the id of the FIRST row of a multi-row insert, so a
        /// batched parent insert would give every run's children the same run_fk. One INSERT per run, then
        /// its own LAST_INSERT_ID(), is the only shape that keeps the foreign key honest. The batch is small
        /// by construction - it is bounded by how many dungeon runs END in one drain tick, not by player
        /// activity - so the extra round trips cost nothing worth optimising.
        ///
        /// Children are still batched per parent: one INSERT for that run's modifiers and one for its
        /// placements. A rollback loses the whole batch, which is correct - a parent row with no children is
        /// indistinguishable from a run that had none.
        /// </summary>
        public static void WriteDungeonRuns(IReadOnlyList<DungeonRunRow> rows)
        {
            if (rows.Count == 0)
                return;

            using var conn = new MySqlConnection(connectionString);
            conn.Open();
            using var tx = conn.BeginTransaction();

            foreach (var r in rows)
            {
                long runFk;

                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "INSERT INTO `dungeon_run` (`run_id`,`start_group`,`started_utc`,`ended_utc`,`duration_secs`,`end_state`,`end_reason`,`entered`," +
                        "`character_id`,`name`,`char_level_start`,`char_level`,`dungeon_id`,`gem_level`,`tier`,`family`,`instability`,`presses`,`seed`," +
                        "`start_attempts`,`populate_reached`,`populate_ms`," +
                        "`planned`,`spawned`,`killed`,`clear_target`,`boss_wcid_intended`,`boss_wcid_placed`,`boss_killed`," +
                        "`boss_health_ratio`,`boss_health_clamped`,`survey_filed`,`credited_kills`,`xp_gained`,`lum_gained`) VALUES " +
                        "(@run,@sg,@start,@end,@dur,@state,@reason,@entered,@char,@name,@lvl0,@lvl,@dg,@gem,@tier,@fam,@inst,@press,@seed," +
                        "@sa,@pr,@pms," +
                        "@planned,@spawned,@killed,@ct,@bwi,@bwp,@bk,@bhr,@bhc,@sf,@ck,@xp,@lum);";

                    cmd.Parameters.AddWithValue("@run", r.RunId);
                    cmd.Parameters.AddWithValue("@sg", r.StartGroup);
                    cmd.Parameters.AddWithValue("@start", r.StartedUtc);
                    cmd.Parameters.AddWithValue("@end", r.EndedUtc);
                    cmd.Parameters.AddWithValue("@dur", r.DurationSecs);
                    cmd.Parameters.AddWithValue("@state", r.EndState);
                    cmd.Parameters.AddWithValue("@reason", r.EndReason);
                    cmd.Parameters.AddWithValue("@entered", r.Entered ? 1 : 0);
                    cmd.Parameters.AddWithValue("@char", r.CharacterId);
                    cmd.Parameters.AddWithValue("@name", r.Name);
                    cmd.Parameters.AddWithValue("@lvl0", r.CharLevelStart);
                    cmd.Parameters.AddWithValue("@lvl", r.CharLevel);
                    cmd.Parameters.AddWithValue("@dg", r.DungeonId);
                    cmd.Parameters.AddWithValue("@gem", r.GemLevel);
                    cmd.Parameters.AddWithValue("@tier", r.Tier);
                    cmd.Parameters.AddWithValue("@fam", r.Family);
                    cmd.Parameters.AddWithValue("@inst", r.Instability);
                    cmd.Parameters.AddWithValue("@press", r.Presses);
                    cmd.Parameters.AddWithValue("@seed", r.Seed);
                    cmd.Parameters.AddWithValue("@sa", r.StartAttempts);
                    cmd.Parameters.AddWithValue("@pr", r.PopulateReached ? 1 : 0);
                    // DBNull, not a sentinel: a run that never populated has no duration, and NULL is what
                    // keeps it out of AVG and percentile queries instead of dragging them toward zero.
                    cmd.Parameters.AddWithValue("@pms", r.PopulateMs.HasValue ? (object)r.PopulateMs.Value : DBNull.Value);
                    cmd.Parameters.AddWithValue("@planned", r.Planned);
                    cmd.Parameters.AddWithValue("@spawned", r.Spawned);
                    cmd.Parameters.AddWithValue("@killed", r.Killed);
                    cmd.Parameters.AddWithValue("@ct", r.ClearTarget);
                    cmd.Parameters.AddWithValue("@bwi", r.BossWcidIntended);
                    cmd.Parameters.AddWithValue("@bwp", r.BossWcidPlaced);
                    cmd.Parameters.AddWithValue("@bk", r.BossKilled ? 1 : 0);
                    cmd.Parameters.AddWithValue("@bhr", r.BossHealthRatio);
                    cmd.Parameters.AddWithValue("@bhc", r.BossHealthClamped ? 1 : 0);
                    cmd.Parameters.AddWithValue("@sf", r.SurveyFiled ? 1 : 0);
                    cmd.Parameters.AddWithValue("@ck", r.CreditedKills);
                    cmd.Parameters.AddWithValue("@xp", r.XpGained);
                    cmd.Parameters.AddWithValue("@lum", r.LumGained);

                    cmd.ExecuteNonQuery();
                }

                // A SEPARATE command, not a second statement appended to the INSERT: multi-statement
                // behaviour is a connection-string option and ExecuteScalar over an INSERT-then-SELECT would
                // depend on it. LAST_INSERT_ID() is per-connection state, and this is the same connection
                // inside the same transaction, so nothing else can move it between the two calls.
                using (var idCmd = conn.CreateCommand())
                {
                    idCmd.Transaction = tx;
                    idCmd.CommandText = "SELECT LAST_INSERT_ID();";
                    runFk = Convert.ToInt64(idCmd.ExecuteScalar());
                }

                var modifiers = r.Modifiers;

                if (modifiers != null && modifiers.Count > 0)
                {
                    var sb = new StringBuilder("INSERT INTO `dungeon_run_modifier` (`run_fk`,`modifier_id`,`magnitude`) VALUES ");
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    for (int i = 0; i < modifiers.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append($"(@fk,@mid{i},@mag{i})");
                        cmd.Parameters.AddWithValue($"@mid{i}", modifiers[i].ModifierId);
                        cmd.Parameters.AddWithValue($"@mag{i}", modifiers[i].Magnitude);
                    }
                    cmd.Parameters.AddWithValue("@fk", runFk);
                    cmd.CommandText = sb.ToString();
                    cmd.ExecuteNonQuery();
                }

                var placements = r.Placements;

                if (placements != null && placements.Count > 0)
                {
                    var sb = new StringBuilder("INSERT INTO `dungeon_run_placement` (`run_fk`,`phase`,`reason`,`is_failure`,`entry_placed`,`credited`,`wcid`,`role`,`attempts`) VALUES ");
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    for (int i = 0; i < placements.Count; i++)
                    {
                        var p = placements[i];
                        if (i > 0) sb.Append(',');
                        sb.Append($"(@fk,@ph{i},@rs{i},@if{i},@ep{i},@cr{i},@w{i},@ro{i},@at{i})");
                        cmd.Parameters.AddWithValue($"@ph{i}", p.Phase);
                        cmd.Parameters.AddWithValue($"@rs{i}", p.Reason);
                        cmd.Parameters.AddWithValue($"@if{i}", p.IsFailure ? 1 : 0);
                        cmd.Parameters.AddWithValue($"@ep{i}", p.EntryPlaced ? 1 : 0);
                        cmd.Parameters.AddWithValue($"@cr{i}", p.Credited ? 1 : 0);
                        cmd.Parameters.AddWithValue($"@w{i}", p.Wcid);
                        cmd.Parameters.AddWithValue($"@ro{i}", p.Role);
                        cmd.Parameters.AddWithValue($"@at{i}", p.Attempts);
                    }
                    cmd.Parameters.AddWithValue("@fk", runFk);
                    cmd.CommandText = sb.ToString();
                    cmd.ExecuteNonQuery();
                }

                var participants = r.Participants;

                if (participants != null && participants.Count > 0)
                {
                    var sb = new StringBuilder(
                        "INSERT INTO `dungeon_run_participant` (`run_fk`,`character_id`,`name`,`is_owner`,`level_start`,`level_end`," +
                        "`entered`,`seconds_inside`,`xp_gained`,`lum_gained`,`piles_received`,`piles_forfeited`,`survey_filed`,`key_granted`) VALUES ");
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    for (int i = 0; i < participants.Count; i++)
                    {
                        var p = participants[i];
                        if (i > 0) sb.Append(',');
                        sb.Append($"(@fk,@pc{i},@pn{i},@po{i},@pls{i},@ple{i},@pe{i},@psi{i},@pxp{i},@plum{i},@ppr{i},@ppf{i},@psf{i},@pkg{i})");
                        cmd.Parameters.AddWithValue($"@pc{i}", p.CharacterId);
                        cmd.Parameters.AddWithValue($"@pn{i}", p.Name);
                        cmd.Parameters.AddWithValue($"@po{i}", p.IsOwner ? 1 : 0);
                        cmd.Parameters.AddWithValue($"@pls{i}", p.LevelStart);
                        cmd.Parameters.AddWithValue($"@ple{i}", p.LevelEnd);
                        cmd.Parameters.AddWithValue($"@pe{i}", p.Entered ? 1 : 0);
                        cmd.Parameters.AddWithValue($"@psi{i}", p.SecondsInside);
                        cmd.Parameters.AddWithValue($"@pxp{i}", p.XpGained);
                        cmd.Parameters.AddWithValue($"@plum{i}", p.LumGained);
                        cmd.Parameters.AddWithValue($"@ppr{i}", p.PilesReceived);
                        cmd.Parameters.AddWithValue($"@ppf{i}", p.PilesForfeited);
                        cmd.Parameters.AddWithValue($"@psf{i}", p.SurveyFiled ? 1 : 0);
                        cmd.Parameters.AddWithValue($"@pkg{i}", p.KeyGranted ? 1 : 0);
                    }
                    cmd.Parameters.AddWithValue("@fk", runFk);
                    cmd.CommandText = sb.ToString();
                    cmd.ExecuteNonQuery();
                }

                var group = r.Group;

                if (group != null)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "INSERT INTO `dungeon_run_group` (`run_fk`,`roster_size`,`effort`,`count_mult`,`count_mult_target`," +
                        "`health_mult`,`damage_rating_bonus`,`reward_bonus`,`share_total`) VALUES " +
                        "(@fk,@rsz,@eff,@cm,@cmt,@hm,@drb,@rb,@st);";
                    cmd.Parameters.AddWithValue("@fk", runFk);
                    cmd.Parameters.AddWithValue("@rsz", group.RosterSize);
                    cmd.Parameters.AddWithValue("@eff", group.Effort);
                    cmd.Parameters.AddWithValue("@cm", group.CountMult);
                    cmd.Parameters.AddWithValue("@cmt", group.CountMultTarget);
                    cmd.Parameters.AddWithValue("@hm", group.HealthMult);
                    cmd.Parameters.AddWithValue("@drb", group.DamageRatingBonus);
                    cmd.Parameters.AddWithValue("@rb", group.RewardBonus);
                    cmd.Parameters.AddWithValue("@st", group.ShareTotal);
                    cmd.ExecuteNonQuery();
                }

                var lure = r.Lure;

                if (lure != null)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "INSERT INTO `dungeon_run_lure` (`run_fk`,`lure_wcid`,`lure_kind`,`taut`,`outcome`,`placed_row`," +
                        "`placed_kind`,`placed_taut`,`reason`,`prize_rolls_paid`,`refunded_notes`,`completed`) VALUES " +
                        "(@fk,@lw,@lk,@lt,@oc,@pr,@pk,@pt,@rs,@prp,@rn,NULL);";
                    cmd.Parameters.AddWithValue("@fk", runFk);
                    cmd.Parameters.AddWithValue("@lw", lure.LureWcid);
                    cmd.Parameters.AddWithValue("@lk", lure.LureKind);
                    cmd.Parameters.AddWithValue("@lt", lure.Taut ? 1 : 0);
                    cmd.Parameters.AddWithValue("@oc", lure.Outcome);
                    cmd.Parameters.AddWithValue("@pr", (object)lure.PlacedRow ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@pk", (object)lure.PlacedKind ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@pt", lure.PlacedTaut.HasValue ? (lure.PlacedTaut.Value ? 1 : 0) : (object)DBNull.Value);
                    cmd.Parameters.AddWithValue("@rs", (object)lure.Reason ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@prp", lure.PrizeRollsPaid);
                    cmd.Parameters.AddWithValue("@rn", lure.RefundedNotes.HasValue ? lure.RefundedNotes.Value : (object)DBNull.Value);
                    cmd.ExecuteNonQuery();
                }

                // Exactly ONE row per run, always - dungeon_run_detail is 1:1 with dungeon_run, never
                // conditional on whether a plan was built. r.Detail is set by BuildRow for every run.
                {
                    var d = r.Detail;
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "INSERT INTO `dungeon_run_detail` (`run_fk`,`source`,`plan_built`,`cleared_secs`,`family_id`," +
                        "`trash_planned`,`elite_planned`,`entries_planned`,`uplifted_planned`,`natural_band_low`,`effective_band_low`," +
                        "`boss_level`,`boss_normalize`,`boss_health_base`,`pool_max_base`,`health_multiplier`,`boss_health_multiplier`," +
                        "`health_curve_target`,`health_normalize_ratio`,`trash_health_floor`,`band_standard_samples`," +
                        "`damage_rating`,`crit_rating`,`crit_damage_rating`,`damage_resist_rating`,`boss_damage_rating`,`boss_damage_resist_rating`," +
                        "`run_speed_mult`,`ignore_shield`,`hollow_intensity`,`strip_combat_traits`," +
                        "`xp_multiplier`,`boss_xp_multiplier`,`lum_multiplier`,`xp_scale`,`lum_scale`,`loot_tier`,`loot_quantity_mult`) VALUES " +
                        "(@fk,@src,@pb,@cs,@fam,@tp,@ep,@enp,@up,@nbl,@ebl,@bl,@bn,@bhb,@pmb,@hm,@bhm,@hct,@hnr,@thf,@bss," +
                        "@dr,@cr,@cdr,@drr,@bdr,@bdrr,@rsm,@is,@hi,@sct,@xpm,@bxm,@lm,@xps,@lms,@lt,@lqm);";

                    cmd.Parameters.AddWithValue("@fk", runFk);
                    cmd.Parameters.AddWithValue("@src", d.Source);
                    cmd.Parameters.AddWithValue("@pb", d.PlanBuilt ? 1 : 0);
                    cmd.Parameters.AddWithValue("@cs", (object)d.ClearedSecs ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@fam", (object)d.FamilyId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@tp", (object)d.TrashPlanned ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@ep", (object)d.ElitePlanned ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@enp", (object)d.EntriesPlanned ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@up", (object)d.UpliftedPlanned ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@nbl", (object)d.NaturalBandLow ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@ebl", (object)d.EffectiveBandLow ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@bl", (object)d.BossLevel ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@bn", d.BossNormalize.HasValue ? (object)(d.BossNormalize.Value ? 1 : 0) : DBNull.Value);
                    cmd.Parameters.AddWithValue("@bhb", (object)d.BossHealthBase ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@pmb", (object)d.PoolMaxBase ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@hm", (object)d.HealthMultiplier ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@bhm", (object)d.BossHealthMultiplier ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@hct", (object)d.HealthCurveTarget ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@hnr", (object)d.HealthNormalizeRatio ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@thf", (object)d.TrashHealthFloor ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@bss", (object)d.BandStandardSamples ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@dr", (object)d.DamageRating ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@cr", (object)d.CritRating ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@cdr", (object)d.CritDamageRating ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@drr", (object)d.DamageResistRating ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@bdr", (object)d.BossDamageRating ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@bdrr", (object)d.BossDamageResistRating ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@rsm", (object)d.RunSpeedMult ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@is", (object)d.IgnoreShield ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@hi", (object)d.HollowIntensity ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@sct", d.StripCombatTraits.HasValue ? (object)(d.StripCombatTraits.Value ? 1 : 0) : DBNull.Value);
                    cmd.Parameters.AddWithValue("@xpm", (object)d.XpMultiplier ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@bxm", (object)d.BossXpMultiplier ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@lm", (object)d.LumMultiplier ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@xps", (object)d.XpScale ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@lms", (object)d.LumScale ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@lt", (object)d.LootTier ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@lqm", (object)d.LootQuantityMult ?? DBNull.Value);

                    cmd.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }

        /// <summary>
        /// Appends Knot telemetry rows in ONE multi-row INSERT. Kept out of every other writer's transaction on
        /// purpose, like chat: a bad knot row must never roll back the dungeon-run or Tier-2 audit. The caller
        /// (AnalyticsManager.DrainKnotEvents) caps a batch at 1000 rows, so 28 parameters a row stays far under
        /// the protocol limit. Strings are clamped to their column width (Truncate), never rejected, because one
        /// overlong value would otherwise take the whole batch down.
        /// </summary>
        public static void WriteKnotEvents(IReadOnlyList<KnotEventRow> rows)
        {
            if (rows == null || rows.Count == 0)
                return;

            using var conn = new MySqlConnection(connectionString);
            conn.Open();

            var sb = new StringBuilder(
                "INSERT INTO `knot_event` (`ts_utc`,`kind`,`result`,`source`,`character_id`,`name`,`account_id`,`char_level`,`knot_level`,`qty`," +
                "`knot_guid`,`item_guid`,`pinnacle_key`,`entries_left`,`entries_max`,`misses_before`,`misses_after`,`enabled_pinnacles`," +
                "`fiber_levels`,`phase_reached`,`phase_count`,`charged`,`duration_secs`,`reason`,`dungeon_id`,`instance_id`,`start_group`,`attempt_id`) VALUES ");
            using var cmd = conn.CreateCommand();

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (i > 0) sb.Append(',');
                sb.Append($"(@ts{i},@k{i},@rs{i},@src{i},@c{i},@n{i},@a{i},@cl{i},@kl{i},@q{i},@kg{i},@ig{i},@pk{i},@el{i},@em{i},@mb{i},@ma{i},@ep{i}," +
                          $"@fl{i},@pr{i},@pc{i},@ch{i},@d{i},@re{i},@di{i},@ii{i},@sg{i},@at{i})");

                cmd.Parameters.AddWithValue($"@ts{i}", r.TsUtc);
                cmd.Parameters.AddWithValue($"@k{i}", Truncate(r.Kind ?? string.Empty, KnotKindMaxLength, "knot_event.kind"));
                cmd.Parameters.AddWithValue($"@rs{i}", Truncate(r.Result ?? string.Empty, KnotResultMaxLength, "knot_event.result"));
                cmd.Parameters.AddWithValue($"@src{i}", Truncate(r.Source ?? "live", KnotSourceMaxLength, "knot_event.source"));
                cmd.Parameters.AddWithValue($"@c{i}", r.CharacterId);
                cmd.Parameters.AddWithValue($"@n{i}", Truncate(r.Name ?? string.Empty, KnotNameMaxLength, "knot_event.name"));
                cmd.Parameters.AddWithValue($"@a{i}", r.AccountId);
                cmd.Parameters.AddWithValue($"@cl{i}", KnotDb(r.CharLevel));
                cmd.Parameters.AddWithValue($"@kl{i}", KnotDb(r.KnotLevel));
                cmd.Parameters.AddWithValue($"@q{i}", r.Qty);
                cmd.Parameters.AddWithValue($"@kg{i}", KnotDb(r.KnotGuid));
                cmd.Parameters.AddWithValue($"@ig{i}", KnotDb(r.ItemGuid));
                cmd.Parameters.AddWithValue($"@pk{i}", KnotDb(r.PinnacleKey, KnotPinnacleKeyMaxLength, "knot_event.pinnacle_key"));
                cmd.Parameters.AddWithValue($"@el{i}", KnotDb(r.EntriesLeft));
                cmd.Parameters.AddWithValue($"@em{i}", KnotDb(r.EntriesMax));
                cmd.Parameters.AddWithValue($"@mb{i}", KnotDb(r.MissesBefore));
                cmd.Parameters.AddWithValue($"@ma{i}", KnotDb(r.MissesAfter));
                cmd.Parameters.AddWithValue($"@ep{i}", KnotDb(r.EnabledPinnacles));
                cmd.Parameters.AddWithValue($"@fl{i}", KnotDb(r.FiberLevels, KnotFiberLevelsMaxLength, "knot_event.fiber_levels"));
                cmd.Parameters.AddWithValue($"@pr{i}", KnotDb(r.PhaseReached));
                cmd.Parameters.AddWithValue($"@pc{i}", KnotDb(r.PhaseCount));
                cmd.Parameters.AddWithValue($"@ch{i}", r.Charged.HasValue ? (object)(r.Charged.Value ? 1 : 0) : DBNull.Value);
                cmd.Parameters.AddWithValue($"@d{i}", KnotDb(r.DurationSecs));
                cmd.Parameters.AddWithValue($"@re{i}", KnotDb(r.Reason, KnotReasonMaxLength, "knot_event.reason"));
                cmd.Parameters.AddWithValue($"@di{i}", KnotDb(r.DungeonId, KnotDungeonIdMaxLength, "knot_event.dungeon_id"));
                cmd.Parameters.AddWithValue($"@ii{i}", KnotDb(r.InstanceId));
                cmd.Parameters.AddWithValue($"@sg{i}", KnotDb(r.StartGroup, KnotGroupIdMaxLength, "knot_event.start_group"));
                cmd.Parameters.AddWithValue($"@at{i}", KnotDb(r.AttemptId, KnotGroupIdMaxLength, "knot_event.attempt_id"));
            }

            cmd.CommandText = sb.ToString();
            cmd.ExecuteNonQuery();
        }

        private static object KnotDb<T>(T? value) where T : struct => value.HasValue ? (object)value.Value : DBNull.Value;

        private static object KnotDb(string value, int maxLength, string column)
            => value == null ? DBNull.Value : (object)Truncate(value, maxLength, column);

        /// <summary>
        /// Appends Balance Trials run rows in ONE multi-row INSERT, in their own connection like knot_event: a bad
        /// trial row must never roll back another writer's transaction. The caller (AnalyticsManager.DrainTrialRuns)
        /// caps a batch at 500 rows, so 57 parameters a row stays far under the protocol limit. Strings are clamped
        /// to their column width (Truncate), never rejected, because one overlong value would otherwise take the
        /// whole batch down. A ux_run_key duplicate is NOT swallowed: it fails the batch, because two runs sharing
        /// a key would corrupt the event join.
        /// </summary>
        public static void WriteTrialRuns(IReadOnlyList<TrialRunRow> rows)
        {
            if (rows == null || rows.Count == 0)
                return;

            const string insertHead =
                "INSERT INTO `trial_run` (`run_key`,`trial_uuid`,`rep`,`scenario_id`,`scenario_hash`,`archetype_id`,`archetype_checksum`,`state_digest`,`digest_drift`," +
                "`driver`,`client_count`,`character_id`,`char_level`,`gem_level`,`gem_level_pressed`,`tier`,`dungeon_id`,`family`,`seed`," +
                "`mods_json`,`started_utc`,`ended_utc`,`end_state`,`engaged_secs`,`idle_secs`,`ttk_trash_avg`,`ttk_elite_avg`,`ttk_boss`," +
                "`kills_trash`,`kills_elite`,`boss_killed`,`deaths`,`dmg_dealt`,`dmg_taken`,`hits_out`,`misses_out`,`resisted_out`," +
                "`hits_in`,`evaded_in`,`resisted_in`,`xp_earned`,`lum_earned`,`xp_per_hour`,`lum_per_hour`,`xp_per_engaged_hour`," +
                "`lum_per_engaged_hour`,`xp_multiplier`,`boss_xp_multiplier`,`lum_multiplier`,`hp_low_pct`,`stam_low_pct`,`mana_low_pct`," +
                "`consumables_used`,`ability_procs`,`pred_player_hits_to_kill_boss`,`pred_boss_hits_to_kill_player`,`pred_boss_hit_chance`) VALUES ";

            using var conn = new MySqlConnection(connectionString);
            conn.Open();

            var sb = new StringBuilder(insertHead);
            using var cmd = conn.CreateCommand();

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                var values = new object[]
                {
                    Truncate(r.RunKey ?? string.Empty, TrialKeyMaxLength, "trial_run.run_key"),
                    Truncate(r.TrialUuid ?? string.Empty, TrialKeyMaxLength, "trial_run.trial_uuid"),
                    r.Rep,
                    Truncate(r.ScenarioId ?? string.Empty, TrialIdMaxLength, "trial_run.scenario_id"),
                    Truncate(r.ScenarioHash ?? string.Empty, TrialHashMaxLength, "trial_run.scenario_hash"),
                    Truncate(r.ArchetypeId ?? string.Empty, TrialIdMaxLength, "trial_run.archetype_id"),
                    Truncate(r.ArchetypeChecksum ?? string.Empty, TrialHashMaxLength, "trial_run.archetype_checksum"),
                    KnotDb(r.StateDigest, TrialHashMaxLength, "trial_run.state_digest"),
                    r.DigestDrift ? 1 : 0,
                    Truncate(r.Driver ?? string.Empty, TrialIdMaxLength, "trial_run.driver"),
                    r.ClientCount,
                    r.CharacterId,
                    r.CharLevel,
                    r.GemLevel,
                    KnotDb(r.GemLevelPressed),
                    r.Tier,
                    Truncate(r.DungeonId ?? string.Empty, TrialDungeonIdMaxLength, "trial_run.dungeon_id"),
                    Truncate(r.Family ?? string.Empty, TrialFamilyMaxLength, "trial_run.family"),
                    r.Seed,
                    Truncate(r.ModsJson ?? string.Empty, TrialModsJsonMaxLength, "trial_run.mods_json"),
                    r.StartedUtc,
                    r.EndedUtc,
                    Truncate(r.EndState ?? string.Empty, TrialEndStateMaxLength, "trial_run.end_state"),
                    r.EngagedSecs,
                    r.IdleSecs,
                    KnotDb(r.TtkTrashAvg),
                    KnotDb(r.TtkEliteAvg),
                    KnotDb(r.TtkBoss),
                    r.KillsTrash,
                    r.KillsElite,
                    r.BossKilled ? 1 : 0,
                    r.Deaths,
                    r.DmgDealt,
                    r.DmgTaken,
                    r.HitsOut,
                    r.MissesOut,
                    r.ResistedOut,
                    r.HitsIn,
                    r.EvadedIn,
                    r.ResistedIn,
                    r.XpEarned,
                    r.LumEarned,
                    KnotDb(r.XpPerHour),
                    KnotDb(r.LumPerHour),
                    KnotDb(r.XpPerEngagedHour),
                    KnotDb(r.LumPerEngagedHour),
                    r.XpMultiplier,
                    r.BossXpMultiplier,
                    r.LumMultiplier,
                    KnotDb(r.HpLowPct),
                    KnotDb(r.StamLowPct),
                    KnotDb(r.ManaLowPct),
                    r.ConsumablesUsed,
                    r.AbilityProcs,
                    KnotDb(r.PredPlayerHitsToKillBoss),
                    KnotDb(r.PredBossHitsToKillPlayer),
                    KnotDb(r.PredBossHitChance),
                };

                AppendTrialTuple(sb, cmd, i, values, InsertColumnCount(insertHead));
            }

            cmd.CommandText = sb.ToString();
            cmd.ExecuteNonQuery();
        }

        /// <summary>
        /// Appends Balance Trials event rows in ONE multi-row INSERT, same rules as <see cref="WriteTrialRuns"/>. The
        /// caller (AnalyticsManager.DrainTrialEvents) caps a batch at 1000 rows, 16 parameters a row.
        /// </summary>
        public static void WriteTrialEvents(IReadOnlyList<TrialEventRow> rows)
        {
            if (rows == null || rows.Count == 0)
                return;

            const string insertHead =
                "INSERT INTO `trial_event` (`run_key`,`t_ms`,`kind`,`dir`,`actor_wcid`,`target_wcid`,`actor_role`,`damage_type`,`amount`,`crit`,`combat_type`," +
                "`spell_id`,`item_wcid`,`pred_json`,`xp`,`lum`) VALUES ";

            using var conn = new MySqlConnection(connectionString);
            conn.Open();

            var sb = new StringBuilder(insertHead);
            using var cmd = conn.CreateCommand();

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                var values = new object[]
                {
                    Truncate(r.RunKey ?? string.Empty, TrialKeyMaxLength, "trial_event.run_key"),
                    r.TMs,
                    Truncate(r.Kind ?? string.Empty, TrialEventKindMaxLength, "trial_event.kind"),
                    KnotDb(r.Dir, TrialEventDirMaxLength, "trial_event.dir"),
                    KnotDb(r.ActorWcid),
                    KnotDb(r.TargetWcid),
                    KnotDb(r.ActorRole, TrialEventRoleMaxLength, "trial_event.actor_role"),
                    KnotDb(r.DamageType, TrialEventDamageTypeMaxLength, "trial_event.damage_type"),
                    KnotDb(r.Amount),
                    r.Crit.HasValue ? (object)(r.Crit.Value ? 1 : 0) : DBNull.Value,
                    KnotDb(r.CombatType, TrialEventRoleMaxLength, "trial_event.combat_type"),
                    KnotDb(r.SpellId),
                    KnotDb(r.ItemWcid),
                    KnotDb(r.PredJson, TrialEventPredJsonMaxLength, "trial_event.pred_json"),
                    KnotDb(r.Xp),
                    KnotDb(r.Lum),
                };

                AppendTrialTuple(sb, cmd, i, values, InsertColumnCount(insertHead));
            }

            cmd.CommandText = sb.ToString();
            cmd.ExecuteNonQuery();
        }

        /// <summary>
        /// Appends player_death_event rows in ONE multi-row INSERT, in their own connection like knot_event: a bad death row
        /// must never roll back another writer's transaction. The caller (AnalyticsManager.DrainPlayerDeaths) caps a batch
        /// at 500 rows, 35 parameters a row. Strings are clamped to their column width (Truncate), never rejected.
        /// </summary>
        public static void WritePlayerDeaths(IReadOnlyList<PlayerDeathRow> rows)
        {
            if (rows == null || rows.Count == 0)
                return;

            const string insertHead =
                "INSERT INTO `player_death_event` (`ts_utc`,`character_id`,`name`,`level`,`landblock`,`instance_id`,`max_health`,`killing_blow_known`," +
                "`thrown`,`health_before`,`attack_kind`,`damage_type`,`is_critical`,`spell_id`,`killer_guid`,`killer_wcid`,`killer_name`,`killer_level`," +
                "`killer_is_player`,`element`,`had_vulnerability`,`vulnerability_spell_id`,`had_imperil`,`imperil_spell_id`,`had_element_protection`," +
                "`element_protection_spell_id`,`had_armor_self`,`armor_self_spell_id`,`prot_resist_mod`,`vuln_resist_mod`,`body_armor_mod`," +
                "`thread_start_group`,`thread_dungeon_id`,`thread_gem_level`,`message`) VALUES ";

            using var conn = new MySqlConnection(connectionString);
            conn.Open();

            var sb = new StringBuilder(insertHead);
            using var cmd = conn.CreateCommand();

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                var values = new object[]
                {
                    r.TsUtc,
                    r.CharacterId,
                    Truncate(r.Name ?? string.Empty, DeathNameMaxLength, "player_death_event.name"),
                    KnotDb(r.Level),
                    r.Landblock,
                    KnotDb(r.InstanceId),
                    r.MaxHealth,
                    r.KillingBlowKnown ? 1 : 0,
                    KnotDb(r.Thrown),
                    KnotDb(r.HealthBefore),
                    KnotDb(r.AttackKind, DeathAttackKindMaxLength, "player_death_event.attack_kind"),
                    KnotDb(r.DamageType, DeathDamageTypeMaxLength, "player_death_event.damage_type"),
                    DbBool(r.IsCritical),
                    KnotDb(r.SpellId),
                    KnotDb(r.KillerGuid),
                    KnotDb(r.KillerWcid),
                    KnotDb(r.KillerName, DeathNameMaxLength, "player_death_event.killer_name"),
                    KnotDb(r.KillerLevel),
                    DbBool(r.KillerIsPlayer),
                    KnotDb(r.Element, DeathElementMaxLength, "player_death_event.element"),
                    DbBool(r.HadVulnerability),
                    KnotDb(r.VulnerabilitySpellId),
                    DbBool(r.HadImperil),
                    KnotDb(r.ImperilSpellId),
                    DbBool(r.HadElementProtection),
                    KnotDb(r.ElementProtectionSpellId),
                    DbBool(r.HadArmorSelf),
                    KnotDb(r.ArmorSelfSpellId),
                    KnotDb(r.ProtResistMod),
                    KnotDb(r.VulnResistMod),
                    KnotDb(r.BodyArmorMod),
                    KnotDb(r.ThreadStartGroup, DeathStartGroupMaxLength, "player_death_event.thread_start_group"),
                    KnotDb(r.ThreadDungeonId, DeathDungeonIdMaxLength, "player_death_event.thread_dungeon_id"),
                    KnotDb(r.ThreadGemLevel),
                    Truncate(r.Message ?? string.Empty, DeathMessageMaxLength, "player_death_event.message"),
                };

                AppendTrialTuple(sb, cmd, i, values, InsertColumnCount(insertHead));
            }

            cmd.CommandText = sb.ToString();
            cmd.ExecuteNonQuery();
        }

        /// <summary>The bound values of one row, in the INSERT head's column order (pinned by name in AnalyticsWebClientSchemaTests).</summary>
        internal static object[] WebClientFirstMinuteValues(WebClientFirstMinuteRow r)
        {
            return new object[]
            {
                r.TsUtc,
                r.Eid,
                KnotDb(r.EntryIndex),
                DbString(r.Trace),
                DbString(r.Build),
                DbString(r.Era),
                DbString(r.Exit),
                KnotDb(r.LeftAfterMs),
                DbBool(r.Resumed),
                DbBool(r.StartedHidden),
                KnotDb(r.Frames),
                KnotDb(r.WorldFrames),
                KnotDb(r.FrameMedianMs),
                KnotDb(r.FrameP95Ms),
                KnotDb(r.FrameMaxMs),
                KnotDb(r.FrameMeanMs),
                KnotDb(r.WorkMedianMs),
                KnotDb(r.WorkP95Ms),
                KnotDb(r.DrawCalls),
                KnotDb(r.Triangles),
                DbBool(r.ContextLost),
                KnotDb(r.ContextLossCount),
                DbString(r.Gpu),
                DbString(r.GpuName),
                DbString(r.Browser),
                KnotDb(r.BrowserMajor),
                DbString(r.Os),
                KnotDb(r.Cores),
                KnotDb(r.MemGb),
                KnotDb(r.Dpr),
                KnotDb(r.CanvasW),
                KnotDb(r.CanvasH),
                KnotDb(r.ZoomPct),
                KnotDb(r.RenderScalePct),
                DbBool(r.MsaaOff),
                KnotDb(r.DrawDistanceSteps),
                KnotDb(r.WorldDrawnMs),
                DbString(r.Landblock),
                DbString(r.ExtraJson),
            };
        }

        /// <summary>
        /// Inserts web client first-minute telemetry rows with INSERT IGNORE: the UNIQUE key on `eid` makes a re-read of
        /// the same NDJSON line a no-op, so a retried pass cannot duplicate. Returns the rows actually inserted
        /// (duplicates are not counted). One multi-row statement on its own connection, like WritePlayerDeaths; the
        /// caller caps a batch (39 parameters a row). `exit` is a reserved word, so every column is backticked.
        /// </summary>
        internal static int WriteWebClientFirstMinutes(IReadOnlyList<WebClientFirstMinuteRow> rows)
        {
            if (rows == null || rows.Count == 0)
                return 0;

            const string insertHead =
                "INSERT IGNORE INTO `web_client_first_minute` (" +
                "`ts_utc`,`eid`,`entry_index`,`trace`,`build`,`era`," +
                "`exit`,`left_after_ms`,`resumed`,`started_hidden`,`frames`,`world_frames`," +
                "`frame_median_ms`,`frame_p95_ms`,`frame_max_ms`,`frame_mean_ms`,`work_median_ms`,`work_p95_ms`," +
                "`draw_calls`,`triangles`,`context_lost`,`context_loss_count`,`gpu`,`gpu_name`," +
                "`browser`,`browser_major`,`os`,`cores`,`mem_gb`,`dpr`," +
                "`canvas_w`,`canvas_h`,`zoom_pct`,`render_scale_pct`,`msaa_off`,`draw_distance_steps`," +
                "`world_drawn_ms`,`landblock`,`extra`" +
                ") VALUES ";

            using var conn = new MySqlConnection(connectionString);
            conn.Open();

            var sb = new StringBuilder(insertHead);
            using var cmd = conn.CreateCommand();

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                var values = WebClientFirstMinuteValues(r);

                AppendTrialTuple(sb, cmd, i, values, InsertColumnCount(insertHead));
            }

            cmd.CommandText = sb.ToString();
            return cmd.ExecuteNonQuery();
        }

        /// <summary>Binds a string as-is (width already enforced upstream); null becomes DBNull.</summary>
        private static object DbString(string value) => value != null ? (object)value : DBNull.Value;

        private static object DbBool(bool? value) => value.HasValue ? (object)(value.Value ? 1 : 0) : DBNull.Value;

        /// <summary>The column count of an INSERT head: its backtick-quoted names, less the table name.</summary>
        private static int InsertColumnCount(string insertHead) => System.Linq.Enumerable.Count(insertHead, c => c == (char)96) / 2 - 1;

        /// <summary>Appends one "(@p{row}_0,@p{row}_1,...)" tuple and binds its values, in column order.</summary>
        private static void AppendTrialTuple(StringBuilder sb, MySqlCommand cmd, int row, object[] values, int columnCount)
        {
            if (values.Length != columnCount)
                throw new InvalidOperationException($"trial INSERT names {columnCount} columns but the row supplies {values.Length} values.");

            if (row > 0) sb.Append(',');
            sb.Append('(');
            for (int j = 0; j < values.Length; j++)
            {
                if (j > 0) sb.Append(',');
                var name = $"@p{row}_{j}";
                sb.Append(name);
                cmd.Parameters.AddWithValue(name, values[j]);
            }

            sb.Append(')');
        }

        // --- session_event (IP integrity; see SessionEvents.cs and Docs/Monitoring/IP-INTEGRITY-DESIGN.md) ---

        /// <summary>
        /// Boot cleanup: a row still open belongs to a previous process (nothing in this one has opened any
        /// yet), so close it at the last time it was known alive.
        /// </summary>
        public static void CloseAbandonedSessions()
        {
            using var conn = new MySqlConnection(connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE `session_event` SET `logout_utc` = `last_seen_utc`, `close_reason` = 'boot' WHERE `logout_utc` IS NULL;";
            cmd.ExecuteNonQuery();
        }

        /// <summary>Inserts one open session and returns its id.</summary>
        public static long InsertSessionOpen(SessionEventRow row, AsnResult asn)
        {
            using var conn = new MySqlConnection(connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "INSERT INTO `session_event` (`account_id`,`account_name`,`character_id`,`character_name`,`ip`,`asn`,`asn_org`,`is_hosting`,`login_utc`,`last_seen_utc`,`logout_utc`,`close_reason`) " +
                "VALUES (@a,@an,@c,@cn,@ip,@asn,@org,@host,@t,@t,NULL,NULL);";
            cmd.Parameters.AddWithValue("@a", row.AccountId);
            cmd.Parameters.AddWithValue("@an", row.AccountName ?? string.Empty);
            cmd.Parameters.AddWithValue("@c", row.CharacterId);
            cmd.Parameters.AddWithValue("@cn", row.CharacterName ?? string.Empty);
            cmd.Parameters.AddWithValue("@ip", row.Ip);
            cmd.Parameters.AddWithValue("@asn", asn.Asn.HasValue ? (object)asn.Asn.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@org", asn.Org != null ? (object)Truncate(asn.Org, SessionAsnOrgMaxLength, "session_event.asn_org") : DBNull.Value);
            cmd.Parameters.AddWithValue("@host", asn.IsHosting.HasValue ? (object)(asn.IsHosting.Value ? 1 : 0) : DBNull.Value);
            cmd.Parameters.AddWithValue("@t", row.Ts);
            cmd.ExecuteNonQuery();

            // The connector's own per-command id, not a second SELECT LAST_INSERT_ID() statement: this is one
            // command on its own connection, so nothing can move it in between.
            return cmd.LastInsertedId;
        }

        /// <summary>Matches session_event.asn_org VARCHAR(128) in ace_analytics.sql. Keep in sync.</summary>
        internal const int SessionAsnOrgMaxLength = 128;

        /// <summary>Closes one open session at <paramref name="ts"/>. A no-op on a row already closed.</summary>
        public static void CloseSession(long id, DateTime ts, string reason)
        {
            using var conn = new MySqlConnection(connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE `session_event` SET `logout_utc` = @t, `last_seen_utc` = GREATEST(`last_seen_utc`, @t), `close_reason` = @r WHERE `id` = @id AND `logout_utc` IS NULL;";
            cmd.Parameters.AddWithValue("@t", ts);
            cmd.Parameters.AddWithValue("@r", reason);
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }

        /// <summary>Closes one open session whose logout was never seen, at its last_seen_utc.</summary>
        public static void CloseSessionAtLastSeen(long id, string reason)
        {
            using var conn = new MySqlConnection(connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE `session_event` SET `logout_utc` = `last_seen_utc`, `close_reason` = @r WHERE `id` = @id AND `logout_utc` IS NULL;";
            cmd.Parameters.AddWithValue("@r", reason);
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }

        /// <summary>Advances last_seen_utc for the given still-open sessions, chunked so the IN list stays small.</summary>
        public static void TouchSessions(IReadOnlyCollection<long> ids, DateTime ts)
        {
            if (ids.Count == 0)
                return;

            using var conn = new MySqlConnection(connectionString);
            conn.Open();

            var chunk = new List<long>(SessionTouchChunk);

            void Flush()
            {
                if (chunk.Count == 0)
                    return;

                using var cmd = conn.CreateCommand();
                var sb = new StringBuilder("UPDATE `session_event` SET `last_seen_utc` = @t WHERE `logout_utc` IS NULL AND `id` IN (");
                for (int i = 0; i < chunk.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append($"@i{i}");
                    cmd.Parameters.AddWithValue($"@i{i}", chunk[i]);
                }
                sb.Append(");");
                cmd.Parameters.AddWithValue("@t", ts);
                cmd.CommandText = sb.ToString();
                cmd.ExecuteNonQuery();
                chunk.Clear();
            }

            foreach (var id in ids)
            {
                chunk.Add(id);
                if (chunk.Count >= SessionTouchChunk)
                    Flush();
            }

            Flush();
        }

        private const int SessionTouchChunk = 500;

        /// <summary>Prunes session rows (raw login IPs) older than their own retention window.</summary>
        public static void PruneSessions(int retentionDays)
        {
            using var conn = new MySqlConnection(connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM `session_event` WHERE `login_utc` < @cutoff;";
            cmd.Parameters.AddWithValue("@cutoff", DateTime.UtcNow.AddDays(-retentionDays));
            cmd.ExecuteNonQuery();
        }

        /// <summary>Prunes chat rows older than their own retention window.</summary>
        public static void PruneChat(int retentionDays)
        {
            using var conn = new MySqlConnection(connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM `chat_event` WHERE `ts_utc` < @cutoff;";
            cmd.Parameters.AddWithValue("@cutoff", DateTime.UtcNow.AddDays(-retentionDays));
            cmd.ExecuteNonQuery();
        }

        /// <summary>Prunes raw interval rows older than the retention window.</summary>
        public static void PruneRates(int retentionDays)
        {
            using var conn = new MySqlConnection(connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM `char_rate_interval` WHERE `ts_utc` < @cutoff;";
            cmd.Parameters.AddWithValue("@cutoff", DateTime.UtcNow.AddDays(-retentionDays));
            cmd.ExecuteNonQuery();
        }

        /// <summary>
        /// Prunes banked-pyreal snapshot history older than the retention window, EXCEPT the newest row per
        /// character, which is kept forever.
        ///
        /// That exception is the invariant the table is read through: every character that has ever been
        /// snapshotted always has its most recent balance on file, so "what is this character's balance"
        /// is answerable at any time, and only the intermediate history ages out. The dashboard queries
        /// depend on exactly this - they read the latest row per character with NO time filter (an
        /// ORDER BY ts_utc DESC LIMIT 1, and a MAX(ts_utc) per-character join for the top-banked table) -
        /// so a flat cutoff would delete every row for anyone whose balance had not moved inside the
        /// window and render a wealthy inactive account as no money rather than as no change. Do NOT
        /// "simplify" this back into a plain DELETE ... WHERE ts_utc < cutoff: it looks equivalent and
        /// silently empties the leaderboard of everyone who is not actively trading.
        ///
        /// What is retained is bounded by character count - one row each - so there is no growth concern.
        ///
        /// The keep row is chosen by MAX(`id`), not by MAX(`ts_utc`): `id` is the autoincrement primary
        /// key, so it is unique and cannot tie, while two rows could in principle share a timestamp and
        /// leave the "newest" ambiguous.
        ///
        /// Shares the rate rows' AnalyticsRetentionDays rather than taking a key of its own: both are
        /// per-flush interval history of the same characters, and splitting the window would only make the
        /// two disagree about how far back "recently" goes.
        /// </summary>
        public static void PruneBankSnapshots(int retentionDays)
        {
            using var conn = new MySqlConnection(connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "DELETE `s` FROM `char_bank_snapshot` `s` " +
                "JOIN (SELECT `character_id`, MAX(`id`) AS `keep_id` FROM `char_bank_snapshot` GROUP BY `character_id`) `m` " +
                "ON `m`.`character_id` = `s`.`character_id` " +
                "WHERE `s`.`ts_utc` < @cutoff AND `s`.`id` < `m`.`keep_id`;";
            cmd.Parameters.AddWithValue("@cutoff", DateTime.UtcNow.AddDays(-retentionDays));
            cmd.ExecuteNonQuery();
        }

        /// <summary>Prunes web client first-minute rows older than the retention window.</summary>
        internal static void PruneWebClientFirstMinutes(int retentionDays)
        {
            using var conn = new MySqlConnection(connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM `web_client_first_minute` WHERE `ts_utc` < @cutoff;";
            cmd.Parameters.AddWithValue("@cutoff", DateTime.UtcNow.AddDays(-retentionDays));
            cmd.ExecuteNonQuery();
        }

        private static void ExecNonQuery(MySqlConnection conn, MySqlTransaction tx, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
    }
}
