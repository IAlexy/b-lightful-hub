namespace Catalog.Service.Persistence;

using B2B.BuildingBlocks.Security;
using Catalog.Service.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// EF Core DbContext mapping the 6 tenant-isolated relational tables of the Catalog Microservice
/// with optional TenantGroup catalog sharing (<see cref="IGroupShareable"/>):
/// 1. "CatalogCategories" (CatalogCategoryEntity)
/// 2. "CatalogProducts" (CatalogProductEntity)
/// 3. "ProductTags" (ProductTagEntity — independent from any product)
/// 4. "ProductTagAssignments" (ProductTagAssignmentEntity — many-to-many join table)
/// 5. "ProductVolumePriceTiers" (ProductVolumePriceTierEntity — multi-tier B2B pricing brackets)
/// 6. "StockRefillAlerts" (StockRefillAlertEntity — strictly tenant-private back-in-stock subscriptions)
/// </summary>
public class CatalogDbContext(
    DbContextOptions<CatalogDbContext> options,
    ITenantContext? tenantContext = null) : DbContext(options)
{
    private readonly ITenantContext _tenantContext = tenantContext ?? new AsyncLocalTenantContext();

    public Guid CurrentTenantId => _tenantContext.TenantId;
    public Guid? CurrentTenantGroupId => _tenantContext.TenantGroupId;

    public DbSet<CatalogCategoryEntity> Categories => Set<CatalogCategoryEntity>();
    public DbSet<CatalogProductEntity> Products => Set<CatalogProductEntity>();
    public DbSet<ProductTagEntity> ProductTags => Set<ProductTagEntity>();
    public DbSet<ProductTagAssignmentEntity> ProductTagAssignments => Set<ProductTagAssignmentEntity>();
    public DbSet<ProductVolumePriceTierEntity> VolumePriceTiers => Set<ProductVolumePriceTierEntity>();
    public DbSet<StockRefillAlertEntity> StockRefillAlerts => Set<StockRefillAlertEntity>();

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

        // 1. Table 1: "CatalogCategories"
        modelBuilder.Entity<CatalogCategoryEntity>(entity =>
        {
            entity.ToTable("CatalogCategories");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.TenantId).IsRequired();
            entity.Property(c => c.Name).IsRequired().HasMaxLength(120);
            entity.Property(c => c.Slug).IsRequired().HasMaxLength(140);
            entity.Property(c => c.Description).HasMaxLength(500);
            entity.HasIndex(c => new { c.TenantId, c.Name }).IsUnique().HasDatabaseName("IX_CatalogCategories_TenantId_Name");
            entity.HasIndex(c => new { c.TenantId, c.Slug }).IsUnique().HasDatabaseName("IX_CatalogCategories_TenantId_Slug");
            entity.HasIndex(c => c.TenantGroupId).HasDatabaseName("IX_CatalogCategories_TenantGroupId");
            entity.HasQueryFilter(c =>
                c.TenantId == CurrentTenantId ||
                (c.IsSharedWithGroup && CurrentTenantGroupId != null && c.TenantGroupId == CurrentTenantGroupId));
        });

        // 2. Table 2: "CatalogProducts"
        modelBuilder.Entity<CatalogProductEntity>(entity =>
        {
            entity.ToTable("CatalogProducts");
            entity.HasKey(p => p.Id);
            entity.Property(p => p.TenantId).IsRequired();
            entity.Property(p => p.Sku).IsRequired().HasMaxLength(64);
            entity.Property(p => p.Name).IsRequired().HasMaxLength(200);
            entity.Property(p => p.Description).HasMaxLength(1000);
            entity.Property(p => p.UnitPriceHt).HasPrecision(18, 2);
            entity.Property(p => p.BulkUnitPriceHt).HasPrecision(18, 2);
            entity.HasIndex(p => new { p.TenantId, p.Sku }).IsUnique().HasDatabaseName("IX_CatalogProducts_TenantId_Sku");
            entity.HasIndex(p => p.TenantGroupId).HasDatabaseName("IX_CatalogProducts_TenantGroupId");
            entity.HasQueryFilter(p =>
                p.TenantId == CurrentTenantId ||
                (p.IsSharedWithGroup && CurrentTenantGroupId != null && p.TenantGroupId == CurrentTenantGroupId));

            entity.HasOne(p => p.Category)
                  .WithMany(c => c.Products)
                  .HasForeignKey(p => p.CategoryId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        // 3. Table 3: "ProductTags"
        modelBuilder.Entity<ProductTagEntity>(entity =>
        {
            entity.ToTable("ProductTags");
            entity.HasKey(t => t.Id);
            entity.Property(t => t.TenantId).IsRequired();
            entity.Property(t => t.Name).IsRequired().HasMaxLength(80);
            entity.Property(t => t.Value).HasMaxLength(250);
            entity.Property(t => t.Color).IsRequired().HasMaxLength(20);
            entity.HasIndex(t => new { t.TenantId, t.Name }).IsUnique().HasDatabaseName("IX_ProductTags_TenantId_Name");
            entity.HasIndex(t => t.TenantGroupId).HasDatabaseName("IX_ProductTags_TenantGroupId");
            entity.HasQueryFilter(t =>
                t.TenantId == CurrentTenantId ||
                (t.IsSharedWithGroup && CurrentTenantGroupId != null && t.TenantGroupId == CurrentTenantGroupId));
        });

        // 4. Table 4: "ProductTagAssignments"
        modelBuilder.Entity<ProductTagAssignmentEntity>(entity =>
        {
            entity.ToTable("ProductTagAssignments");
            entity.HasKey(a => new { a.ProductId, a.TagId });
            entity.Property(a => a.TenantId).IsRequired();
            entity.HasIndex(a => a.TenantId).HasDatabaseName("IX_ProductTagAssignments_TenantId");
            entity.HasQueryFilter(a =>
                a.TenantId == CurrentTenantId ||
                (a.IsSharedWithGroup && CurrentTenantGroupId != null && a.TenantGroupId == CurrentTenantGroupId));

            entity.HasOne(a => a.Product)
                  .WithMany(p => p.TagAssignments)
                  .HasForeignKey(a => a.ProductId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(a => a.Tag)
                  .WithMany(t => t.ProductAssignments)
                  .HasForeignKey(a => a.TagId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // 5. Table 5: "ProductVolumePriceTiers"
        modelBuilder.Entity<ProductVolumePriceTierEntity>(entity =>
        {
            entity.ToTable("ProductVolumePriceTiers");
            entity.HasKey(t => t.Id);
            entity.Property(t => t.TenantId).IsRequired();
            entity.Property(t => t.UnitPriceHt).HasPrecision(18, 2);
            entity.HasIndex(t => new { t.TenantId, t.ProductId, t.MinQuantity })
                  .IsUnique()
                  .HasDatabaseName("IX_ProductVolumePriceTiers_Tenant_Product_MinQty");
            entity.HasQueryFilter(t =>
                t.TenantId == CurrentTenantId ||
                (t.IsSharedWithGroup && CurrentTenantGroupId != null && t.TenantGroupId == CurrentTenantGroupId));

            entity.HasOne(t => t.Product)
                  .WithMany(p => p.VolumePriceTiers)
                  .HasForeignKey(t => t.ProductId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // 6. Table 6: "StockRefillAlerts" (always strictly tenant-private)
        modelBuilder.Entity<StockRefillAlertEntity>(entity =>
        {
            entity.ToTable("StockRefillAlerts");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.TenantId).IsRequired();
            entity.Property(a => a.Email).IsRequired().HasMaxLength(200);
            entity.HasIndex(a => new { a.TenantId, a.ProductId, a.Email, a.IsNotified })
                  .HasDatabaseName("IX_StockRefillAlerts_Tenant_Product_Email_Notified");
            entity.HasQueryFilter(a => a.TenantId == CurrentTenantId);

            entity.HasOne(a => a.Product)
                  .WithMany(p => p.StockRefillAlerts)
                  .HasForeignKey(a => a.ProductId)
                  .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private void StampTenantIds()
    {
        var activeTenantId = CurrentTenantId;
        var activeGroupId = CurrentTenantGroupId;
        foreach (var entry in ChangeTracker.Entries<ITenantScoped>())
        {
            if (entry.State == EntityState.Added && entry.Entity.TenantId == Guid.Empty)
            {
                entry.Entity.TenantId = activeTenantId;
            }

            if (entry.State == EntityState.Added &&
                entry.Entity is IGroupShareable shareable &&
                !shareable.TenantGroupId.HasValue &&
                activeGroupId.HasValue)
            {
                shareable.TenantGroupId = activeGroupId;
            }
        }
    }
}
