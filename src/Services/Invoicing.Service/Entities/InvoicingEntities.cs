namespace Invoicing.Service.Entities;

using B2B.BuildingBlocks.Security;

/// <summary>
/// Table 1 ("Invoices"): Tenant-isolated B2B Invoice entity tracking HT/VAT/TTC,
/// cumulative payments, cumulative credit notes, due date, and lifecycle status.
/// </summary>
public class InvoiceEntity : ITenantScoped
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public Guid OrderId { get; set; }
    public string OrderNumber { get; set; } = string.Empty;
    public string BuyerCompanyName { get; set; } = string.Empty;
    public string BuyerVatNumber { get; set; } = string.Empty;

    public decimal SubtotalHt { get; set; }
    public decimal VatRatePercent { get; set; } = 20.0m;
    public decimal VatAmount { get; set; }
    public decimal TotalTtc { get; set; }
    public decimal PaidAmountTtc { get; set; }
    public decimal CreditedAmountTtc { get; set; }

    public string Status { get; set; } = nameof(B2BInvoiceStatus.Issued);
    public DateTime IssuedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime DueDateUtc { get; set; }
    public DateTime? PaidAtUtc { get; set; }
    public string? Notes { get; set; }

    public ICollection<InvoiceLineEntity> Lines { get; set; } = new List<InvoiceLineEntity>();
    public ICollection<InvoicePaymentEntity> Payments { get; set; } = new List<InvoicePaymentEntity>();
    public ICollection<CreditNoteEntity> CreditNotes { get; set; } = new List<CreditNoteEntity>();
}

/// <summary>
/// Table 2 ("InvoiceLines"): Immutable line-item snapshot captured at invoice issuance.
/// </summary>
public class InvoiceLineEntity : ITenantScoped
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid InvoiceId { get; set; }
    public InvoiceEntity Invoice { get; set; } = null!;

    public string Sku { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal UnitPriceHt { get; set; }
    public decimal LineTotalHt { get; set; }
}

/// <summary>
/// Table 3 ("InvoicePayments"): Individual partial or full settlement transactions recorded on an invoice.
/// </summary>
public class InvoicePaymentEntity : ITenantScoped
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid InvoiceId { get; set; }
    public InvoiceEntity Invoice { get; set; } = null!;

    public decimal AmountTtc { get; set; }
    public decimal AmountHt { get; set; }
    public string PaymentMethod { get; set; } = "BankTransfer";
    public string? Reference { get; set; }
    public string? RecordedByEmail { get; set; }
    public DateTime PaidAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Table 4 ("CreditNotes"): Formal B2B credit notes (avoirs) issued manually or automatically
/// on full order cancellation or single order-line cancellation.
/// </summary>
public class CreditNoteEntity : ITenantScoped
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public string CreditNoteNumber { get; set; } = string.Empty;
    public Guid InvoiceId { get; set; }
    public InvoiceEntity Invoice { get; set; } = null!;

    public Guid OrderId { get; set; }
    public string OrderNumber { get; set; } = string.Empty;
    public Guid? OrderLineId { get; set; }
    public string Reason { get; set; } = string.Empty;

    public decimal SubtotalHt { get; set; }
    public decimal VatRatePercent { get; set; } = 20.0m;
    public decimal VatAmount { get; set; }
    public decimal TotalTtc { get; set; }
    public DateTime IssuedAtUtc { get; set; } = DateTime.UtcNow;
}
