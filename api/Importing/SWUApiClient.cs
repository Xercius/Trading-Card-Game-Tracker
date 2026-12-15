using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Web;

namespace api.Importing;

// ──────────────────────────────────────────────────────────────────────────────
// Public contract
// ──────────────────────────────────────────────────────────────────────────────

/// <summary>Filter parameters forwarded to the SWU card-database endpoint.</summary>
internal sealed record SWUCardFilter(
    string? ExpansionCode = null,
    string? ExpansionId = null,
    DateTimeOffset? UpdatedSince = null);

/// <summary>HTTP client abstraction for the Star Wars: Unlimited card-data API.</summary>
internal interface ISWUApiClient
{
    /// <summary>
    /// Fetches all card printings that match <paramref name="filter"/>, paging through every
    /// page of the Payload CMS card-database endpoint automatically.
    /// </summary>
    /// <param name="filter">Expansion and date-range constraints.</param>
    /// <param name="ct">Propagated cancellation token.</param>
    /// <returns>All matching normalized <see cref="StrapiRecord"/> objects.</returns>
    Task<IReadOnlyList<StrapiRecord>> GetAllCardsAsync(SWUCardFilter filter, CancellationToken ct = default);

    /// <summary>
    /// Resolves an expansion code or name (e.g. <c>"SOR"</c> or <c>"Spark of Rebellion"</c>)
    /// to its internal Payload CMS set ID. Returns <c>null</c> if the lookup request fails
    /// or no match is found, allowing callers to fall back to client-side code filtering.
    /// </summary>
    Task<string?> TryResolveExpansionIdAsync(string code, CancellationToken ct = default);
}

// ──────────────────────────────────────────────────────────────────────────────
// Implementation
// ──────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Dedicated HTTP client for the Star Wars: Unlimited official Payload CMS API
/// (<c>https://back.starwarsunlimited.com/api/</c>).
/// <para>
/// Fetches all printings from <c>card-database/cards</c> using bounded concurrency across
/// pages, adapts Payload CMS documents into <see cref="StrapiRecord"/> for the shared
/// importer pipeline, and automatically retries transient HTTP 429/502/503/504 responses
/// using exponential back-off.
/// </para>
/// </summary>
internal sealed partial class SWUApiClient : ISWUApiClient
{
    private const int PageSize = 100;
    private const int MaxRetries = 3;
    private const int MaxConcurrentPages = 4;

    private readonly HttpClient _http;
    private readonly TimeSpan _retryBaseDelay;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Initialises the client using the typed <see cref="HttpClient"/> injected by DI.</summary>
    public SWUApiClient(HttpClient http)
        : this(http, TimeSpan.FromSeconds(1))
    {
    }

