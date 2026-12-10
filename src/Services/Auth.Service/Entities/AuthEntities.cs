namespace Auth.Service.Entities;

using B2B.BuildingBlocks.Security;

/// <summary>
/// Table 1 ("TenantGroups"): Hierarchical group of related Tenants (e.g. Supplier Network / Holding Company)
/// sharing a group-level catalog while keeping child Tenants' users, customers, orders, invoices & shipments isolated.
/// </summary>
public class TenantGroupEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public ICollection<TenantEntity> Tenants { get; set; } = new List<TenantEntity>();
}

/// <summary>
/// Table 2 ("Tenants"): SaaS Organization / Workspace boundary belonging to a <see cref="TenantGroupEntity"/>.
/// </summary>
public class TenantEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantGroupId { get; set; }
    public TenantGroupEntity TenantGroup { get; set; } = null!;

    public string Name { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public ICollection<UserEntity> Users { get; set; } = new List<UserEntity>();
}

/// <summary>
/// Table 3 ("Users"): Tenant-scoped user identity supporting Local (PBKDF2 password) and Google OIDC authentication.
/// </summary>
public class UserEntity : ITenantScoped
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public TenantEntity Tenant { get; set; } = null!;

    public string Email { get; set; } = string.Empty;
    public string NormalizedEmail { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string? PasswordHash { get; set; }
    public string Role { get; set; } = B2BRoles.Customer;
    public string AuthProvider { get; set; } = "Local";
    public string? GoogleSubject { get; set; }
    public Guid? CustomerId { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastLoginAtUtc { get; set; }

    public ICollection<RefreshTokenEntity> RefreshTokens { get; set; } = new List<RefreshTokenEntity>();
}

/// <summary>
/// Table 4 ("RefreshTokens"): Hashed, rotatable refresh tokens for stateless JWT session renewal and revocation.
/// </summary>
public class RefreshTokenEntity : ITenantScoped
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public UserEntity User { get; set; } = null!;

    public string TokenHash { get; set; } = string.Empty;
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? RevokedAtUtc { get; set; }
}
