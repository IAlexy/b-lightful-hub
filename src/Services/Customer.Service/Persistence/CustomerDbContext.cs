namespace Customer.Service.Persistence;

using B2B.BuildingBlocks.Security;
using Customer.Service.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// EF Core DbContext mapping the 5 tenant-isolated relational tables of the Customer Microservice:
/// 1. "B2BCustomers" (CustomerProfileEntity)
/// 2. "CustomTags" (CustomTagEntity — independent from any customer)
/// 3. "CustomerTagAssignments" (CustomerTagAssignmentEntity — many-to-many association table)
/// 4. "CustomerManualFavorites" (CustomerManualFavoriteEntity)
/// 5. "CustomerWishlistItems" (CustomerWishlistItemEntity)
/// </summary>
public class CustomerDbContext(
    DbContextOptions<CustomerDbContext> options,
    ITenantContext? tenantContext = null) : DbContext(options)
{
    private readonly ITenantContext _tenantContext = tenantContext ?? new AsyncLocalTenantContext();

    public Guid CurrentTenantId => _tenantContext.TenantId;

    public DbSet<CustomerProfileEntity> Customers => Set<CustomerProfileEntity>();
    public DbSet<CustomTagEntity> CustomTags => Set<CustomTagEntity>();
    public DbSet<CustomerTagAssignmentEntity> CustomerTagAssignments => Set<CustomerTagAssignmentEntity>();
    public DbSet<CustomerManualFavoriteEntity> ManualFavorites => Set<CustomerManualFavoriteEntity>();
    public DbSet<CustomerWishlistItemEntity> WishlistItems => Set<CustomerWishlistItemEntity>();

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

        // 1. Table 1: "B2BCustomers"
        modelBuilder.Entity<CustomerProfileEntity>(entity =>
        {
            entity.ToTable("B2BCustomers");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.TenantId).IsRequired();
            entity.Property(c => c.Name).IsRequired().HasMaxLength(200);
            entity.Property(c => c.SirenSiret).IsRequired().HasMaxLength(30);
            entity.Property(c => c.InvoicingAddress).IsRequired().HasMaxLength(350);
            entity.Property(c => c.DeliveryAddress).IsRequired().HasMaxLength(350);
            entity.Property(c => c.ContactEmail).HasMaxLength(150);
            entity.Property(c => c.PhoneNumber).HasMaxLength(40);
            entity.HasIndex(c => new { c.TenantId, c.SirenSiret }).IsUnique().HasDatabaseName("IX_B2BCustomers_TenantId_SirenSiret");
            entity.HasQueryFilter(c => c.TenantId == CurrentTenantId);
        });

        // 2. Table 2: "CustomTags" (independent custom tag definitions)
        modelBuilder.Entity<CustomTagEntity>(entity =>
        {
            entity.ToTable("CustomTags");
            entity.HasKey(t => t.Id);
            entity.Property(t => t.TenantId).IsRequired();
            entity.Property(t => t.Name).IsRequired().HasMaxLength(80);
            entity.Property(t => t.Value).HasMaxLength(250);
            entity.Property(t => t.Color).IsRequired().HasMaxLength(20);
            entity.HasIndex(t => new { t.TenantId, t.Name }).IsUnique().HasDatabaseName("IX_CustomTags_TenantId_Name");
            entity.HasQueryFilter(t => t.TenantId == CurrentTenantId);
        });

        // 3. Table 3: "CustomerTagAssignments" (association table between Customers and CustomTags)
        modelBuilder.Entity<CustomerTagAssignmentEntity>(entity =>
        {
            entity.ToTable("CustomerTagAssignments");
            entity.HasKey(a => new { a.CustomerId, a.TagId });
            entity.Property(a => a.TenantId).IsRequired();
            entity.HasIndex(a => a.TenantId).HasDatabaseName("IX_CustomerTagAssignments_TenantId");
            entity.HasQueryFilter(a => a.TenantId == CurrentTenantId);

            entity.HasOne(a => a.Customer)
                  .WithMany(c => c.TagAssignments)
                  .HasForeignKey(a => a.CustomerId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(a => a.Tag)
                  .WithMany(t => t.CustomerAssignments)
                  .HasForeignKey(a => a.TagId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // 4. Table 4: "CustomerManualFavorites"
        modelBuilder.Entity<CustomerManualFavoriteEntity>(entity =>
        {
            entity.ToTable("CustomerManualFavorites");
            entity.HasKey(f => new { f.CustomerId, f.ProductId });
            entity.Property(f => f.TenantId).IsRequired();
            entity.Property(f => f.Sku).IsRequired().HasMaxLength(64);
            entity.HasIndex(f => f.TenantId).HasDatabaseName("IX_CustomerManualFavorites_TenantId");
            entity.HasQueryFilter(f => f.TenantId == CurrentTenantId);

            entity.HasOne(f => f.Customer)
                  .WithMany(c => c.ManualFavorites)
                  .HasForeignKey(f => f.CustomerId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // 5. Table 5: "CustomerWishlistItems"
        modelBuilder.Entity<CustomerWishlistItemEntity>(entity =>
        {
            entity.ToTable("CustomerWishlistItems");
            entity.HasKey(w => w.Id);
            entity.Property(w => w.TenantId).IsRequired();
            entity.Property(w => w.Sku).IsRequired().HasMaxLength(64);
            entity.Property(w => w.Note).HasMaxLength(400);
            entity.HasIndex(w => new { w.TenantId, w.CustomerId, w.ProductId })
                  .IsUnique()
                  .HasDatabaseName("IX_CustomerWishlistItems_Tenant_Customer_Product");
            entity.HasQueryFilter(w => w.TenantId == CurrentTenantId);

            entity.HasOne(w => w.Customer)
                  .WithMany(c => c.WishlistItems)
                  .HasForeignKey(w => w.CustomerId)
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