    internal SWUApiClient(HttpClient http, TimeSpan retryBaseDelay)
    {
        _http = http;
        _retryBaseDelay = retryBaseDelay;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<StrapiRecord>> GetAllCardsAsync(
        SWUCardFilter filter,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var firstPage = await FetchCardDatabasePageAsync(filter, page: 1, ct);
        ValidateFirstPage(firstPage);

        var expectedLeaders = firstPage.Leaders!;
        var expectedBases = firstPage.Bases!;
        var expectedOther = firstPage.Other!;

        int maxPages = Math.Max(
            expectedLeaders.TotalPages,
            Math.Max(expectedBases.TotalPages, expectedOther.TotalPages));

        if (maxPages == 0)
            return [];

        var pages = new PayloadCardDatabaseResponse[maxPages];
        pages[0] = firstPage;

        if (maxPages > 1)
        {
            using var gate = new SemaphoreSlim(MaxConcurrentPages, MaxConcurrentPages);
            var tasks = Enumerable.Range(2, maxPages - 1).Select(async pageNumber =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var pageResponse = await FetchCardDatabasePageAsync(filter, pageNumber, ct);
                    ValidateSubsequentPage(pageResponse, pageNumber, expectedLeaders, expectedBases, expectedOther);
                    pages[pageNumber - 1] = pageResponse;
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(tasks);
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        int leadersCount = 0;
        int basesCount = 0;
        int otherCount = 0;
        var allDocs = new List<PayloadPrintingDoc>(
            expectedLeaders.TotalDocs + expectedBases.TotalDocs + expectedOther.TotalDocs);

        foreach (var page in pages)
        {
            CollectBucket(page.Leaders!.Docs!, ref leadersCount, seenIds, allDocs);
            CollectBucket(page.Bases!.Docs!, ref basesCount, seenIds, allDocs);
            CollectBucket(page.Other!.Docs!, ref otherCount, seenIds, allDocs);
        }

        if (leadersCount != expectedLeaders.TotalDocs
            || basesCount != expectedBases.TotalDocs
            || otherCount != expectedOther.TotalDocs)
        {
            throw new InvalidOperationException("Incomplete pagination response from Star Wars: Unlimited API.");
        }

        IEnumerable<PayloadPrintingDoc> filtered = allDocs;
        if (string.IsNullOrWhiteSpace(filter.ExpansionId) && !string.IsNullOrWhiteSpace(filter.ExpansionCode))
        {
            var code = filter.ExpansionCode.Trim();
            filtered = filtered.Where(doc =>
                string.Equals(doc.Set?.Code?.Trim(), code, StringComparison.OrdinalIgnoreCase));
        }

        if (filter.UpdatedSince is { } since)
        {
            filtered = filtered.Where(doc =>
            {
                var updated = doc.UpdatedAt ?? doc.Card?.UpdatedAt;
                return updated is null || updated > since;
            });
        }

        return filtered.Select(MapToStrapiRecord).ToList();
    }

    /// <inheritdoc/>
    public async Task<string?> TryResolveExpansionIdAsync(string code, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code))
            return null;

        try
        {
            var normalized = code.Trim();
            var filters = await FetchJsonAsync<PayloadFiltersResponse>("card-database/filters?locale=en", ct);
            var match = filters.Sets?.FirstOrDefault(set =>
                string.Equals(set.Code?.Trim(), normalized, StringComparison.OrdinalIgnoreCase)
                || string.Equals(set.Id?.Trim(), normalized, StringComparison.OrdinalIgnoreCase)
                || string.Equals(set.Value?.Trim(), normalized, StringComparison.OrdinalIgnoreCase)
                || string.Equals(set.Label?.Trim(), normalized, StringComparison.OrdinalIgnoreCase));

            return string.IsNullOrWhiteSpace(match?.Value) ? match?.Id : match.Value;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Pagination & HTTP helpers
    // ──────────────────────────────────────────────────────────────────────────

    private static string BuildCardDatabaseQuery(SWUCardFilter filter, int page)
    {
        var qs = HttpUtility.ParseQueryString(string.Empty);
        qs["locale"] = "en";
        qs["filters[printingType]"] = "all";

        if (!string.IsNullOrWhiteSpace(filter.ExpansionId))
            qs["filters[sets]"] = filter.ExpansionId.Trim();

        qs["limit"] = PageSize.ToString(CultureInfo.InvariantCulture);
        qs["page"] = page.ToString(CultureInfo.InvariantCulture);
        return qs.ToString()!;
    }

    private Task<PayloadCardDatabaseResponse> FetchCardDatabasePageAsync(
        SWUCardFilter filter,
        int page,
        CancellationToken ct)
    {
        var qs = BuildCardDatabaseQuery(filter, page);
        return FetchJsonAsync<PayloadCardDatabaseResponse>($"card-database/cards?{qs}", ct);
    }

    private async Task<T> FetchJsonAsync<T>(string relativeUrl, CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            using var response = await _http.GetAsync(relativeUrl, HttpCompletionOption.ResponseHeadersRead, ct);

            if (IsRetryableStatus(response.StatusCode) && attempt < MaxRetries)
            {
                var delay = response.Headers.RetryAfter?.Delta
                    ?? TimeSpan.FromMilliseconds(_retryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt));
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct);
                attempt++;
                continue;
            }

            ImportHttpGuard.EnsureNotRedirect(response);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var bytes = await ImportHttpGuard.ReadStreamWithLimitAsync(stream, ImportHttpGuard.DefaultMaxJsonBytes, ct);
            return JsonSerializer.Deserialize<T>(bytes, JsonOptions)
                   ?? throw new InvalidOperationException("Empty response from Star Wars: Unlimited API.");
        }
    }

