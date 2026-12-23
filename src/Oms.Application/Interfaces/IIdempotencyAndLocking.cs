namespace Oms.Application.Interfaces;

public interface IDistributedLockHandle : IAsyncDisposable
{
    bool IsAcquired { get; }
}

public interface IDistributedLockService
{
    Task<IDistributedLockHandle?> TryAcquireLockAsync(
        string resource,
        TimeSpan expiryTime,
        TimeSpan waitTime,
        TimeSpan retryTime,
        CancellationToken cancellationToken = default);
}

public enum IdempotencyStatus
{
    Processing,
    Completed,
    Failed
}

public record IdempotencyRecord(
    string Key,
    IdempotencyStatus Status,
    int? StatusCode = null,
    string? ResponsePayload = null,
    DateTime CreatedAtUtc = default,
    string? RequestFingerprint = null);

public interface IIdempotencyStore
{
    Task<IdempotencyRecord?> GetAsync(string key, CancellationToken cancellationToken = default);
    Task SetAsync(string key, IdempotencyRecord record, TimeSpan ttl, CancellationToken cancellationToken = default);
}
