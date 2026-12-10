namespace Invoicing.Service;

using B2B.BuildingBlocks.Security;

public enum B2BInvoiceStatus
{
    Issued,
    PartiallyPaid,
    Paid,
    Overdue,
    Credited,
    Cancelled
}

public sealed class InvoicingDomainException(string errorCode, string message) : InvalidOperationException(message)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed record InvoiceLineInput(
    string Sku,
    string ProductName,
    int Quantity,
    decimal UnitPriceHt);

public sealed record InvoiceLineDto(
    Guid Id,
    string Sku,
    string ProductName,
    int Quantity,
    decimal UnitPriceHt,
    decimal LineTotalHt);

public sealed record InvoicePaymentDto(
    Guid Id,
    Guid InvoiceId,
    decimal AmountTtc,
    decimal AmountHt,
    string PaymentMethod,
    string? Reference,
    string? RecordedByEmail,
    DateTime PaidAtUtc);

public sealed record CreditNoteDto(
    Guid Id,
    string CreditNoteNumber,
    Guid InvoiceId,
    string InvoiceNumber,
    Guid OrderId,
    string OrderNumber,
    Guid? OrderLineId,
    string Reason,
    decimal SubtotalHt,
    decimal VatRatePercent,
    decimal VatAmount,
    decimal TotalTtc,
    DateTime IssuedAtUtc,
    Guid TenantId = default);

public sealed record B2BInvoiceDto(
    Guid Id,
    string InvoiceNumber,
    Guid OrderId,
    string OrderNumber,
    string BuyerCompanyName,
    string BuyerVatNumber,
    decimal SubtotalHt,
    decimal VatRatePercent,
    decimal VatAmount,
    decimal TotalTtc,
    string Status,
    DateTime IssuedAtUtc,
    DateTime DueDateUtc,
    DateTime? PaidAtUtc,
    Guid TenantId = default,
    decimal PaidAmountTtc = 0m,
    decimal CreditedAmountTtc = 0m,
    decimal BalanceDueTtc = 0m,
    bool IsOverdue = false,
    IReadOnlyList<InvoiceLineDto>? Lines = null,
    IReadOnlyList<InvoicePaymentDto>? Payments = null,
    IReadOnlyList<CreditNoteDto>? CreditNotes = null);

public sealed record InvoicingSummaryDto(
    Guid TenantId,
    int TotalInvoices,
    int IssuedCount,
    int PartiallyPaidCount,
    int PaidCount,
    int OverdueCount,
    int CreditedOrCancelledCount,
    int TotalCreditNotes,
    decimal TotalInvoicedTtc,
    decimal TotalPaidTtc,
    decimal TotalCreditedTtc,
    decimal TotalOutstandingTtc,
    decimal TotalOverdueTtc);

public sealed record OverdueRefreshResultDto(
    int MarkedOverdueCount,
    IReadOnlyList<string> OverdueInvoiceNumbers);

public sealed record InvoiceDocumentResult(
    string FileName,
    string ContentType,
    byte[] Content,
    string CountryCode = "FR");

public sealed record InvoiceComplianceProfileDto(
    string CountryCode,
    string DisplayName,
    string StandardReference,
    string TaxLabel,
    string LegalFooterNotice);

/// <summary>
/// Legacy domain class preserved for IB2BMapper profile compatibility.
/// </summary>
public sealed class B2BInvoice
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TenantId { get; init; } = TenantDefaults.DefaultTenantId;
    public required string InvoiceNumber { get; init; }
    public required Guid OrderId { get; init; }
    public required string OrderNumber { get; init; }
    public required string BuyerCompanyName { get; init; }
    public required string BuyerVatNumber { get; init; }
    public decimal SubtotalHt { get; init; }
    public decimal VatRatePercent { get; init; } = 20.0m;
    public decimal VatAmount => Math.Round(SubtotalHt * (VatRatePercent / 100m), 2);
    public decimal TotalTtc => SubtotalHt + VatAmount;
    public B2BInvoiceStatus Status { get; set; } = B2BInvoiceStatus.Issued;
    public DateTime IssuedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime DueDateUtc { get; init; }
    public DateTime? PaidAtUtc { get; set; }
}
