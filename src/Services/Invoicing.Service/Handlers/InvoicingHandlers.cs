namespace Invoicing.Service.Handlers;

using B2B.BuildingBlocks.Cqrs;
using B2B.BuildingBlocks.Messaging;
using Invoicing.Service.Services;

public sealed class IssueInvoiceCommandHandler(IInvoicingService invoicingService)
    : ICommandHandler<IssueInvoiceCommand, B2BInvoiceDto>
{
    public Task<B2BInvoiceDto> HandleAsync(IssueInvoiceCommand command, CancellationToken ct = default) =>
        invoicingService.IssueInvoiceAsync(command, ct);
}

public sealed class MarkInvoicePaidCommandHandler(IInvoicingService invoicingService)
    : ICommandHandler<MarkInvoicePaidCommand, B2BInvoiceDto?>
{
    public Task<B2BInvoiceDto?> HandleAsync(MarkInvoicePaidCommand command, CancellationToken ct = default) =>
        invoicingService.MarkInvoicePaidAsync(command, ct);
}

public sealed class RecordInvoicePaymentCommandHandler(IInvoicingService invoicingService)
    : ICommandHandler<RecordInvoicePaymentCommand, B2BInvoiceDto>
{
    public Task<B2BInvoiceDto> HandleAsync(RecordInvoicePaymentCommand command, CancellationToken ct = default) =>
        invoicingService.RecordPaymentAsync(command, ct);
}

public sealed class IssueCreditNoteCommandHandler(IInvoicingService invoicingService)
    : ICommandHandler<IssueCreditNoteCommand, CreditNoteDto>
{
    public Task<CreditNoteDto> HandleAsync(IssueCreditNoteCommand command, CancellationToken ct = default) =>
        invoicingService.IssueCreditNoteAsync(command, ct);
}

public sealed class RefreshOverdueInvoicesCommandHandler(IInvoicingService invoicingService)
    : ICommandHandler<RefreshOverdueInvoicesCommand, OverdueRefreshResultDto>
{
    public Task<OverdueRefreshResultDto> HandleAsync(RefreshOverdueInvoicesCommand command, CancellationToken ct = default) =>
        invoicingService.RefreshOverdueInvoicesAsync(command.AsOfUtc, ct);
}

public sealed class GetInvoicesQueryHandler(IInvoicingService invoicingService)
    : IQueryHandler<GetInvoicesQuery, IReadOnlyList<B2BInvoiceDto>>
{
    public Task<IReadOnlyList<B2BInvoiceDto>> HandleAsync(GetInvoicesQuery query, CancellationToken ct = default) =>
        invoicingService.GetInvoicesAsync(query.Status, query.OverdueOnly, query.Search, ct);
}

public sealed class GetInvoiceByIdQueryHandler(IInvoicingService invoicingService)
    : IQueryHandler<GetInvoiceByIdQuery, B2BInvoiceDto?>
{
    public Task<B2BInvoiceDto?> HandleAsync(GetInvoiceByIdQuery query, CancellationToken ct = default) =>
        invoicingService.GetInvoiceByIdAsync(query.InvoiceId, ct);
}

public sealed class GetInvoiceByOrderIdQueryHandler(IInvoicingService invoicingService)
    : IQueryHandler<GetInvoiceByOrderIdQuery, B2BInvoiceDto?>
{
    public Task<B2BInvoiceDto?> HandleAsync(GetInvoiceByOrderIdQuery query, CancellationToken ct = default) =>
        invoicingService.GetInvoiceByOrderIdAsync(query.OrderId, ct);
}

public sealed class GetCreditNotesQueryHandler(IInvoicingService invoicingService)
    : IQueryHandler<GetCreditNotesQuery, IReadOnlyList<CreditNoteDto>>
{
    public Task<IReadOnlyList<CreditNoteDto>> HandleAsync(GetCreditNotesQuery query, CancellationToken ct = default) =>
        invoicingService.GetCreditNotesAsync(query.InvoiceId, ct);
}

public sealed class GetInvoicingSummaryQueryHandler(IInvoicingService invoicingService)
    : IQueryHandler<GetInvoicingSummaryQuery, InvoicingSummaryDto>
{
    public Task<InvoicingSummaryDto> HandleAsync(GetInvoicingSummaryQuery query, CancellationToken ct = default) =>
        invoicingService.GetSummaryAsync(ct);
}

public sealed class ExportInvoiceDocumentQueryHandler(IInvoicingService invoicingService)
    : IQueryHandler<ExportInvoiceDocumentQuery, InvoiceDocumentResult?>
{
    public Task<InvoiceDocumentResult?> HandleAsync(ExportInvoiceDocumentQuery query, CancellationToken ct = default) =>
        invoicingService.ExportInvoiceDocumentAsync(query.InvoiceId, query.Format, query.CountryCode, ct);
}

