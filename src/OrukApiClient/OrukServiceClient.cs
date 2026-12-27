using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OrukApiClient.Internal;
using OrukModels.Json;
using OrukModels.Models;

namespace OrukApiClient;

/// <summary>
/// Queries an ORUK v3 /services endpoint with pagination, optional server-side
/// filtering, and client-side fallback filtering for criteria the endpoint may
/// not support natively.
/// </summary>
/// <remarks>
/// Supports both standard page-number pagination and RPDE (Realtime Paged Data
/// Exchange) feeds that return a <c>next_url</c> cursor link.  The mode is
/// detected automatically from the first response.
/// UK postcodes passed as proximity are geocoded via postcodes.io before being
/// forwarded to the ORUK endpoint, which requires lat,long coordinates.
/// </remarks>
public sealed class OrukServiceClient : IOrukServiceClient
{
    private const int MaxPageSize = 100;
    private const int MaxPages = 100;

    private readonly HttpClient _httpClient;
    private readonly ILogger<OrukServiceClient> _logger;
    private readonly IPostcodeGeocoder _geocoder;

    public OrukServiceClient(
        HttpClient httpClient,
        ILogger<OrukServiceClient> logger,
        IPostcodeGeocoder geocoder)
    {
        _httpClient = httpClient;
        _logger = logger;
        _geocoder = geocoder;
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<OrukService> SearchAsync(
        Uri feedBaseUrl,
        OrukServiceQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var noLimit = query.MaxRecords < 1;
        var remaining = noLimit ? int.MaxValue : query.MaxRecords;
        var pageSize = MaxPageSize;
        var costs = query.FreeOnly ? new OrukServiceCostLookup(this, query.MaxRecords) : null;

        // Geocode the proximity string to lat,long — ORUK endpoints require coordinates,
        // not postcodes or place names. Passing a raw postcode returns zero results.
        // geoPoint is retained for client-side proximity filtering (see IsWithinRadius).
        GeoPoint? geoPoint = null;
        string? resolvedProximity = null;
        if (!string.IsNullOrWhiteSpace(query.Proximity))
        {
            geoPoint = await _geocoder.LookupAsync(query.Proximity, cancellationToken);
            if (geoPoint is not null)
                resolvedProximity = geoPoint.ToString();
            else
                _logger.LogWarning(
                    "Could not geocode '{Location}' to coordinates. " +
                    "The proximity filter will be omitted — results will not be geographically filtered.",
                    query.Proximity);
        }

        // serverProximity is what we send to the ORUK API. Some feeds (e.g. LA directories)
        // return zero results when a proximity parameter is sent even though they have matching
        // services. On first-page zero results we retry without it and rely on client-side
        // filtering instead.
        string? serverProximity = resolvedProximity;
        bool retriedWithoutServerProximity = false;
        bool appendServicesPath = false;
        bool triedServicesSuffixFallback = feedBaseUrl.AbsolutePath.TrimEnd('/')
            .EndsWith("/services", StringComparison.OrdinalIgnoreCase);

        // RPDE mode: when a feed returns next_url we follow cursor links instead
        // of incrementing page numbers.
        Uri? rpdeNextUrl = null;
        int currentPage = 1;
        int pagesFetched = 0;
        int harvested = 0;
        bool firstPage = true;

        // The server's actual page size, learned from the first full page. Some ORUK servers
        // cap their page size below the requested per_page (e.g. Dorset returns 50 for a
        // requested 100), so the end-of-data heuristic must compare against what the server
        // returns, not what we asked for — otherwise the first short page looks like the last.
        int effectivePageSize = pageSize;

        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // pagesFetched bounds successful pages; currentPage also bounds the page-number path
            // defensively, so a feed that never signals its last page (and whose tail pages 404
            // into the skip-and-continue path) cannot loop indefinitely.
            if (pagesFetched >= MaxPages || currentPage > MaxPages)
            {
                // Hitting the cap means the harvest is truncated, not that the feed ended.
                // Alert with the record-count framing so it is not mistaken for a clean finish.
                _logger.LogWarning(
                    "Harvest of {Feed} hit the safety cap of {MaxPages} pages (~{MaxRecords} records) " +
                    "after {Harvested} record(s). The feed may contain more records that were not " +
                    "fetched — data is incomplete.",
                    OrukUrlBuilder.EnsureBase(feedBaseUrl), MaxPages, MaxPages * MaxPageSize, harvested);
                yield break;
            }

            Uri url;
            if (rpdeNextUrl is not null)
            {
                url = rpdeNextUrl;
            }
            else
            {
                url = OrukUrlBuilder.BuildServicesUrl(
                    feedBaseUrl, query, currentPage, pageSize, serverProximity, appendServicesPath);
            }

            OrukPage<OrukService>? page = null;
            try
            {
                var response = await _httpClient.GetAsync(url, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    LogHttpError(response, currentPage, url);
                    if (firstPage && !triedServicesSuffixFallback)
                    {
                        _logger.LogInformation(
                            "First-page request to {Url} failed. Retrying feed {BaseUrl} with '/services' suffix.",
                            url, feedBaseUrl);
                        appendServicesPath = true;
                        triedServicesSuffixFallback = true;
                        currentPage = 1;
                        pagesFetched = 0;
                        rpdeNextUrl = null;
                        continue;
                    }
                    if (firstPage) yield break;
                    if (rpdeNextUrl is not null) break;
                    currentPage++;
                    continue;
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                page = TryDeserialise(body, currentPage, url);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                // Connectivity/parse failures (dead host, DNS, timeout, non-JSON) are expected
                // when harvesting many external feeds. Log the reason concisely — the full
                // exception (with stack trace) is available at debug level for diagnosis.
                if (firstPage && !triedServicesSuffixFallback)
                {
                    _logger.LogWarning(
                        "First-page request to {Url} failed ({Reason}). Retrying feed {BaseUrl} with '/services' suffix.",
                        url, Describe(ex), feedBaseUrl);
                    _logger.LogDebug(ex, "First-page request failure detail for {Url}.", url);
                    appendServicesPath = true;
                    triedServicesSuffixFallback = true;
                    currentPage = 1;
                    pagesFetched = 0;
                    rpdeNextUrl = null;
                    continue;
                }
                if (firstPage)
                {
                    _logger.LogWarning(
                        "Could not fetch the first page from {Url}: {Reason}. Skipping this feed.",
                        url, Describe(ex));
                    _logger.LogDebug(ex, "First-page fetch failure detail for {Url}.", url);
                    yield break;
                }
                _logger.LogWarning(
                    "Error fetching page {Page} from {Url}: {Reason}. Skipping page.",
                    currentPage, url, Describe(ex));
                _logger.LogDebug(ex, "Page {Page} fetch failure detail for {Url}.", currentPage, url);
                if (rpdeNextUrl is not null) break;
                currentPage++;
                continue;
            }

            pagesFetched++;

            // Distinguish a genuinely empty page (end of data) from a page whose records were
            // dropped as malformed: the raw item count is the harvested records plus any that
            // were skipped during deserialization.
            var rawItemCount = page is null ? 0 : page.Contents.Count + page.MalformedItemCount;

            if (page is { MalformedItemCount: > 0 })
                _logger.LogWarning(
                    "Page {Page} from {Url}: skipped {Dropped} malformed record(s) of {Raw}; " +
                    "harvested the remaining {Kept}. Data may be incomplete.",
                    currentPage, url, page.MalformedItemCount, rawItemCount, page.Contents.Count);

            if (page is null || rawItemCount == 0)
            {
                if (firstPage && !triedServicesSuffixFallback)
                {
                    _logger.LogInformation(
                        "Feed {BaseUrl} returned no results from {Url}. Retrying with '/services' suffix.",
                        feedBaseUrl, url);
                    appendServicesPath = true;
                    triedServicesSuffixFallback = true;
                    currentPage = 1;
                    pagesFetched = 0;
                    rpdeNextUrl = null;
                    continue;
                }

                // RPDE feeds may return an empty page with a next_url — stop only
                // when the next_url is also absent (end of feed).
                if (page?.NextUrl is not null)
                    goto advance;

                // First-page zero results with proximity sent: some ORUK feeds do not
                // support the proximity parameter and return empty instead of ignoring it.
                // Retry without server-side proximity and apply client-side filtering instead.
                if (firstPage && serverProximity is not null && !retriedWithoutServerProximity)
                {
                    _logger.LogInformation(
                        "Feed {BaseUrl} returned 0 results with server-side proximity — " +
                        "retrying without it. Client-side proximity filter will be applied.",
                        OrukUrlBuilder.EnsureBase(feedBaseUrl));
                    serverProximity = null;
                    retriedWithoutServerProximity = true;
                    pagesFetched = 0;
                    continue;
                }

                // A null page is a parse failure, not a legitimate end-of-data. Surface it as a
                // warning so a truncated harvest is not mistaken for a feed that simply ended;
                // an actually-empty page is a clean completion, logged as such.
                if (page is null && !firstPage)
                    _logger.LogWarning(
                        "Stopping harvest of {Url} at page {Page}: the page could not be parsed, " +
                        "so any remaining pages were not fetched. Data may be incomplete.",
                        url, currentPage);
                else
                    LogHarvestComplete(feedBaseUrl, harvested, pagesFetched);
                yield break;
            }

            if (firstPage)
            {
                firstPage = false;

                if (page!.NextUrl is not null)
                {
                    _logger.LogInformation(
                        "Feed at {BaseUrl} uses RPDE pagination (next_url present).",
                        OrukUrlBuilder.EnsureBase(feedBaseUrl));
                }
                else
                {
                    // Learn the server's real page size from the first page rather than trusting
                    // total_pages (some feeds always report total_pages: 1). This is the threshold
                    // the end-of-data heuristic uses, so a server that caps below the requested
                    // per_page still pages to the end.
                    effectivePageSize = rawItemCount;
                    _logger.LogInformation(
                        "Feed at {BaseUrl} reports {Total} total items, {Pages} page(s); server page " +
                        "size is {PageSize} (using observed-page-size heuristic to detect end of data).",
                        OrukUrlBuilder.EnsureBase(feedBaseUrl), page.TotalItems, page.TotalPages,
                        effectivePageSize);
                }
            }

            foreach (var service in page!.Contents)
            {
                if (remaining <= 0)
                {
                    // The caller's requested record limit was reached — a clean, expected stop.
                    LogHarvestComplete(feedBaseUrl, harvested, pagesFetched);
                    yield break;
                }

                if (!MatchesClientSideFilters(service, query))
                    continue;

                // Client-side proximity filter — applied whether or not server-side proximity
                // was sent. This handles feeds that ignore the proximity parameter entirely.
                if (geoPoint is not null && query.RadiusKm.HasValue &&
                    !IsWithinRadius(service, geoPoint, query.RadiusKm.Value))
                    continue;

                // Only look up costs for services that passed every other filter.
                if (costs is not null && await costs.IsFreeAsync(feedBaseUrl, service, cancellationToken) != true)
                    continue;

                yield return service;
                remaining--;
                harvested++;
            }

            if (costs is { LimitReached: true } && remaining > 0)
            {
                _logger.LogWarning("Reached the cost lookup limit for {Feed}. Free results may be incomplete.", feedBaseUrl);
                yield break;
            }

            advance:
            // Advance to next page
            if (page!.NextUrl is not null)
            {
                if (!Uri.TryCreate(page.NextUrl, UriKind.Absolute, out var nextUri))
                {
                    _logger.LogWarning(
                        "RPDE next_url '{NextUrl}' is not a valid absolute URI. Stopping.", page.NextUrl);
                    yield break;
                }
                rpdeNextUrl = nextUri;
            }
            else
            {
                rpdeNextUrl = null;

                // End-of-data detection. Prefer the server's own last-page flag, which is the
                // authoritative signal and correctly handles a short first page (a feed smaller
                // than one page). Fall back to a page shorter than the server's observed page size
                // (learned from the first page, not the requested per_page) so we still page to the
                // end when a server caps its page size below what we requested — and never mistake
                // a full first page for the last. total_pages is not trusted (some feeds always
                // report 1). rawItemCount includes records skipped as malformed, so dropping a bad
                // record cannot look like the last page.
                if (page.LastPage || rawItemCount < effectivePageSize) break;
                currentPage++;
            }
        }

        // Reached when the feed ends via the full-page heuristic (a partial final page) or the
        // record limit falls exactly on a page boundary — both clean completions.
        LogHarvestComplete(feedBaseUrl, harvested, pagesFetched);
    }

    /// <summary>
    /// Emits a positive, distinguishable end-of-harvest signal at information level. A clean
    /// completion logs this; a truncated harvest (parse failure, safety cap) logs a warning
    /// instead — so an incomplete result is never mistaken for a feed that simply ended.
    /// </summary>
    private void LogHarvestComplete(Uri feedBaseUrl, int harvested, int pagesFetched) =>
        _logger.LogInformation(
            "Harvest of {Feed} complete: {Harvested} record(s) over {Pages} page(s).",
            OrukUrlBuilder.EnsureBase(feedBaseUrl), harvested, pagesFetched);

    /// <inheritdoc/>
    public async Task<OrukService?> GetByIdAsync(
        Uri feedBaseUrl,
        string serviceId,
        CancellationToken cancellationToken = default)
    {
        var url = OrukUrlBuilder.BuildServiceByIdUrl(feedBaseUrl, serviceId);

        try
        {
            var response = await _httpClient.GetAsync(url, cancellationToken);

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                _logger.LogWarning("Service {Id} not found at {Url}.", serviceId, url);
                return null;
            }

            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            // Single-service endpoints return the object directly, not wrapped in a page.
            return JsonSerializer.Deserialize<OrukService>(body, OrukJson.Default);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            _logger.LogError(ex, "Failed to retrieve service {Id} from {Url}.", serviceId, url);
            return null;
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────

    private OrukPage<OrukService>? TryDeserialise(string body, int page, Uri url)
    {
        // A response that begins with '<' is HTML/XML, not JSON — commonly a redirect
        // landing page, a login/error page, or the feed's website rather than its JSON
        // API. Report it concisely (no stack trace): the caller recovers by falling back
        // to the /services endpoint, so this is not a fatal condition.
        if (LooksLikeMarkup(body))
        {
            _logger.LogWarning(
                "Response for page {Page} from {Url} was not JSON (it looks like HTML/XML) — " +
                "the endpoint may not be an ORUK JSON API. Falling back to the /services endpoint.",
                page, url);
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<OrukPage<OrukService>>(body, OrukJson.Default);
        }
        catch (JsonException ex)
        {
            // Recoverable: the caller treats a null page as "no results" and may retry
            // the /services endpoint, so log concisely at warning level without a stack trace.
            _logger.LogWarning(
                "Could not parse the response for page {Page} from {Url} as an ORUK page: {Reason}",
                page, url, ex.Message);
            return null;
        }
    }

    private static bool LooksLikeMarkup(string body)
    {
        var trimmed = body.AsSpan().TrimStart();
        return trimmed.Length > 0 && trimmed[0] == '<';
    }

    /// <summary>
    /// Produces a concise, human-readable reason for a fetch failure (e.g. the underlying
    /// "No such host is known" rather than the outer wrapper), for logging without a stack trace.
    /// </summary>
    private static string Describe(Exception ex)
    {
        if (ex is TaskCanceledException)
            return "request timed out";

        var inner = ex;
        while (inner.InnerException is not null)
            inner = inner.InnerException;
        return inner.Message.TrimEnd('.', ' ');
    }

    private void LogHttpError(HttpResponseMessage response, int page, Uri url)
    {
        var code = (int)response.StatusCode;
        var reason = response.ReasonPhrase ?? "Unknown";
        _logger.LogError(
            "HTTP {Code} ({Reason}) fetching page {Page} from {Url}.",
            code, reason, page, url);
    }

    /// <summary>
    /// Applies filter criteria that may not be supported as server-side query
    /// parameters by all ORUK endpoint implementations.
    /// </summary>
    private static bool MatchesClientSideFilters(OrukService service, OrukServiceQuery query)
    {
        // Client-side keyword fallback — applied when no taxonomy terms were resolved.
        // Many ORUK endpoints do not implement the `text` query parameter; this ensures
        // the keyword still filters results even if the server returned unfiltered data.
        if (!string.IsNullOrWhiteSpace(query.Keyword) && query.TaxonomyTermIds.Count == 0)
        {
            var kw = query.Keyword;
            var inName = service.Name?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false;
            var inDesc = service.Description?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false;
            var inOrg  = service.Organization?.Name?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false;
            if (!inName && !inDesc && !inOrg)
                return false;
        }

        // Age range
        // Guard: treat maximum_age == 0 as "no maximum" — some feeds (e.g. Open Sessions)
        // translate an absent upper bound as 0 rather than null, which would otherwise
        // cause all services to be excluded from minimum-age queries.
        if (query.MinimumAge.HasValue &&
            service.MaximumAge.HasValue &&
            service.MaximumAge.Value > 0 &&
            service.MaximumAge.Value < query.MinimumAge.Value)
            return false;

        if (query.MaximumAge.HasValue &&
            service.MinimumAge.HasValue &&
            service.MinimumAge.Value > query.MaximumAge.Value)
            return false;

        // Taxonomy term filter (client-side fallback)
        if (query.TaxonomyTermIds.Count > 0)
        {
            var serviceTermIds = service.Attributes
                .Where(a => a.TaxonomyTerm is not null)
                .Select(a => a.TaxonomyTerm!.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (!query.TaxonomyTermIds.Any(id => serviceTermIds.Contains(id)))
                return false;
        }

        // Language filter
        if (query.Language is not null)
        {
            var lang = query.Language;
            var hasLanguage = service.Languages.Any(l =>
                (l.Name?.Contains(lang, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (l.Code?.Equals(lang, StringComparison.OrdinalIgnoreCase) ?? false));
            if (!hasLanguage) return false;
        }

        // Accessibility feature filter
        if (query.AccessibilityFeature is not null)
        {
            var feature = query.AccessibilityFeature;
            var hasFeature = service.ServiceAtLocations
                .Select(sal => sal.Location)
                .Where(l => l is not null)
                .SelectMany(l => l!.Accessibility)
                .Any(a => a.Description?.Contains(feature, StringComparison.OrdinalIgnoreCase) ?? false);
            if (!hasFeature) return false;
        }

        // Delivery type filter
        // Primary: match OrukLocation.LocationType (e.g. "physical", "virtual", "postal")
        // Fallback: keyword match on description/name when LocationType is not populated,
        // which is common in many ORUK feed implementations.
        if (query.DeliveryType is not null)
        {
            var type = query.DeliveryType;

            var hasLocationType = service.ServiceAtLocations
                .Select(sal => sal.Location)
                .Any(l => l?.LocationType?.Equals(type, StringComparison.OrdinalIgnoreCase) ?? false);

            if (!hasLocationType)
                hasLocationType = MatchesDeliveryTypeFallback(service, type);

            if (!hasLocationType) return false;
        }

        // Updated since filter
        if (query.UpdatedSince.HasValue)
        {
            if (string.IsNullOrWhiteSpace(service.LastModified))
                return false;

            if (!DateTimeOffset.TryParse(service.LastModified, out var modified) ||
                modified < query.UpdatedSince.Value)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Fallback delivery-type check for when <c>location_type</c> is not populated.
    /// Uses description/name keywords and structural signals (no physical address + has URL).
    /// </summary>
    private static bool MatchesDeliveryTypeFallback(OrukService service, string deliveryType)
    {
        var isVirtual = deliveryType.Equals("virtual", StringComparison.OrdinalIgnoreCase)
                     || deliveryType.Equals("online", StringComparison.OrdinalIgnoreCase)
                     || deliveryType.Equals("remote", StringComparison.OrdinalIgnoreCase);

        if (!isVirtual) return false;

        // Signal 1: service description or name mentions online delivery
        var text = $"{service.Name} {service.Description}";
        string[] virtualKeywords = ["online", "virtual", "remote", "zoom", "teams", "webinar", "digital", "telephone", "phone"];
        if (virtualKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)))
            return true;

        // Signal 2: service has a URL but no service-at-location with a physical address
        if (service.Url is not null && service.ServiceAtLocations.Count == 0)
            return true;

        return false;
    }

    /// <summary>
    /// Returns true when the service has at least one geocoded location within
    /// <paramref name="radiusKm"/> of <paramref name="queryPoint"/>.
    /// Services with no geocoded locations are included (receive-liberally policy).
    /// </summary>
    private static bool IsWithinRadius(OrukService service, GeoPoint queryPoint, double radiusKm)
    {
        var geoLocations = service.ServiceAtLocations
            .Select(sal => sal.Location)
            .Where(l => l is not null && l.Latitude.HasValue && l.Longitude.HasValue)
            .ToList();

        // No geocoded locations — include rather than exclude (data may be incomplete).
        if (geoLocations.Count == 0) return true;

        return geoLocations.Any(loc =>
            HaversineKm(queryPoint.Latitude, queryPoint.Longitude,
                        loc!.Latitude!.Value, loc!.Longitude!.Value) <= radiusKm);
    }

    /// <summary>
    /// Haversine great-circle distance in kilometres between two WGS84 coordinates.
    /// </summary>
    private static double HaversineKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371.0;
        var dLat = ToRadians(lat2 - lat1);
        var dLon = ToRadians(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(ToRadians(lat1)) * Math.Cos(ToRadians(lat2)) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return R * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    private static double ToRadians(double degrees) => degrees * Math.PI / 180.0;
}
