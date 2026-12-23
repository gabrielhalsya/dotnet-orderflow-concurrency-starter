using System.Net;
using System.Net.Http.Json;
using Oms.Application.DTOs.Auth;
using Oms.Application.DTOs.Products;
using Oms.Domain.Entities;

namespace Oms.Tests;

public class AuthSecurityTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public AuthSecurityTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Registration_IgnoresClientSuppliedAdminRole_AndCreatesCustomer()
    {
        using var client = _factory.CreateClient();
        var email = $"signup-{Guid.NewGuid():N}@example.test";

        // Role is intentionally sent as an extra field to simulate an attempted privilege escalation.
        var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            email,
            password = "A-Long-Unique-Password-2026!",
            fullName = "Portfolio Demo User",
            role = Roles.Admin
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var registration = await response.Content.ReadFromJsonAsync<AuthResponseDto>()
            ?? throw new InvalidOperationException("The registration endpoint returned an empty response.");

        Assert.Equal(Roles.Customer, registration.Role);
        Assert.Equal(email, registration.Email);

        using var authenticatedClient = _factory.CreateClient();
        authenticatedClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", registration.Token);

        var adminOnlyResponse = await authenticatedClient.PostAsJsonAsync(
            "/api/products",
            new CreateProductRequestDto("Unauthorized Product", "Should not be created", 10m, 1));

        Assert.Equal(HttpStatusCode.Forbidden, adminOnlyResponse.StatusCode);
    }
}
