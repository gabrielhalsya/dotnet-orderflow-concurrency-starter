using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Oms.Domain.Entities;

namespace Oms.Infrastructure.Persistence;

public static class DbSeeder
{
    public static readonly Guid ProductLaptopId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    public static readonly Guid ProductKeyboardId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    public static readonly Guid ProductMouseId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    public static readonly Guid ProductMonitorId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
    public static readonly Guid ProductHeadphonesId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
    public static readonly Guid ProductDockId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
    public static readonly Guid ProductStandId = Guid.Parse("10101010-1010-1010-1010-101010101010");
    public static readonly Guid ProductMicId = Guid.Parse("20202020-2020-2020-2020-202020202020");

    public static async Task SeedAsync(
        OmsDbContext context,
        ILogger logger)
    {
        try
        {
            if (context.Database.IsRelational())
            {
                // Bootstrap an empty database for this starter. Use reviewed, versioned migrations before evolving a long-lived database.
                await context.Database.EnsureCreatedAsync();
            }

            // Seed Products
            if (!await context.Products.AnyAsync())
            {
                logger.LogInformation("Seeding default Products...");

                var products = new List<Product>
                {
                    new(ProductLaptopId, "Ultra Gaming Laptop Pro 16", "High-performance laptop with RTX 4080 and 32GB RAM", 1899.99m, 15),
                    new(ProductKeyboardId, "Wireless Mechanical Keyboard RGB", "Tactile switches with low-latency 2.4GHz wireless connection", 129.99m, 50),
                    new(ProductMouseId, "Ergonomic Gaming Mouse 16000 DPI", "Lightweight optical sensor gaming mouse with RGB", 79.99m, 40),
                    new(ProductMonitorId, "27-inch 4K UHD IPS Monitor 144Hz", "Crisp HDR display for creators and gamers", 449.99m, 25),
                    new(ProductHeadphonesId, "Noise-Cancelling Studio Headphones", "Active noise cancellation with 40-hour battery life", 299.99m, 30),
                    new(ProductDockId, "USB-C Dual 4K Docking Station", "100W Power Delivery and dual HDMI 2.1 outputs", 189.50m, 20),
                    new(ProductStandId, "Aluminium Adjustable Laptop Stand", "Ergonomic ventilated desk riser for laptops up to 17 inches", 49.99m, 60),
                    new(ProductMicId, "Streamer Microphone with Arm Stand", "Cardioid condenser microphone with boom arm and pop filter", 119.00m, 35)
                };

                await context.Products.AddRangeAsync(products);
                await context.SaveChangesAsync();
                logger.LogInformation("Default Products seeded successfully ({Count} items).", products.Count);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An error occurred during database initialization/seeding.");
            throw;
        }
    }
}