    private static bool IsRetryableStatus(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private static void ValidateFirstPage(PayloadCardDatabaseResponse page)
    {
        ValidateBucketFirstPage(page.Leaders);
        ValidateBucketFirstPage(page.Bases);
        ValidateBucketFirstPage(page.Other);
    }

    private static void ValidateBucketFirstPage(PayloadPagedBucket? bucket)
    {
        if (bucket?.Docs is null
            || bucket.Page != 1
            || bucket.Limit <= 0
            || bucket.TotalPages < 0
            || bucket.TotalDocs < 0
            || (bucket.TotalPages == 0 && (bucket.TotalDocs != 0 || bucket.Docs.Count != 0))
            || bucket.Docs.Count > bucket.Limit
            || (bucket.TotalDocs > 0 && bucket.Docs.Count == 0))
        {
            throw new InvalidOperationException("Invalid pagination response from Star Wars: Unlimited API.");
        }
    }

    private static void ValidateSubsequentPage(
        PayloadCardDatabaseResponse response,
        int expectedPage,
        PayloadPagedBucket expectedLeaders,
        PayloadPagedBucket expectedBases,
        PayloadPagedBucket expectedOther)
    {
        ValidateBucketSubsequentPage(response.Leaders, expectedPage, expectedLeaders);
        ValidateBucketSubsequentPage(response.Bases, expectedPage, expectedBases);
        ValidateBucketSubsequentPage(response.Other, expectedPage, expectedOther);
    }

    private static void ValidateBucketSubsequentPage(
        PayloadPagedBucket? bucket,
        int expectedPage,
        PayloadPagedBucket firstPageBucket)
    {
        if (bucket?.Docs is null
            || bucket.Page != expectedPage
            || bucket.Limit <= 0
            || bucket.TotalPages != firstPageBucket.TotalPages
            || bucket.TotalDocs != firstPageBucket.TotalDocs
            || bucket.Docs.Count > bucket.Limit
            || (expectedPage <= firstPageBucket.TotalPages && firstPageBucket.TotalDocs > 0 && bucket.Docs.Count == 0)
            || (expectedPage > firstPageBucket.TotalPages && bucket.Docs.Count != 0))
        {
            throw new InvalidOperationException("Invalid pagination response from Star Wars: Unlimited API.");
        }
    }

    private static void CollectBucket(
        List<PayloadPrintingDoc> docs,
        ref int bucketCount,
        HashSet<string> seenIds,
        List<PayloadPrintingDoc> target)
    {
        foreach (var doc in docs)
        {
            var identityKey = !string.IsNullOrWhiteSpace(doc.Id)
                ? doc.Id.Trim()
                : doc.LegacyId is > 0 ? $"legacy:{doc.LegacyId.Value}" : null;

            if (identityKey is not null && !seenIds.Add(identityKey))
                throw new InvalidOperationException("Repeated card identity in Star Wars: Unlimited API pagination.");

            target.Add(doc);
            bucketCount++;
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Payload CMS -> StrapiRecord adapter
    // ──────────────────────────────────────────────────────────────────────────

    internal static StrapiRecord MapToStrapiRecord(PayloadPrintingDoc doc)
    {
        var card = doc.Card ?? throw new InvalidOperationException($"SWU printing '{doc.Id}' is missing its card payload.");

        int sourceId = doc.LegacyId is > 0
            ? doc.LegacyId.Value
            : ComputeDeterministicPositiveId(!string.IsNullOrWhiteSpace(doc.Id) ? doc.Id : $"{card.CardUid}:{doc.Set?.Code}:{doc.CardNumber}");

        string? baseCardUid = string.IsNullOrWhiteSpace(card.CardUid) ? null : card.CardUid.Trim();
        string? printingUid = !string.IsNullOrWhiteSpace(doc.LegacyUid)
            ? doc.LegacyUid.Trim()
            : (doc.IsDefault && baseCardUid is not null
                ? baseCardUid
                : (!string.IsNullOrWhiteSpace(doc.Id) ? $"payload:{doc.Id.Trim()}" : baseCardUid));

        string variantName = !string.IsNullOrWhiteSpace(doc.VariantType?.Name)
            ? doc.VariantType.Name.Trim()
            : (doc.HasFoil ? "Standard Foil" : "Standard");
        bool isFoil = doc.HasFoil || variantName.Contains("Foil", StringComparison.OrdinalIgnoreCase);

        var variantTypes = new StrapiRelationList<SwuVariantTypeAttributes>(
        [
            new StrapiRelationData<SwuVariantTypeAttributes>(
                0,
                new SwuVariantTypeAttributes(variantName, doc.VariantType?.Slug, isFoil))
        ]);

        StrapiRelation<SwuVariantRefAttributes>? variantOf = null;
        StrapiRelation<SwuVariantRefAttributes>? reprintOf = null;
        if (!doc.IsDefault && baseCardUid is not null && !string.Equals(printingUid, baseCardUid, StringComparison.Ordinal))
        {
            var refRelation = new StrapiRelation<SwuVariantRefAttributes>(
                new StrapiRelationData<SwuVariantRefAttributes>(
                    card.LegacyId ?? 0,
                    new SwuVariantRefAttributes(card.Title, baseCardUid)));
            if (string.Equals(doc.PrintingType?.Slug, "reprint", StringComparison.OrdinalIgnoreCase))
                reprintOf = refRelation;
            else
                variantOf = refRelation;
        }

        DateOnly? releaseDate = doc.Set?.ReleaseDate is { } rd
            ? DateOnly.FromDateTime(rd.UtcDateTime)
            : null;
        var expansion = doc.Set is null
            ? null
            : new StrapiRelation<SwuExpansionAttributes>(
                new StrapiRelationData<SwuExpansionAttributes>(
                    doc.Set.LegacyId ?? 0,
                    new SwuExpansionAttributes(doc.Set.Name, doc.Set.Code, releaseDate)));

        var rarity = doc.Rarity is null || string.IsNullOrWhiteSpace(doc.Rarity.Name)
            ? null
            : new SwuRarityAttributes(doc.Rarity.Name.Trim(), doc.Rarity.Code?.Trim());

        var primaryType = card.Types?.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Name));
        var secondaryType = card.Types?.Where(t => !string.IsNullOrWhiteSpace(t.Name)).Skip(1).FirstOrDefault()
            ?? card.Reverse?.Types?.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Name)
                && !string.Equals(t.Name, primaryType?.Name, StringComparison.OrdinalIgnoreCase));

        var typeRel = primaryType is null
            ? null
            : new StrapiRelation<SwuTypeAttributes>(
                new StrapiRelationData<SwuTypeAttributes>(0, new SwuTypeAttributes(primaryType.Name, primaryType.Name)));
        var type2Rel = secondaryType is null
            ? null
            : new StrapiRelation<SwuTypeAttributes>(
                new StrapiRelationData<SwuTypeAttributes>(0, new SwuTypeAttributes(secondaryType.Name, secondaryType.Name)));

        var sourceAspects = card.Aspects is { Count: > 0 } ? card.Aspects : card.Reverse?.Aspects;
        var aspectDetails = sourceAspects?
            .Where(a => !string.IsNullOrWhiteSpace(a.Name))
            .Select(a => new SwuAspectAttributes(a.Name!.Trim()))
            .ToArray();

        var sourceArenas = card.Arenas is { Count: > 0 } ? card.Arenas : card.Reverse?.Arenas;
        var arenas = sourceArenas?
            .Where(a => !string.IsNullOrWhiteSpace(a.Name))
            .Select(a => a.Name!.Trim())
            .ToArray();

