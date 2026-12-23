using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Oms.Application.Interfaces;
using Oms.Domain.Repositories;
using Oms.Infrastructure.Auth;
using Oms.Infrastructure.Caching;
using Oms.Infrastructure.Locking;
using Oms.Infrastructure.Persistence;
using Oms.Infrastructure.Repositories;
using StackExchange.Redis;

namespace Oms.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var dbProvider = configuration["DatabaseProvider"] ?? "Postgres";
        var isLocalEnvironment = environment.IsDevelopment() || environment.IsEnvironment("Testing");

        if (dbProvider.Equals("InMemory", StringComparison.OrdinalIgnoreCase))
        {
            if (!isLocalEnvironment)
            {
                throw new InvalidOperationException("The InMemory database provider is permitted only in Development and Testing.");
            }

            var inMemoryDbName = configuration["InMemoryDbName"] ?? "OmsInMemoryDb";
            services.AddDbContext<OmsDbContext>(options =>
            {
                options.UseInMemoryDatabase(inMemoryDbName);
            });
        }
        else
        {
            // PostgreSQL database configuration
            var postgresConnection = configuration.GetConnectionString("Postgres")
                ?? configuration.GetConnectionString("DefaultConnection");

            if (string.IsNullOrWhiteSpace(postgresConnection))
            {
                throw new InvalidOperationException(
                    "PostgreSQL is selected but no connection string is configured. Set ConnectionStrings:Postgres via environment variables or user secrets.");
            }

            services.AddDbContext<OmsDbContext>(options =>
            {
                options.UseNpgsql(postgresConnection, npgsqlOptions =>
                {
                    npgsqlOptions.MigrationsAssembly(typeof(OmsDbContext).Assembly.FullName);
                    npgsqlOptions.EnableRetryOnFailure(
                        maxRetryCount: 5,
                        maxRetryDelay: TimeSpan.FromSeconds(10),
                        errorCodesToAdd: null);
                });
            });
        }

        // Repositories & Unit of Work
        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<IOrderRepository, OrderRepository>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();

        // Auth
        services.Configure<JwtOptions>(opt =>
        {
            configuration.GetSection(JwtOptions.SectionName).Bind(opt);
        });
        services.AddSingleton<IPasswordHasher, BcryptPasswordHasher>();
        services.AddSingleton<IJwtTokenGenerator, JwtTokenGenerator>();

        // Redis & Distributed Locking
        var redisConnection = configuration.GetConnectionString("Redis")
            ?? configuration["Redis:Configuration"];

        if (string.IsNullOrWhiteSpace(redisConnection))
        {
            if (!isLocalEnvironment)
            {
                throw new InvalidOperationException(
                    "Redis is required outside Development/Testing for shared idempotency and distributed locking. Set ConnectionStrings:Redis.");
            }

            services.AddDistributedMemoryCache();
        }
        else
        {
            try
            {
                var configOptions = ConfigurationOptions.Parse(redisConnection);
                configOptions.AbortOnConnectFail = !isLocalEnvironment;
                configOptions.ConnectTimeout = 5000;
                var multiplexer = ConnectionMultiplexer.Connect(configOptions);

                if (!isLocalEnvironment && !multiplexer.IsConnected)
                {
                    multiplexer.Dispose();
                    throw new InvalidOperationException("Redis is not reachable. A working Redis connection is required outside Development/Testing.");
                }

                services.AddSingleton<IConnectionMultiplexer>(multiplexer);
                services.AddStackExchangeRedisCache(options =>
                {
                    options.Configuration = redisConnection;
                    options.InstanceName = "Oms_";
                });
            }
            catch when (isLocalEnvironment)
            {
                // In-process fallbacks are acceptable only for local development and automated tests.
                services.AddDistributedMemoryCache();
            }
        }

        services.AddSingleton<IDistributedLockService, RedLockDistributedLockService>();
        services.AddSingleton<IIdempotencyStore, RedisIdempotencyStore>();

        return services;
    }
}
