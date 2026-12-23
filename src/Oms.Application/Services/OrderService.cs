using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Oms.Application.Common;
using Oms.Application.DTOs.Orders;
using Oms.Application.Interfaces;
using Oms.Domain.Entities;
using Oms.Domain.Enums;
using Oms.Domain.Exceptions;
using Oms.Domain.Repositories;

namespace Oms.Application.Services;

public class OrderService : IOrderService
{
    private readonly IOrderRepository _orderRepository;
    private readonly IProductRepository _productRepository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IIdempotencyStore _idempotencyStore;
    private readonly IDistributedLockService _lockService;
    private readonly ILogger<OrderService> _logger;

    public OrderService(
        IOrderRepository orderRepository,
        IProductRepository productRepository,
        IUnitOfWork unitOfWork,
        IIdempotencyStore idempotencyStore,
        IDistributedLockService lockService,
        ILogger<OrderService> logger)
    {
        _orderRepository = orderRepository;
        _productRepository = productRepository;
        _unitOfWork = unitOfWork;
        _idempotencyStore = idempotencyStore;
        _lockService = lockService;
        _logger = logger;
    }

    public async Task<OrderResponseDto> CreateOrderAsync(
        CreateOrderRequestDto request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        IDistributedLockHandle? lockHandle = null;
        string? idempotencyStorageKey = null;
        string? requestFingerprint = null;
        var commitMayHaveSucceeded = false;
        var ownsIdempotencyProcessingRecord = false;
        var rollbackOrCompensationSucceeded = true;
        var deductedItems = new List<(Guid ProductId, int Quantity)>();

        try
        {
            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                // Scope keys to the authenticated customer to prevent cross-customer cache collisions.
                idempotencyStorageKey = CreateScopedIdempotencyKey(request.CustomerId, idempotencyKey);
                requestFingerprint = CreateRequestFingerprint(request);

                var lockKey = $"lock:order:idempotency:{idempotencyStorageKey}";
                lockHandle = await _lockService.TryAcquireLockAsync(
                    lockKey,
                    expiryTime: TimeSpan.FromMinutes(5),
                    waitTime: TimeSpan.FromSeconds(10),
                    retryTime: TimeSpan.FromMilliseconds(200),
                    cancellationToken);

                if (lockHandle == null || !lockHandle.IsAcquired)
                {
                    _logger.LogWarning("Concurrent request detected for idempotency key scope {IdempotencyKeyScope}", idempotencyStorageKey);
                    throw new DuplicateIdempotencyRequestException(
                        idempotencyStorageKey,
                        "A request with this idempotency key is currently being processed by another worker.");
                }

                var existingRecord = await _idempotencyStore.GetAsync(idempotencyStorageKey, cancellationToken);
                if (existingRecord != null)
                {
                    if (!string.Equals(existingRecord.RequestFingerprint, requestFingerprint, StringComparison.Ordinal))
                    {
                        throw new DuplicateIdempotencyRequestException(
                            idempotencyStorageKey,
                            "This idempotency key has already been used with a different order payload.");
                    }

                    switch (existingRecord.Status)
                    {
                        case IdempotencyStatus.Completed:
                        {
                            if (string.IsNullOrWhiteSpace(existingRecord.ResponsePayload))
                            {
                                throw new InvalidOperationException(
                                    "The stored idempotency result is incomplete. Manual reconciliation is required before retrying this order.");
                            }

                            var cachedDto = JsonSerializer.Deserialize<OrderResponseDto>(existingRecord.ResponsePayload);
                            return cachedDto ?? throw new InvalidOperationException(
                                "The stored idempotency result is invalid. Manual reconciliation is required before retrying this order.");
                        }

                        case IdempotencyStatus.Processing:
                            _logger.LogWarning("Idempotency key scope {IdempotencyKeyScope} is still processing", idempotencyStorageKey);
                            throw new DuplicateIdempotencyRequestException(
                                idempotencyStorageKey,
                                "A request with this idempotency key is already in progress or requires reconciliation.");

                        case IdempotencyStatus.Failed:
                            // A known pre-commit failure can be retried with the same payload.
                            break;

                        default:
                            throw new InvalidOperationException("The stored idempotency status is unknown; manual reconciliation is required.");
                    }
                }

                await _idempotencyStore.SetAsync(
                    idempotencyStorageKey,
                    new IdempotencyRecord(idempotencyStorageKey, IdempotencyStatus.Processing, null, null, DateTime.UtcNow, requestFingerprint),
                    TimeSpan.FromHours(24),
                    cancellationToken);
                ownsIdempotencyProcessingRecord = true;
            }

            var productIds = request.Items.Select(i => i.ProductId).Distinct().ToList();
            var products = await _productRepository.GetByIdsAsync(productIds, cancellationToken);
            var productMap = products.ToDictionary(p => p.Id);

            foreach (var item in request.Items)
            {
                if (!productMap.ContainsKey(item.ProductId))
                {
                    throw new ProductNotFoundException(item.ProductId);
                }
            }

            // Stable ordering reduces deadlocks when different orders contain overlapping products.
            var sortedItems = request.Items.OrderBy(i => i.ProductId).ToList();
            await _unitOfWork.BeginTransactionAsync(cancellationToken);

            try
            {
                foreach (var item in sortedItems)
                {
                    var deducted = await _productRepository.DeductStockAtomicAsync(
                        item.ProductId,
                        item.Quantity,
                        cancellationToken);

                    if (!deducted)
                    {
                        var currentProduct = await _productRepository.GetByIdAsync(item.ProductId, cancellationToken);
                        var available = currentProduct?.StockQuantity ?? 0;
                        _logger.LogWarning(
                            "Stock deduction failed for product {ProductId}. Requested: {Qty}, Available: {Avail}",
                            item.ProductId, item.Quantity, available);
                        throw new InsufficientStockException(item.ProductId, item.Quantity, available);
                    }

                    deductedItems.Add((item.ProductId, item.Quantity));
                }

                var orderItems = request.Items.Select(item =>
                {
                    var product = productMap[item.ProductId];
                    return new OrderItem(
                        Guid.NewGuid(),
                        item.ProductId,
                        product.Name,
                        product.Price,
                        item.Quantity);
                }).ToList();

                var order = new Order(
                    Guid.NewGuid(),
                    request.CustomerId,
                    request.ShippingAddress,
                    orderItems);

                await _orderRepository.AddAsync(order, cancellationToken);
                await _unitOfWork.SaveChangesAsync(cancellationToken);

                // Once commit is attempted, its outcome can be ambiguous after a connection failure.
                // Keep the idempotency record in Processing rather than risk a duplicate order.
                commitMayHaveSucceeded = true;
                await _unitOfWork.CommitTransactionAsync(cancellationToken);

                var responseDto = MapToResponseDto(order);

                if (idempotencyStorageKey != null)
                {
                    var payload = JsonSerializer.Serialize(responseDto);
                    await _idempotencyStore.SetAsync(
                        idempotencyStorageKey,
                        new IdempotencyRecord(idempotencyStorageKey, IdempotencyStatus.Completed, 201, payload, DateTime.UtcNow, requestFingerprint),
                        TimeSpan.FromHours(24),
                        cancellationToken);
                }

                return responseDto;
            }
            catch (Exception ex)
            {
                if (!commitMayHaveSucceeded)
                {
                    try
                    {
                        await _unitOfWork.RollbackTransactionAsync(CancellationToken.None);
                    }
                    catch (Exception rollbackException)
                    {
                        rollbackOrCompensationSucceeded = false;
                        _logger.LogError(rollbackException, "Order transaction rollback failed; idempotency state will remain Processing.");
                    }

                    // Relational providers roll back stock deductions with the database transaction.
                    // The InMemory test provider has no transactions, so it needs explicit compensation.
                    if (!_unitOfWork.SupportsTransactions)
                    {
                        foreach (var (productId, quantity) in deductedItems)
                        {
                            try
                            {
                                var restored = await _productRepository.RestoreStockAtomicAsync(productId, quantity, CancellationToken.None);
                                if (!restored)
                                {
                                    rollbackOrCompensationSucceeded = false;
                                    _logger.LogError("Stock compensation did not restore product {ProductId} after order failure.", productId);
                                }
                            }
                            catch (Exception restoreException)
                            {
                                rollbackOrCompensationSucceeded = false;
                                _logger.LogError(restoreException, "Failed to restore stock for product {ProductId} after order failure.", productId);
                            }
                        }
                    }
                }

                _logger.LogError(ex, "Order creation failed for customer {CustomerId}", request.CustomerId);
                throw;
            }
        }
        catch (Exception ex)
        {
            // Do not replace an uncertain/committed transaction state with Failed.
            // A retry must remain blocked until the order can be reconciled.
            if (idempotencyStorageKey != null && ownsIdempotencyProcessingRecord &&
                !commitMayHaveSucceeded && rollbackOrCompensationSucceeded)
            {
                try
                {
                    await _idempotencyStore.SetAsync(
                        idempotencyStorageKey,
                        new IdempotencyRecord(idempotencyStorageKey, IdempotencyStatus.Failed, 500, ex.Message, DateTime.UtcNow, requestFingerprint),
                        TimeSpan.FromHours(1),
                        CancellationToken.None);
                }
                catch (Exception storeException)
                {
                    _logger.LogError(storeException, "Could not persist failed idempotency state for scope {IdempotencyKeyScope}.", idempotencyStorageKey);
                }
            }

            throw;
        }
        finally
        {
            if (lockHandle != null)
            {
                await lockHandle.DisposeAsync();
            }
        }
    }

    private static string CreateScopedIdempotencyKey(Guid customerId, string idempotencyKey)
    {
        var scopedValue = $"{customerId:N}:{idempotencyKey}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scopedValue)));
    }

    private static string CreateRequestFingerprint(CreateOrderRequestDto request)
    {
        var canonicalRequest = new
        {
            CustomerId = request.CustomerId,
            ShippingAddress = request.ShippingAddress.Trim(),
            Items = request.Items
                .OrderBy(item => item.ProductId)
                .ThenBy(item => item.Quantity)
                .Select(item => new { item.ProductId, item.Quantity })
                .ToArray()
        };

        var serializedRequest = JsonSerializer.Serialize(canonicalRequest);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serializedRequest)));
    }

    public async Task<OrderResponseDto> GetOrderByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var order = await _orderRepository.GetByIdWithItemsAsync(id, cancellationToken);
        if (order == null)
        {
            throw new OrderNotFoundException(id);
        }

        return MapToResponseDto(order);
    }

    public async Task<PagedResult<OrderResponseDto>> ListOrdersAsync(
        OrderFilterDto filter,
        CancellationToken cancellationToken = default)
    {
        OrderStatus? statusFilter = null;
        if (!string.IsNullOrWhiteSpace(filter.Status) && Enum.TryParse<OrderStatus>(filter.Status, true, out var parsedStatus))
        {
            statusFilter = parsedStatus;
        }

        var (orders, totalCount) = await _orderRepository.GetListAsync(
            statusFilter,
            filter.CustomerId,
            filter.StartDate,
            filter.EndDate,
            filter.PageNumber,
            filter.PageSize,
            cancellationToken);

        var dtos = orders.Select(MapToResponseDto).ToList();
        return new PagedResult<OrderResponseDto>(dtos, totalCount, filter.PageNumber, filter.PageSize);
    }

    public async Task<OrderResponseDto> UpdateOrderStatusAsync(
        Guid id,
        UpdateOrderStatusRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.TryParse<OrderStatus>(request.Status, true, out var newStatus))
        {
            throw new ArgumentException($"Invalid order status '{request.Status}'.", nameof(request.Status));
        }

        var order = await _orderRepository.GetByIdWithItemsAsync(id, cancellationToken);
        if (order == null)
        {
            throw new OrderNotFoundException(id);
        }

        // Scenario B: State machine validation + Optimistic Concurrency Control
        order.TransitionTo(newStatus);
        _orderRepository.Update(order);

        try
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException ex)
        {
            _logger.LogWarning(ex, "Concurrency conflict detected while updating status for Order {OrderId}", id);
            throw new ConcurrencyConflictException("The order status was updated concurrently by another user. Please reload the latest state.");
        }

        return MapToResponseDto(order);
    }

    public async Task<OrderResponseDto> CancelOrderAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var order = await _orderRepository.GetByIdWithItemsAsync(id, cancellationToken);
        if (order == null)
        {
            throw new OrderNotFoundException(id);
        }

        // Validate cancellation state machine (Allowed only if Pending or Confirmed)
        order.Cancel();

        await _unitOfWork.BeginTransactionAsync(cancellationToken);

        try
        {
            // Restore inventory stock atomically for each ordered item
            foreach (var item in order.Items)
            {
                await _productRepository.RestoreStockAtomicAsync(item.ProductId, item.Quantity, cancellationToken);
            }

            _orderRepository.Update(order);

            // Optimistic concurrency check will fail if order was concurrently shipped or cancelled
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            await _unitOfWork.CommitTransactionAsync(cancellationToken);

            _logger.LogInformation("Order {OrderId} cancelled successfully. Inventory restored.", id);
            return MapToResponseDto(order);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException ex)
        {
            await _unitOfWork.RollbackTransactionAsync(cancellationToken);
            _logger.LogWarning(ex, "Concurrency conflict during order cancellation for Order {OrderId}", id);
            throw new ConcurrencyConflictException("Order was updated concurrently during cancellation attempt.");
        }
        catch
        {
            await _unitOfWork.RollbackTransactionAsync(cancellationToken);
            throw;
        }
    }

    private static OrderResponseDto MapToResponseDto(Order order)
    {
        var items = order.Items.Select(i => new OrderItemResponseDto(
            i.Id,
            i.ProductId,
            i.ProductName,
            i.UnitPrice,
            i.Quantity,
            i.TotalPrice)).ToList();

        return new OrderResponseDto(
            order.Id,
            order.CustomerId,
            order.Status.ToString(),
            order.ShippingAddress,
            order.TotalAmount,
            order.CreatedAtUtc,
            order.UpdatedAtUtc,
            order.Version,
            items);
    }
}