/// <summary>
/// Saga consumer: automatically issues a Net-30/45 B2B invoice with line-item snapshots when a Purchase Order is confirmed.
/// </summary>
public sealed class OrderConfirmedInvoiceHandler(ISender sender)
    : IIntegrationEventHandler<OrderConfirmedIntegrationEvent>
{
    public async Task HandleAsync(OrderConfirmedIntegrationEvent integrationEvent, CancellationToken ct = default)
    {
        var lines = integrationEvent.Lines
            .Select(l => new InvoiceLineInput(l.Sku, l.ProductName, l.Quantity, l.UnitPriceHt))
            .ToList();

        await sender.SendCommandAsync<IssueInvoiceCommand, B2BInvoiceDto>(
            new IssueInvoiceCommand(
                OrderId: integrationEvent.OrderId,
                OrderNumber: integrationEvent.OrderNumber,
                BuyerCompanyName: integrationEvent.BuyerCompanyName,
                BuyerVatNumber: integrationEvent.BuyerVatNumber,
                SubtotalHt: integrationEvent.TotalAmountHt,
                PaymentTermsDays: integrationEvent.PaymentTermsDays,
                Lines: lines), ct);
    }
}

/// <summary>
/// Saga consumer: automatically issues a full Credit Note (avoir) when a confirmed Purchase Order is cancelled.
/// </summary>
public sealed class OrderCancelledInvoiceHandler(ISender sender)
    : IIntegrationEventHandler<OrderCancelledIntegrationEvent>
{
    public async Task HandleAsync(OrderCancelledIntegrationEvent integrationEvent, CancellationToken ct = default)
    {
        var invoice = await sender.SendQueryAsync<GetInvoiceByOrderIdQuery, B2BInvoiceDto?>(
            new GetInvoiceByOrderIdQuery(integrationEvent.OrderId), ct);

        if (invoice is null)
        {
            return;
        }

        var remainingCreditableTtc = Math.Round(invoice.TotalTtc - invoice.CreditedAmountTtc, 2);
        if (remainingCreditableTtc <= 0m)
        {
            return;
        }

        var vatMultiplier = 1m + (invoice.VatRatePercent / 100m);
        var remainingHt = Math.Round(remainingCreditableTtc / vatMultiplier, 2);
        if (remainingHt <= 0m)
        {
            return;
        }

        await sender.SendCommandAsync<IssueCreditNoteCommand, CreditNoteDto>(
            new IssueCreditNoteCommand(
                InvoiceId: invoice.Id,
                AmountHt: remainingHt,
                Reason: $"Automatic credit note — Order {integrationEvent.OrderNumber} cancelled: {integrationEvent.Reason}"), ct);
    }
}

/// <summary>
/// Saga consumer: automatically issues a partial Credit Note for the cancelled line amount when a single OrderLine is cancelled.
/// </summary>
public sealed class OrderLineCancelledInvoiceHandler(ISender sender)
    : IIntegrationEventHandler<OrderLineCancelledIntegrationEvent>
{
    public async Task HandleAsync(OrderLineCancelledIntegrationEvent integrationEvent, CancellationToken ct = default)
    {
        var invoice = await sender.SendQueryAsync<GetInvoiceByOrderIdQuery, B2BInvoiceDto?>(
            new GetInvoiceByOrderIdQuery(integrationEvent.OrderId), ct);

        if (invoice is null)
        {
            return;
        }

        var lineHt = Math.Round(integrationEvent.ReleasedLine.Quantity * integrationEvent.ReleasedLine.UnitPriceHt, 2);
        if (lineHt <= 0m)
        {
            return;
        }

        var remainingCreditableTtc = Math.Round(invoice.TotalTtc - invoice.CreditedAmountTtc, 2);
        var vatMultiplier = 1m + (invoice.VatRatePercent / 100m);
        var maxCreditableHt = Math.Round(remainingCreditableTtc / vatMultiplier, 2);
        var creditHt = Math.Min(lineHt, maxCreditableHt);
        if (creditHt <= 0m)
        {
            return;
        }

        await sender.SendCommandAsync<IssueCreditNoteCommand, CreditNoteDto>(
            new IssueCreditNoteCommand(
                InvoiceId: invoice.Id,
                AmountHt: creditHt,
                Reason: $"Automatic line credit note — {integrationEvent.ReleasedLine.Sku} x{integrationEvent.ReleasedLine.Quantity} cancelled: {integrationEvent.Reason}",
                OrderLineId: integrationEvent.OrderLineId), ct);
    }
}
