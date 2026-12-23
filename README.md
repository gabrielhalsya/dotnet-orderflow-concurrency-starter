# OrderFlow

### A Concurrency-Aware Order Management System Built with .NET 10

A practical starter project exploring real-world backend engineering: inventory consistency, distributed locking, idempotency, transactional integrity, authentication, and clean architecture.

A portfolio/reference implementation of an **Order Management System (OMS)** built with **.NET 10, C#, ASP.NET Core REST API, Blazor Interactive Server, Tailwind CSS, PostgreSQL, and Redis**.

It demonstrates inventory concurrency, idempotency, order-state integrity, and layered architecture. It is an educational reference implementation, not a security certification or a turnkey production deployment.

---

## Table of Contents

- [1. Architectural Decision Records](#1-architectural-decision-records)
- [2. High-Concurrency and Idempotency Strategies](#2-high-concurrency-and-idempotency-strategies)
- [3. Race Condition Identification and Mitigation](#3-race-condition-identification-and-mitigation)
- [4. Order State Machine](#4-order-state-machine)
- [5. Authentication and Administrator Provisioning](#5-authentication-and-administrator-provisioning)
- [6. Installation and Setup](#6-installation-and-setup)
- [7. Security Configuration](#7-security-configuration)
- [8. REST API Reference](#8-rest-api-reference)
- [9. Frontend Pages and Workflows](#9-frontend-pages-and-workflows)

---

## 1. Architectural Decision Records

### ADR 1: Database Engine — PostgreSQL

**Decision:** PostgreSQL 16 as the primary relational database using `Npgsql.EntityFrameworkCore.PostgreSQL`.

**Rationale:**

1. **Row-Level Locking:** Native support for `SELECT ... FOR UPDATE` row-level pessimistic locks.
2. **Atomic Operations:** Conditional SQL updates such as `UPDATE ... WHERE "StockQuantity" >= @qty` execute with ACID guarantees.
3. **Optimistic Concurrency:** PostgreSQL's system column `xmin` provides a transaction-version token. EF Core maps it through `.IsRowVersion()` for optimistic concurrency control.

### ADR 2: Distributed Cache and Locking — Redis

**Decision:** Redis 7 with `StackExchange.Redis` and `RedLock.net`.

**Rationale:**

1. **Idempotency Store:** Redis stores request states (`Processing`, `Completed`, `Failed`) and serialized successful order responses with explicit expiration times.
2. **Distributed Coordination:** RedLock.net provides time-bounded cross-instance coordination for requests using the same idempotency key.
3. **TTL Management:** Processing and completed records use a 24-hour TTL; known pre-commit failures use a one-hour TTL.

Distributed locks are coordination aids, not substitutes for database transactions or atomic inventory operations.

### ADR 3: Solution Architecture — Clean Architecture

**Decision:** Four concentric architectural layers.

| Project | Responsibility |
|---|---|
| `Oms.Domain` | Entities, domain exceptions, order state machine, repository interfaces |
| `Oms.Application` | Use cases, CQRS services, DTOs, FluentValidation, idempotency and locking abstractions |
| `Oms.Infrastructure` | EF Core, PostgreSQL, Redis, distributed locking, BCrypt, JWT generation |
| `Oms.Api` | REST controllers, authentication, authorization, Serilog, correlation IDs, exception handling |

**Architectural principles:**

- Dependency inversion.
- Separation of concerns.
- Domain-driven business rules.
- Explicit application boundaries.
- Infrastructure-independent domain logic.

### ADR 4: Frontend — Blazor Interactive Server

**Decision:** Blazor Interactive Server with a reusable Razor Class Library (`Oms.UI.Components`) styled using Tailwind CSS.

**Reusable components:**

- `DataTable<T>`
- `ModalDialog`
- `StatusChip`
- `StockIndicator`
- `ActionButton`
- `AlertBadge`

The frontend uses typed C# data binding and cascading authentication state. Authorization is independently enforced by API controller policies.

---

## 2. High-Concurrency and Idempotency Strategies

OrderFlow demonstrates three important backend engineering problems:

1. Concurrent inventory deduction.
2. Concurrent order status updates.
3. Duplicate order submissions.

### Idempotent Order Processing Flow

```text
             Incoming Client Request
                       |
                 Correlation ID
                       |
              Idempotency-Key?
                       |
              Acquire Redis Lock
                       |
              Lock Acquired?
                 /         \
               No           Yes
               |             |
         409 Conflict    Check Redis Store
                             |
                      Already Completed?
                         /       \
                       Yes        No
                        |          |
                   Cached 201   Begin DB Transaction
                                   |
                             Atomic Stock Deduction
                                   |
                             Save Order & Commit
                                   |
                             Save Result to Redis
                                   |
                              Release Lock
                                   |
                               201 Created
```

### Scenario A: Concurrent Stock Deduction

**Problem:**

20 customers attempt to purchase 10 units simultaneously when inventory contains only 15 units.

**Solution:**

Use an atomic conditional SQL update:

```sql
UPDATE "Products"
SET
    "StockQuantity" = "StockQuantity" - @qty,
    "UpdatedAtUtc" = @now
WHERE
    "Id" = @id
    AND "StockQuantity" >= @qty;
```

**Implementation rules:**

1. Affected rows equal to zero means insufficient stock or a missing product.
2. Product IDs are sorted before processing multi-item orders to reduce database deadlock risk.
3. Stock deductions and order writes execute inside one relational database transaction.
4. Failed relational transactions roll back their stock changes.
5. The non-relational in-memory test provider requires explicit stock compensation because it does not support relational transactions.

**Expected invariant:** Inventory must never become negative, and an unsuccessful relational order must not leave partial stock deductions.

### Scenario B: Concurrent Order Status Updates

**Problem:**

Two administrators open the same Pending order. One attempts to Confirm while the other attempts to Cancel.

**Solution: PostgreSQL Optimistic Concurrency**

1. EF Core maps PostgreSQL's `xmin` system column to the entity's `uint Version` using `.IsRowVersion()`.
2. The first transaction successfully commits its update.
3. PostgreSQL changes the row's transaction version.
4. The second transaction attempts to update using a stale concurrency token.
5. EF Core raises `DbUpdateConcurrencyException`.
6. The API returns an RFC 7807 `409 Conflict`.

**Expected invariant:** Conflicting updates cannot silently overwrite each other.

### Scenario C: Idempotent Order Creation

**Problem:**

Network latency causes the client to submit the same order multiple times.

**Solution: Redis + RedLock.net + Request Fingerprinting**

1. The API requires an `Idempotency-Key` header.
2. The key is hashed and scoped to the authenticated customer.
3. A distributed lock coordinates concurrent requests using that key.
4. Redis stores the request state and canonical request fingerprint.
5. Requests with the same key and different payloads receive `409 Conflict`.
6. Completed requests with the same key and payload return the cached successful response.
7. Inventory is deducted only once.
8. If the database commit may have succeeded but Redis completion persistence fails, the record remains in `Processing` for manual reconciliation.

**Expected invariant:** A retry must not create another order or deduct inventory twice.

---

## 3. Race Condition Identification and Mitigation

### Race Condition 1: Concurrent Cancel vs. Ship

**Vulnerability:**

An order is Confirmed. A customer tries to cancel while an administrator attempts to mark it Shipped.

Without concurrency control, the system could ship an order while also restoring its inventory.

**Mitigation:**

1. The order state machine prohibits cancellation after shipment.
2. Both operations update the same order inside database transactions.
3. PostgreSQL optimistic concurrency detects stale writes.
4. The losing transaction rolls back.
5. The API returns a conflict rather than allowing contradictory state changes.

### Race Condition 2: Duplicate Inventory Refund

**Vulnerability:**

A customer rapidly submits two cancellation requests.

Without protection, both requests could restore the same inventory.

**Mitigation:**

1. `Order.Cancel()` validates the current order status.
2. Only Pending and Confirmed orders can be cancelled.
3. The first successful cancellation changes the status to Cancelled and restores inventory.
4. A subsequent cancellation is rejected.
5. Optimistic concurrency prevents concurrent updates from silently committing contradictory changes.

**Expected invariant:** One order can restore its inventory only once.

---

## 4. Order State Machine

OrderFlow uses explicit state-transition rules.

| Current status | Allowed transitions | Terminal |
|---|---|---|
| Pending | Confirmed, Cancelled | No |
| Confirmed | Shipped, Cancelled | No |
| Shipped | Delivered | No |
| Delivered | None | Yes |
| Cancelled | None | Yes |

### State Transition Rules

- Newly created orders begin in `Pending`.
- Inventory is deducted during order creation.
- Confirmed orders can be shipped or cancelled.
- Cancelled orders restore inventory.
- Shipped orders cannot be cancelled.
- Delivered and Cancelled orders are terminal states.

Invalid transitions are rejected with an appropriate API error response.

---

## 5. Authentication and Administrator Provisioning

### Registration Security

Public registration always creates a `Customer` account.

The registration DTO does not accept a client-selected role. Unexpected role fields are ignored.

Administrator privileges are assigned only through a trusted database administration session.

### Password Requirements

- Minimum password length: 12 characters.
- Maximum password length: 72 UTF-8 bytes.
- BCrypt password hashing.
- No default administrator or customer accounts.
- No hard-coded demo passwords.

### Promote an Existing User to Administrator

Run the following command using trusted database administration credentials:

```bash
psql "$DATABASE_URL" \
  -v email='operator@example.com' \
  -f scripts/promote-user-to-admin.sql
```

Review the affected-row count. Exactly one existing customer account should be updated.

The promoted user must sign out and sign in again to receive a JWT containing the updated role.

**Never expose administrator promotion through a public API endpoint.**

---

## 6. Installation and Setup

### Prerequisites

- .NET 10 SDK
- Docker and Docker Compose
- PostgreSQL 16
- Redis 7

### Option A: Docker Compose (Recommended)

Clone the repository:

```bash
git clone https://github.com/YOUR_USERNAME/dotnet-orderflow-concurrency-starter.git

cd dotnet-orderflow-concurrency-starter
```

Create the local environment file:

```bash
cp .env.example .env
```

Edit `.env` and supply unique credentials.

Generate secure random values:

```bash
openssl rand -hex 32
```

Start the application:

```bash
docker compose up --build
```

### Available Endpoints

| Service | URL |
|---|---|
| Swagger / REST API | http://localhost:5000/swagger |
| Blazor Web App | http://localhost:5001 |
| PostgreSQL | 127.0.0.1:5432 |
| Redis | 127.0.0.1:6379 |

Database and Redis credentials must come from your local `.env` configuration.

The Compose ports are bound to host loopback only. Swagger is available only in Development.

**Database note:** This starter currently uses EF Core `EnsureCreated` for schema bootstrap. Introduce reviewed, versioned migrations before evolving a long-lived production database.

Do not expose the development Compose configuration directly to the public internet.

### Option B: Run Locally Using .NET CLI

Configure credentials with .NET User Secrets.

```bash
cd OmsSolution
```

Initialize User Secrets:

```bash
dotnet user-secrets set \
  "ConnectionStrings:Postgres" \
  "Host=localhost;Port=5432;Database=oms_db;Username=oms_app;Password=<your-local-password>;" \
  --project src/Oms.Api
```

```bash
dotnet user-secrets set \
  "ConnectionStrings:Redis" \
  "localhost:6379,password=<your-local-redis-password>" \
  --project src/Oms.Api
```

```bash
dotnet user-secrets set \
  "JwtSettings:SecretKey" \
  "<output-of-openssl-rand-hex-32>" \
  --project src/Oms.Api
```

Start PostgreSQL and Redis:

```bash
docker compose up -d postgres redis
```

Run the REST API:

```bash
dotnet run --project src/Oms.Api
```

Run the Blazor application in another terminal:

```bash
dotnet run --project src/Oms.UI.Web
```

### Option C: Run Automated Tests

Execute:

```bash
dotnet test tests/Oms.Tests --logger "console;verbosity=detailed"
```

### Test Coverage

The automated suite covers:

1. Concurrent inventory deduction.
2. Customer-scoped idempotency.
3. Duplicate order requests.
4. Different payloads using the same idempotency key.
5. Mandatory idempotency headers.
6. Order state-machine transitions.
7. Order cancellation and inventory restoration.
8. Registration privilege-escalation protection.
9. Multi-item inventory rollback.

Example concurrency scenario:

```text
Initial inventory: 15 units

Concurrent requests: 15
Requested per order: 10 units

Expected successful orders: 1
Expected rejected orders: 14
Expected remaining stock: 5 units
```

---

## 7. Security Configuration

The application uses explicit security defaults.

| Area | Security behavior |
|---|---|
| JWT | Mandatory secret with at least 32 bytes of cryptographically random data |
| Database | No hard-coded PostgreSQL credentials |
| Redis | Required outside Development and Testing |
| CORS | Disabled unless exact allowed origins are configured |
| Swagger | Development only |
| Registration | Customer role assigned server-side |
| Passwords | BCrypt hashing and input-length validation |
| Administrator | Manual database provisioning |
| Docker | Non-root container execution |

### Important Configuration Rules

- Redis must remain available in production-like environments for shared locking and idempotency.
- In-memory fallbacks are restricted to Development and Testing.
- Production CORS origins must use HTTPS.
- JWT validation is restricted to the configured HS256 algorithm.
- TLS must terminate at a correctly configured HTTPS reverse proxy.
- Development Compose ports must not be exposed directly to the public internet.
- Redis distributed locks do not replace relational database transactions.

For a separate browser-hosted frontend calling the REST API, configure only its exact origin.

Example:

```bash
Cors__AllowedOrigins__0=http://localhost:5126
```

For the Compose UI:

```bash
Cors__AllowedOrigins__0=http://localhost:5001
```

The Blazor server's server-to-server API requests do not require browser CORS.

---

## 8. REST API Reference

| Method | Endpoint | Authorization | Description |
|---|---|---|---|
| POST | `/api/auth/register` | Anonymous | Register a customer |
| POST | `/api/auth/login` | Anonymous | Authenticate and obtain JWT |
| GET | `/api/auth/me` | Bearer | Get current user claims |
| GET | `/api/products` | Anonymous | List product catalog |
| GET | `/api/products/{id}` | Anonymous | Get product details |
| POST | `/api/products` | Admin | Create product |
| PUT | `/api/products/{id}/stock` | Admin | Adjust inventory |
| POST | `/api/orders` | Customer / Admin | Create idempotent order |
| GET | `/api/orders/{id}` | Customer / Admin | Retrieve order details |
| GET | `/api/orders` | Customer / Admin | Paginated order listing |
| PATCH | `/api/orders/{id}/status` | Admin | Advance order status |
| POST | `/api/orders/{id}/cancel` | Customer / Admin | Cancel order and restore stock |

### Order Creation Example

```http
POST /api/orders
Authorization: Bearer YOUR_JWT_TOKEN
Idempotency-Key: unique-request-key
Content-Type: application/json
```

The idempotency key is mandatory.

Reusing the same key with a different request payload returns `409 Conflict`.

---

## 9. Frontend Pages and Workflows

### Customer Storefront

Route:

```text
/
```

Features:

- Product catalog.
- Live inventory indicators.
- Unit prices.
- Add-to-cart controls.

### Checkout

Route:

```text
/cart
```

Features:

- Cart review.
- Automatic idempotency-key generation.
- Shipping destination input.
- Order placement.

### My Orders

Route:

```text
/my-orders
```

Features:

- Order history.
- Active order tracking.
- Line items.
- Customer cancellation.

### Admin Orders Dashboard

Route:

```text
/admin/orders
```

Features:

- Order status management.
- Confirm, Ship, Deliver, and Cancel actions.
- Visual concurrency feedback.

### Admin Inventory

Route:

```text
/admin/inventory
```

Features:

- Product management.
- Inventory adjustment.
- Stock monitoring.
- Administrative controls.

### Authentication

Routes:

```text
/login
/register
```

Features:

- Customer registration.
- JWT authentication.
- Role-aware access.
- Administrator provisioning through trusted database operations.

---

## Learning Objectives

This project demonstrates practical backend engineering concepts:

- Clean Architecture in ASP.NET Core.
- PostgreSQL transactions and atomic updates.
- Optimistic concurrency using EF Core.
- Redis distributed coordination.
- Idempotent REST API design.
- Race-condition identification and prevention.
- Domain-driven order state machines.
- JWT authentication and authorization.
- Integration and concurrency testing.
- Docker-based application deployment.

The goal is to demonstrate how common backend consistency problems can be modeled, investigated, tested, and mitigated using modern .NET technologies.

---

## Disclaimer

OrderFlow is an educational portfolio and starter/reference implementation.

It demonstrates selected engineering patterns but does not guarantee production readiness, security certification, or correctness under every possible failure scenario.

Before production deployment, conduct an independent security review, introduce versioned database migrations, configure monitoring and recovery procedures, and test the system under realistic infrastructure failures.

---

**Built with C#, .NET 10, ASP.NET Core, Blazor, PostgreSQL, Redis, and Docker.**
