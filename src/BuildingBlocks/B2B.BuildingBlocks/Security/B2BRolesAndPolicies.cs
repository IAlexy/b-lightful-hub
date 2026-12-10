namespace B2B.BuildingBlocks.Security;

/// <summary>
/// Platform, Tenant Group, and Tenant RBAC roles for B-Lightful Hub B2B SaaS.
/// - SuperAdmin: Platform operator who can manage all TenantGroups, Tenants, and inspect any tenant.
/// - GroupAdmin: TenantGroup operator who can manage child Tenants, users, shared catalog, and inspect data within their own TenantGroup.
/// - Admin: Tenant administrator with full control within their single tenant.
/// - Supplier: Catalog & fulfillment operator (manage catalog/stock and shipments).
/// - Customer: B2B buyer (browse tenant + shared group catalog, manage own favorites/wishlist, place & view orders in own tenant).
/// </summary>
public static class B2BRoles
{
    public const string SuperAdmin = "SuperAdmin";
    public const string GroupAdmin = "GroupAdmin";
    public const string Admin = "Admin";
    public const string Supplier = "Supplier";
    public const string Customer = "Customer";

    public static readonly IReadOnlyList<string> All =
    [
        SuperAdmin,
        GroupAdmin,
        Admin,
        Supplier,
        Customer
    ];

    public static readonly IReadOnlyList<string> TenantRoles =
    [
        Admin,
        Supplier,
        Customer
    ];

    public static bool IsValid(string? role) =>
        !string.IsNullOrWhiteSpace(role) &&
        All.Any(r => string.Equals(r, role.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string Normalize(string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        var match = All.FirstOrDefault(r => string.Equals(r, role.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            throw new ArgumentException($"Unsupported role '{role}'. Allowed roles: {string.Join(", ", All)}.", nameof(role));
        }

        return match;
    }
}

/// <summary>
/// Named ASP.NET Core authorization policies shared across Gateway REST endpoints and GraphQL resolvers.
/// </summary>
public static class B2BPolicies
{
    public const string RequireAuthenticated = "RequireAuthenticated";
    public const string SuperAdminOnly = "SuperAdminOnly";
    public const string GroupAdminOrAbove = "GroupAdminOrAbove";
    public const string TenantAdmin = "TenantAdmin";
    public const string CatalogWrite = "CatalogWrite";
    public const string CustomerManagement = "CustomerManagement";
    public const string CustomerSelfOrAdmin = "CustomerSelfOrAdmin";
    public const string OrderingAccess = "OrderingAccess";
    public const string InvoicingRead = "InvoicingRead";
    public const string InvoicingWrite = "InvoicingWrite";
    public const string DeliveryRead = "DeliveryRead";
    public const string DeliveryWrite = "DeliveryWrite";
}

/// <summary>
/// Custom JWT claim type constants for B-Lightful Hub multi-tenant identity tokens.
/// </summary>
public static class B2BClaimTypes
{
    public const string TenantId = "tenant_id";
    public const string TenantSlug = "tenant_slug";
    public const string TenantGroupId = "tenant_group_id";
    public const string TenantGroupSlug = "tenant_group_slug";
    public const string CustomerId = "customer_id";
    public const string AuthProvider = "auth_provider";
    public const string FullName = "full_name";
}

public static class B2BHttpHeaders
{
    public const string TenantId = "X-Tenant-Id";
    public const string TenantIdQueryParam = "tenantId";
}