        var sourceTraits = card.Traits is { Count: > 0 } ? card.Traits : card.Reverse?.Traits;
        var traits = sourceTraits?
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .Select(t => t.Name!.Trim())
            .ToArray();

        var sourceKeywords = card.Keywords is { Count: > 0 } ? card.Keywords : card.Reverse?.Keywords;
        var keywords = sourceKeywords?
            .Where(k => !string.IsNullOrWhiteSpace(k.Name))
            .Select(k => k.Name!.Trim())
            .ToArray();

        string? textStyled = NormalizeHtml(card.AbilityTextHtml);
        string? text = StripHtml(textStyled);
        string? epicActionStyled = NormalizeHtml(card.AuxiliaryTextHtml);
        string? epicAction = StripHtml(epicActionStyled);
        string? deployBoxStyled = NormalizeHtml(card.Reverse?.AbilityTextHtml);
        string? deployBox = StripHtml(deployBoxStyled);

        var artFront = ToImageRelation(doc.CardImage?.Url);
        var artBack = ToImageRelation(doc.Reverse?.CardImage?.Url);

        bool? artFrontHorizontal = string.IsNullOrWhiteSpace(doc.Orientation)
            ? null
            : string.Equals(doc.Orientation.Trim(), "horizontal", StringComparison.OrdinalIgnoreCase);
        bool? artBackHorizontal = string.IsNullOrWhiteSpace(doc.Reverse?.Orientation)
            ? null
            : string.Equals(doc.Reverse.Orientation.Trim(), "horizontal", StringComparison.OrdinalIgnoreCase);

        var attributes = new SwuCardAttributes(
            Title: card.Title,
            Subtitle: card.Subtitle,
            CardUid: printingUid,
            SerialCode: doc.ImportId,
            Locale: string.IsNullOrWhiteSpace(doc.Locale) ? "en" : doc.Locale,
            CardNumber: doc.CardNumber,
            RarityDetails: rarity,
            Text: text,
            Artist: doc.Artist?.Name,
            Cost: card.Cost ?? card.Reverse?.Cost,
            Power: card.Power ?? card.Reverse?.Power,
            Health: card.Hp ?? card.Reverse?.Hp,
            Arena: arenas?.FirstOrDefault(),
            AspectDetails: aspectDetails,
            Traits: traits,
            Keywords: keywords,
            CreatedAt: doc.CreatedAt,
            UpdatedAt: doc.UpdatedAt ?? card.UpdatedAt,
            PublishedAt: null,
            Type: typeRel,
            Expansion: expansion,
            VariantTypes: variantTypes,
            VariantOf: variantOf,
            ReprintOf: reprintOf,
            ArtFront: artFront,
            ArtBack: artBack,
            TextStyled: textStyled,
            Type2: type2Rel,
            Arenas: arenas,
            AspectDuplicateDetails: null,
            ArtFrontHorizontal: artFrontHorizontal,
            ArtBackHorizontal: artBackHorizontal,
            Hp: card.Hp ?? card.Reverse?.Hp,
            DeployBox: deployBox,
            DeployBoxStyled: deployBoxStyled,
            EpicAction: epicAction,
            EpicActionStyled: epicActionStyled,
            Hyperspace: variantName.Contains("Hyperspace", StringComparison.OrdinalIgnoreCase),
            Showcase: variantName.Contains("Showcase", StringComparison.OrdinalIgnoreCase),
            UpgradeHp: card.UpgradedHp,
            UpgradePower: card.UpgradedPower);

