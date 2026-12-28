using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using ACE.Common;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Network.Enum;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WebCharacterSelect;
using ACE.Server.WorldEvents;

namespace ACE.Server.Network.Handlers
{
    /// <summary>
    /// Per-session throttle for the summaries request: at most one answered request per <see cref="Interval"/>;
    /// requests inside the interval are ignored (no reply). Thread-safe, though the handler only runs on the world thread.
    /// </summary>
    public sealed class WebSummaryRateGate
    {
        public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

        private readonly object sync = new object();

        private long lastPassTicks = long.MinValue;

        public bool TryPass(long nowTicks)
        {
            lock (sync)
            {
                if (lastPassTicks != long.MinValue && nowTicks - lastPassTicks < Interval.Ticks)
                    return false;

                lastPassTicks = nowTicks;
                return true;
            }
        }
    }

    /// <summary>
    /// C2S DreamWeaveCharacterSummariesRequest (0x44570001), sent by the DreamWeave web client on the character
    /// select screen; answered with <see cref="GameMessageDreamWeaveCharacterSummaries"/>. Contract:
    /// Docs/WebClient/character-summaries-v1.md. The retail client never sends it.
    /// </summary>
    public static class DreamWeaveCharacterSummariesHandler
    {
        private static readonly ConditionalWeakTable<Session, WebSummaryRateGate> gates = new ConditionalWeakTable<Session, WebSummaryRateGate>();

        [GameMessage(GameMessageOpcode.DreamWeaveCharacterSummariesRequest, SessionState.AuthConnected)]
        public static void CharacterSummariesRequest(ClientMessage message, Session session)
        {
            if (!gates.GetValue(session, _ => new WebSummaryRateGate()).TryPass(DateTime.UtcNow.Ticks))
                return;

            var enabled = PropertyManager.GetBool("web_character_summaries_enabled").Item;

            var json = BuildResponseJson(
                enabled,
                session.AccountId,
                session.Characters.Select(c => c.Id).ToList(),
                () => PlayerManager.GetAccountPlayersSnapshot(session.AccountId),
                Time.GetUnixTime(),
                ReadOfflineBonusSettings,
                () => WorldEventTownIndex.Towns);

            session.Network.EnqueueSend(new GameMessageDreamWeaveCharacterSummaries(json));
        }

        /// <summary>
        /// The characters a session may see: those in BOTH the session's own character list (what its character
        /// list message showed) and the account's PlayerManager snapshot, in character-list order. A player whose
        /// account is known and is not <paramref name="accountId"/> is dropped even if a guid matched, so another
        /// account's character can never appear.
        /// </summary>
        public static List<IPlayer> SelectCharacters(uint accountId, IReadOnlyList<uint> sessionCharacterIds, IEnumerable<IPlayer> accountPlayers)
        {
            var byGuid = new Dictionary<uint, IPlayer>();

            if (accountPlayers != null)
            {
                foreach (var p in accountPlayers)
                {
                    if (p == null)
                        continue;

                    if (p.Account != null && p.Account.AccountId != accountId)
                        continue;

                    byGuid.TryAdd(p.Guid.Full, p);
                }
            }

            var result = new List<IPlayer>();
            var seen = new HashSet<uint>();

            if (sessionCharacterIds == null)
                return result;

            foreach (var id in sessionCharacterIds)
            {
                if (seen.Add(id) && byGuid.TryGetValue(id, out var p))
                    result.Add(p);
            }

            return result;
        }

        private static OfflineBonusSettings ReadOfflineBonusSettings() => new OfflineBonusSettings(
            PropertyManager.GetBool("offline_bonus_enabled").Item,
            PropertyManager.GetDouble("offline_bonus_multiplier").Item,
            PropertyManager.GetLong("offline_bonus_max_seconds", 86400).Item);

        /// <summary>
        /// The response body for one session. Disabled: <see cref="CharacterSummaryBuilder.DisabledJson"/>, without
        /// touching any of the sources (they are delegates so the disabled path reads nothing). Enabled: the summaries
        /// of <see cref="SelectCharacters"/>. Pure apart from reading each IPlayer's in-memory properties.
        /// </summary>
        public static string BuildResponseJson(bool enabled, uint accountId, IReadOnlyList<uint> sessionCharacterIds, Func<IEnumerable<IPlayer>> accountPlayers, double nowUnix, Func<OfflineBonusSettings> bonus, Func<IReadOnlyList<WorldEventTown>> towns)
        {
            if (!enabled)
                return CharacterSummaryBuilder.DisabledJson;

            var facts = SelectCharacters(accountId, sessionCharacterIds, accountPlayers())
                .Select(CharacterSummaryFacts.From)
                .ToList();

            return CharacterSummaryBuilder.Build(facts, nowUnix, bonus(), towns());
        }
    }
}
