using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Oms.Application.DTOs.Orders;
using Oms.Domain.Entities;
using Oms.Infrastructure.Persistence;

namespace Oms.Tests;

public class ConcurrencyTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public ConcurrencyTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    /// <summary>
    /// MANDATORY CONCURRENCY TEST:
    /// Simulates 15 parallel tasks attempting to order 10 units of a product with initial stock = 15 simultaneously.
    /// Assertions:
    /// 1. Exactly ONE order succeeds (HTTP 201 Created).
    /// 2. Remaining 14 requests fail with HTTP 422 Unprocessable Entity (Insufficient stock).
    /// 3. Ending stock equals exactly 5 (15 - 10 = 5) and NEVER drops below 0.
    /// </summary>
    [Fact]
    public async Task ScenarioA_ParallelOrders_ExactlyOneSucceeds_StockNeverNegative()
    {
        // Arrange: Dedicated isolated test product with stock = 15
        const int parallelRequests = 15;
        const int requestedQuantity = 10;
        var productId = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmsDbContext>();
            db.Products.Add(new Product(productId, "Isolated Concurrency Test Item", "Race condition test", 100m, 15));
            await db.SaveChangesAsync();
        }

        // Verify initial stock is 15
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmsDbContext>();
            var product = await db.Products.FindAsync(productId);
            Assert.NotNull(product);
            Assert.Equal(15, product.StockQuantity);
        }

        // Act: Launch 15 concurrent requests using Task.WhenAll
        var tasks = Enumerable.Range(0, parallelRequests).Select(async i =>
        {
            var client = _factory.CreateAuthenticatedClient(Roles.Customer);

            var request = new CreateOrderRequestDto(
                CustomWebApplicationFactory.TestCustomerId,
                $"Concurrency Test Destination #{i}",
                new List<CreateOrderItemDto>
                {
                    new(productId, requestedQuantity)
                });

            var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/orders")
            {
                Content = JsonContent.Create(request)
            };
            // Unique idempotency key per distinct customer attempt
            httpRequest.Headers.Add("Idempotency-Key", $"concurrency-race-{i}-{Guid.NewGuid():N}");

            return await client.SendAsync(httpRequest);
        });

        var responses = await Task.WhenAll(tasks);

        // Assert
        var successfulResponses = responses.Where(r => r.StatusCode == HttpStatusCode.Created).ToList();
        var failedResponses = responses.Where(r => r.StatusCode == HttpStatusCode.UnprocessableEntity).ToList();

        // Exactly one order must have succeeded
        Assert.Single(successfulResponses);

        // All other 14 requests must have been rejected with 422 Unprocessable Entity
        Assert.Equal(parallelRequests - 1, failedResponses.Count);

        // Verify ending stock in database
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmsDbContext>();
            var product = await db.Products.FindAsync(productId);

            Assert.NotNull(product);
            // Stock must equal exactly 5 (15 initial - 10 deducted = 5)
            Assert.Equal(5, product.StockQuantity);
            Assert.True(product.StockQuantity >= 0, "Stock dropped below 0!");
        }
    }

    [Fact]
    public async Task FailedMultiItemOrder_RestoresEarlierInMemoryStockDeduction()
    {
        var firstProductId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var secondProductId = Guid.Parse("00000000-0000-0000-0000-000000000002");

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmsDbContext>();
            db.Products.Add(new Product(firstProductId, "First rollback item", "Should be restored", 10m, 10));
            db.Products.Add(new Product(secondProductId, "Second rollback item", "Insufficient stock", 10m, 0));
            await db.SaveChangesAsync();
        }

        var client = _factory.CreateAuthenticatedClient(Roles.Customer);
        var request = new CreateOrderRequestDto(
            CustomWebApplicationFactory.TestCustomerId,
            "Rollback Test Address",
            new List<CreateOrderItemDto>
            {
                new(firstProductId, 2),
                new(secondProductId, 1)
            });
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/orders")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add("Idempotency-Key", $"rollback-{Guid.NewGuid():N}");

        var response = await client.SendAsync(httpRequest);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);

        using var verificationScope = _factory.Services.CreateScope();
        var verificationDb = verificationScope.ServiceProvider.GetRequiredService<OmsDbContext>();
        var firstProduct = await verificationDb.Products.FindAsync(firstProductId);
        var secondProduct = await verificationDb.Products.FindAsync(secondProductId);

        Assert.NotNull(firstProduct);
        Assert.NotNull(secondProduct);
        Assert.Equal(10, firstProduct.StockQuantity);
        Assert.Equal(0, secondProduct.StockQuantity);
    }
}
