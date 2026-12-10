namespace Invoicing.Service;

using B2B.BuildingBlocks.Cqrs;

public sealed record IssueInvoiceCommand(
    Guid OrderId,
    string OrderNumber,
    string BuyerCompanyName,
    string BuyerVatNumber,
    decimal SubtotalHt,
    int PaymentTermsDays = 30,
    IReadOnlyList<InvoiceLineInput>? Lines = null,
    DateTime? DueDateUtc = null,
    decimal VatRatePercent = 20.0m) : ICommand<B2BInvoiceDto>;

public sealed record MarkInvoicePaidCommand(
    Guid InvoiceId,
    string PaymentMethod = "BankTransfer",
    string? Reference = null) : ICommand<B2BInvoiceDto?>;

public sealed record RecordInvoicePaymentCommand(
    Guid InvoiceId,
    decimal AmountTtc,
    string PaymentMethod = "BankTransfer",
    string? Reference = null) : ICommand<B2BInvoiceDto>;

public sealed record IssueCreditNoteCommand(
    Guid InvoiceId,
    decimal AmountHt,
    string Reason,
    Guid? OrderLineId = null) : ICommand<CreditNoteDto>;

public sealed record RefreshOverdueInvoicesCommand(
    DateTime? AsOfUtc = null) : ICommand<OverdueRefreshResultDto>;

public sealed record GetInvoicesQuery(
    string? Status = null,
    bool? OverdueOnly = null,
    string? Search = null) : IQuery<IReadOnlyList<B2BInvoiceDto>>;

public sealed record GetInvoiceByIdQuery(Guid InvoiceId) : IQuery<B2BInvoiceDto?>;

public sealed record GetInvoiceByOrderIdQuery(Guid OrderId) : IQuery<B2BInvoiceDto?>;

public sealed record GetCreditNotesQuery(Guid? InvoiceId = null) : IQuery<IReadOnlyList<CreditNoteDto>>;

public sealed record GetInvoicingSummaryQuery : IQuery<InvoicingSummaryDto>;

public sealed record ExportInvoiceDocumentQuery(
    Guid InvoiceId,
    string Format = "pdf",
    string CountryCode = "FR") : IQuery<InvoiceDocumentResult?>;
