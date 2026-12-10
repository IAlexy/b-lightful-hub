namespace Invoicing.Service.Services;

using B2B.BuildingBlocks.Messaging;
using B2B.BuildingBlocks.Security;
using Invoicing.Service.Entities;
using Invoicing.Service.Persistence;
using Microsoft.EntityFrameworkCore;

public sealed class InvoicingSequenceGenerator
{
    private int _invoiceSeq = 5001;
    private int _creditNoteSeq = 9001;

    public string NextInvoiceNumber() => $"INV-2026-{Interlocked.Increment(ref _invoiceSeq)}";
    public string NextCreditNoteNumber() => $"CN-2026-{Interlocked.Increment(ref _creditNoteSeq)}";
}

public interface IInvoicingService
{
    Task<B2BInvoiceDto> IssueInvoiceAsync(IssueInvoiceCommand command, CancellationToken ct = default);
    Task<B2BInvoiceDto?> MarkInvoicePaidAsync(MarkInvoicePaidCommand command, CancellationToken ct = default);
    Task<B2BInvoiceDto> RecordPaymentAsync(RecordInvoicePaymentCommand command, CancellationToken ct = default);
    Task<CreditNoteDto> IssueCreditNoteAsync(IssueCreditNoteCommand command, CancellationToken ct = default);
    Task<OverdueRefreshResultDto> RefreshOverdueInvoicesAsync(DateTime? asOfUtc = null, CancellationToken ct = default);

    Task<IReadOnlyList<B2BInvoiceDto>> GetInvoicesAsync(string? status = null, bool? overdueOnly = null, string? search = null, CancellationToken ct = default);
    Task<B2BInvoiceDto?> GetInvoiceByIdAsync(Guid invoiceId, CancellationToken ct = default);
    Task<B2BInvoiceDto?> GetInvoiceByOrderIdAsync(Guid orderId, CancellationToken ct = default);
    Task<IReadOnlyList<CreditNoteDto>> GetCreditNotesAsync(Guid? invoiceId = null, CancellationToken ct = default);
    Task<InvoicingSummaryDto> GetSummaryAsync(CancellationToken ct = default);
    Task<InvoiceDocumentResult?> ExportInvoiceDocumentAsync(Guid invoiceId, string format = "pdf", string countryCode = "FR", CancellationToken ct = default);
}

