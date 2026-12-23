using Oms.Domain.Entities;
using Oms.Domain.Enums;

namespace Oms.Domain.Repositories;

public interface IProductRepository
{
    Task<Product?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<Product?> GetByIdForUpdateAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Product>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Product>> GetAllAsync(CancellationToken cancellationToken = default);
    Task AddAsync(Product product, CancellationToken cancellationToken = default);
    void Update(Product product);

    /// <summary>
    /// Executes an atomic conditional deduction:
    /// UPDATE "Products" SET "StockQuantity" = "StockQuantity" - @qty WHERE "Id" = @id AND "StockQuantity" >= @qty
    /// Returns true if deducted, false if insufficient stock or product not found.
    /// </summary>
    Task<bool> DeductStockAtomicAsync(Guid productId, int quantity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes an atomic stock restore:
    /// UPDATE "Products" SET "StockQuantity" = "StockQuantity" + @qty WHERE "Id" = @id
    /// </summary>
    Task<bool> RestoreStockAtomicAsync(Guid productId, int quantity, CancellationToken cancellationToken = default);
}

public interface IOrderRepository
{
    Task<Order?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<Order?> GetByIdWithItemsAsync(Guid id, CancellationToken cancellationToken = default);
    Task<(IReadOnlyList<Order> Orders, int TotalCount)> GetListAsync(
        OrderStatus? status,
        Guid? customerId,
        DateTime? startDate,
        DateTime? endDate,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default);
    Task AddAsync(Order order, CancellationToken cancellationToken = default);
    void Update(Order order);
}

public interface IUserRepository
{
    Task<User?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<User?> GetByEmailAsync(string email, CancellationToken cancellationToken = default);
    Task<bool> ExistsAsync(string email, CancellationToken cancellationToken = default);
    Task AddAsync(User user, CancellationToken cancellationToken = default);
}

public interface IUnitOfWork
{
    bool SupportsTransactions { get; }
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
    Task BeginTransactionAsync(CancellationToken cancellationToken = default);
    Task CommitTransactionAsync(CancellationToken cancellationToken = default);
    Task RollbackTransactionAsync(CancellationToken cancellationToken = default);
}
