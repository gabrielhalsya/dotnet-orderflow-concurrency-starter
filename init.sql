-- =========================================================================
-- Order Management System (OMS) PostgreSQL Initialization Script
-- =========================================================================

CREATE TABLE IF NOT EXISTS "Users" (
    "Id" UUID PRIMARY KEY,
    "Email" VARCHAR(256) NOT NULL UNIQUE,
    "PasswordHash" TEXT NOT NULL,
    "FullName" VARCHAR(100) NOT NULL,
    "Role" VARCHAR(50) NOT NULL,
    "CreatedAtUtc" TIMESTAMP WITH TIME ZONE NOT NULL
);

CREATE TABLE IF NOT EXISTS "Products" (
    "Id" UUID PRIMARY KEY,
    "Name" VARCHAR(200) NOT NULL,
    "Description" VARCHAR(1000) NOT NULL DEFAULT '',
    "Price" NUMERIC(18, 2) NOT NULL,
    "StockQuantity" INTEGER NOT NULL CHECK ("StockQuantity" >= 0),
    "CreatedAtUtc" TIMESTAMP WITH TIME ZONE NOT NULL,
    "UpdatedAtUtc" TIMESTAMP WITH TIME ZONE NULL
);

CREATE TABLE IF NOT EXISTS "Orders" (
    "Id" UUID PRIMARY KEY,
    "CustomerId" UUID NOT NULL,
    "Status" INTEGER NOT NULL,
    "ShippingAddress" VARCHAR(500) NOT NULL,
    "TotalAmount" NUMERIC(18, 2) NOT NULL,
    "CreatedAtUtc" TIMESTAMP WITH TIME ZONE NOT NULL,
    "UpdatedAtUtc" TIMESTAMP WITH TIME ZONE NULL
);

CREATE TABLE IF NOT EXISTS "OrderItems" (
    "Id" UUID PRIMARY KEY,
    "OrderId" UUID NOT NULL REFERENCES "Orders"("Id") ON DELETE CASCADE,
    "ProductId" UUID NOT NULL REFERENCES "Products"("Id"),
    "ProductName" VARCHAR(200) NOT NULL,
    "UnitPrice" NUMERIC(18, 2) NOT NULL,
    "Quantity" INTEGER NOT NULL CHECK ("Quantity" > 0)
);

CREATE INDEX IF NOT EXISTS "IX_Orders_CustomerId" ON "Orders"("CustomerId");
CREATE INDEX IF NOT EXISTS "IX_Orders_Status" ON "Orders"("Status");
CREATE INDEX IF NOT EXISTS "IX_Orders_CreatedAtUtc" ON "Orders"("CreatedAtUtc");
CREATE INDEX IF NOT EXISTS "IX_OrderItems_OrderId" ON "OrderItems"("OrderId");

-- =========================================================================
-- Pre-seeded Products (5-10 Items with varying stock levels)
-- =========================================================================
INSERT INTO "Products" ("Id", "Name", "Description", "Price", "StockQuantity", "CreatedAtUtc")
VALUES
('aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa', 'Ultra Gaming Laptop Pro 16', 'High-performance laptop with RTX 4080 and 32GB RAM', 1899.99, 15, NOW()),
('bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb', 'Wireless Mechanical Keyboard RGB', 'Tactile switches with low-latency 2.4GHz wireless connection', 129.99, 50, NOW()),
('cccccccc-cccc-cccc-cccc-cccccccccccc', 'Ergonomic Gaming Mouse 16000 DPI', 'Lightweight optical sensor gaming mouse with RGB', 79.99, 40, NOW()),
('dddddddd-dddd-dddd-dddd-dddddddddddd', '27-inch 4K UHD IPS Monitor 144Hz', 'Crisp HDR display for creators and gamers', 449.99, 25, NOW()),
('eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee', 'Noise-Cancelling Studio Headphones', 'Active noise cancellation with 40-hour battery life', 299.99, 30, NOW()),
('ffffffff-ffff-ffff-ffff-ffffffffffff', 'USB-C Dual 4K Docking Station', '100W Power Delivery and dual HDMI 2.1 outputs', 189.50, 20, NOW()),
('10101010-1010-1010-1010-101010101010', 'Aluminium Adjustable Laptop Stand', 'Ergonomic ventilated desk riser for laptops up to 17 inches', 49.99, 60, NOW()),
('20202020-2020-2020-2020-202020202020', 'Streamer Microphone with Arm Stand', 'Cardioid condenser microphone with boom arm and pop filter', 119.00, 35, NOW())
ON CONFLICT ("Id") DO NOTHING;
