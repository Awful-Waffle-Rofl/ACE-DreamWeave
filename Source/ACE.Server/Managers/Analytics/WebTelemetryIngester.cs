using System;
using System.Collections.Generic;

using log4net;

namespace ACE.Server.Managers.Analytics
{
    /// <summary>
    /// Reads new lines from the relay's NDJSON files, parses them, inserts the good rows in batches, and only then commits the
    /// file offset. Runs on the AnalyticsManager worker thread. It does not catch: a failing store throws out of
    /// <see cref="Pass"/>, the chunk stays uncommitted, and the next pass re-reads it (eid UNIQUE plus INSERT IGNORE dedupes the part that landed).
    /// </summary>
    internal sealed class WebTelemetryIngester
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        internal static readonly TimeSpan PassInterval = TimeSpan.FromSeconds(30);
        internal static readonly TimeSpan DeleteInterval = TimeSpan.FromHours(1);
        internal const int InsertBatchRows = 200;

        private readonly IWebClientStore store;
        private readonly WebTelemetryFileTail tail;
        private DateTime lastPass = DateTime.MinValue;
        private DateTime lastDelete = DateTime.MinValue;

        public WebTelemetryIngester(string basePath, IWebClientStore store)
        {
            this.store = store ?? throw new ArgumentNullException(nameof(store));
            tail = new WebTelemetryFileTail(basePath);
        }

        public string BasePath => tail.BasePath;
        internal WebTelemetryFileTail Tail => tail;

        public long Inserted { get; private set; }
        public long Malformed { get; private set; }
        public long MissingEid { get; private set; }
        public long WrongOutcome { get; private set; }

        /// <summary>Runs a pass when <see cref="PassInterval"/> has elapsed. lastPass is set BEFORE the pass, so a throwing store is retried in 30 s, not on the next 1 s tick.</summary>
        public bool PassIfDue(DateTime nowUtc)
        {
            if (nowUtc - lastPass < PassInterval)
                return false;
            lastPass = nowUtc;
            Pass(nowUtc);
            return true;
        }

        public void Pass(DateTime nowUtc)
        {
            long insertedBefore = Inserted, malformedBefore = Malformed, missingBefore = MissingEid, wrongBefore = WrongOutcome;

            foreach (var chunk in tail.ReadNew(nowUtc))
            {
                long malformed = chunk.OverlongSkipped, missingEid = 0, wrong = 0, inserted = 0;
                var rows = new List<WebClientFirstMinuteRow>();

                foreach (var line in chunk.Lines)
                {
                    switch (WebTelemetryLine.TryParse(line, out var row))
                    {
                        case WebTelemetryLineResult.Ok: rows.Add(row); break;
                        case WebTelemetryLineResult.MissingEid: missingEid++; break;
                        case WebTelemetryLineResult.WrongOutcome: wrong++; break;
                        default: malformed++; break;
                    }
                }

                for (int i = 0; i < rows.Count; i += InsertBatchRows)
                {
                    int n = Math.Min(InsertBatchRows, rows.Count - i);
                    inserted += store.InsertIgnore(rows.GetRange(i, n)); // a throw leaves the chunk uncommitted
                }

                // Committed even when the chunk had no lines: the tail advances EndOffset over blank lines, and skipping the commit would re-read them forever.
                tail.Commit(chunk);
                Inserted += inserted;
                Malformed += malformed;
                MissingEid += missingEid;
                WrongOutcome += wrong;
            }

            if (nowUtc - lastDelete >= DeleteInterval)
            {
                lastDelete = nowUtc;
                tail.DeleteOldFiles(nowUtc);
            }

            if (Inserted != insertedBefore || Malformed != malformedBefore || MissingEid != missingBefore || WrongOutcome != wrongBefore)
                log.Info($"AnalyticsManager: web telemetry +{Inserted - insertedBefore} rows ({Malformed} malformed, {MissingEid} without eid, {WrongOutcome} other outcome so far)");
        }
    }
}
