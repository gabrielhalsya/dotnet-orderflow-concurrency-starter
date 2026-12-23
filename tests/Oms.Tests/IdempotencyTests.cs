using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Oms.Application.DTOs.Orders;
using Oms.Domain.Entities;
using Oms.Infrastructure.Persistence;

namespace Oms.Tests;

public class IdempotencyTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public IdempotencyTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task ScenarioC_DualRequestsWithSameIdempotencyKey_ReturnsSameOrder_NoDoubleDeduction()
    {
        // Arrange
        var client = _factory.CreateAuthenticatedClient(Roles.Customer);
        var testProductId = Guid.NewGuid();
        const int initialStock = 50;
        const int orderQuantity = 5;
        var idempotencyKey = $"idempotency-dual-{Guid.NewGuid():N}";

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmsDbContext>();
            db.Products.Add(new Product(testProductId, "Idempotency Test Item", "Desc", 80m, initialStock));
            await db.SaveChangesAsync();
        }

        var requestDto = new CreateOrderRequestDto(
            CustomWebApplicationFactory.TestCustomerId,
            "456 Idempotency Blvd",
            new List<CreateOrderItemDto> { new(testProductId, orderQuantity) });

        // Act 1: Send first request
        var firstHttpRequest = new HttpRequestMessage(HttpMethod.Post, "api/orders")
        {
            Content = JsonContent.Create(requestDto)
        };
        firstHttpRequest.Headers.Add("Idempotency-Key", idempotencyKey);

        var firstResponse = await client.SendAsync(firstHttpRequest);
        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);
        var firstOrder = await firstResponse.Content.ReadFromJsonAsync<OrderResponseDto>();
        Assert.NotNull(firstOrder);

        // Act 2: Send duplicate request with the exact same Idempotency-Key
        var secondHttpRequest = new HttpRequestMessage(HttpMethod.Post, "api/orders")
        {
            Content = JsonContent.Create(requestDto)
        };
        secondHttpRequest.Headers.Add("Idempotency-Key", idempotencyKey);

        var secondResponse = await client.SendAsync(secondHttpRequest);

        // Assert
        // Must either return 200/201 cached order or 409 duplicate without re-creating order
        Assert.True(secondResponse.StatusCode == HttpStatusCode.Created || secondResponse.StatusCode == HttpStatusCode.OK);

        var secondOrder = await secondResponse.Content.ReadFromJsonAsync<OrderResponseDto>();
        Assert.NotNull(secondOrder);
        // Order ID must match exactly
        Assert.Equal(firstOrder.Id, secondOrder.Id);

        // Verify stock in database was deducted ONCE (50 - 5 = 45), NOT twice (40)
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmsDbContext>();
            var product = await db.Products.FindAsync(testProductId);
            Assert.NotNull(product);
            Assert.Equal(initialStock - orderQuantity, product.StockQuantity);
        }
    }

    [Fact]
    public async Task CreateOrder_WithoutIdempotencyKey_Returns400BadRequest()
    {
        // Arrange
        var client = _factory.CreateAuthenticatedClient(Roles.Customer);
        var requestDto = new CreateOrderRequestDto(
            CustomWebApplicationFactory.TestCustomerId,
            "123 Missing Header Lane",
            new List<CreateOrderItemDto> { new(CustomWebApplicationFactory.ConcurrencyProductId, 1) });

        // Act: Do not include Idempotency-Key header
        var response = await client.PostAsJsonAsync("api/orders", requestDto);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadAsStringAsync();
        Assert.Contains("Idempotency-Key", error);
    }
    [Fact]
    public async Task SameIdempotencyKey_IsScopedToEachCustomer()
    {
        var customerA = _factory.CreateAuthenticatedClient(Roles.Customer);
        var customerBId = Guid.NewGuid();
        var customerB = _factory.CreateAuthenticatedClient(Roles.Customer, customerBId);
        var productId = Guid.NewGuid();
        const string sharedKey = "same-client-key-across-customers";

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmsDbContext>();
            db.Products.Add(new Product(productId, "Scoped Idempotency Item", "Test item", 25m, 10));
            await db.SaveChangesAsync();
        }

        static HttpRequestMessage BuildRequest(Guid product, string key)
        {
            var dto = new CreateOrderRequestDto(
                CustomWebApplicationFactory.TestCustomerId,
                "Scoped Idempotency Road",
                new List<CreateOrderItemDto> { new(product, 1) });
            var request = new HttpRequestMessage(HttpMethod.Post, "api/orders")
            {
                Content = JsonContent.Create(dto)
            };
            request.Headers.Add("Idempotency-Key", key);
            return request;
        }

        var firstResponse = await customerA.SendAsync(BuildRequest(productId, sharedKey));
        var secondResponse = await customerB.SendAsync(BuildRequest(productId, sharedKey));
        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Created, secondResponse.StatusCode);

        var firstOrder = await firstResponse.Content.ReadFromJsonAsync<OrderResponseDto>()
            ?? throw new InvalidOperationException("First order response was empty.");
        var secondOrder = await secondResponse.Content.ReadFromJsonAsync<OrderResponseDto>()
            ?? throw new InvalidOperationException("Second order response was empty.");

        Assert.NotEqual(firstOrder.Id, secondOrder.Id);
        Assert.Equal(CustomWebApplicationFactory.TestCustomerId, firstOrder.CustomerId);
        Assert.Equal(customerBId, secondOrder.CustomerId);
    }

    [Fact]
    public async Task ReusingIdempotencyKeyWithDifferentPayload_ReturnsConflict()
    {
        var client = _factory.CreateAuthenticatedClient(Roles.Customer);
        var productId = Guid.NewGuid();
        const string key = "same-customer-key-different-payload";

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmsDbContext>();
            db.Products.Add(new Product(productId, "Payload Fingerprint Item", "Test item", 25m, 10));
            await db.SaveChangesAsync();
        }

        static HttpRequestMessage BuildRequest(Guid product, string key, int quantity)
        {
            var dto = new CreateOrderRequestDto(
                CustomWebApplicationFactory.TestCustomerId,
                "Payload Fingerprint Road",
                new List<CreateOrderItemDto> { new(product, quantity) });
            var request = new HttpRequestMessage(HttpMethod.Post, "api/orders")
            {
                Content = JsonContent.Create(dto)
            };
            request.Headers.Add("Idempotency-Key", key);
            return request;
        }

        var firstResponse = await client.SendAsync(BuildRequest(productId, key, 1));
        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);
        var firstOrder = await firstResponse.Content.ReadFromJsonAsync<OrderResponseDto>()
            ?? throw new InvalidOperationException("First order response was empty.");
        var replayWithDifferentPayload = await client.SendAsync(BuildRequest(productId, key, 2));
        var replayOriginalPayload = await client.SendAsync(BuildRequest(productId, key, 1));
        var replayedOrder = await replayOriginalPayload.Content.ReadFromJsonAsync<OrderResponseDto>()
            ?? throw new InvalidOperationException("Cached order response was empty.");

        Assert.Equal(HttpStatusCode.Conflict, replayWithDifferentPayload.StatusCode);
        Assert.True(replayOriginalPayload.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK);
        Assert.Equal(firstOrder.Id, replayedOrder.Id);
    }

}
