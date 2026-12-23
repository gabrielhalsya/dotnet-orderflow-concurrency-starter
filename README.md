# Order Management System (OMS) — .NET 10 Reference Project

A portfolio/reference implementation of an **Order Management System (OMS)** built with **.NET 10, C#, ASP.NET Core REST API, Blazor Interactive Server, Tailwind CSS, PostgreSQL, and Redis**. It demonstrates inventory concurrency, idempotency, order-state integrity, and layered architecture; it is not a security certification or a turnkey production deployment.

The reference implementation demonstrates controls intended to mitigate **inventory race conditions, duplicate submissions, and invalid order-state transitions** under concurrent write loads.

---

## 1. Architectural Decision Record (ADR)

### ADR 1: Database Engine — PostgreSQL
* **Decision**: Adopt PostgreSQL 16 as the primary relational database with `Npgsql.EntityFrameworkCore.PostgreSQL`.
* **Justification**:
  1. **Row-Level Locking**: Native support for `SELECT ... FOR UPDATE` row-level pessimistic locks.
  2. **Storage-Level Atomic Operations**: High-throughput atomic conditional SQL updates (`UPDATE ... WHERE "StockQuantity" >= @qty`) executed with ACID guarantees.
  3. **Optimistic Concurrency via `xmin`**: PostgreSQL automatically tracks transaction IDs per row in the hidden `xmin` system column. EF Core maps this column via `.IsRowVersion()`, providing zero-overhead optimistic concurrency control without manual timestamp/version increment triggers.

### ADR 2: Distributed Cache & Locking — Redis & RedLock
* **Decision**: Deploy Redis 7 paired with `StackExchange.Redis` and `RedLock.net`.
* **Justification**:
  1. **Fast Idempotency Store**: Redis serves as a key-value store caching request state (`Processing`, `Completed`, `Failed`) and serialized successful order responses with explicit TTLs (24 hours for processing/completed records; one hour for known pre-commit failures).
  2. **Distributed Coordination (RedLock.net)**: Provides a time-bounded, cross-instance coordination lease for requests using the same idempotency key. It is an additional guard, not the source of transactional correctness; database transactions and atomic stock updates remain responsible for inventory invariants.

### ADR 3: Solution Architecture — Clean Architecture
* **Decision**: Decompose the system into four concentric Clean Architecture layers:
  * `Oms.Domain`: Enterprise entities (`Order`, `Product`, `User`), domain exceptions, state machine transition rules, repository interfaces. Zero external infrastructure dependencies.
  * `Oms.Application`: Use cases, CQRS services, DTOs, FluentValidation validators, idempotency & lock abstractions.
  * `Oms.Infrastructure`: EF Core `OmsDbContext`, PostgreSQL repositories, RedLock distributed locking, Redis caching, BCrypt hashing, JWT token generation.
  * `Oms.Api`: REST controllers, Serilog structured logging, `X-Correlation-ID` middleware, RFC 7807 global exception handling, development-only Swagger OpenAPI with JWT Bearer auth.

### ADR 4: Frontend Framework — Blazor Web App & Tailwind CSS RCL
* **Decision**: Blazor Interactive Server consuming a standalone **Razor Class Library (RCL)** `Oms.UI.Components` styled exclusively with **Tailwind CSS** (zero Bootstrap).
* **Justification**:
  * Clean component reuse: `DataTable<T>`, `ModalDialog`, `StatusChip`, `StockIndicator`, `ActionButton`, `AlertBadge`.
  * Type-safe C# data binding across the entire stack.
  * The UI uses cascading authentication state and role-aware rendering; authorization is independently enforced by API controller policies.

---

## 2. High-Concurrency & Idempotency Strategies

