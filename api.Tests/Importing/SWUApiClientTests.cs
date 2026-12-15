using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using api.Importing;
using Xunit;

namespace api.Tests.Importing;

/// <summary>
/// Unit tests for <see cref="SWUApiClient"/> covering Payload CMS query-string construction,
/// concurrent multi-bucket pagination, card/printing adaptation, retry behaviour, and error handling.
/// All tests use stub <see cref="HttpMessageHandler"/> implementations so no real network calls are made.
/// </summary>
public sealed class SWUApiClientTests
{
    private const string BaseAddress = "https://back.starwarsunlimited.com/api/";

    // ─── helpers ────────────────────────────────────────────────────────────

    private static SWUApiClient CreateClient(HttpMessageHandler handler)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri(BaseAddress) };
        return new SWUApiClient(http, TimeSpan.Zero);
    }

    private static object BuildPrintingDoc(
        string id,
        string title,
        int? legacyId = 1,
        string? legacyUid = "uid-1",
        string? cardUid = "card-uid-1",
        bool isDefault = true,
        string setCode = "SOR",
        string setName = "Spark of Rebellion",
        int? cardNumber = 1,
        string? variantName = "Standard",
        string? printingTypeSlug = "standard",
        bool hasFoil = false,
        string orientation = "vertical",
        string? updatedAt = "2026-12-14T20:00:00.000Z")
        => new
        {
            id,
            legacyId,
            legacyUid,
            importId = $"IMP-{id}",
            isDefault,
            cardNumber,
            orientation,
            hasFoil,
            locale = "en",
            createdAt = "2026-11-25T16:38:59.782Z",
            updatedAt,
            set = new
            {
                id = $"set-{setCode}",
                code = setCode,
                name = setName,
                legacyId = 1,
                releaseDate = "2024-03-08T00:00:00.000Z"
            },
            rarity = new { id = "r-1", name = "Common", code = "C" },
            variantType = variantName is null ? null : new { id = "vt-1", slug = variantName.ToLowerInvariant().Replace(' ', '-'), name = variantName },
            printingType = new { id = "pt-1", slug = printingTypeSlug, name = printingTypeSlug },
            artist = new { id = "a-1", name = "Test Artist" },
            cardImage = new { url = $"https://cdn.svc.asmodee.net/production-payload-swu/card_medias/{id}.png" },
            reverse = (object?)null,
            card = new
            {
                id = $"card-{id}",
                cardUID = cardUid,
                legacyId = legacyId ?? 99,
                title,
                subtitle = (string?)null,
                unique = true,
                cost = 3,
                power = 2,
                hp = 4,
                abilityText_html = "<div class=\"payload-richtext\"><p><strong>When Played:</strong> Draw a card.</p></div>",
                auxiliaryText_html = "<div class=\"payload-richtext\"></div>",
                updatedAt,
                types = new[] { new { id = "t-1", slug = "unit", name = "Unit" } },
                arenas = new[] { new { id = "ar-1", slug = "ground", name = "Ground" } },
                aspects = new[] { new { id = "as-1", slug = "vigilance", name = "Vigilance" } },
                traits = new[] { new { id = "tr-1", slug = "rebel", name = "Rebel" } },
                keywords = new[] { new { id = "kw-1", slug = "sentinel", name = "Sentinel" } },
                reverse = (object?)null
            }
        };

    private static string BuildEnvelope(
        object[]? leaders = null,
        int leadersTotal = -1,
        int leadersPages = -1,
        object[]? bases = null,
        int basesTotal = -1,
        int basesPages = -1,
        object[]? other = null,
        int otherTotal = -1,
        int otherPages = -1,
        int page = 1,
        int limit = 100)
    {
        leaders ??= [];
        bases ??= [];
        other ??= [];

        int lTotal = leadersTotal >= 0 ? leadersTotal : leaders.Length;
        int lPages = leadersPages >= 0 ? leadersPages : (lTotal > 0 ? 1 : 0);
        int bTotal = basesTotal >= 0 ? basesTotal : bases.Length;
        int bPages = basesPages >= 0 ? basesPages : (bTotal > 0 ? 1 : 0);
        int oTotal = otherTotal >= 0 ? otherTotal : other.Length;
        int oPages = otherPages >= 0 ? otherPages : (oTotal > 0 ? 1 : 0);

        return JsonSerializer.Serialize(new
        {
            leaders = new { docs = leaders, totalDocs = lTotal, limit, totalPages = lPages, page },
            bases = new { docs = bases, totalDocs = bTotal, limit, totalPages = bPages, page },
            other = new { docs = other, totalDocs = oTotal, limit, totalPages = oPages, page }
        });
    }

    private static string EmptyEnvelope(int page = 1)
        => BuildEnvelope(page: page);

    // ─── Handlers ───────────────────────────────────────────────────────────

    private sealed class CapturingHandler(string responseJson) : HttpMessageHandler
    {
        public List<Uri> CapturedRequests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            CapturedRequests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class PagedHandler(Dictionary<int, string> pages) : HttpMessageHandler
    {
        public ConcurrentBag<Uri> CapturedRequests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            CapturedRequests.Add(request.RequestUri!);
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            int page = int.TryParse(query["page"], out int p) ? p : 1;
            string json = pages.TryGetValue(page, out string? r) ? r : EmptyEnvelope(page);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class TransientStatusHandler(HttpStatusCode statusCode, string successJson, int failCount = 1)
        : HttpMessageHandler
    {
        private int _callCount;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _callCount) <= failCount)
                return Task.FromResult(new HttpResponseMessage(statusCode));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(successJson, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class ErrorHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(statusCode));
    }

    // ─── Query building ─────────────────────────────────────────────────────

    [Fact]
    public async Task GetAllCardsAsync_AlwaysRequestsEnLocaleAllPrintingsAndLimit100()
    {
        var handler = new CapturingHandler(BuildEnvelope(other: [BuildPrintingDoc("p-1", "Test Unit")]));
        var client = CreateClient(handler);

        await client.GetAllCardsAsync(new SWUCardFilter());

        var uri = Assert.Single(handler.CapturedRequests);
        Assert.EndsWith("/card-database/cards", uri.AbsolutePath);
        var query = HttpUtility.ParseQueryString(uri.Query);
        Assert.Equal("en", query["locale"]);
        Assert.Equal("all", query["filters[printingType]"]);
        Assert.Equal("100", query["limit"]);
        Assert.Equal("1", query["page"]);
        Assert.Null(query["filters[sets]"]);
    }

    [Fact]
    public async Task GetAllCardsAsync_WithExpansionId_IncludesSetsFilter()
    {
        var handler = new CapturingHandler(BuildEnvelope(other: [BuildPrintingDoc("p-1", "Test Unit")]));
        var client = CreateClient(handler);

        await client.GetAllCardsAsync(new SWUCardFilter(ExpansionId: "6ac5441c9f3ec0ea66b6a6ee"));

        var query = HttpUtility.ParseQueryString(handler.CapturedRequests[0].Query);
        Assert.Equal("6ac5441c9f3ec0ea66b6a6ee", query["filters[sets]"]);
    }

    [Fact]
    public async Task GetAllCardsAsync_WithExpansionCodeOnly_FiltersClientSideBySetCode()
    {
        var json = BuildEnvelope(other:
        [
            BuildPrintingDoc("p-1", "SOR Unit", legacyId: 1, legacyUid: "u1", setCode: "SOR"),
            BuildPrintingDoc("p-2", "SHD Unit", legacyId: 2, legacyUid: "u2", setCode: "SHD")
        ]);
        var client = CreateClient(new CapturingHandler(json));

        var result = await client.GetAllCardsAsync(new SWUCardFilter(ExpansionCode: "sor"));

        var item = Assert.Single(result);
        Assert.Equal("SOR Unit", item.Attributes?.Title);
    }

    [Fact]
    public async Task GetAllCardsAsync_WithUpdatedSince_FiltersClientSide()
    {
        var json = BuildEnvelope(other:
        [
            BuildPrintingDoc("p-old", "Old Card", legacyId: 1, legacyUid: "u1", updatedAt: "2026-11-01T00:00:00.000Z"),
            BuildPrintingDoc("p-new", "New Card", legacyId: 2, legacyUid: "u2", updatedAt: "2026-12-10T00:00:00.000Z")
        ]);
        var client = CreateClient(new CapturingHandler(json));
        var since = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        var result = await client.GetAllCardsAsync(new SWUCardFilter(UpdatedSince: since));

        var item = Assert.Single(result);
        Assert.Equal("New Card", item.Attributes?.Title);
    }

    // ─── Payload CMS field adaptation ───────────────────────────────────────

    [Fact]
    public async Task GetAllCardsAsync_AdaptsLeaderCardWithReverseOrientationHtmlAndMultiAspects()
    {
        const string json = """
            {
              "leaders": {
                "docs": [{
                  "id": "6b08305e6685a374245047e8",
                  "legacyId": 65888,
                  "legacyUid": null,
                  "importId": "0001a_SWHA_SBVLX_Darth Vader",
                  "isDefault": true,
                  "cardNumber": "001",
                  "orientation": "horizontal",
                  "hasFoil": false,
                  "locale": "en",
                  "set": {
                    "id": "set-ic27",
                    "code": "IC27",
                    "name": "Icons 2027 Edition",
                    "legacyId": 143,
                    "releaseDate": "2026-11-20T00:00:00.000Z"
                  },
                  "rarity": { "id": "r-s", "name": "Special", "code": "S" },
                  "variantType": { "id": "vt-s", "slug": "standard", "name": "Standard" },
                  "printingType": { "id": "pt-s", "slug": "standard", "name": "Original" },
                  "artist": null,
                  "cardImage": { "url": "https://cdn.svc.asmodee.net/production-payload-swu/card_medias/vader-front.png" },
                  "reverse": {
                    "cardImage": { "url": "https://cdn.svc.asmodee.net/production-payload-swu/card_medias/vader-back.png" },
                    "orientation": "vertical"
                  },
                  "card": {
                    "id": "c-vader",
                    "cardUID": "5222380842",
                    "legacyId": 65888,
                    "title": "Darth Vader",
                    "subtitle": "No One to Stop Us",
                    "cost": null,
                    "power": 5,
                    "hp": 7,
                    "upgradedPower": "+2",
                    "upgradedHp": "+3",
                    "abilityText_html": "<div class=\"payload-richtext\"><p><strong>Action:</strong> Draw a card.</p></div>",
                    "auxiliaryText_html": "<div class=\"payload-richtext\"><p><strong>Epic Action:</strong> Deploy this leader.</p></div>",
                    "types": [{ "id": "t-1", "slug": "leader", "name": "Leader" }],
                    "arenas": [{ "id": "ar-1", "slug": "ground", "name": "Ground" }],
                    "aspects": [
                      { "id": "as-1", "slug": "vigilance", "name": "Vigilance" },
                      { "id": "as-2", "slug": "vigilance", "name": "Vigilance" },
                      "unpopulated-id-ignored"
                    ],
                    "traits": [{ "id": "tr-1", "slug": "sith", "name": "Sith" }],
                    "keywords": [],
                    "reverse": {
                      "cost": 7,
                      "power": 5,
                      "hp": 7,
                      "abilityText_html": "<div class=\"payload-richtext\"><p><strong>On Attack:</strong> Deal 2 damage.</p></div>",
                      "types": [{ "id": "t-2", "slug": "leader-unit", "name": "Leader Unit" }]
                    }
                  }
                }],
                "totalDocs": 1, "limit": 100, "totalPages": 1, "page": 1
              },
              "bases": { "docs": [], "totalDocs": 0, "limit": 100, "totalPages": 0, "page": 1 },
              "other": { "docs": [], "totalDocs": 0, "limit": 100, "totalPages": 0, "page": 1 }
            }
            """;

        var client = CreateClient(new CapturingHandler(json));
        var record = Assert.Single(await client.GetAllCardsAsync(new SWUCardFilter()));
        var attrs = record.Attributes!;

        Assert.Equal(65888, record.Id);
        Assert.Equal("Darth Vader", attrs.Title);
        Assert.Equal("No One to Stop Us", attrs.Subtitle);
        Assert.Equal("5222380842", attrs.CardUid);
        Assert.Equal(1, attrs.CardNumber);
        Assert.Equal(7, attrs.Cost);
        Assert.Equal(5, attrs.Power);
        Assert.Equal(7, attrs.Hp);
        Assert.Equal(2, attrs.UpgradePower);
        Assert.Equal(3, attrs.UpgradeHp);
        Assert.Equal("Action: Draw a card.", attrs.Text);
        Assert.Equal("Epic Action: Deploy this leader.", attrs.EpicAction);
        Assert.Equal("On Attack: Deal 2 damage.", attrs.DeployBox);
        Assert.True(attrs.ArtFrontHorizontal);
        Assert.False(attrs.ArtBackHorizontal);
        Assert.Equal("https://cdn.svc.asmodee.net/production-payload-swu/card_medias/vader-front.png", attrs.ArtFront?.Data?.Attributes?.Url);
        Assert.Equal("https://cdn.svc.asmodee.net/production-payload-swu/card_medias/vader-back.png", attrs.ArtBack?.Data?.Attributes?.Url);
        Assert.Equal("Leader", attrs.Type?.Data?.Attributes?.Name);
        Assert.Equal("Leader Unit", attrs.Type2?.Data?.Attributes?.Name);
        Assert.Equal(["Vigilance", "Vigilance"], attrs.Aspects!);
        Assert.Equal("Special", attrs.Rarity);
        Assert.Equal("S", attrs.RarityDetails?.Character);
        Assert.Equal("IC27", attrs.Expansion?.Data?.Attributes?.Code);
        Assert.Equal(new DateOnly(2026, 11, 20), attrs.Expansion?.Data?.Attributes?.ReleaseDate);
    }

    [Fact]
    public async Task GetAllCardsAsync_NonDefaultPrintingWithoutLegacyUid_UsesPayloadIdAndLinksVariantOrReprint()
    {
        var json = BuildEnvelope(other:
        [
            BuildPrintingDoc(
                id: "6b08308f6685a37424508b2c",
                title: "Moff Gideon",
                legacyId: null,
                legacyUid: null,
                cardUid: "2284519061",
                isDefault: false,
                variantName: "Hyperspace Foil",
                printingTypeSlug: "variant",
                hasFoil: true),
            BuildPrintingDoc(
                id: "6b08308f6685a37424508b2d",
                title: "Moff Gideon",
                legacyId: null,
                legacyUid: null,
                cardUid: "2284519061",
                isDefault: false,
                variantName: "Standard",
                printingTypeSlug: "reprint",
                hasFoil: false)
        ]);

        var client = CreateClient(new CapturingHandler(json));
        var records = await client.GetAllCardsAsync(new SWUCardFilter());

        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.True(r.Id > 0));

        var variant = records[0].Attributes!;
        Assert.Equal("payload:6b08308f6685a37424508b2c", variant.CardUid);
        Assert.Equal("2284519061", variant.VariantOf?.Data?.Attributes?.CardUid);
        Assert.Null(variant.ReprintOf);
        Assert.True(variant.Hyperspace);

        var reprint = records[1].Attributes!;
        Assert.Equal("payload:6b08308f6685a37424508b2d", reprint.CardUid);
        Assert.Equal("2284519061", reprint.ReprintOf?.Data?.Attributes?.CardUid);
        Assert.Null(reprint.VariantOf);
    }

    // ─── Multi-bucket concurrent pagination ─────────────────────────────────

    [Fact]
    public async Task GetAllCardsAsync_FetchesAllPagesAcrossUnequalBuckets()
    {
        var pages = new Dictionary<int, string>
        {
            [1] = BuildEnvelope(
                leaders: [BuildPrintingDoc("l-1", "Leader 1", legacyId: 1, legacyUid: "l1")],
                leadersTotal: 1,
                leadersPages: 1,
                other: [BuildPrintingDoc("o-1", "Other 1", legacyId: 2, legacyUid: "o1")],
                otherTotal: 3,
                otherPages: 3,
                page: 1),
            [2] = BuildEnvelope(
                leaders: [],
                leadersTotal: 1,
                leadersPages: 1,
                other: [BuildPrintingDoc("o-2", "Other 2", legacyId: 3, legacyUid: "o2")],
                otherTotal: 3,
                otherPages: 3,
                page: 2),
            [3] = BuildEnvelope(
                leaders: [],
                leadersTotal: 1,
                leadersPages: 1,
                other: [BuildPrintingDoc("o-3", "Other 3", legacyId: 4, legacyUid: "o3")],
                otherTotal: 3,
                otherPages: 3,
                page: 3)
        };
        var handler = new PagedHandler(pages);
        var client = CreateClient(handler);

        var result = await client.GetAllCardsAsync(new SWUCardFilter());

        Assert.Equal(4, result.Count);
        Assert.Equal(3, handler.CapturedRequests.Count);
        Assert.Contains(result, r => r.Attributes?.Title == "Leader 1");
        Assert.Contains(result, r => r.Attributes?.Title == "Other 3");
    }

    [Fact]
    public async Task GetAllCardsAsync_EmptyResponse_ReturnsEmptyList()
    {
        var client = CreateClient(new CapturingHandler(EmptyEnvelope()));

        var result = await client.GetAllCardsAsync(new SWUCardFilter());

        Assert.Empty(result);
    }

    // ─── Validation, retries & errors ───────────────────────────────────────

    [Theory]
    [InlineData("""{"leaders":{"docs":[],"totalDocs":1,"limit":100,"totalPages":1,"page":1},"bases":{"docs":[],"totalDocs":0,"limit":100,"totalPages":0,"page":1},"other":{"docs":[],"totalDocs":0,"limit":100,"totalPages":0,"page":1}}""")]
    [InlineData("""{"leaders":{"docs":[],"totalDocs":0,"limit":0,"totalPages":0,"page":1},"bases":{"docs":[],"totalDocs":0,"limit":100,"totalPages":0,"page":1},"other":{"docs":[],"totalDocs":0,"limit":100,"totalPages":0,"page":1}}""")]
    public async Task GetAllCardsAsync_MalformedPagination_ThrowsInvalidOperationException(string json)
    {
        var client = CreateClient(new CapturingHandler(json));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAllCardsAsync(new SWUCardFilter()));
    }

    [Fact]
    public async Task GetAllCardsAsync_MissingPaginationCounters_ThrowsJsonException()
    {
        var client = CreateClient(new CapturingHandler(
            """{"leaders":{"docs":[]},"bases":{"docs":[]},"other":{"docs":[]}}"""));

        await Assert.ThrowsAsync<JsonException>(() => client.GetAllCardsAsync(new SWUCardFilter()));
    }

    [Fact]
    public async Task GetAllCardsAsync_RepeatedPrintingIdAcrossPages_ThrowsInvalidOperationException()
    {
        var pages = new Dictionary<int, string>
        {
            [1] = BuildEnvelope(other: [BuildPrintingDoc("dup-id", "Card 1")], otherTotal: 2, otherPages: 2, page: 1),
            [2] = BuildEnvelope(other: [BuildPrintingDoc("dup-id", "Card 1 Again")], otherTotal: 2, otherPages: 2, page: 2)
        };
        var client = CreateClient(new PagedHandler(pages));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAllCardsAsync(new SWUCardFilter()));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task GetAllCardsAsync_RetriesTransientStatus_ThenSucceeds(HttpStatusCode statusCode)
    {
        var json = BuildEnvelope(other: [BuildPrintingDoc("p-retry", "Retry Card")]);
        var client = CreateClient(new TransientStatusHandler(statusCode, json, failCount: 1));

        var result = await client.GetAllCardsAsync(new SWUCardFilter());

        var record = Assert.Single(result);
        Assert.Equal("Retry Card", record.Attributes?.Title);
    }

    [Fact]
    public async Task GetAllCardsAsync_ExceedsMaxRetries_ThrowsHttpRequestException()
    {
        var client = CreateClient(new TransientStatusHandler(HttpStatusCode.TooManyRequests, EmptyEnvelope(), failCount: 10));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAllCardsAsync(new SWUCardFilter()));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task GetAllCardsAsync_NonRetryableHttpError_ThrowsHttpRequestException(HttpStatusCode statusCode)
    {
        var client = CreateClient(new ErrorHandler(statusCode));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAllCardsAsync(new SWUCardFilter()));
    }

    [Fact]
    public async Task GetAllCardsAsync_RedirectResponse_ThrowsInvalidOperationException()
    {
        var client = CreateClient(new ErrorHandler(HttpStatusCode.Found));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAllCardsAsync(new SWUCardFilter()));
    }

    [Fact]
    public async Task GetAllCardsAsync_CancellationToken_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var client = CreateClient(new CapturingHandler(EmptyEnvelope()));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetAllCardsAsync(new SWUCardFilter(), cts.Token));
    }

    // ─── TryResolveExpansionIdAsync ──────────────────────────────────────────

    [Fact]
    public async Task TryResolveExpansionIdAsync_ResolvesSetValueByCodeOrName()
    {
        const string filtersJson = """
            {
              "sets": [
                { "id": "6a674a2cd90b41f5a138b089", "label": "Intro Battle: Hoth", "value": "6a674a2cd90b41f5a138b089", "code": "IBH" },
                { "id": "6ac5441c9f3ec0ea66b6a6ee", "label": "Icons 2027 Edition", "value": "6ac5441c9f3ec0ea66b6a6ee", "code": "IC27" }
              ]
            }
            """;
        var handler = new CapturingHandler(filtersJson);
        var client = CreateClient(handler);

        Assert.Equal("6ac5441c9f3ec0ea66b6a6ee", await client.TryResolveExpansionIdAsync("IC27"));
        Assert.Equal("6a674a2cd90b41f5a138b089", await client.TryResolveExpansionIdAsync("Intro Battle: Hoth"));
        Assert.EndsWith("/card-database/filters", handler.CapturedRequests[0].AbsolutePath);
    }

    [Fact]
    public async Task TryResolveExpansionIdAsync_ReturnsNull_WhenNotFoundOrHttpError()
    {
        var emptyClient = CreateClient(new CapturingHandler("""{"sets":[]}"""));
        Assert.Null(await emptyClient.TryResolveExpansionIdAsync("UNKNOWN"));

        var errorClient = CreateClient(new ErrorHandler(HttpStatusCode.InternalServerError));
        Assert.Null(await errorClient.TryResolveExpansionIdAsync("SOR"));
    }
}
