using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Oms.Application.Interfaces;
using RedLockNet.SERedis;
using RedLockNet.SERedis.Configuration;
using StackExchange.Redis;

namespace Oms.Infrastructure.Locking;

public class RedLockDistributedLockService : IDistributedLockService
{
    private readonly RedLockFactory? _redLockFactory;
    private readonly ILogger<RedLockDistributedLockService> _logger;
    private readonly bool _allowLocalFallback;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> LocalSemaphores = new();

    public RedLockDistributedLockService(
        ILogger<RedLockDistributedLockService> logger,
        IHostEnvironment environment,
        IConnectionMultiplexer? redisMultiplexer = null)
    {
        _logger = logger;
        _allowLocalFallback = environment.IsDevelopment() || environment.IsEnvironment("Testing");

        if (redisMultiplexer != null && redisMultiplexer.IsConnected)
        {
            var endPoints = redisMultiplexer.GetEndPoints();
            var multiplexers = new List<RedLockMultiplexer> { new RedLockMultiplexer(redisMultiplexer) };
            _redLockFactory = RedLockFactory.Create(multiplexers);
            _logger.LogInformation("RedLockFactory initialized successfully with Redis endpoints: {Endpoints}",
                string.Join(", ", endPoints.Select(e => e.ToString())));
        }
        else if (_allowLocalFallback)
        {
            _logger.LogWarning("Redis connection not active. Distributed lock service using in-process semaphore fallback (Development/Testing only).");
        }
        else
        {
            throw new InvalidOperationException("A working Redis connection is required for distributed locking outside Development/Testing.");
        }
    }

    public async Task<IDistributedLockHandle?> TryAcquireLockAsync(
        string resource,
        TimeSpan expiryTime,
        TimeSpan waitTime,
        TimeSpan retryTime,
        CancellationToken cancellationToken = default)
    {
        if (_redLockFactory != null)
        {
            try
            {
                var redLock = await _redLockFactory.CreateLockAsync(
                    resource,
                    expiryTime,
                    waitTime,
                    retryTime,
                    cancellationToken);

                if (redLock.IsAcquired)
                {
                    return new RedLockHandle(redLock);
                }

                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (!_allowLocalFallback)
                {
                    _logger.LogError(ex, "RedLock acquisition failed for resource {Resource}; refusing a non-distributed fallback.", resource);
                    throw;
                }

                _logger.LogWarning(ex, "RedLock acquisition failed for resource {Resource}. Falling back to local lock in Development/Testing.", resource);
            }
        }

        if (!_allowLocalFallback)
        {
            throw new InvalidOperationException("Distributed locking is unavailable. No in-process fallback is permitted outside Development/Testing.");
        }

        // Local semaphore fallback is restricted to Development/Testing.
        var sem = LocalSemaphores.GetOrAdd(resource, _ => new SemaphoreSlim(1, 1));
        var acquired = await sem.WaitAsync(waitTime, cancellationToken);
        if (!acquired)
            return null;

        return new LocalLockHandle(sem);
    }

    private sealed class RedLockHandle : IDistributedLockHandle
    {
        private readonly RedLockNet.IRedLock _lock;

        public RedLockHandle(RedLockNet.IRedLock redLock)
        {
            _lock = redLock;
        }

        public bool IsAcquired => _lock.IsAcquired;

        public async ValueTask DisposeAsync()
        {
            _lock.Dispose();
            await Task.CompletedTask;
        }
    }

    private sealed class LocalLockHandle : IDistributedLockHandle
    {
        private readonly SemaphoreSlim _semaphore;
        private bool _disposed;

        public LocalLockHandle(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
            IsAcquired = true;
        }

        public bool IsAcquired { get; }

        public ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _semaphore.Release();
                _disposed = true;
            }
            return ValueTask.CompletedTask;
        }
    }
}