        return new StrapiRecord(sourceId, attributes);
    }

    private static StrapiRelation<SwuImageAttributes>? ToImageRelation(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        return new StrapiRelation<SwuImageAttributes>(
            new StrapiRelationData<SwuImageAttributes>(0, new SwuImageAttributes(url.Trim(), null)));
    }

    private static int ComputeDeterministicPositiveId(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        int value = BitConverter.ToInt32(hash, 0) & int.MaxValue;
        return value == 0 ? 1 : value;
    }

    private static string? NormalizeHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return null;

        var stripped = StripHtml(html);
        return string.IsNullOrWhiteSpace(stripped) ? null : html.Trim();
    }

    private static string? StripHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return null;

        var withBreaks = BlockTagRegex().Replace(html, "\n");
        var withoutTags = HtmlTagRegex().Replace(withBreaks, string.Empty);
        var decoded = WebUtility.HtmlDecode(withoutTags);
        var lines = decoded
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => WhitespaceRegex().Replace(line, " ").Trim())
            .Where(line => line.Length > 0);
        var result = string.Join("\n", lines);
        return result.Length == 0 ? null : result;
    }

    [GeneratedRegex(@"</(?:p|div|li|br)\s*>|<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTagRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}

// ──────────────────────────────────────────────────────────────────────────────
// Strapi response models  (internal; shared with SwuDbImporter)
// ──────────────────────────────────────────────────────────────────────────────

internal sealed record StrapiPagedResponse(
    [property: JsonPropertyName("data")] List<StrapiRecord>? Data,
    [property: JsonPropertyName("meta")] StrapiMeta? Meta);

internal sealed record StrapiMeta(
    [property: JsonPropertyName("pagination")] StrapiPagination? Pagination);

internal sealed record StrapiPagination(
    [property: JsonRequired]
    [property: JsonPropertyName("page")] int Page,
    [property: JsonRequired]
    [property: JsonPropertyName("pageSize")] int PageSize,
    [property: JsonRequired]
    [property: JsonPropertyName("pageCount")] int PageCount,
    [property: JsonRequired]
    [property: JsonPropertyName("total")] int Total);

internal sealed record StrapiRecord(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("attributes")] SwuCardAttributes? Attributes);

[method: JsonConstructor]
internal sealed record SwuCardAttributes(
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("subtitle")] string? Subtitle,
    [property: JsonPropertyName("cardUid")] string? CardUid,
    [property: JsonPropertyName("serialCode")] string? SerialCode,
    [property: JsonPropertyName("locale")] string? Locale,
    [property: JsonPropertyName("cardNumber")] int? CardNumber,
    [property: JsonConverter(typeof(SwuRarityConverter))]
    [property: JsonPropertyName("rarity")] SwuRarityAttributes? RarityDetails,
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("artist")] string? Artist,
    [property: JsonPropertyName("cost")] int? Cost,
    [property: JsonPropertyName("power")] int? Power,
    [property: JsonPropertyName("health")] int? Health,
    [property: JsonPropertyName("arena")] string? Arena,
    [property: JsonConverter(typeof(SwuAspectListConverter))]
    [property: JsonPropertyName("aspects")] SwuAspectAttributes[]? AspectDetails,
    [property: JsonConverter(typeof(SwuNameListConverter))]
    [property: JsonPropertyName("traits")] string[]? Traits,
    [property: JsonConverter(typeof(SwuNameListConverter))]
    [property: JsonPropertyName("keywords")] string[]? Keywords,
    [property: JsonPropertyName("createdAt")] DateTimeOffset? CreatedAt,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset? UpdatedAt,
    [property: JsonPropertyName("publishedAt")] DateTimeOffset? PublishedAt,
    [property: JsonPropertyName("type")] StrapiRelation<SwuTypeAttributes>? Type,
    [property: JsonPropertyName("expansion")] StrapiRelation<SwuExpansionAttributes>? Expansion,
    [property: JsonPropertyName("variantTypes")] StrapiRelationList<SwuVariantTypeAttributes>? VariantTypes,
    [property: JsonPropertyName("variantOf")] StrapiRelation<SwuVariantRefAttributes>? VariantOf,
    [property: JsonPropertyName("reprintOf")] StrapiRelation<SwuVariantRefAttributes>? ReprintOf,
    [property: JsonPropertyName("artFront")] StrapiRelation<SwuImageAttributes>? ArtFront,
    [property: JsonPropertyName("artBack")] StrapiRelation<SwuImageAttributes>? ArtBack,
    [property: JsonPropertyName("textStyled")] string? TextStyled = null,
    [property: JsonPropertyName("type2")] StrapiRelation<SwuTypeAttributes>? Type2 = null,
    [property: JsonConverter(typeof(SwuNameListConverter))]
    [property: JsonPropertyName("arenas")] string[]? Arenas = null,
    [property: JsonConverter(typeof(SwuAspectListConverter))]
    [property: JsonPropertyName("aspectDuplicates")] SwuAspectAttributes[]? AspectDuplicateDetails = null,
    [property: JsonPropertyName("artFrontHorizontal")] bool? ArtFrontHorizontal = null,
    [property: JsonPropertyName("artBackHorizontal")] bool? ArtBackHorizontal = null,
    [property: JsonPropertyName("hp")] int? Hp = null,
    [property: JsonPropertyName("deployBox")] string? DeployBox = null,
    [property: JsonPropertyName("deployBoxStyled")] string? DeployBoxStyled = null,
    [property: JsonPropertyName("epicAction")] string? EpicAction = null,
    [property: JsonPropertyName("epicActionStyled")] string? EpicActionStyled = null,
    [property: JsonPropertyName("rules")] string? Rules = null,
    [property: JsonPropertyName("rulesStyled")] string? RulesStyled = null,
    [property: JsonPropertyName("hyperspace")] bool? Hyperspace = null,
    [property: JsonPropertyName("showcase")] bool? Showcase = null,
    [property: JsonPropertyName("upgradeHp")] int? UpgradeHp = null,
    [property: JsonPropertyName("upgradePower")] int? UpgradePower = null)
{
    public SwuCardAttributes(
        string? Title,
        string? Subtitle,
        string? CardUid,
        string? SerialCode,
        string? Locale,
        int? CardNumber,
        string? Rarity,
        string? Text,
        string? Artist,
        int? Cost,
        int? Power,
        int? Health,
        string? Arena,
        string[]? Aspects,
        string[]? Traits,
        string[]? Keywords,
        DateTimeOffset? CreatedAt,
        DateTimeOffset? UpdatedAt,
        DateTimeOffset? PublishedAt,
        StrapiRelation<SwuTypeAttributes>? Type,
        StrapiRelation<SwuExpansionAttributes>? Expansion,
        StrapiRelationList<SwuVariantTypeAttributes>? VariantTypes,
        StrapiRelation<SwuVariantRefAttributes>? VariantOf,
        StrapiRelation<SwuVariantRefAttributes>? ReprintOf,
        StrapiRelation<SwuImageAttributes>? ArtFront,
        StrapiRelation<SwuImageAttributes>? ArtBack,
        string? TextStyled = null,
        StrapiRelation<SwuTypeAttributes>? Type2 = null,
        string[]? Arenas = null,
        string[]? AspectDuplicates = null,
        bool? ArtFrontHorizontal = null,
        bool? ArtBackHorizontal = null,
        int? Hp = null,
        string? DeployBox = null,
        string? DeployBoxStyled = null,
        string? EpicAction = null,
        string? EpicActionStyled = null,
        string? Rules = null,
        string? RulesStyled = null,
        bool? Hyperspace = null,
        bool? Showcase = null,
        int? UpgradeHp = null,
        int? UpgradePower = null)
        : this(
            Title,
            Subtitle,
            CardUid,
            SerialCode,
            Locale,
            CardNumber,
            Rarity is null ? null : new SwuRarityAttributes(Rarity),
            Text,
            Artist,
            Cost,
            Power,
            Health,
            Arena,
            Aspects?.Select(a => new SwuAspectAttributes(a)).ToArray(),
            Traits,
            Keywords,
            CreatedAt,
            UpdatedAt,
            PublishedAt,
            Type,
            Expansion,
            VariantTypes,
            VariantOf,
            ReprintOf,
            ArtFront,
            ArtBack,
            TextStyled,
            Type2,
            Arenas,
            AspectDuplicates?.Select(a => new SwuAspectAttributes(a)).ToArray(),
            ArtFrontHorizontal,
            ArtBackHorizontal,
            Hp,
            DeployBox,
            DeployBoxStyled,
            EpicAction,
            EpicActionStyled,
            Rules,
            RulesStyled,
            Hyperspace,
            Showcase,
            UpgradeHp,
            UpgradePower)
    {
    }

    [JsonIgnore]
    public string? Rarity => RarityDetails?.Name;

    [JsonIgnore]
    public string[]? Aspects => AspectDetails?.Select(a => a.Name!).ToArray();

    [JsonIgnore]
    public string[]? AspectDuplicates => AspectDuplicateDetails?.Select(a => a.Name!).ToArray();
}

