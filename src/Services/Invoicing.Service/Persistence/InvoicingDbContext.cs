namespace Invoicing.Service.Persistence;

using B2B.BuildingBlocks.Security;
using Invoicing.Service.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// EF Core DbContext mapping the 4 tenant-isolated relational tables of Invoicing.Service:
/// 1. "Invoices" (InvoiceEntity)
/// 2. "InvoiceLines" (InvoiceLineEntity)
/// 3. "InvoicePayments" (InvoicePaymentEntity)
/// 4. "CreditNotes" (CreditNoteEntity)
/// </summary>
public class InvoicingDbContext(
    DbContextOptions<InvoicingDbContext> options,
    ITenantContext? tenantContext = null) : DbContext(options)
{
    private readonly ITenantContext _tenantContext = tenantContext ?? new AsyncLocalTenantContext();

    public Guid CurrentTenantId => _tenantContext.TenantId;

    public DbSet<InvoiceEntity> Invoices => Set<InvoiceEntity>();
    public DbSet<InvoiceLineEntity> InvoiceLines => Set<InvoiceLineEntity>();
    public DbSet<InvoicePaymentEntity> InvoicePayments => Set<InvoicePaymentEntity>();
    public DbSet<CreditNoteEntity> CreditNotes => Set<CreditNoteEntity>();

    public override int SaveChanges()
    {
        StampTenantIds();
        return base.SaveChanges();
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        StampTenantIds();
        return base.SaveChangesAsync(cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<InvoiceEntity>(entity =>
        {
            entity.ToTable("Invoices");
            entity.HasKey(i => i.Id);
            entity.Property(i => i.TenantId).IsRequired();
            entity.Property(i => i.InvoiceNumber).IsRequired().HasMaxLength(60);
            entity.Property(i => i.OrderNumber).IsRequired().HasMaxLength(60);
            entity.Property(i => i.BuyerCompanyName).IsRequired().HasMaxLength(200);
            entity.Property(i => i.BuyerVatNumber).IsRequired().HasMaxLength(60);
            entity.Property(i => i.SubtotalHt).HasPrecision(18, 2);
            entity.Property(i => i.VatRatePercent).HasPrecision(5, 2);
            entity.Property(i => i.VatAmount).HasPrecision(18, 2);
            entity.Property(i => i.TotalTtc).HasPrecision(18, 2);
            entity.Property(i => i.PaidAmountTtc).HasPrecision(18, 2);
            entity.Property(i => i.CreditedAmountTtc).HasPrecision(18, 2);
            entity.Property(i => i.Status).IsRequired().HasMaxLength(30);
            entity.Property(i => i.Notes).HasMaxLength(500);

            entity.HasIndex(i => new { i.TenantId, i.InvoiceNumber }).IsUnique().HasDatabaseName("IX_Invoices_TenantId_InvoiceNumber");
            entity.HasIndex(i => new { i.TenantId, i.OrderId }).IsUnique().HasDatabaseName("IX_Invoices_TenantId_OrderId");
            entity.HasQueryFilter(i => i.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<InvoiceLineEntity>(entity =>
        {
            entity.ToTable("InvoiceLines");
            entity.HasKey(l => l.Id);
            entity.Property(l => l.TenantId).IsRequired();
            entity.Property(l => l.Sku).IsRequired().HasMaxLength(80);
            entity.Property(l => l.ProductName).IsRequired().HasMaxLength(250);
            entity.Property(l => l.UnitPriceHt).HasPrecision(18, 2);
            entity.Property(l => l.LineTotalHt).HasPrecision(18, 2);
            entity.HasIndex(l => l.TenantId).HasDatabaseName("IX_InvoiceLines_TenantId");
            entity.HasQueryFilter(l => l.TenantId == CurrentTenantId);

            entity.HasOne(l => l.Invoice)
                  .WithMany(i => i.Lines)
                  .HasForeignKey(l => l.InvoiceId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InvoicePaymentEntity>(entity =>
        {
            entity.ToTable("InvoicePayments");
            entity.HasKey(p => p.Id);
            entity.Property(p => p.TenantId).IsRequired();
            entity.Property(p => p.AmountTtc).HasPrecision(18, 2);
            entity.Property(p => p.AmountHt).HasPrecision(18, 2);
            entity.Property(p => p.PaymentMethod).IsRequired().HasMaxLength(50);
            entity.Property(p => p.Reference).HasMaxLength(120);
            entity.Property(p => p.RecordedByEmail).HasMaxLength(200);
            entity.HasIndex(p => p.TenantId).HasDatabaseName("IX_InvoicePayments_TenantId");
            entity.HasQueryFilter(p => p.TenantId == CurrentTenantId);

            entity.HasOne(p => p.Invoice)
                  .WithMany(i => i.Payments)
                  .HasForeignKey(p => p.InvoiceId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CreditNoteEntity>(entity =>
        {
            entity.ToTable("CreditNotes");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.TenantId).IsRequired();
            entity.Property(c => c.CreditNoteNumber).IsRequired().HasMaxLength(60);
            entity.Property(c => c.OrderNumber).IsRequired().HasMaxLength(60);
            entity.Property(c => c.Reason).IsRequired().HasMaxLength(500);
            entity.Property(c => c.SubtotalHt).HasPrecision(18, 2);
            entity.Property(c => c.VatRatePercent).HasPrecision(5, 2);
            entity.Property(c => c.VatAmount).HasPrecision(18, 2);
            entity.Property(c => c.TotalTtc).HasPrecision(18, 2);

            entity.HasIndex(c => new { c.TenantId, c.CreditNoteNumber }).IsUnique().HasDatabaseName("IX_CreditNotes_TenantId_Number");
            entity.HasQueryFilter(c => c.TenantId == CurrentTenantId);

            entity.HasOne(c => c.Invoice)
                  .WithMany(i => i.CreditNotes)
                  .HasForeignKey(c => c.InvoiceId)
                  .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private void StampTenantIds()
    {
        var activeTenantId = CurrentTenantId;
        foreach (var entry in ChangeTracker.Entries<ITenantScoped>())
        {
            if (entry.State == EntityState.Added && entry.Entity.TenantId == Guid.Empty)
            {
                entry.Entity.TenantId = activeTenantId;
            }
        }
    }
}
