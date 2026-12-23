using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Oms.Application.Interfaces;
using Oms.Domain.Entities;
using Oms.Infrastructure.Persistence;

namespace Oms.Tests;

public class CustomWebApplicationFactory : WebApplicationFactory<Program>
{
    public readonly string DatabaseName = $"OmsTestDb_{Guid.NewGuid():N}";
    public static readonly Guid ConcurrencyProductId = Guid.Parse("99999999-9999-9999-9999-999999999999");
    public static readonly Guid TestCustomerId = Guid.Parse("88888888-8888-8888-8888-888888888888");
    public static readonly Guid TestAdminId = Guid.Parse("77777777-7777-7777-7777-777777777777");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("DatabaseProvider", "InMemory");
        builder.UseSetting("InMemoryDbName", DatabaseName);
        builder.UseSetting("JwtSettings:SecretKey", "TEST_ONLY_SIGNING_SECRET_DO_NOT_USE_OUTSIDE_TESTS_0123456789");

        builder.ConfigureServices(services =>
        {
            // Build service provider and seed testing data
            var sp = services.BuildServiceProvider();
            using var scope = sp.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OmsDbContext>();
            var logger = scope.ServiceProvider.GetRequiredService<ILogger<CustomWebApplicationFactory>>();

            db.Database.EnsureCreated();

            // Seed Concurrency Product (Stock = 15)
            if (!db.Products.Any(p => p.Id == ConcurrencyProductId))
            {
                db.Products.Add(new Product(
                    ConcurrencyProductId,
                    "High Concurrency Test Item",
                    "Dedicated product for parallel race condition tests",
                    100.00m,
                    15)); // Exactly 15 units available
            }

            // Seed Test Customer User
            if (!db.Users.Any(u => u.Id == TestCustomerId))
            {
                db.Users.Add(new User(
                    TestCustomerId,
                    "testcustomer@oms.com",
                    "hash",
                    "Test Customer",
                    Roles.Customer));
            }

            // Seed Test Admin User
            if (!db.Users.Any(u => u.Id == TestAdminId))
            {
                db.Users.Add(new User(
                    TestAdminId,
                    "testadmin@oms.com",
                    "hash",
                    "Test Admin",
                    Roles.Admin));
            }

            db.SaveChanges();
        });
    }

    public HttpClient CreateAuthenticatedClient(string role = Roles.Customer, Guid? userId = null)
    {
        var client = CreateClient();
        using var scope = Services.CreateScope();
        var tokenGen = scope.ServiceProvider.GetRequiredService<IJwtTokenGenerator>();

        var user = new User(
            userId ?? (role == Roles.Admin ? TestAdminId : TestCustomerId),
            role == Roles.Admin ? "testadmin@oms.com" : "testcustomer@oms.com",
            "dummy_hash",
            role == Roles.Admin ? "Admin User" : "Customer User",
            role);

        var token = tokenGen.GenerateToken(user);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}
