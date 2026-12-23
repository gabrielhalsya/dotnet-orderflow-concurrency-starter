using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Oms.Application.Common;
using Oms.Application.DTOs.Orders;
using Oms.Application.Interfaces;
using Oms.Domain.Entities;

namespace Oms.Api.Controllers;

[Authorize]
public class OrdersController : BaseApiController
{
    private readonly IOrderService _orderService;
    private readonly IValidator<CreateOrderRequestDto> _createOrderValidator;
    private readonly IValidator<UpdateOrderStatusRequestDto> _updateStatusValidator;

    public OrdersController(
        IOrderService orderService,
        IValidator<CreateOrderRequestDto> createOrderValidator,
        IValidator<UpdateOrderStatusRequestDto> updateStatusValidator)
    {
        _orderService = orderService;
        _createOrderValidator = createOrderValidator;
        _updateStatusValidator = updateStatusValidator;
    }

    /// <summary>
    /// Creates a new order. Requires 'Idempotency-Key' header. Stock is deducted immediately.
    /// </summary>
    [HttpPost]
    [ProducesResponseType(typeof(OrderResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create(
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        [FromBody] CreateOrderRequestDto request,
        CancellationToken cancellationToken)
    {
        // Enforce Idempotency-Key header requirement
        if (string.IsNullOrWhiteSpace(idempotencyKey) ||
            idempotencyKey.Length > 128 ||
            idempotencyKey.Any(char.IsControl))
        {
            return BadRequest(new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "Missing Idempotency-Key",
                Detail = "Provide an Idempotency-Key header containing 1–128 non-control characters.",
                Instance = HttpContext.Request.Path
            });
        }

        // Validate payload
        var validationResult = await _createOrderValidator.ValidateAsync(request, cancellationToken);
        if (!validationResult.IsValid)
        {
            throw new ValidationException(validationResult.Errors);
        }

        // If customer, ensure they are creating order for themselves
        if (!IsAdmin && request.CustomerId != CurrentUserId)
        {
            // Auto-align customer ID to the authenticated user token
            request = request with { CustomerId = CurrentUserId };
        }

        var order = await _orderService.CreateOrderAsync(request, idempotencyKey, cancellationToken);
        return CreatedAtAction(nameof(GetById), new { id = order.Id }, order);
    }

    /// <summary>
    /// Retrieves order details by ID.
    /// </summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(OrderResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken cancellationToken)
    {
        var order = await _orderService.GetOrderByIdAsync(id, cancellationToken);

        // RBAC check: Customers can only view their own orders
        if (!IsAdmin && order.CustomerId != CurrentUserId)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = "Forbidden",
                Detail = "You are not authorized to access this order.",
                Instance = HttpContext.Request.Path
            });
        }

        return Ok(order);
    }

    /// <summary>
    /// Retrieves paginated list of orders with optional filters.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(PagedResult<OrderResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List(
        [FromQuery] string? status,
        [FromQuery] Guid? customerId,
        [FromQuery] DateTime? startDate,
        [FromQuery] DateTime? endDate,
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = 10,
        CancellationToken cancellationToken = default)
    {
        // Enforce customer isolation
        var targetCustomerId = IsAdmin ? customerId : CurrentUserId;

        var filter = new OrderFilterDto(
            status,
            targetCustomerId,
            startDate,
            endDate,
            pageNumber <= 0 ? 1 : pageNumber,
            pageSize <= 0 ? 10 : Math.Min(pageSize, 100));

        var result = await _orderService.ListOrdersAsync(filter, cancellationToken);
        return Ok(result);
    }

    /// <summary>
    /// Updates order status strictly following the state machine transition rules. Admin only.
    /// </summary>
    [Authorize(Roles = Roles.Admin)]
    [HttpPatch("{id:guid}/status")]
    [ProducesResponseType(typeof(OrderResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdateStatus(
        Guid id,
        [FromBody] UpdateOrderStatusRequestDto request,
        CancellationToken cancellationToken)
    {
        var validationResult = await _updateStatusValidator.ValidateAsync(request, cancellationToken);
        if (!validationResult.IsValid)
        {
            throw new ValidationException(validationResult.Errors);
        }

        var updatedOrder = await _orderService.UpdateOrderStatusAsync(id, request, cancellationToken);
        return Ok(updatedOrder);
    }

    /// <summary>
    /// Cancels an order and automatically restores inventory stock.
    /// Allowed only if order is in Pending or Confirmed status.
    /// </summary>
    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType(typeof(OrderResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Cancel(Guid id, CancellationToken cancellationToken)
    {
        var order = await _orderService.GetOrderByIdAsync(id, cancellationToken);

        // RBAC: Customer can only cancel their own order
        if (!IsAdmin && order.CustomerId != CurrentUserId)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = "Forbidden",
                Detail = "You are not authorized to cancel this order.",
                Instance = HttpContext.Request.Path
            });
        }

        var cancelledOrder = await _orderService.CancelOrderAsync(id, cancellationToken);
        return Ok(cancelledOrder);
    }
}
