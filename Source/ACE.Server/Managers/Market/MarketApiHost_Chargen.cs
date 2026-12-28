using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace ACE.Server.Managers.Market
{
    /// <summary>
    /// GET /v1/webclient/chargen: the DreamWeave web client's character-creation catalog (schema v1,
    /// ACE.Server.WebChargen.ChargenCatalog). Key-gated, NO session and NO write bucket, like /v1/materials:
    /// it is public game data (names and counts from the server's own dat, plus the owner's presets) that
    /// the market site caches and proxies.
    ///
    /// The body is the catalog service's pre-serialized JSON, sent verbatim. It is snake_case like every
    /// other route here, and the preset file, this body, the market proxy and the creator share that one
    /// schema (plan invariant 5). The reply is built per call from
    /// <see cref="MarketApiOptions.ChargenCatalogJson"/>, which reads olthoi_play_disabled live; null or a
    /// null result (the catalog failed to build at start) answers server_error.
    /// </summary>
    public static partial class MarketApiHost
    {
        private static void MapChargenRoutes(WebApplication a)
        {
            a.MapGet("/v1/webclient/chargen", (HttpContext ctx) => Guard(ctx, requireSession: false, isWrite: false, handler: _ =>
            {
                var json = options.ChargenCatalogJson?.Invoke();

                if (json == null)
                    return Error(MarketError.ServerError);

                return Results.Text(json, "application/json");
            }));
        }
    }
}
