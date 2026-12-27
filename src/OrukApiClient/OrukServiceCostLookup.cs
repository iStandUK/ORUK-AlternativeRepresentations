using System.Diagnostics;
using OrukModels.Models;

namespace OrukApiClient;

/// <summary>
/// Resolves the free flag for one search. Open Sessions omits cost_options from
/// its list endpoint, even with full=true, but supplies them on /services/{id}.
/// </summary>
public sealed class OrukServiceCostLookup(IOrukServiceClient client, int maxRecords)
{
    // Bound the additional work even for an unlimited search or a feed with no free services.
    private const int MaxDetailRequests = 20;
    private readonly int _limit = maxRecords > 0 ? Math.Min(maxRecords, MaxDetailRequests) : MaxDetailRequests;
    private readonly Dictionary<string, bool?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private TimeSpan _remaining = TimeSpan.FromSeconds(10);

    internal bool LimitReached => _cache.Count >= _limit || _remaining <= TimeSpan.Zero;

    /// <summary>Returns null when the price of an Open Sessions service cannot be established.</summary>
    public async Task<bool?> IsFreeAsync(Uri feed, OrukService service, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!feed.Host.Equals("opensessions.io", StringComparison.OrdinalIgnoreCase))
            return service.CostOptions?.Any(c => c?.Amount > 0m) != true;

        if (service.CostOptions is { Count: > 0 })
            return IsFree(service.CostOptions);

        if (string.IsNullOrWhiteSpace(service.Id)) return null;
        if (_cache.TryGetValue(service.Id, out var cached)) return cached;
        if (LimitReached) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_remaining);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var detail = await client.GetByIdAsync(feed, service.Id, timeout.Token);
            var free = IsFree(detail?.CostOptions);
            _cache[service.Id] = free;
            return free;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A timeout must not discard the other results or turn an unknown price into free.
            _remaining = TimeSpan.Zero;
            return null;
        }
        finally
        {
            _remaining -= Stopwatch.GetElapsedTime(started);
        }
    }

    private static bool? IsFree(ICollection<OrukCostOption>? costs)
    {
        if (costs is not { Count: > 0 }) return null;
        if (costs.Any(c => c?.Amount > 0m)) return false;
        return costs.All(c => c?.Amount == 0m) ? true : null;
    }
}
