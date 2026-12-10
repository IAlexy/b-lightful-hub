namespace B2B.BuildingBlocks.Messaging;

using System.Collections.Concurrent;
using B2B.BuildingBlocks.Security;
using Microsoft.Extensions.DependencyInjection;

public interface IIntegrationEvent
{
    Guid EventId { get; }
    DateTime OccurredOnUtc { get; }
    Guid TenantId { get; }
    Guid? TenantGroupId { get; }
}

public interface IIntegrationEventHandler<in TEvent>
    where TEvent : IIntegrationEvent
{
    Task HandleAsync(TEvent integrationEvent, CancellationToken ct = default);
}

public interface IEventBus
{
    Task PublishAsync<TEvent>(TEvent integrationEvent, CancellationToken ct = default)
        where TEvent : IIntegrationEvent;

    IReadOnlyList<IIntegrationEvent> PublishedEvents { get; }
}

public sealed class InMemoryEventBus(IServiceProvider serviceProvider) : IEventBus
{
    private readonly ConcurrentQueue<IIntegrationEvent> _published = new();

    public IReadOnlyList<IIntegrationEvent> PublishedEvents => _published.ToArray();

    public async Task PublishAsync<TEvent>(TEvent integrationEvent, CancellationToken ct = default)
        where TEvent : IIntegrationEvent
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        _published.Enqueue(integrationEvent);

        var tenantContext = serviceProvider.GetService<ITenantContext>();
        var targetTenantId = integrationEvent.TenantId == Guid.Empty
            ? tenantContext?.TenantId ?? TenantDefaults.DefaultTenantId
            : integrationEvent.TenantId;

        var targetTenantGroupId = integrationEvent.TenantGroupId ?? tenantContext?.TenantGroupId;

        using var tenantScope = tenantContext?.BeginScope(
            tenantId: targetTenantId,
            tenantSlug: tenantContext.TenantSlug,
            userId: tenantContext.UserId,
            userEmail: tenantContext.UserEmail,
            role: tenantContext.Role,
            customerId: tenantContext.CustomerId,
            isAuthenticated: tenantContext.IsAuthenticated,
            tenantGroupId: targetTenantGroupId,
            tenantGroupSlug: tenantContext.TenantGroupSlug);

        var handlers = serviceProvider.GetServices<IIntegrationEventHandler<TEvent>>();
        foreach (var handler in handlers)
        {
            await handler.HandleAsync(integrationEvent, ct);
        }
    }
}

public sealed record OrderLineItemEventPayload(
    string Sku,
    string ProductName,
    int Quantity,
    decimal UnitPriceHt,
    double UnitWeightKg);

/// <summary>
/// Published by Ordering.Service when a B2B Purchase Order is confirmed.
/// Consumed by:
/// - Catalog.Service (stock reservation)
/// - Invoicing.Service (automatic Net-30 B2B invoice creation)
/// - Delivery.Service (freight & pallet shipment scheduling)
/// </summary>
public sealed record OrderConfirmedIntegrationEvent(
    Guid EventId,
    DateTime OccurredOnUtc,
    Guid OrderId,
    string OrderNumber,
    string BuyerCompanyName,
    string BuyerVatNumber,
    int PaymentTermsDays,
    string ShippingDestination,
    decimal TotalAmountHt,
    IReadOnlyList<OrderLineItemEventPayload> Lines,
    Guid TenantId = default,
    Guid? TenantGroupId = null) : IIntegrationEvent;

/// <summary>
/// Published by Ordering.Service when a confirmed B2B Purchase Order is cancelled.
/// Consumed by:
/// - Catalog.Service (automatic stock release back to available stock + refill alerts if stock was 0)
/// </summary>
public sealed record OrderCancelledIntegrationEvent(
    Guid EventId,
    DateTime OccurredOnUtc,
    Guid OrderId,
    string OrderNumber,
    string Reason,
    IReadOnlyList<OrderLineItemEventPayload> ReleasedLines,
    Guid TenantId = default,
    Guid? TenantGroupId = null) : IIntegrationEvent;

/// <summary>
/// Published by Ordering.Service when a single OrderLine is cancelled on a confirmed B2B Purchase Order.
/// Consumed by:
/// - Catalog.Service (automatic stock release for that SKU + refill alerts if stock was 0)
/// </summary>
public sealed record OrderLineCancelledIntegrationEvent(
    Guid EventId,
    DateTime OccurredOnUtc,
    Guid OrderId,
    string OrderNumber,
    Guid OrderLineId,
    string Reason,
    OrderLineItemEventPayload ReleasedLine,
    Guid TenantId = default,
    Guid? TenantGroupId = null) : IIntegrationEvent;

/// <summary>
/// Published by Invoicing.Service whenever a partial or full payment is recorded on a B2B Invoice.
/// Consumed by Ordering.Service to synchronize PaidAmountHt and PaymentStatus (Unpaid -> PartiallyPaid -> Paid),
/// which automatically enforces B2B cancellation protection on paid/partially paid orders.
/// </summary>
public sealed record InvoicePaymentRecordedIntegrationEvent(
    Guid EventId,
    DateTime OccurredOnUtc,
    Guid InvoiceId,
    string InvoiceNumber,
    Guid OrderId,
    string OrderNumber,
    decimal PaymentAmountHt,
    decimal PaymentAmountTtc,
    decimal TotalPaidHt,
    bool IsFullyPaid,
    Guid TenantId = default,
    Guid? TenantGroupId = null) : IIntegrationEvent;