```
                            [ Incoming Client Request ]
                                         │
                                [ Correlation ID ]
                                         │
                          ┌──────────────┴──────────────┐
                          │  Idempotency-Key Present?   │
                          └──────────────┬──────────────┘
                                         │ Yes
                      [ Try Acquire Redis Distributed Lock ]
                                         │
                 ┌───────────────────────┴───────────────────────┐
                 │ Lock Acquired?                                │
                 ├───────────────────────────────┬───────────────┤
                 │ No (Concurrent In-Flight)     │ Yes
                 ▼                               ▼
     [ 409 Conflict: Processing ]    [ Check Redis Idempotency Store ]
                                                 │
                                 ┌───────────────┴───────────────┐
                                 │ Already Completed?            │
                                 ├───────────────┬───────────────┤
                                 │ Yes           │ No
                                 ▼               ▼
                       [ Return Cached 201 ] [ Begin DB Transaction ]
                                                         │
                                             [ Atomic Stock Deduction ]
                                                         │
                                             [ Save Order & Commit ]
                                                         │
                                             [ Save Result to Redis ]
                                                         │
                                             [ Release RedLock ]
                                                         │
                                                [ Return 201 Created ]
```

### Scenario A: Concurrent Stock Deduction (Never Drops Below 0)
* **Problem**: 20 customers attempt to buy 10 units simultaneously from an inventory of only 15 units.
* **Mechanism**:
  1. We execute an atomic SQL conditional decrement directly against PostgreSQL:
     ```sql
     UPDATE "Products"
     SET "StockQuantity" = "StockQuantity" - @qty, "UpdatedAtUtc" = @now
     WHERE "Id" = @id AND "StockQuantity" >= @qty;
     ```
  2. If the update statement returns `0 rows affected`, the stock is insufficient or the product was not found.
  3. Product IDs are always sorted beforehand to prevent database deadlocks across multi-item orders.
  4. All relational stock decrements and order writes run in one database transaction. A failed order rolls the transaction back, which also rolls back earlier decrements. The non-relational in-memory test provider has no transaction support, so tests use explicit stock compensation.
* **Invariant**: The conditional SQL update prevents a decrement when available stock is below the requested quantity. Database transaction boundaries keep the stock changes consistent with the order write.

### Scenario B: Concurrent Order Status Update (Optimistic Concurrency)
* **Problem**: Two administrators view an order in `Pending` status. Admin A clicks "Confirm" at the same instant Admin B clicks "Cancel".
* **Mechanism**:
  1. EF Core entity maps PostgreSQL's native `xmin` system column to `uint Version` using `.IsRowVersion()`.
  2. The first transaction succeeds and changes the row's `xmin` transaction ID in PostgreSQL.
  3. The second transaction attempts to commit with the stale `xmin` token, triggering `DbUpdateConcurrencyException`.
  4. The API middleware catches the concurrency failure and returns an **RFC 7807 409 Conflict**, preventing contradictory status updates.

### Scenario C: Idempotent Order Creation Under Race Conditions
* **Problem**: A network lag causes a client or payment gateway to send duplicate POST requests with the identical `Idempotency-Key` at the exact same millisecond.
* **Mechanism**:
  1. The API hashes a customer-scoped idempotency key, acquires a time-bounded RedLock.net lease, and checks the stored request state.
  2. A concurrent request that cannot acquire the lock, or that finds the same key already in `Processing`, receives **409 Conflict** (`IDEMPOTENCY_CONFLICT`).
  3. The key is hashed and scoped to the authenticated customer, so equal keys from different customers cannot collide or return another customer's order.
  4. A canonical request fingerprint is stored with the result; reusing a key with a different payload returns 409 Conflict.
  5. Once the first request completes, its serialized response is stored in Redis with a 24-hour TTL. Same-customer replays with the same payload return the cached order without deducting inventory again.
  6. If the database commit may have succeeded but the completion record cannot be saved, the record remains `Processing`. This intentionally blocks retries rather than risk a duplicate order; the order and Redis record must be reconciled by an operator.

---

## 3. Identification & Mitigation of Additional Race Conditions

