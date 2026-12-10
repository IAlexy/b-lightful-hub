namespace B2B.BuildingBlocks.Security;

/// <summary>
/// Well-known tenant group and tenant identifiers used for baseline/Development seeding and fallback ambient context in isolated tests.
/// </summary>
public static class TenantDefaults
{
    public static readonly Guid DefaultTenantGroupId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    public const string DefaultTenantGroupSlug = "b-lightful-group";
    public const string DefaultTenantGroupName = "B-Lightful Core Network";

    public static readonly Guid SecondaryDemoTenantGroupId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    public const string SecondaryDemoTenantGroupSlug = "acme-group";
    public const string SecondaryDemoTenantGroupName = "Acme Industrial Group";

    public static readonly Guid DefaultTenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public const string DefaultTenantSlug = "b-lightful-default";
    public const string DefaultTenantName = "B-Lightful Default Workspace";

    public static readonly Guid SiblingBuyerTenantId = Guid.Parse("11111111-1111-1111-1111-111111111112");
    public const string SiblingBuyerTenantSlug = "helios-buyer";
    public const string SiblingBuyerTenantName = "Helios Buyer Workspace";

    public static readonly Guid SecondaryDemoTenantId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public const string SecondaryDemoTenantSlug = "acme-industrial";
    public const string SecondaryDemoTenantName = "Acme Industrial Supply";
}

/// <summary>
/// Thrown when an authenticated caller attempts to access or modify a resource belonging to another tenant or tenant group.
/// Translated to HTTP 403 Forbidden (CROSS_TENANT_ACCESS_FORBIDDEN) by the Gateway security middleware.
/// </summary>
public sealed class TenantAccessDeniedException(
    string message,
    string errorCode = "CROSS_TENANT_ACCESS_FORBIDDEN") : UnauthorizedAccessException(message)
{
    public string ErrorCode { get; } = errorCode;
}

/// <summary>
/// Implemented by all multi-tenant relational entities across every microservice DbContext.
/// Enables automatic TenantId stamping on insert and EF Core Global Query Filter isolation.
/// </summary>
public interface ITenantScoped
{
    Guid TenantId { get; set; }
}

/// <summary>
/// Implemented by catalog entities that can optionally be shared across all child tenants
/// belonging to the same <see cref="TenantGroupId"/>.
/// </summary>
public interface IGroupShareable : ITenantScoped
{
    Guid? TenantGroupId { get; set; }
    bool IsSharedWithGroup { get; set; }
}

/// <summary>
/// Immutable snapshot of the active multi-tenant, tenant-group, and authenticated user execution context.
/// </summary>
public sealed record TenantContextSnapshot(
    Guid TenantId,
    string? TenantSlug = null,
    Guid? TenantGroupId = null,
    string? TenantGroupSlug = null,
    Guid? UserId = null,
    string? UserEmail = null,
    string? Role = null,
    Guid? CustomerId = null,
    bool IsAuthenticated = false);

/// <summary>
/// Ambient multi-tenant, tenant-group, and identity context propagated across HTTP requests,
/// CQRS handlers, EF Core DbContexts, and Integration Event handlers.
/// </summary>
public interface ITenantContext
{
    Guid TenantId { get; }
    string? TenantSlug { get; }
    Guid? TenantGroupId { get; }
    string? TenantGroupSlug { get; }
    Guid? UserId { get; }
    string? UserEmail { get; }
    string? Role { get; }
    Guid? CustomerId { get; }
    bool IsAuthenticated { get; }
    bool IsSuperAdmin { get; }
    bool IsGroupAdmin { get; }
    bool IsInRole(params string[] roles);

    IDisposable BeginScope(
        Guid tenantId,
        string? tenantSlug = null,
        Guid? userId = null,
        string? userEmail = null,
        string? role = null,
        Guid? customerId = null,
        bool isAuthenticated = true,
        Guid? tenantGroupId = null,
        string? tenantGroupSlug = null);
}

/// <summary>
/// AsyncLocal-backed singleton implementation of <see cref="ITenantContext"/>.
/// Safe for concurrent HTTP requests, parallel xUnit tests, singleton CQRS/EventBus dispatchers,
/// and transient EF Core DbContexts.
/// </summary>
public sealed class AsyncLocalTenantContext : ITenantContext
{
    private static readonly AsyncLocal<TenantContextSnapshot?> CurrentSnapshot = new();

    private static TenantContextSnapshot Active =>
        CurrentSnapshot.Value ?? new TenantContextSnapshot(
            TenantId: TenantDefaults.DefaultTenantId,
            TenantSlug: TenantDefaults.DefaultTenantSlug,
            TenantGroupId: TenantDefaults.DefaultTenantGroupId,
            TenantGroupSlug: TenantDefaults.DefaultTenantGroupSlug,
            IsAuthenticated: false);

    public Guid TenantId => Active.TenantId == Guid.Empty ? TenantDefaults.DefaultTenantId : Active.TenantId;
    public string? TenantSlug => Active.TenantSlug;
    public Guid? TenantGroupId => Active.TenantGroupId;
    public string? TenantGroupSlug => Active.TenantGroupSlug;
    public Guid? UserId => Active.UserId;
    public string? UserEmail => Active.UserEmail;
    public string? Role => Active.Role;
    public Guid? CustomerId => Active.CustomerId;
    public bool IsAuthenticated => Active.IsAuthenticated;
    public bool IsSuperAdmin => string.Equals(Active.Role, B2BRoles.SuperAdmin, StringComparison.OrdinalIgnoreCase);
    public bool IsGroupAdmin => string.Equals(Active.Role, B2BRoles.GroupAdmin, StringComparison.OrdinalIgnoreCase);

    public bool IsInRole(params string[] roles)
    {
        if (roles is null || roles.Length == 0 || string.IsNullOrWhiteSpace(Active.Role))
        {
            return false;
        }

        return roles.Any(r => string.Equals(r, Active.Role, StringComparison.OrdinalIgnoreCase));
    }

    public IDisposable BeginScope(
        Guid tenantId,
        string? tenantSlug = null,
        Guid? userId = null,
        string? userEmail = null,
        string? role = null,
        Guid? customerId = null,
        bool isAuthenticated = true,
        Guid? tenantGroupId = null,
        string? tenantGroupSlug = null)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        var previous = CurrentSnapshot.Value;
        CurrentSnapshot.Value = new TenantContextSnapshot(
            TenantId: tenantId,
            TenantSlug: tenantSlug,
            TenantGroupId: tenantGroupId,
            TenantGroupSlug: tenantGroupSlug,
            UserId: userId,
            UserEmail: userEmail,
            Role: role,
            CustomerId: customerId,
            IsAuthenticated: isAuthenticated);

        return new ScopeRestorer(previous);
    }

    private sealed class ScopeRestorer(TenantContextSnapshot? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            CurrentSnapshot.Value = previous;
            _disposed = true;
        }
    }
}
