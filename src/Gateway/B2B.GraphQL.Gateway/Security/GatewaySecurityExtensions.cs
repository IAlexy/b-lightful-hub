namespace B2B.GraphQL.Gateway.Security;

using System.Security.Claims;
using Auth.Service;
using Auth.Service.Options;
using Auth.Service.Persistence;
using Auth.Service.Services;
using B2B.BuildingBlocks.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi.Models;

public static class GatewaySecurityExtensions
{
    public static IServiceCollection AddB2BGatewaySecurity(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var jwtOptions = new JwtAuthOptions();
        configuration.GetSection(JwtAuthOptions.SectionName).Bind(jwtOptions);

        var googleOptions = new GoogleAuthOptions
        {
            AllowDevTokens = environment.IsDevelopment()
        };
        configuration.GetSection(GoogleAuthOptions.SectionName).Bind(googleOptions);

        services.AddSingleton<ITenantContext, AsyncLocalTenantContext>();
        services.AddAuthMicroservice(jwtOptions, googleOptions);

        var jwtService = new JwtTokenService(jwtOptions);

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = jwtService.CreateTokenValidationParameters();
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(B2BPolicies.RequireAuthenticated, policy => policy.RequireAuthenticatedUser())
            .AddPolicy(B2BPolicies.SuperAdminOnly, policy => policy.RequireRole(B2BRoles.SuperAdmin))
            .AddPolicy(B2BPolicies.GroupAdminOrAbove, policy => policy.RequireRole(B2BRoles.SuperAdmin, B2BRoles.GroupAdmin))
            .AddPolicy(B2BPolicies.TenantAdmin, policy => policy.RequireRole(B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin))
            .AddPolicy(B2BPolicies.CatalogWrite, policy => policy.RequireRole(B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin, B2BRoles.Supplier))
            .AddPolicy(B2BPolicies.CustomerManagement, policy => policy.RequireRole(B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin))
            .AddPolicy(B2BPolicies.CustomerSelfOrAdmin, policy => policy.RequireRole(B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin, B2BRoles.Customer))
            .AddPolicy(B2BPolicies.OrderingAccess, policy => policy.RequireRole(B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin, B2BRoles.Customer))
            .AddPolicy(B2BPolicies.InvoicingRead, policy => policy.RequireRole(B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin, B2BRoles.Customer))
            .AddPolicy(B2BPolicies.InvoicingWrite, policy => policy.RequireRole(B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin))
            .AddPolicy(B2BPolicies.DeliveryRead, policy => policy.RequireRole(B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin, B2BRoles.Supplier, B2BRoles.Customer))
            .AddPolicy(B2BPolicies.DeliveryWrite, policy => policy.RequireRole(B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin, B2BRoles.Supplier));

        services.AddSwaggerGen(options =>
        {
            var bearerScheme = new OpenApiSecurityScheme
            {
                Name = "Authorization",
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                In = ParameterLocation.Header,
                Description = "Enter your B-Lightful Hub JWT access token (obtained from POST /api/auth/login or /api/auth/google).",
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = JwtBearerDefaults.AuthenticationScheme
                }
            };

            options.AddSecurityDefinition(JwtBearerDefaults.AuthenticationScheme, bearerScheme);
            options.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                [bearerScheme] = Array.Empty<string>()
            });
        });

        return services;
    }

    public static IApplicationBuilder UseB2BTenantResolution(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            if (context.User.Identity?.IsAuthenticated != true)
            {
                await next();
                return;
            }

            var tenantClaim = context.User.FindFirstValue(B2BClaimTypes.TenantId);
            if (!Guid.TryParse(tenantClaim, out var jwtTenantId) || jwtTenantId == Guid.Empty)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new
                {
                    errorCode = "INVALID_TENANT_CLAIM",
                    message = "Authenticated token is missing a valid tenant_id claim."
                });
                return;
            }

            var groupClaim = context.User.FindFirstValue(B2BClaimTypes.TenantGroupId);
            Guid? jwtTenantGroupId = Guid.TryParse(groupClaim, out var parsedGid) && parsedGid != Guid.Empty ? parsedGid : null;

            var role = context.User.FindFirstValue(ClaimTypes.Role) ?? context.User.FindFirstValue("role");
            var isSuperAdmin = string.Equals(role, B2BRoles.SuperAdmin, StringComparison.OrdinalIgnoreCase);
            var isGroupAdmin = string.Equals(role, B2BRoles.GroupAdmin, StringComparison.OrdinalIgnoreCase);

            var effectiveTenantId = jwtTenantId;
            var effectiveTenantSlug = context.User.FindFirstValue(B2BClaimTypes.TenantSlug);
            var effectiveTenantGroupId = jwtTenantGroupId;
            var effectiveTenantGroupSlug = context.User.FindFirstValue(B2BClaimTypes.TenantGroupSlug);

            // Optional tenantId filter (?tenantId=<guid> or X-Tenant-Id header):
            // - SuperAdmin: allowed for any valid tenant across all TenantGroups.
            // - GroupAdmin: allowed only for tenants inside their own TenantGroup (403 for foreign groups).
            // - Admin / Supplier / Customer: 403 Forbidden for any foreign tenant.
            var (hasOverride, overrideResult) = await TryResolveTenantOverrideAsync(
                context, jwtTenantId, jwtTenantGroupId, isSuperAdmin, isGroupAdmin);

            if (hasOverride)
            {
                if (!overrideResult.Success)
                {
                    context.Response.StatusCode = overrideResult.StatusCode;
                    await context.Response.WriteAsJsonAsync(new
                    {
                        errorCode = overrideResult.ErrorCode,
                        message = overrideResult.ErrorMessage
                    });
                    return;
                }

                effectiveTenantId = overrideResult.TenantId;
                effectiveTenantSlug = overrideResult.TenantSlug ?? effectiveTenantSlug;
                effectiveTenantGroupId = overrideResult.TenantGroupId ?? effectiveTenantGroupId;
                effectiveTenantGroupSlug = overrideResult.TenantGroupSlug ?? effectiveTenantGroupSlug;
            }

            var userIdStr = context.User.FindFirstValue(ClaimTypes.NameIdentifier)
                            ?? context.User.FindFirstValue("sub");
            Guid? userId = Guid.TryParse(userIdStr, out var parsedUid) ? parsedUid : null;

            var customerIdStr = context.User.FindFirstValue(B2BClaimTypes.CustomerId);
            Guid? customerId = Guid.TryParse(customerIdStr, out var parsedCid) ? parsedCid : null;

            var email = context.User.FindFirstValue(ClaimTypes.Email) ?? context.User.FindFirstValue("email");
            var tenantContext = context.RequestServices.GetRequiredService<ITenantContext>();

            try
            {
                using (tenantContext.BeginScope(
                    tenantId: effectiveTenantId,
                    tenantSlug: effectiveTenantSlug,
                    userId: userId,
                    userEmail: email,
                    role: role,
                    customerId: customerId,
                    isAuthenticated: true,
                    tenantGroupId: effectiveTenantGroupId,
                    tenantGroupSlug: effectiveTenantGroupSlug))
                {
                    await next();
                }
            }
            catch (TenantAccessDeniedException ex) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    errorCode = ex.ErrorCode,
                    message = ex.Message
                });
            }
        });
    }

    public static bool CanAccessCustomerResource(ITenantContext tenantContext, Guid targetCustomerId)
    {
        ArgumentNullException.ThrowIfNull(tenantContext);

        if (!tenantContext.IsAuthenticated)
        {
            return false;
        }

        if (tenantContext.IsInRole(B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin))
        {
            return true;
        }

        if (tenantContext.IsInRole(B2BRoles.Customer))
        {
            return !tenantContext.CustomerId.HasValue || tenantContext.CustomerId.Value == targetCustomerId;
        }

        return false;
    }

    private sealed record TenantOverrideResult(
        bool Success,
        Guid TenantId = default,
        string? TenantSlug = null,
        Guid? TenantGroupId = null,
        string? TenantGroupSlug = null,
        int StatusCode = StatusCodes.Status200OK,
        string? ErrorCode = null,
        string? ErrorMessage = null);

    private static async Task<(bool HasOverride, TenantOverrideResult Result)> TryResolveTenantOverrideAsync(
        HttpContext context,
        Guid jwtTenantId,
        Guid? jwtTenantGroupId,
        bool isSuperAdmin,
        bool isGroupAdmin)
    {
        var rawQuery = context.Request.Query[B2BHttpHeaders.TenantIdQueryParam].FirstOrDefault();
        var rawHeader = context.Request.Headers[B2BHttpHeaders.TenantId].FirstOrDefault();
        var rawOverride = !string.IsNullOrWhiteSpace(rawQuery) ? rawQuery : rawHeader;

        if (string.IsNullOrWhiteSpace(rawOverride))
        {
            return (false, new TenantOverrideResult(true, jwtTenantId));
        }

        if (!Guid.TryParse(rawOverride.Trim(), out var requestedTenantId) || requestedTenantId == Guid.Empty)
        {
            return (true, new TenantOverrideResult(
                Success: false,
                StatusCode: StatusCodes.Status400BadRequest,
                ErrorCode: "INVALID_TENANT_FILTER",
                ErrorMessage: $"Tenant filter '{rawOverride}' is not a valid GUID."));
        }

        if (requestedTenantId == jwtTenantId)
        {
            return (false, new TenantOverrideResult(true, jwtTenantId));
        }

        if (!isSuperAdmin && !isGroupAdmin)
        {
            return (true, new TenantOverrideResult(
                Success: false,
                StatusCode: StatusCodes.Status403Forbidden,
                ErrorCode: "CROSS_TENANT_ACCESS_FORBIDDEN",
                ErrorMessage: "Only a SuperAdmin or GroupAdmin (within their TenantGroup) can filter resources in another tenant."));
        }

        var authDb = context.RequestServices.GetRequiredService<AuthDbContext>();
        var targetTenant = await authDb.Tenants
            .AsNoTracking()
            .Include(t => t.TenantGroup)
            .FirstOrDefaultAsync(t => t.Id == requestedTenantId, context.RequestAborted);

        if (targetTenant is null)
        {
            return (true, new TenantOverrideResult(
                Success: false,
                StatusCode: StatusCodes.Status404NotFound,
                ErrorCode: "TENANT_NOT_FOUND",
                ErrorMessage: $"Tenant {requestedTenantId} was not found."));
        }

        if (isGroupAdmin && (!jwtTenantGroupId.HasValue || targetTenant.TenantGroupId != jwtTenantGroupId.Value))
        {
            return (true, new TenantOverrideResult(
                Success: false,
                StatusCode: StatusCodes.Status403Forbidden,
                ErrorCode: "CROSS_TENANT_ACCESS_FORBIDDEN",
                ErrorMessage: "GroupAdmin cannot access tenants outside their own TenantGroup."));
        }

        return (true, new TenantOverrideResult(
            Success: true,
            TenantId: targetTenant.Id,
            TenantSlug: targetTenant.Slug,
            TenantGroupId: targetTenant.TenantGroupId,
            TenantGroupSlug: targetTenant.TenantGroup.Slug));
    }
}