internal sealed record StrapiRelation<T>(
    [property: JsonPropertyName("data")] StrapiRelationData<T>? Data);

internal sealed record StrapiRelationList<T>(
    [property: JsonPropertyName("data")] List<StrapiRelationData<T>>? Data);

internal sealed record StrapiRelationData<T>(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("attributes")] T? Attributes);

internal sealed record SwuNameAttributes(
    [property: JsonPropertyName("name")] string? Name);

internal sealed record SwuRarityAttributes(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("character")] string? Character = null,
    [property: JsonPropertyName("color")] string? Color = null);

internal sealed record SwuAspectAttributes(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("color")] string? Color = null);

/// <summary>Normalizes a live Strapi relationship or legacy string to its name.</summary>
internal sealed class SwuNameConverter : JsonConverter<string>
{
    /// <inheritdoc/>
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return reader.GetString();

        var relationship = JsonSerializer.Deserialize<StrapiRelation<SwuNameAttributes>>(ref reader, options);
        return relationship?.Data?.Attributes?.Name;
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        => writer.WriteStringValue(value);
}

/// <summary>Normalizes a live Strapi rarity relationship or legacy string to <see cref="SwuRarityAttributes"/>.</summary>
internal sealed class SwuRarityConverter : JsonConverter<SwuRarityAttributes>
{
    /// <inheritdoc/>
    public override SwuRarityAttributes? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return new SwuRarityAttributes(reader.GetString());

        var relationship = JsonSerializer.Deserialize<StrapiRelation<SwuRarityAttributes>>(ref reader, options);
        return relationship?.Data?.Attributes;
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, SwuRarityAttributes value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, new StrapiRelation<SwuRarityAttributes>(new StrapiRelationData<SwuRarityAttributes>(0, value)), options);
}

/// <summary>Normalizes live Strapi aspect relationships and legacy file arrays to <see cref="SwuAspectAttributes"/> arrays.</summary>
internal sealed class SwuAspectListConverter : JsonConverter<SwuAspectAttributes[]>
{
    /// <inheritdoc/>
    public override SwuAspectAttributes[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            var names = JsonSerializer.Deserialize<string[]>(ref reader, options);
            return names?.Select(n => new SwuAspectAttributes(n)).ToArray();
        }

        var relationship = JsonSerializer.Deserialize<StrapiRelationList<SwuAspectAttributes>>(ref reader, options);
        return relationship?.Data?.Select(item => item?.Attributes is { Name: not null } attrs
            ? attrs
            : throw new JsonException("SWU relationship entry is missing its name.")).ToArray();
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, SwuAspectAttributes[] value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value.Select(v => v.Name).ToArray(), options);
}

/// <summary>Normalizes live Strapi relationships and legacy file arrays to names.</summary>
internal sealed class SwuNameListConverter : JsonConverter<string[]>
{
    /// <inheritdoc/>
    public override string[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartArray)
            return JsonSerializer.Deserialize<string[]>(ref reader, options);

        var relationship = JsonSerializer.Deserialize<StrapiRelationList<SwuNameAttributes>>(ref reader, options);
        return relationship?.Data?.Select(item => item?.Attributes?.Name
            ?? throw new JsonException("SWU relationship entry is missing its name.")).ToArray();
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, string[] value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value, options);
}

internal sealed record SwuTypeAttributes(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("value")] string? Value);

