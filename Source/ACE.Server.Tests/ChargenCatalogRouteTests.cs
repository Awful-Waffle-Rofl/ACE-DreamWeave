using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Managers.Market;
using ACE.Server.WebChargen;

namespace ACE.Server.Tests
{
    /// <summary>
    /// GET /v1/webclient/chargen over a real loopback Kestrel (the WebLaunchRouteTests shape): what the HTTP
    /// layer returns, not only what the catalog builder produces. The route's delegate is the one seam, as
    /// Program.cs wires it, so no PropertyManager value is read here.
    /// </summary>
    [TestClass]
    public class ChargenCatalogRouteTests
    {
        private const string Key = "chargen-test-key";

        private HttpClient client;

        [TestCleanup]
        public void Teardown()
        {
            client?.Dispose();
            MarketApiHost.Stop();
        }

        private void Start(Func<string> catalogJson)
        {
            MarketApiHost.Start(new MarketApiOptions
            {
                ListenUrl = "http://127.0.0.1:0",
                SharedKey = Key,
                MaxInFlight = 8,
                WriteRatePerMinute = 20,
                RequestTimeoutMs = 3000,
                ChargenCatalogJson = catalogJson,
            });

            client = new HttpClient { BaseAddress = new Uri(MarketApiHost.ListeningUrl) };
        }

        private async Task<(HttpStatusCode status, string contentType, string body)> Get(string key = Key)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/v1/webclient/chargen");

            if (key != null)
                request.Headers.Add("X-Market-Key", key);

            using var response = await client.SendAsync(request);
            return (response.StatusCode, response.Content.Headers.ContentType?.MediaType, await response.Content.ReadAsStringAsync());
        }

        private static WebClientChargenCatalog Fixture() => new WebClientChargenCatalog(olthoiDisabled =>
        {
            var rules = ChargenTestRules.Make();
            rules.Heritages[1].Enabled = !olthoiDisabled;
            return rules;
        }, ChargenTestRules.File(ChargenTestRules.GoodPreset()));

        [TestMethod]
        public async Task Route_ReturnsExactlyTheSerializedCatalog_AsJson()
        {
            var catalog = Fixture();
            Start(() => catalog.GetJson(false));

            var (status, contentType, body) = await Get();

            Assert.AreEqual(HttpStatusCode.OK, status);
            Assert.AreEqual("application/json", contentType);
            Assert.AreEqual(catalog.GetJson(false), body, "the HTTP body must be the catalog's own bytes, unwrapped and un-renamed");
            StringAssert.Contains(body, "\"template_option\":3", "snake_case schema keys survive the HTTP layer");
        }

        [TestMethod]
        public async Task Route_ReadsTheOlthoiFlagPerRequest()
        {
            var catalog = Fixture();
            var disabled = false;
            Start(() => catalog.GetJson(disabled));

            var (_, _, before) = await Get();
            disabled = true;
            var (_, _, after) = await Get();

            Assert.AreEqual(catalog.GetJson(false), before);
            Assert.AreEqual(catalog.GetJson(true), after);
            Assert.AreNotEqual(before, after);
        }

        [TestMethod]
        public async Task Route_WithoutTheKey_Is401WithZeroBytes()
        {
            Start(() => Fixture().GetJson(false));

            var (status, _, body) = await Get(key: null);

            Assert.AreEqual(HttpStatusCode.Unauthorized, status);
            Assert.AreEqual(0, body.Length);
        }

        [TestMethod]
        public async Task Route_WithNoCatalog_AnswersServerError()
        {
            Start(() => null);

            var (status, _, body) = await Get();

            Assert.AreEqual(HttpStatusCode.InternalServerError, status);
            StringAssert.Contains(body, "server_error");
        }

        [TestMethod]
        public async Task Route_WithTheDelegateUnset_AnswersServerError()
        {
            Start(null);

            var (status, _, _) = await Get();

            Assert.AreEqual(HttpStatusCode.InternalServerError, status);
        }
    }
}
