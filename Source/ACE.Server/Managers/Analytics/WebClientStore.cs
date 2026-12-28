using System.Collections.Generic;

namespace ACE.Server.Managers.Analytics
{
    /// <summary>The persistence the web client telemetry ingester needs. MySqlWebClientStore is the real one.</summary>
    internal interface IWebClientStore
    {
        /// <summary>INSERT IGNORE of a batch; returns the rows actually inserted (duplicate eids are skipped). Throws on a database failure.</summary>
        int InsertIgnore(IReadOnlyList<WebClientFirstMinuteRow> rows);

        /// <summary>Deletes rows older than <paramref name="retentionDays"/>.</summary>
        void Prune(int retentionDays);
    }

    /// <summary>The production store: ace_analytics through AnalyticsDatabase.</summary>
    internal sealed class MySqlWebClientStore : IWebClientStore
    {
        public int InsertIgnore(IReadOnlyList<WebClientFirstMinuteRow> rows) => AnalyticsDatabase.WriteWebClientFirstMinutes(rows);

        public void Prune(int retentionDays) => AnalyticsDatabase.PruneWebClientFirstMinutes(retentionDays);
    }
}