internal sealed record SwuExpansionAttributes(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("releaseDate")] DateOnly? ReleaseDate = null,
    [property: JsonPropertyName("publishedAt")] DateTimeOffset? PublishedAt = null);

internal sealed record SwuVariantTypeAttributes(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("variantId")] string? VariantId,
    [property: JsonPropertyName("foil")] bool? Foil)
{
    [JsonPropertyName("icon")]
    public StrapiRelation<SwuImageAttributes>? Icon { get; set; }
}

internal sealed record SwuVariantRefAttributes(
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("cardUid")] string? CardUid);

internal sealed record SwuImageAttributes(
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("formats")] SwuImageFormats? Formats);

internal sealed record SwuImageFormats(
    [property: JsonPropertyName("card")] SwuImageFormat? Card,
    [property: JsonPropertyName("thumbnail")] SwuImageFormat? Thumbnail);

internal sealed record SwuImageFormat(
    [property: JsonPropertyName("url")] string? Url);

// ──────────────────────────────────────────────────────────────────────────────
// Payload CMS response models (internal; adapted into StrapiRecord above)
// ──────────────────────────────────────────────────────────────────────────────

internal sealed record PayloadCardDatabaseResponse(
    [property: JsonPropertyName("leaders")] PayloadPagedBucket? Leaders,
    [property: JsonPropertyName("bases")] PayloadPagedBucket? Bases,
    [property: JsonPropertyName("other")] PayloadPagedBucket? Other);

internal sealed record PayloadPagedBucket(
    [property: JsonPropertyName("docs")] List<PayloadPrintingDoc>? Docs,
    [property: JsonRequired]
    [property: JsonPropertyName("totalDocs")] int TotalDocs,
    [property: JsonRequired]
    [property: JsonPropertyName("limit")] int Limit,
    [property: JsonRequired]
    [property: JsonPropertyName("totalPages")] int TotalPages,
    [property: JsonRequired]
    [property: JsonPropertyName("page")] int Page);

internal sealed record PayloadPrintingDoc(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("legacyId")] int? LegacyId,
    [property: JsonPropertyName("legacyUid")] string? LegacyUid,
    [property: JsonPropertyName("importId")] string? ImportId,
    [property: JsonPropertyName("isDefault")] bool IsDefault,
    [property: JsonConverter(typeof(FlexibleNullableIntConverter))]
    [property: JsonPropertyName("cardNumber")] int? CardNumber,
    [property: JsonPropertyName("orientation")] string? Orientation,
    [property: JsonPropertyName("hasFoil")] bool HasFoil,
    [property: JsonPropertyName("locale")] string? Locale,
    [property: JsonPropertyName("createdAt")] DateTimeOffset? CreatedAt,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset? UpdatedAt,
    [property: JsonPropertyName("card")] PayloadCardDoc? Card,
    [property: JsonConverter(typeof(FlexibleObjectOrIdConverter<PayloadSetDoc>))]
    [property: JsonPropertyName("set")] PayloadSetDoc? Set,
    [property: JsonConverter(typeof(FlexibleObjectOrIdConverter<PayloadRarityDoc>))]
    [property: JsonPropertyName("rarity")] PayloadRarityDoc? Rarity,
    [property: JsonConverter(typeof(FlexibleObjectOrIdConverter<PayloadNamedRef>))]
    [property: JsonPropertyName("variantType")] PayloadNamedRef? VariantType,
    [property: JsonConverter(typeof(FlexibleObjectOrIdConverter<PayloadNamedRef>))]
    [property: JsonPropertyName("printingType")] PayloadNamedRef? PrintingType,
    [property: JsonConverter(typeof(FlexibleObjectOrIdConverter<PayloadNamedRef>))]
    [property: JsonPropertyName("artist")] PayloadNamedRef? Artist,
    [property: JsonConverter(typeof(FlexibleObjectOrIdConverter<PayloadMediaDoc>))]
    [property: JsonPropertyName("cardImage")] PayloadMediaDoc? CardImage,
    [property: JsonPropertyName("reverse")] PayloadPrintingReverseDoc? Reverse);

internal sealed record PayloadPrintingReverseDoc(
    [property: JsonConverter(typeof(FlexibleObjectOrIdConverter<PayloadMediaDoc>))]
    [property: JsonPropertyName("cardImage")] PayloadMediaDoc? CardImage,
    [property: JsonPropertyName("orientation")] string? Orientation,
    [property: JsonPropertyName("hasFoil")] bool? HasFoil);

