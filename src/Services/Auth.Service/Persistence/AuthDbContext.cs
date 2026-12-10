namespace Auth.Service.Persistence;

using Auth.Service.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// EF Core DbContext mapping the 4 relational tables of Auth.Service:
/// 1. "TenantGroups"
/// 2. "Tenants" (belongs to a TenantGroup)
/// 3. "Users" (unique per TenantId + NormalizedEmail, and unique per TenantId + GoogleSubject)
/// 4. "RefreshTokens"
/// </summary>
public class AuthDbContext(DbContextOptions<AuthDbContext> options) : DbContext(options)
{
    public DbSet<TenantGroupEntity> TenantGroups => Set<TenantGroupEntity>();
    public DbSet<TenantEntity> Tenants => Set<TenantEntity>();
    public DbSet<UserEntity> Users => Set<UserEntity>();
    public DbSet<RefreshTokenEntity> RefreshTokens => Set<RefreshTokenEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<TenantGroupEntity>(entity =>
        {
            entity.ToTable("TenantGroups");
            entity.HasKey(g => g.Id);
            entity.Property(g => g.Name).IsRequired().HasMaxLength(160);
            entity.Property(g => g.Slug).IsRequired().HasMaxLength(80);
            entity.Property(g => g.Description).HasMaxLength(500);
            entity.HasIndex(g => g.Slug).IsUnique().HasDatabaseName("IX_TenantGroups_Slug");
        });

        modelBuilder.Entity<TenantEntity>(entity =>
        {
            entity.ToTable("Tenants");
            entity.HasKey(t => t.Id);
            entity.Property(t => t.TenantGroupId).IsRequired();
            entity.Property(t => t.Name).IsRequired().HasMaxLength(160);
            entity.Property(t => t.Slug).IsRequired().HasMaxLength(80);
            entity.HasIndex(t => t.Slug).IsUnique().HasDatabaseName("IX_Tenants_Slug");
            entity.HasIndex(t => t.TenantGroupId).HasDatabaseName("IX_Tenants_TenantGroupId");

            entity.HasOne(t => t.TenantGroup)
                  .WithMany(g => g.Tenants)
                  .HasForeignKey(t => t.TenantGroupId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<UserEntity>(entity =>
        {
            entity.ToTable("Users");
            entity.HasKey(u => u.Id);
            entity.Property(u => u.TenantId).IsRequired();
            entity.Property(u => u.Email).IsRequired().HasMaxLength(200);
            entity.Property(u => u.NormalizedEmail).IsRequired().HasMaxLength(200);
            entity.Property(u => u.FullName).IsRequired().HasMaxLength(160);
            entity.Property(u => u.PasswordHash).HasMaxLength(256);
            entity.Property(u => u.Role).IsRequired().HasMaxLength(40);
            entity.Property(u => u.AuthProvider).IsRequired().HasMaxLength(40);
            entity.Property(u => u.GoogleSubject).HasMaxLength(128);

            entity.HasIndex(u => new { u.TenantId, u.NormalizedEmail })
                  .IsUnique()
                  .HasDatabaseName("IX_Users_TenantId_NormalizedEmail");

            entity.HasIndex(u => new { u.TenantId, u.GoogleSubject })
                  .IsUnique()
                  .HasFilter("\"GoogleSubject\" IS NOT NULL")
                  .HasDatabaseName("IX_Users_TenantId_GoogleSubject");

            entity.HasOne(u => u.Tenant)
                  .WithMany(t => t.Users)
                  .HasForeignKey(u => u.TenantId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<RefreshTokenEntity>(entity =>
        {
            entity.ToTable("RefreshTokens");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.TenantId).IsRequired();
            entity.Property(r => r.TokenHash).IsRequired().HasMaxLength(128);
            entity.HasIndex(r => r.TokenHash).IsUnique().HasDatabaseName("IX_RefreshTokens_TokenHash");

            entity.HasOne(r => r.User)
                  .WithMany(u => u.RefreshTokens)
                  .HasForeignKey(r => r.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