public sealed class InvoicingCrudService(
    InvoicingDbContext dbContext,
    InvoicingSequenceGenerator sequenceGenerator,
    IEventBus eventBus,
    ITenantContext tenantContext) : IInvoicingService
{
    private static readonly HashSet<string> AllowedPaymentMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "BankTransfer",
        "SepaDirectDebit",
        "Card",
        "Check"
    };

    public async Task<B2BInvoiceDto> IssueInvoiceAsync(IssueInvoiceCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.OrderId == Guid.Empty)
        {
            throw new InvoicingDomainException("INVALID_INVOICE_DATA", "OrderId is required.");
        }

        if (command.SubtotalHt < 0m)
        {
            throw new InvoicingDomainException("INVALID_INVOICE_DATA", "Invoice SubtotalHt cannot be negative.");
        }

        var existing = await QueryInvoicesWithIncludes()
            .FirstOrDefaultAsync(i => i.OrderId == command.OrderId, ct);

        if (existing is not null)
        {
            return MapInvoiceToDto(existing);
        }

        var vatRate = command.VatRatePercent < 0m ? 0m : command.VatRatePercent;
        var subtotalHt = Math.Round(command.SubtotalHt, 2);
        var vatAmount = Math.Round(subtotalHt * (vatRate / 100m), 2);
        var totalTtc = Math.Round(subtotalHt + vatAmount, 2);
        var now = DateTime.UtcNow;
        var dueDateUtc = command.DueDateUtc ?? now.AddDays(Math.Max(15, command.PaymentTermsDays));

        var entity = new InvoiceEntity
        {
            Id = Guid.NewGuid(),
            InvoiceNumber = sequenceGenerator.NextInvoiceNumber(),
            OrderId = command.OrderId,
            OrderNumber = command.OrderNumber,
            BuyerCompanyName = command.BuyerCompanyName,
            BuyerVatNumber = command.BuyerVatNumber,
            SubtotalHt = subtotalHt,
            VatRatePercent = vatRate,
            VatAmount = vatAmount,
            TotalTtc = totalTtc,
            PaidAmountTtc = 0m,
            CreditedAmountTtc = 0m,
            Status = dueDateUtc < now && totalTtc > 0m
                ? nameof(B2BInvoiceStatus.Overdue)
                : nameof(B2BInvoiceStatus.Issued),
            IssuedAtUtc = now,
            DueDateUtc = dueDateUtc
        };

        if (command.Lines is { Count: > 0 })
        {
            foreach (var line in command.Lines)
            {
                var lineTotal = Math.Round(line.Quantity * line.UnitPriceHt, 2);
                entity.Lines.Add(new InvoiceLineEntity
                {
                    Id = Guid.NewGuid(),
                    InvoiceId = entity.Id,
                    Sku = line.Sku,
                    ProductName = line.ProductName,
                    Quantity = line.Quantity,
                    UnitPriceHt = Math.Round(line.UnitPriceHt, 2),
                    LineTotalHt = lineTotal
                });
            }
        }

        dbContext.Invoices.Add(entity);
        await dbContext.SaveChangesAsync(ct);

        return MapInvoiceToDto(entity);
    }

    public async Task<B2BInvoiceDto?> MarkInvoicePaidAsync(MarkInvoicePaidCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var entity = await QueryInvoicesWithIncludes()
            .FirstOrDefaultAsync(i => i.Id == command.InvoiceId, ct);

        if (entity is null)
        {
            await EnsureInvoiceNotInOtherTenantAsync(command.InvoiceId, ct);
            return null;
        }

        var balanceDue = ComputeBalanceDue(entity);
        if (balanceDue <= 0m)
        {
            return MapInvoiceToDto(entity);
        }

        return await RecordPaymentOnEntityAsync(
            entity,
            balanceDue,
            command.PaymentMethod,
            command.Reference ?? $"FULL-SETTLEMENT-{entity.InvoiceNumber}",
            ct);
    }

    public async Task<B2BInvoiceDto> RecordPaymentAsync(RecordInvoicePaymentCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var entity = await QueryInvoicesWithIncludes()
            .FirstOrDefaultAsync(i => i.Id == command.InvoiceId, ct);

        if (entity is null)
        {
            await EnsureInvoiceNotInOtherTenantAsync(command.InvoiceId, ct);
            throw new InvoicingDomainException("INVOICE_NOT_FOUND", $"Invoice {command.InvoiceId} was not found.");
        }

        return await RecordPaymentOnEntityAsync(
            entity,
            command.AmountTtc,
            command.PaymentMethod,
            command.Reference,
            ct);
    }

    public async Task<CreditNoteDto> IssueCreditNoteAsync(IssueCreditNoteCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.AmountHt <= 0m)
        {
            throw new InvoicingDomainException("INVALID_CREDIT_NOTE_AMOUNT", "Credit note AmountHt must be strictly positive.");
        }

        var reason = command.Reason?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new InvoicingDomainException("INVALID_CREDIT_NOTE_REASON", "A reason is required to issue a credit note.");
        }

        var entity = await QueryInvoicesWithIncludes()
            .FirstOrDefaultAsync(i => i.Id == command.InvoiceId, ct);

        if (entity is null)
        {
            await EnsureInvoiceNotInOtherTenantAsync(command.InvoiceId, ct);
            throw new InvoicingDomainException("INVOICE_NOT_FOUND", $"Invoice {command.InvoiceId} was not found.");
        }

        var subtotalHt = Math.Round(command.AmountHt, 2);
        var vatAmount = Math.Round(subtotalHt * (entity.VatRatePercent / 100m), 2);
        var totalTtc = Math.Round(subtotalHt + vatAmount, 2);

        var remainingCreditableTtc = Math.Round(entity.TotalTtc - entity.CreditedAmountTtc, 2);
        if (totalTtc > remainingCreditableTtc + 0.01m)
        {
            throw new InvoicingDomainException(
                "CREDIT_NOTE_EXCEEDS_INVOICE",
                $"Credit note TTC ({totalTtc:0.00} EUR) exceeds remaining creditable amount ({remainingCreditableTtc:0.00} EUR) on invoice {entity.InvoiceNumber}.");
        }

        // Clamp minor rounding penny difference when crediting the full remaining balance
        if (totalTtc > remainingCreditableTtc)
        {
            totalTtc = remainingCreditableTtc;
            vatAmount = Math.Round(totalTtc - subtotalHt, 2);
        }

        var creditNote = new CreditNoteEntity
        {
            Id = Guid.NewGuid(),
            CreditNoteNumber = sequenceGenerator.NextCreditNoteNumber(),
            InvoiceId = entity.Id,
            Invoice = entity,
            OrderId = entity.OrderId,
            OrderNumber = entity.OrderNumber,
            OrderLineId = command.OrderLineId,
            Reason = reason,
            SubtotalHt = subtotalHt,
            VatRatePercent = entity.VatRatePercent,
            VatAmount = vatAmount,
            TotalTtc = totalTtc,
            IssuedAtUtc = DateTime.UtcNow
        };

        entity.CreditNotes.Add(creditNote);
        dbContext.CreditNotes.Add(creditNote);

        entity.CreditedAmountTtc = Math.Round(entity.CreditedAmountTtc + totalTtc, 2);
        RecomputeInvoiceStatus(entity, DateTime.UtcNow);

        await dbContext.SaveChangesAsync(ct);

        return MapCreditNoteToDto(creditNote, entity.InvoiceNumber);
    }

    public async Task<OverdueRefreshResultDto> RefreshOverdueInvoicesAsync(DateTime? asOfUtc = null, CancellationToken ct = default)
    {
        var referenceUtc = asOfUtc ?? DateTime.UtcNow;
        var candidates = await dbContext.Invoices
            .Where(i => i.DueDateUtc < referenceUtc &&
                        (i.Status == nameof(B2BInvoiceStatus.Issued) || i.Status == nameof(B2BInvoiceStatus.PartiallyPaid)))
            .ToListAsync(ct);

        var markedNumbers = new List<string>();
        foreach (var invoice in candidates.Where(i => ComputeBalanceDue(i) > 0m))
        {
            invoice.Status = nameof(B2BInvoiceStatus.Overdue);
            markedNumbers.Add(invoice.InvoiceNumber);
        }

        if (markedNumbers.Count > 0)
        {
            await dbContext.SaveChangesAsync(ct);
        }

        return new OverdueRefreshResultDto(markedNumbers.Count, markedNumbers);
    }

    public async Task<IReadOnlyList<B2BInvoiceDto>> GetInvoicesAsync(
        string? status = null,
        bool? overdueOnly = null,
        string? search = null,
        CancellationToken ct = default)
    {
        var entities = await QueryInvoicesWithIncludes()
            .AsNoTracking()
            .OrderByDescending(i => i.IssuedAtUtc)
            .ToListAsync(ct);

        var dtos = entities.Select(MapInvoiceToDto);

        if (!string.IsNullOrWhiteSpace(status))
        {
            var statusTerm = status.Trim();
            dtos = dtos.Where(i => string.Equals(i.Status, statusTerm, StringComparison.OrdinalIgnoreCase));
        }

        if (overdueOnly == true)
        {
            dtos = dtos.Where(i => i.IsOverdue || string.Equals(i.Status, nameof(B2BInvoiceStatus.Overdue), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            dtos = dtos.Where(i =>
                i.InvoiceNumber.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                i.OrderNumber.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                i.BuyerCompanyName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                i.BuyerVatNumber.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        return dtos.ToList();
    }

    public async Task<B2BInvoiceDto?> GetInvoiceByIdAsync(Guid invoiceId, CancellationToken ct = default)
    {
        var entity = await QueryInvoicesWithIncludes()
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == invoiceId, ct);

        if (entity is null)
        {
            await EnsureInvoiceNotInOtherTenantAsync(invoiceId, ct);
            return null;
        }

        return MapInvoiceToDto(entity);
    }

    public async Task<B2BInvoiceDto?> GetInvoiceByOrderIdAsync(Guid orderId, CancellationToken ct = default)
    {
        var entity = await QueryInvoicesWithIncludes()
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.OrderId == orderId, ct);

        return entity is null ? null : MapInvoiceToDto(entity);
    }

    public async Task<IReadOnlyList<CreditNoteDto>> GetCreditNotesAsync(Guid? invoiceId = null, CancellationToken ct = default)
    {
        if (invoiceId.HasValue)
        {
            var invoiceExists = await dbContext.Invoices.AnyAsync(i => i.Id == invoiceId.Value, ct);
            if (!invoiceExists)
            {
                await EnsureInvoiceNotInOtherTenantAsync(invoiceId.Value, ct);
            }
        }

        IQueryable<CreditNoteEntity> query = dbContext.CreditNotes
            .AsNoTracking()
            .Include(c => c.Invoice);

        if (invoiceId.HasValue)
        {
            query = query.Where(c => c.InvoiceId == invoiceId.Value);
        }

        var notes = await query.OrderByDescending(c => c.IssuedAtUtc).ToListAsync(ct);
        return notes.Select(c => MapCreditNoteToDto(c, c.Invoice.InvoiceNumber)).ToList();
    }

    public async Task<InvoicingSummaryDto> GetSummaryAsync(CancellationToken ct = default)
    {
        var invoices = await GetInvoicesAsync(ct: ct);
        var creditNotesCount = await dbContext.CreditNotes.CountAsync(ct);

        return new InvoicingSummaryDto(
            TenantId: dbContext.CurrentTenantId,
            TotalInvoices: invoices.Count,
            IssuedCount: invoices.Count(i => string.Equals(i.Status, nameof(B2BInvoiceStatus.Issued), StringComparison.OrdinalIgnoreCase)),
            PartiallyPaidCount: invoices.Count(i => string.Equals(i.Status, nameof(B2BInvoiceStatus.PartiallyPaid), StringComparison.OrdinalIgnoreCase)),
            PaidCount: invoices.Count(i => string.Equals(i.Status, nameof(B2BInvoiceStatus.Paid), StringComparison.OrdinalIgnoreCase)),
            OverdueCount: invoices.Count(i => i.IsOverdue || string.Equals(i.Status, nameof(B2BInvoiceStatus.Overdue), StringComparison.OrdinalIgnoreCase)),
            CreditedOrCancelledCount: invoices.Count(i =>
                string.Equals(i.Status, nameof(B2BInvoiceStatus.Credited), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(i.Status, nameof(B2BInvoiceStatus.Cancelled), StringComparison.OrdinalIgnoreCase)),
            TotalCreditNotes: creditNotesCount,
            TotalInvoicedTtc: Math.Round(invoices.Sum(i => i.TotalTtc), 2),
            TotalPaidTtc: Math.Round(invoices.Sum(i => i.PaidAmountTtc), 2),
            TotalCreditedTtc: Math.Round(invoices.Sum(i => i.CreditedAmountTtc), 2),
            TotalOutstandingTtc: Math.Round(invoices.Sum(i => i.BalanceDueTtc), 2),
            TotalOverdueTtc: Math.Round(invoices.Where(i => i.IsOverdue || i.Status == nameof(B2BInvoiceStatus.Overdue)).Sum(i => i.BalanceDueTtc), 2));
    }

    public async Task<InvoiceDocumentResult?> ExportInvoiceDocumentAsync(
        Guid invoiceId,
        string format = "pdf",
        string countryCode = "FR",
        CancellationToken ct = default)
    {
        var dto = await GetInvoiceByIdAsync(invoiceId, ct);
        return dto is null ? null : InvoiceDocumentExporter.Export(dto, format, countryCode);
    }

    private async Task<B2BInvoiceDto> RecordPaymentOnEntityAsync(
        InvoiceEntity entity,
        decimal amountTtc,
        string paymentMethod,
        string? reference,
        CancellationToken ct)
    {
        if (amountTtc <= 0m)
        {
            throw new InvoicingDomainException("INVALID_PAYMENT_AMOUNT", "Payment amount must be strictly positive.");
        }

        if (entity.Status is nameof(B2BInvoiceStatus.Credited) or nameof(B2BInvoiceStatus.Cancelled))
        {
            throw new InvoicingDomainException(
                "INVOICE_CANCELLED_OR_CREDITED",
                $"Cannot record payment on {entity.Status.ToLowerInvariant()} invoice {entity.InvoiceNumber}.");
        }

        var balanceDue = ComputeBalanceDue(entity);
        if (balanceDue <= 0m)
        {
            throw new InvoicingDomainException(
                "INVOICE_ALREADY_SETTLED",
                $"Invoice {entity.InvoiceNumber} is already fully settled.");
        }

        var roundedTtc = Math.Round(amountTtc, 2);
        if (roundedTtc > balanceDue)
        {
            throw new InvoicingDomainException(
                "PAYMENT_EXCEEDS_BALANCE",
                $"Payment amount ({roundedTtc:0.00} EUR TTC) exceeds remaining balance due ({balanceDue:0.00} EUR TTC) on invoice {entity.InvoiceNumber}.");
        }

        var normalizedMethod = string.IsNullOrWhiteSpace(paymentMethod) ? "BankTransfer" : paymentMethod.Trim();
        if (!AllowedPaymentMethods.Contains(normalizedMethod))
        {
            throw new InvoicingDomainException(
                "INVALID_PAYMENT_METHOD",
                $"Unsupported payment method '{paymentMethod}'. Allowed: {string.Join(", ", AllowedPaymentMethods)}.");
        }

        var vatMultiplier = 1m + (entity.VatRatePercent / 100m);
        var amountHt = Math.Round(roundedTtc / vatMultiplier, 2);
        var now = DateTime.UtcNow;

        var payment = new InvoicePaymentEntity
        {
            Id = Guid.NewGuid(),
            InvoiceId = entity.Id,
            Invoice = entity,
            AmountTtc = roundedTtc,
            AmountHt = amountHt,
            PaymentMethod = normalizedMethod,
            Reference = string.IsNullOrWhiteSpace(reference) ? null : reference.Trim(),
            RecordedByEmail = tenantContext.UserEmail,
            PaidAtUtc = now
        };

        entity.Payments.Add(payment);
        dbContext.InvoicePayments.Add(payment);

        entity.PaidAmountTtc = Math.Round(entity.PaidAmountTtc + roundedTtc, 2);
        RecomputeInvoiceStatus(entity, now);

        await dbContext.SaveChangesAsync(ct);

        var totalPaidHt = Math.Round(entity.Payments.Sum(p => p.AmountHt), 2);
        var isFullyPaid = ComputeBalanceDue(entity) <= 0m;

        await eventBus.PublishAsync(new InvoicePaymentRecordedIntegrationEvent(
            EventId: Guid.NewGuid(),
            OccurredOnUtc: now,
            InvoiceId: entity.Id,
            InvoiceNumber: entity.InvoiceNumber,
            OrderId: entity.OrderId,
            OrderNumber: entity.OrderNumber,
            PaymentAmountHt: amountHt,
            PaymentAmountTtc: roundedTtc,
            TotalPaidHt: totalPaidHt,
            IsFullyPaid: isFullyPaid,
            TenantId: entity.TenantId,
            TenantGroupId: tenantContext.TenantGroupId), ct);

        return MapInvoiceToDto(entity);
    }

    private IQueryable<InvoiceEntity> QueryInvoicesWithIncludes() =>
        dbContext.Invoices
            .Include(i => i.Lines)
            .Include(i => i.Payments)
            .Include(i => i.CreditNotes);

    private async Task EnsureInvoiceNotInOtherTenantAsync(Guid invoiceId, CancellationToken ct)
    {
        var existsInOtherTenant = await dbContext.Invoices
            .IgnoreQueryFilters()
            .AnyAsync(i => i.Id == invoiceId && i.TenantId != dbContext.CurrentTenantId, ct);

        if (existsInOtherTenant)
        {
            throw new TenantAccessDeniedException($"Access to invoice {invoiceId} outside your tenant scope is forbidden.");
        }
    }

    private static decimal ComputeBalanceDue(InvoiceEntity entity) =>
        Math.Max(0m, Math.Round(entity.TotalTtc - entity.PaidAmountTtc - entity.CreditedAmountTtc, 2));

    private static void RecomputeInvoiceStatus(InvoiceEntity entity, DateTime nowUtc)
    {
        var balanceDue = ComputeBalanceDue(entity);
        if (entity.CreditedAmountTtc >= entity.TotalTtc && entity.TotalTtc > 0m)
        {
            entity.Status = entity.PaidAmountTtc == 0m
                ? nameof(B2BInvoiceStatus.Cancelled)
                : nameof(B2BInvoiceStatus.Credited);
            return;
        }

        if (balanceDue <= 0m)
        {
            entity.Status = nameof(B2BInvoiceStatus.Paid);
            entity.PaidAtUtc ??= nowUtc;
            return;
        }

        if (entity.DueDateUtc < nowUtc)
        {
            entity.Status = nameof(B2BInvoiceStatus.Overdue);
            return;
        }

        entity.Status = entity.PaidAmountTtc > 0m
            ? nameof(B2BInvoiceStatus.PartiallyPaid)
            : nameof(B2BInvoiceStatus.Issued);
    }

    private static B2BInvoiceDto MapInvoiceToDto(InvoiceEntity entity)
    {
        var balanceDue = ComputeBalanceDue(entity);
        var isOverdue = balanceDue > 0m &&
                        entity.DueDateUtc < DateTime.UtcNow &&
                        entity.Status is not (nameof(B2BInvoiceStatus.Paid) or nameof(B2BInvoiceStatus.Credited) or nameof(B2BInvoiceStatus.Cancelled));

        return new B2BInvoiceDto(
            Id: entity.Id,
            InvoiceNumber: entity.InvoiceNumber,
            OrderId: entity.OrderId,
            OrderNumber: entity.OrderNumber,
            BuyerCompanyName: entity.BuyerCompanyName,
            BuyerVatNumber: entity.BuyerVatNumber,
            SubtotalHt: entity.SubtotalHt,
            VatRatePercent: entity.VatRatePercent,
            VatAmount: entity.VatAmount,
            TotalTtc: entity.TotalTtc,
            Status: entity.Status,
            IssuedAtUtc: entity.IssuedAtUtc,
            DueDateUtc: entity.DueDateUtc,
            PaidAtUtc: entity.PaidAtUtc,
            TenantId: entity.TenantId,
            PaidAmountTtc: entity.PaidAmountTtc,
            CreditedAmountTtc: entity.CreditedAmountTtc,
            BalanceDueTtc: balanceDue,
            IsOverdue: isOverdue,
            Lines: entity.Lines
                .OrderBy(l => l.Sku, StringComparer.OrdinalIgnoreCase)
                .Select(l => new InvoiceLineDto(l.Id, l.Sku, l.ProductName, l.Quantity, l.UnitPriceHt, l.LineTotalHt))
                .ToList(),
            Payments: entity.Payments
                .OrderByDescending(p => p.PaidAtUtc)
                .Select(p => new InvoicePaymentDto(p.Id, p.InvoiceId, p.AmountTtc, p.AmountHt, p.PaymentMethod, p.Reference, p.RecordedByEmail, p.PaidAtUtc))
                .ToList(),
            CreditNotes: entity.CreditNotes
                .OrderByDescending(c => c.IssuedAtUtc)
                .Select(c => MapCreditNoteToDto(c, entity.InvoiceNumber))
                .ToList());
    }

    private static CreditNoteDto MapCreditNoteToDto(CreditNoteEntity cn, string invoiceNumber) =>
        new(
            Id: cn.Id,
            CreditNoteNumber: cn.CreditNoteNumber,
            InvoiceId: cn.InvoiceId,
            InvoiceNumber: invoiceNumber,
            OrderId: cn.OrderId,
            OrderNumber: cn.OrderNumber,
            OrderLineId: cn.OrderLineId,
            Reason: cn.Reason,
            SubtotalHt: cn.SubtotalHt,
            VatRatePercent: cn.VatRatePercent,
            VatAmount: cn.VatAmount,
            TotalTtc: cn.TotalTtc,
            IssuedAtUtc: cn.IssuedAtUtc,
            TenantId: cn.TenantId);
}