internal sealed record PayloadCardDoc(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("cardUID")] string? CardUid,
    [property: JsonPropertyName("legacyId")] int? LegacyId,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("subtitle")] string? Subtitle,
    [property: JsonPropertyName("unique")] bool? Unique,
    [property: JsonConverter(typeof(FlexibleNullableIntConverter))]
    [property: JsonPropertyName("cost")] int? Cost,
    [property: JsonConverter(typeof(FlexibleNullableIntConverter))]
    [property: JsonPropertyName("power")] int? Power,
    [property: JsonConverter(typeof(FlexibleNullableIntConverter))]
    [property: JsonPropertyName("hp")] int? Hp,
    [property: JsonConverter(typeof(FlexibleNullableIntConverter))]
    [property: JsonPropertyName("upgradedPower")] int? UpgradedPower,
    [property: JsonConverter(typeof(FlexibleNullableIntConverter))]
    [property: JsonPropertyName("upgradedHp")] int? UpgradedHp,
    [property: JsonPropertyName("abilityText_html")] string? AbilityTextHtml,
    [property: JsonPropertyName("auxiliaryText_html")] string? AuxiliaryTextHtml,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset? UpdatedAt,
    [property: JsonConverter(typeof(FlexibleNamedRefListConverter))]
    [property: JsonPropertyName("types")] List<PayloadNamedRef>? Types,
    [property: JsonConverter(typeof(FlexibleNamedRefListConverter))]
    [property: JsonPropertyName("arenas")] List<PayloadNamedRef>? Arenas,
    [property: JsonConverter(typeof(FlexibleNamedRefListConverter))]
    [property: JsonPropertyName("aspects")] List<PayloadNamedRef>? Aspects,
    [property: JsonConverter(typeof(FlexibleNamedRefListConverter))]
    [property: JsonPropertyName("traits")] List<PayloadNamedRef>? Traits,
    [property: JsonConverter(typeof(FlexibleNamedRefListConverter))]
    [property: JsonPropertyName("keywords")] List<PayloadNamedRef>? Keywords,
    [property: JsonPropertyName("reverse")] PayloadReverseCardDoc? Reverse);

internal sealed record PayloadReverseCardDoc(
    [property: JsonConverter(typeof(FlexibleNullableIntConverter))]
    [property: JsonPropertyName("cost")] int? Cost,
    [property: JsonConverter(typeof(FlexibleNullableIntConverter))]
    [property: JsonPropertyName("power")] int? Power,
    [property: JsonConverter(typeof(FlexibleNullableIntConverter))]
    [property: JsonPropertyName("hp")] int? Hp,
    [property: JsonPropertyName("abilityText_html")] string? AbilityTextHtml,
    [property: JsonPropertyName("auxiliaryText_html")] string? AuxiliaryTextHtml,
    [property: JsonConverter(typeof(FlexibleNamedRefListConverter))]
    [property: JsonPropertyName("types")] List<PayloadNamedRef>? Types,
    [property: JsonConverter(typeof(FlexibleNamedRefListConverter))]
    [property: JsonPropertyName("arenas")] List<PayloadNamedRef>? Arenas,
    [property: JsonConverter(typeof(FlexibleNamedRefListConverter))]
    [property: JsonPropertyName("aspects")] List<PayloadNamedRef>? Aspects,
    [property: JsonConverter(typeof(FlexibleNamedRefListConverter))]
    [property: JsonPropertyName("traits")] List<PayloadNamedRef>? Traits,
    [property: JsonConverter(typeof(FlexibleNamedRefListConverter))]
    [property: JsonPropertyName("keywords")] List<PayloadNamedRef>? Keywords);

internal sealed record PayloadSetDoc(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("legacyId")] int? LegacyId,
    [property: JsonPropertyName("releaseDate")] DateTimeOffset? ReleaseDate);

internal sealed record PayloadRarityDoc(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("slug")] string? Slug);

internal sealed record PayloadNamedRef(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("slug")] string? Slug,
    [property: JsonPropertyName("name")] string? Name);

internal sealed record PayloadMediaDoc(
    [property: JsonPropertyName("url")] string? Url);

internal sealed record PayloadFiltersResponse(
    [property: JsonPropertyName("sets")] List<PayloadFilterSetOption>? Sets);

internal sealed record PayloadFilterSetOption(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("label")] string? Label,
    [property: JsonPropertyName("value")] string? Value,
    [property: JsonPropertyName("code")] string? Code);

/// <summary>Parses nullable integers encoded as either JSON numbers or strings (e.g. "+2", "001").</summary>
internal sealed class FlexibleNullableIntConverter : JsonConverter<int?>
{
    public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
            return number;
        if (reader.TokenType == JsonTokenType.String)
        {
            var raw = reader.GetString()?.Trim();
            if (string.IsNullOrEmpty(raw))
                return null;
            if (int.TryParse(raw, NumberStyles.Integer | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
            return null;
        }
        throw new JsonException($"Unexpected token {reader.TokenType} for nullable integer.");
    }

    public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
    {
        if (value.HasValue) writer.WriteNumberValue(value.Value);
        else writer.WriteNullValue();
    }
}

/// <summary>Deserializes a Payload relationship that may be a populated object or an unpopulated string ID.</summary>
internal sealed class FlexibleObjectOrIdConverter<T> : JsonConverter<T?> where T : class
{
    public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType is JsonTokenType.Null or JsonTokenType.String)
            return null;
        return JsonSerializer.Deserialize<T>(ref reader, options);
    }

    public override void Write(Utf8JsonWriter writer, T? value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value, options);
}

/// <summary>Deserializes a Payload relationship array whose items may be populated objects or bare string IDs.</summary>
internal sealed class FlexibleNamedRefListConverter : JsonConverter<List<PayloadNamedRef>?>
{
    public override List<PayloadNamedRef>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException($"Expected array for named reference list, got {reader.TokenType}.");

        var list = new List<PayloadNamedRef>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.Null)
                continue;
            if (reader.TokenType == JsonTokenType.String)
                continue;
            var item = JsonSerializer.Deserialize<PayloadNamedRef>(ref reader, options);
            if (item is not null)
                list.Add(item);
        }
        return list;
    }

    public override void Write(Utf8JsonWriter writer, List<PayloadNamedRef>? value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value, options);
}