### Race Condition 1: Concurrent "Cancel" vs. "Ship" (State Transition Collision)
* **Vulnerability**: An order is in `Confirmed` status. The customer triggers `POST /api/orders/{id}/cancel` while an admin simultaneously triggers `PATCH /api/orders/{id}/status` to `Shipped`. If both requests read `Confirmed` and commit simultaneously without concurrency tokens, the warehouse ships the goods while the customer's payment and stock are refunded!
* **Mitigation**:
  1. The order state machine enforces that `Shipped` orders cannot be cancelled (`CanTransitionTo(Cancelled)` returns `false`).
  2. When both operations execute concurrently, both update the `Order` entity within their respective database transactions.
  3. Because both orders carry the same optimistic concurrency token (`xmin`), only one transaction commits. The losing transaction throws `DbUpdateConcurrencyException`, triggering an immediate rollback of the inventory refund or status change.

### Race Condition 2: Double Inventory Refund during Duplicate Cancellation Attempts
* **Vulnerability**: A user rapidly double-clicks the "Cancel Order" button or network retries re-issue cancellation. In an unhardened system, both requests read `Pending`, execute `product.RestoreStock(quantity)`, and increase product stock twice.
* **Mitigation**:
  1. In `Order.Cancel()`, the state transition strictly checks `Status != OrderStatus.Pending && Status != OrderStatus.Confirmed`.
  2. When the first request executes, it sets the status to `Cancelled` and saves the order.
  3. The second cancellation attempt encounters `Status == OrderStatus.Cancelled`, causing `CanTransitionTo(Cancelled)` to evaluate to `false` and throwing `InvalidOrderStateTransitionException` (422 Unprocessable Entity) before any stock restoration can occur.
  4. If both cancel requests arrive inside the same millisecond window, the database optimistic concurrency token (`xmin`) rejects the second transaction with a 409 Conflict, rolling back any inventory restoration.

---

## 4. State Machine Transition Table

| Current Status | Allowed Target Statuses | Terminal? | Notes |
| :--- | :--- | :---: | :--- |
| **Pending** | `Confirmed`, `Cancelled` | No | Initial state upon creation. Stock is deducted immediately. |
| **Confirmed** | `Shipped`, `Cancelled` | No | Stock restored if cancelled. |
| **Shipped** | `Delivered` | No | Order is in transit. Cancellation is strictly prohibited. |
| **Delivered** | *None* | **Yes** | Fulfillment complete. Status is immutable. |
| **Cancelled** | *None* | **Yes** | Order revoked. Inventory restored. Status is immutable. |

---

## 5. Authentication & Administrator Provisioning

- Public registration always creates a **Customer** account. The API DTO does not accept a client-selected role; unexpected `role` fields are ignored.
- Administrator privileges are assigned only by a trusted database operator after the account has been registered.
- No default administrator/customer accounts or passwords are seeded. Removing seed code does not delete accounts already stored in an existing PostgreSQL volume; inspect and manage any data created by an earlier checkout before reusing that volume.
- Registration requires a password of at least 12 characters and no more than 72 UTF-8 bytes (the BCrypt input limit). Login also rejects inputs longer than 72 UTF-8 bytes so passwords are not silently truncated by BCrypt.

To promote an existing account, use a trusted database administration session:

```bash
psql "$DATABASE_URL" -v email='operator@example.com' -f scripts/promote-user-to-admin.sql
```

Review the affected-row count; exactly one existing Customer account should be updated. The user must sign out and sign in again to receive a JWT containing the updated role. Never expose database credentials or this operation through a public endpoint.

---

## 6. How to Run the Solution

### Option A: Using Docker Compose (Recommended)
Orchestrates PostgreSQL, Redis, REST API, and Blazor Web App in containers.

```bash
# Navigate to the solution folder
cd OmsSolution

# Create local-only secrets (the populated .env file is git-ignored)
cp .env.example .env
# Edit .env and set unique values. Generate each secret with: openssl rand -hex 32

# Build and start all services
docker compose up --build
```

