using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Database;
using ACE.Database.Models.Shard;
using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Entity.Enum.Properties;
using ACE.Server.Knots;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity
{
    /// <summary>
    /// Describes one of the per-character leaderboards /top and the character sheet share.
    /// </summary>
    public sealed class LeaderboardBoard
    {
        public string Key { get; init; }                 // "dps", "defense", "wave", "knot", "level", "cap", "stamp", "thread", "title", "deaths"
        public string Title { get; init; }               // exactly the /top title
        public Func<IPlayer, long> Score { get; init; }
        public Func<long, string> Format { get; init; }
        public Func<IPlayer, long> TieBreaker { get; init; }   // null = none
        public Func<IPlayer, string> Detail { get; init; }     // extra per-player line text, appended after Format; null = none
        public string FeatureGate { get; init; }         // PropertyManager bool key or null
        public bool ExcludeFromSheet { get; init; }      // true = /top only; the character-sheet rank snapshot skips it
    }

    /// <summary>
    /// The shared ranking pipeline behind /top: which candidates make a board, in what order, and the
    /// definitions of the per-character boards themselves. A later task (the web character sheet) reports
    /// a character's ranks through this same code rather than reimplementing it.
    /// </summary>
    public static class LeaderboardRanking
    {
        // how many places every /top board lists before it cuts off
        public const int LeaderboardSize = 20;

        // DPS-challenge duration all scores are reported against (the content portal uses 60s).
        private const double DpsLeaderboardDuration = 60.0;

        /// <summary>
        /// The per-character boards /top and the sheet share. Bank is NOT here: its score closes over a
        /// per-render balance snapshot and it is account-collapsed; /top bank calls Rank directly.
        /// </summary>
        public static IReadOnlyList<LeaderboardBoard> Boards { get; } = new List<LeaderboardBoard>
        {
            new LeaderboardBoard
            {
                Key = "dps",
                Title = "DPS Challenge",
                Score = p => p.GetProperty(PropertyInt64.BestDpsScore) ?? 0,
                Format = score => $"{score:N0} damage ({score / DpsLeaderboardDuration:N0} DPS)",
                TieBreaker = null,
                FeatureGate = null,
            },
            new LeaderboardBoard
            {
                Key = "defense",
                Title = "Defense Challenge",
                Score = p => p.GetProperty(PropertyInt64.BestSurvivalScore) ?? 0,
                Format = score => $"{score:N0}s",
                TieBreaker = null,
                FeatureGate = null,
            },
            new LeaderboardBoard
            {
                Key = "wave",
                Title = "Wave Challenge",
                Score = Player.GetBestWaveScoreCenti,
                Format = Player.FormatWaveScore,
                // Faster clear times sort first; a tied player with no recorded time (every full clear before
                // this shipped) sorts LAST among the tie, never mixed in among the timed entries - long.MinValue
                // is smaller than every negated positive time.
                TieBreaker = p =>
                {
                    var t = p.GetProperty(PropertyInt64.BestWaveClearTimeCenti) ?? 0;
                    return t > 0 ? -t : long.MinValue;
                },
                Detail = p =>
                {
                    var t = p.GetProperty(PropertyInt64.BestWaveClearTimeCenti);
                    return t.HasValue && t.Value > 0 ? $" - {Player.FormatWaveClearTime(t.Value)}" : null;
                },
                FeatureGate = null,
            },
            new LeaderboardBoard
            {
                Key = "knot",
                Title = "Knot Clears",
                // Best clear per character: highest Knot level first, then the faster time. Level, time and Knot type
                // are written together by KnotClearRecords.Record, so a line never mixes clears.
                Score = p => p.GetProperty(PropertyInt.BestKnotClearLevel) ?? 0,
                Format = level => $"Level {level:N0}",
                // Faster first, like wave: a level with no usable time sorts below every timed tie.
                TieBreaker = p =>
                {
                    var t = p.GetProperty(PropertyInt64.BestKnotClearTimeCenti) ?? 0;
                    return t > 0 ? -t : long.MinValue;
                },
                Detail = p => KnotClearRecords.FormatDetail(
                    p.GetProperty(PropertyString.BestKnotClearPinnacleKey),
                    p.GetProperty(PropertyInt64.BestKnotClearTimeCenti)),
                FeatureGate = null,
            },
            new LeaderboardBoard
            {
                Key = "level",
                Title = "Level",
                Score = p => p.Level ?? 0,
                Format = level => $"Level {level:N0}",
                TieBreaker = p => p.GetProperty(PropertyInt64.TotalExperience) ?? 0,
                FeatureGate = null,
            },
            new LeaderboardBoard
            {
                Key = "cap",
                Title = "Class Ability Points",
                Score = p => p.GetProperty(PropertyInt.TotalClassAbilityPointsEarned) ?? 0,
                Format = points => $"{points:N0} earned",
                TieBreaker = null,
                FeatureGate = "class_abilities_enabled",
            },
            new LeaderboardBoard
            {
                Key = "stamp",
                Title = "Quest Stamps",
                Score = p => p.GetProperty(PropertyInt64.QuestStampCount) ?? 0,
                Format = stamps => $"{stamps:N0} stamps",
                TieBreaker = null,
                FeatureGate = "quest_stamps_enabled",
            },
            new LeaderboardBoard
            {
                Key = "thread",
                Title = "Thread-Guide",
                Score = ThreadBoardScore,
                Format = ThreadBoardFormat,
                // Rung first, lifetime clears break a tie on the same rung.
                TieBreaker = p => p.GetProperty(PropertyInt.ThreadClearsLifetime) ?? 0,
                Detail = p => $" ({p.GetProperty(PropertyInt.ThreadClearsLifetime) ?? 0:N0} clears)",
                FeatureGate = "dynamic_dungeons_enabled",
            },
            new LeaderboardBoard
            {
                Key = "title",
                Title = "Titles",
                // NumCharacterTitles is persisted on the biota, set by AddTitle and re-synced from the title book
                // on login, so offline characters rank too; starting heritage titles count like any other.
                Score = p => p.GetProperty(PropertyInt.NumCharacterTitles) ?? 0,
                Format = titles => titles == 1 ? "1 title" : $"{titles:N0} titles",
                TieBreaker = p => p.GetProperty(PropertyInt64.TotalExperience) ?? 0,
                FeatureGate = null,
            },
            new LeaderboardBoard
            {
                Key = "deaths",
                Title = "Deaths",
                // NumDeaths is persisted on the biota, so offline characters rank too; zero deaths scores 0 and is dropped.
                // Honors the AllowOthersToSeeYourNumberOfDeaths option, the same as the appraisal panel (see DeathsBoardScore).
                Score = p => DeathsBoardScore(p, ReadDeathsVisible),
                Format = deaths => deaths == 1 ? "1 death" : $"{deaths:N0} deaths",
                TieBreaker = p => p.GetProperty(PropertyInt64.TotalExperience) ?? 0,
                FeatureGate = null,
                // A privacy-gated count: it stays a /top-only board so the web sheet never publishes it.
                ExcludeFromSheet = true,
            },
        };

        /// <summary>
        /// The "deaths" board's score: NumDeaths, or 0 (dropped from the board) when the character has the
        /// AllowOthersToSeeYourNumberOfDeaths option off - AppraiseInfo hides the same count under the same
        /// option - or when the option cannot be determined (privacy-safe default: excluded).
        /// </summary>
        internal static long DeathsBoardScore(IPlayer p, Func<IPlayer, bool?> deathsVisible)
        {
            var deaths = p.GetProperty(PropertyInt.NumDeaths) ?? 0;

            if (deaths <= 0)
                return 0;

            return deathsVisible(p) == true ? deaths : 0;
        }

        /// <summary>
        /// Reads AllowOthersToSeeYourNumberOfDeaths with no database access: from the live Character for an online
        /// Player, from the option words an OfflinePlayer carries (PlayerManager keeps them current). Null when it
        /// cannot be determined, which the board treats as hidden.
        /// </summary>
        internal static bool? ReadDeathsVisible(IPlayer p)
        {
            if (p is Player online)
                return online.GetCharacterOption(CharacterOption.AllowOthersToSeeYourNumberOfDeaths);

            if (p is OfflinePlayer offline && offline.HasCharacterOptions)
                return CharacterOption.AllowOthersToSeeYourNumberOfDeaths.IsSet(offline.CharacterOptions1, offline.CharacterOptions2);

            return null;
        }

        /// <summary>One /top board ranked per (account, form) mule rather than per character.</summary>
        public sealed class MuleLeaderboard
        {
            public string Key { get; init; }
            public string Title { get; init; }
            public MuleBoard Board { get; init; }
            public bool ExcludeFromSheet { get; init; }
            /// <summary>How a score renders in the /top list.</summary>
            public Func<long, string> Format { get; init; } = score => score.ToString("N0");
        }

        public sealed record MuleBoardEntry(string Name, long Score);

        /// <summary>The mule boards. Not in <see cref="Boards"/>: their score is per (account, form), not per IPlayer.</summary>
        public static IReadOnlyList<MuleLeaderboard> MuleBoards { get; } = new List<MuleLeaderboard>
        {
            new MuleLeaderboard { Key = "mule", Title = "Top Mule Level", Board = MuleBoard.Level, ExcludeFromSheet = true, Format = score => $"Level {score:N0}" },
            new MuleLeaderboard { Key = "mulepvp", Title = "Mule Duel Kills", Board = MuleBoard.DuelKills, ExcludeFromSheet = true },
        };

        // Test seams: the database read and the donor weenie name lookup.
        internal static Func<MuleBoard, int, (bool Ok, List<AccountMuleLevel> Rows)> MuleRowsSource =
            (board, limit) => ACE.Database.DatabaseManager.Shard.BaseDatabase.GetTopAccountMuleLevels(board, limit);

        /// <summary>Test seam: the per-account level cap (reaches PlayerManager's lock in production).</summary>
        internal static Func<uint, int> MuleCapSource = ACE.Server.Entity.AccountVault.MuleLevelStore.CapFor;

        internal static Func<uint, string> MuleFormNameSource =
            wcid => ACE.Database.DatabaseManager.World.GetCachedWeenie(wcid)?.GetProperty(PropertyString.Name);

        /// <summary>The donor weenie's name, or "Lugian" for the default form or a missing weenie.</summary>
        internal static string MuleFormName(uint formWcid, Func<uint, string> lookup)
        {
            if (formWcid == ACE.Server.WorldObjects.FightingMule.DefaultFormWcid)
                return "Lugian";

            var name = lookup(formWcid);
            return string.IsNullOrWhiteSpace(name) ? "Lugian" : name;
        }

        /// <summary>
        /// Reads and renders one mule board: zero rows dropped, score descending (the database order
        /// breaks ties), at most LeaderboardSize entries. Ok=false when the read failed.
        /// </summary>
        public static (bool Ok, List<MuleBoardEntry> Entries) BuildMuleBoard(MuleLeaderboard board)
        {
            // The level board ranks on the level readers see (floor, then the account's cap), which can reorder rows the database ordered
            // on the stored level, so fetch extra and re-sort here.
            var isLevel = board.Board == MuleBoard.Level;
            // twice as many again: one form can be two stored rows (MuleFormKey), folded below before anything is ranked
            var (ok, stored) = MuleRowsSource(board.Board, isLevel ? LeaderboardSize * 6 : LeaderboardSize * 2);
            if (!ok || stored == null)
                return (false, null);

            var rows = ACE.Server.Entity.AccountVault.MuleLevelStore.MergeForms(stored);

            if (isLevel)
            {
                var caps = new Dictionary<uint, int>();

                int CapOf(uint account)
                {
                    if (!caps.TryGetValue(account, out var c))
                        caps[account] = c = MuleCapSource(account);
                    return c;
                }

                var shown = rows
                    .Where(r => r.Level > 0)
                    .Select(r => (Row: r, Read: ACE.Server.Entity.AccountVault.MuleLevelStore.ReadAs(r, CapOf(r.AccountId))))
                    .OrderByDescending(x => x.Read.Level)
                    .ThenByDescending(x => x.Read.TotalXp)
                    .ThenBy(x => x.Row.AccountId)
                    .ThenBy(x => x.Row.FormWcid)
                    .Take(LeaderboardSize)
                    .Select(x => new MuleBoardEntry($"{x.Row.LastCharacterName}'s {MuleFormName(x.Row.FormWcid, MuleFormNameSource)}", x.Read.Level))
                    .ToList();

                return (true, shown);
            }

            long ScoreOf(AccountMuleLevel r) => board.Board switch
            {
                MuleBoard.MonsterKills => r.MonsterKills,
                _ => r.DuelKills,
            };

            var entries = rows
                .Where(r => ScoreOf(r) > 0)
                .OrderByDescending(ScoreOf)
                .Take(LeaderboardSize)
                .Select(r => new MuleBoardEntry($"{r.LastCharacterName}'s {MuleFormName(r.FormWcid, MuleFormNameSource)}", ScoreOf(r)))
                .ToList();

            return (true, entries);
        }

        /// <summary>
        /// The boards the character sheet's rank snapshot ranks: every board not flagged ExcludeFromSheet.
        /// </summary>
        internal static IEnumerable<LeaderboardBoard> SheetBoards() => Boards.Where(b => !b.ExcludeFromSheet);
        /// <summary>
        /// The "thread" board's score: the highest Thread-Guide rung won PLUS ONE, or 0 when the character
        /// has neither a rung nor a single Thread clear. Rank drops every score of 0 or less, so a plain
        /// rung score (0 = no rung) would also drop a character who has cleared Threads but never won a
        /// rung; the +1 keeps that character listed (below every rung holder, ordered by clears) while a
        /// character with both values at 0 stays off the board. The offset is internal: ThreadBoardFormat
        /// undoes it, so nothing player-visible ever shows the shifted number.
        /// </summary>
        private static long ThreadBoardScore(IPlayer p)
        {
            var rung = Math.Max(0, p.GetProperty(PropertyInt.ThreadGuideLevel) ?? 0);
            var clears = p.GetProperty(PropertyInt.ThreadClearsLifetime) ?? 0;
            return rung > 0 || clears > 0 ? rung + 1L : 0;
        }

        private static string ThreadBoardFormat(long score) =>
            score <= 1 ? "no rung" : $"rung {score - 1:N0}";

        /// <summary>
        /// Pure core. Exemption first, optional account collapse, score > 0, score desc then tie-break desc.
        /// </summary>
        public static List<T> Rank<T>(
            IEnumerable<T> candidates,
            Func<T, bool> isExempt,
            Func<T, long> score,
            Func<T, long> tieBreaker,
            Func<T, uint> accountKey,
            Func<T, int> level,
            Func<T, long> totalXp,
            Func<T, uint> ordinal)
        {
            tieBreaker ??= _ => 0;

            var filtered = candidates.Where(c => !isExempt(c));

            if (accountKey != null)
            {
                filtered = AccountLeaderboard.CollapseToAccountRepresentatives(filtered, accountKey, level, totalXp, ordinal);
            }

            return filtered
                .Where(c => score(c) > 0)
                .OrderByDescending(score)
                .ThenByDescending(tieBreaker)
                .ToList();
        }

        /// <summary>
        /// "Season Name - Dungeon Name" for a header or a winners line, degrading to just the season name
        /// when a row carries no dungeon name (only Name is guarded by SpeedSeasonManager.IsWellFormed, so a
        /// blank dungeon_name is a survivable content error rather than a reason to render a dangling dash).
        /// The one title rule for a speed season: /top speed, /top speed winners and the character sheet's
        /// speed rank all read it.
        /// </summary>
        public static string SpeedSeasonTitle(ACE.Database.Models.World.SpeedSeason season)
        {
            if (season == null)
                return "Speed Trial";

            return string.IsNullOrWhiteSpace(season.DungeonName) ? season.Name : $"{season.Name} - {season.DungeonName}";
        }

        /// <summary>
        /// Same filter /top speed applies: Centiseconds > 0, and an entry is dropped only when its character
        /// resolves AND is exempt. Order preserved.
        /// </summary>
        public static List<TEntry> RankSpeed<TEntry>(
            IEnumerable<TEntry> board,
            Func<TEntry, long> centiseconds,
            Func<TEntry, bool> resolvesToExemptCharacter)
        {
            return board
                .Where(e => centiseconds(e) > 0)
                .Where(e => !resolvesToExemptCharacter(e))
                .ToList();
        }
    }
}
