using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Oms.Application.Interfaces;

namespace Oms.Infrastructure.Caching;

public class RedisIdempotencyStore : IIdempotencyStore
{
    private readonly IDistributedCache _cache;
    private readonly ILogger<RedisIdempotencyStore> _logger;
    private readonly bool _allowLocalFallback;
    private static readonly ConcurrentDictionary<string, (IdempotencyRecord Record, DateTime ExpiresAt)> LocalMemoryCache = new();

    public RedisIdempotencyStore(
        IDistributedCache cache,
        ILogger<RedisIdempotencyStore> logger,
        IHostEnvironment environment)
    {
        _cache = cache;
        _logger = logger;
        _allowLocalFallback = environment.IsDevelopment() || environment.IsEnvironment("Testing");
    }

    public async Task<IdempotencyRecord?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var cacheKey = $"idempotency:{key}";
        string? cachedData = null;

        try
        {
            cachedData = await _cache.GetStringAsync(cacheKey, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (!_allowLocalFallback)
            {
                throw;
            }

            _logger.LogWarning(ex, "Failed to retrieve idempotency key {Key} from Redis. Checking in-memory fallback.", key);
        }

        // A present but malformed record must fail closed. Treating corruption as a cache miss
        // could create a second order for a request that has already committed.
        if (!string.IsNullOrWhiteSpace(cachedData))
        {
            return JsonSerializer.Deserialize<IdempotencyRecord>(cachedData)
                ?? throw new InvalidOperationException("The stored idempotency record is empty or invalid.");
        }

        if (!_allowLocalFallback)
        {
            return null;
        }

        if (LocalMemoryCache.TryGetValue(cacheKey, out var entry))
        {
            if (DateTime.UtcNow <= entry.ExpiresAt)
            {
                return entry.Record;
            }

            LocalMemoryCache.TryRemove(cacheKey, out _);
        }

        return null;
    }

    public async Task SetAsync(string key, IdempotencyRecord record, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        var cacheKey = $"idempotency:{key}";
        var json = JsonSerializer.Serialize(record);

        try
        {
            var options = new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = ttl
            };
            await _cache.SetStringAsync(cacheKey, json, options, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (!_allowLocalFallback)
            {
                throw;
            }

            _logger.LogWarning(ex, "Failed to persist idempotency key {Key} in Redis. Saving to in-memory fallback.", key);
        }

        if (_allowLocalFallback)
        {
            LocalMemoryCache[cacheKey] = (record, DateTime.UtcNow.Add(ttl));
        }
    }
}