#### Running Endpoints:
* **Swagger / REST API**: [http://localhost:5000/swagger](http://localhost:5000/swagger)
* **Blazor UI Web App**: [http://localhost:5001](http://localhost:5001)
* **PostgreSQL Database**: `127.0.0.1:5432` (credentials from `.env`)
* **Redis Cache**: `127.0.0.1:6379` (password from `.env`)

The Compose ports are bound to host loopback only. Swagger is enabled only in the Development environment. The API fails startup outside Development/Testing if database initialization or product seeding fails. This starter currently uses EF Core `EnsureCreated` for schema bootstrap; introduce reviewed, versioned migrations before evolving a long-lived production database. Do not expose this development Compose configuration directly to the public internet.

---

### Option B: Running Locally via .NET CLI

Ensure the .NET 10 SDK is installed. Configure secrets with .NET User Secrets; do not put credentials in tracked JSON files.

```bash
# Navigate to OmsSolution root
cd OmsSolution

# 1. Initialize local User Secrets once (replace placeholders with your local values)

dotnet user-secrets set "ConnectionStrings:Postgres" "Host=localhost;Port=5432;Database=oms_db;Username=oms_app;Password=<your-local-password>;" --project src/Oms.Api
dotnet user-secrets set "ConnectionStrings:Redis" "localhost:6379,password=<your-local-redis-password>" --project src/Oms.Api
dotnet user-secrets set "JwtSettings:SecretKey" "<output-of-openssl-rand-hex-32>" --project src/Oms.Api

# 2. Start only PostgreSQL and Redis from Compose (or provide equivalent services).
docker compose up -d postgres redis

# 3. Run the REST API (Terminal 1)
dotnet run --project src/Oms.Api

# 4. Run the Blazor Web App (Terminal 2)
dotnet run --project src/Oms.UI.Web
```

---

### Option C: Running the Automated Test Suite

The automated test suite covers the **15-request parallel concurrency scenario**, customer-scoped idempotency, payload fingerprint conflicts, state-machine transitions, cancellation, and the registration privilege-escalation regression.

```bash
cd OmsSolution
dotnet test tests/Oms.Tests --logger "console;verbosity=detailed"
```

#### Test Suite Breakdown:
1. `ScenarioA_ParallelOrders_ExactlyOneSucceeds_StockNeverNegative`:
   * Simulates 15 parallel threads ordering 10 units each from initial stock = 15.
   * Asserts exactly 1 succeeds (201 Created), remaining 14 fail (422 Insufficient Stock), and ending stock equals 5 (never negative).
2. `ScenarioC_DualRequestsWithSameIdempotencyKey_ReturnsSameOrder_NoDoubleDeduction`:
   * Dual requests with matching `Idempotency-Key` headers return identical Order ID with stock deducted only once.
3. `CreateOrder_WithoutIdempotencyKey_Returns400BadRequest`:
   * Enforces mandatory `Idempotency-Key` header requirement.
4. `DomainStateMachine_ValidatesTransitionsStrictly`:
   * Evaluates all legal and illegal permutations across order states.
5. `Api_InvalidStatusTransition_Returns422UnprocessableEntity`:
   * Asserts illegal jump (e.g., `Pending` directly to `Delivered`) produces RFC 7807 422 error with code `INVALID_STATE_TRANSITION`.
6. `CancelOrder_RestoresInventoryStock_AndRejectsDoubleCancellation`:
   * Verifies automatic stock restoration and rejection of double-cancellation attempts.
7. `Registration_IgnoresClientSuppliedAdminRole_AndCreatesCustomer`:
   * Sends a forged `role: Admin` field and verifies the new account remains a Customer and cannot create products.
8. `SameIdempotencyKey_IsScopedToEachCustomer`:
   * Reuses one client key for two customers and verifies they receive separate orders.
9. `ReusingIdempotencyKeyWithDifferentPayload_ReturnsConflict`:
   * Reuses one customer's key with a changed order payload, verifies a 409 conflict, then confirms the original completed request remains replayable.
10. `FailedMultiItemOrder_RestoresEarlierInMemoryStockDeduction`:
   * Forces a later line item to fail and verifies an earlier stock deduction is restored by the non-relational test-provider fallback.

---


### Security configuration notes

- `JwtSettings:SecretKey` is mandatory and must contain at least 32 bytes of cryptographically random data. The API fails fast if it is missing or too short.
- `ConnectionStrings:Postgres` is mandatory when PostgreSQL is selected. There is no hard-coded database password fallback.
- PostgreSQL is the default database provider. The InMemory provider and in-process Redis fallbacks are permitted only in Development/Testing. Redis is required in every other environment for shared idempotency and locking; those environments fail closed if Redis is absent or unavailable.
- CORS is disabled unless exact origins are listed under `Cors:AllowedOrigins`. In non-Development environments, configured CORS origins must use HTTPS.
- Swagger is enabled only when `ASPNETCORE_ENVIRONMENT=Development`.
- Public deployments must terminate TLS at a correctly configured HTTPS reverse proxy and must not expose the development Compose ports or development Swagger endpoint.
- For a separate browser-hosted frontend that calls the API directly, configure only its exact origin (for example, `Cors__AllowedOrigins__0=http://localhost:5126` for the local UI launch profile or `http://localhost:5001` for the Compose UI). The Blazor server's server-to-server API calls do not require browser CORS.
- Redis lock leases are time-bounded coordination aids, not a substitute for database transactions. If an order commit may have succeeded but its Redis completion record could not be persisted, its idempotency record is deliberately left in `Processing` for manual reconciliation rather than allowing a potentially duplicate retry.

## 7. REST API Endpoints Specification

| Method | Endpoint | Authorization | Description |
| :--- | :--- | :--- | :--- |
| `POST` | `/api/auth/register` | Anonymous | Register a Customer account (role is assigned server-side) |
| `POST` | `/api/auth/login` | Anonymous | Authenticate and obtain JWT Bearer Token |
| `GET` | `/api/auth/me` | Bearer | Inspect current user token claims |
| `GET` | `/api/products` | Anonymous | List product catalog with live stock counts |
| `GET` | `/api/products/{id}` | Anonymous | Retrieve single product details |
| `POST` | `/api/products` | Admin | Create a new product |
| `PUT` | `/api/products/{id}/stock` | Admin | Adjust product inventory stock |
| `POST` | `/api/orders` | Customer / Admin | Place order with `Idempotency-Key` header |
| `GET` | `/api/orders/{id}` | Customer / Admin | Get order details (Customer isolated) |
| `GET` | `/api/orders` | Customer / Admin | Paginated list with status & date filters |
| `PATCH`| `/api/orders/{id}/status` | Admin | Advance order status strictly per state machine |
| `POST` | `/api/orders/{id}/cancel` | Customer / Admin | Cancel order and automatically restore inventory |

---

## 8. Frontend Pages & Workflows

1. **Customer Storefront (`/`)**: Product catalog grid with live inventory badges, unit prices, and "Add to Cart" controls.
2. **Checkout (`/cart`)**: Interactive cart review, automatic `Idempotency-Key` generation, shipping destination input, and atomic order placement.
3. **My Orders (`/my-orders`)**: Historical and active order tracking with line items and customer self-cancellation.
4. **Admin Orders Dashboard (`/admin/orders`)**: State machine transition buttons (Confirm, Ship, Deliver, Cancel) with visual concurrency tokens.
5. **Admin Inventory (`/admin/inventory`)**: Product stock adjustment modal with real-time feedback.
6. **Authentication (`/login`, `/register`)**: Customer self-registration and JWT sign-in. Administrator role provisioning is an operator-only database action.
