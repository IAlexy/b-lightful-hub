namespace B2B.GraphQL.Gateway.Security;

using Auth.Service;
using B2B.BuildingBlocks.Cqrs;
using B2B.BuildingBlocks.Security;
using Microsoft.AspNetCore.Mvc;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this WebApplication app)
    {
        // Public tenant discovery for login/registration tenant selector
        app.MapGet("/api/auth/tenants/public", async (ISender sender, CancellationToken ct) =>
        {
            var tenants = await sender.SendQueryAsync<GetPublicTenantsQuery, IReadOnlyList<PublicTenantDto>>(
                new GetPublicTenantsQuery(), ct);
            return Results.Ok(tenants);
        })
        .AllowAnonymous()
        .WithName("GetPublicTenants")
        .WithOpenApi();

        // Standard B2B registration (assigns Customer role in target tenant)
        app.MapPost("/api/auth/register", async ([FromBody] RegisterUserCommand command, ISender sender, CancellationToken ct) =>
        {
            try
            {
                var tokens = await sender.SendCommandAsync<RegisterUserCommand, AuthTokenResponseDto>(command, ct);
                return Results.Created("/api/auth/me", tokens);
            }
            catch (AuthDomainException ex) when (ex.ErrorCode == "EMAIL_ALREADY_EXISTS")
            {
                return Results.Conflict(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
            catch (AuthDomainException ex) when (ex.ErrorCode == "TENANT_NOT_FOUND")
            {
                return Results.NotFound(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
            catch (AuthDomainException ex)
            {
                return Results.BadRequest(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
        })
        .AllowAnonymous()
        .WithName("RegisterUser")
        .WithOpenApi();

        // Standard Email + Password login
        app.MapPost("/api/auth/login", async ([FromBody] LoginUserCommand command, ISender sender, CancellationToken ct) =>
        {
            try
            {
                var tokens = await sender.SendCommandAsync<LoginUserCommand, AuthTokenResponseDto>(command, ct);
                return Results.Ok(tokens);
            }
            catch (AuthDomainException ex) when (ex.ErrorCode is "INVALID_CREDENTIALS" or "USER_DISABLED")
            {
                return Results.Json(new { errorCode = ex.ErrorCode, message = ex.Message }, statusCode: StatusCodes.Status401Unauthorized);
            }
            catch (AuthDomainException ex) when (ex.ErrorCode == "TENANT_NOT_FOUND")
            {
                return Results.NotFound(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
            catch (AuthDomainException ex)
            {
                return Results.BadRequest(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
        })
        .AllowAnonymous()
        .WithName("LoginUser")
        .WithOpenApi();

        // Google OIDC ID token exchange -> auto-provision/link user & issue B-Lightful JWT
        app.MapPost("/api/auth/google", async ([FromBody] GoogleAuthCommand command, ISender sender, CancellationToken ct) =>
        {
            try
            {
                var tokens = await sender.SendCommandAsync<GoogleAuthCommand, AuthTokenResponseDto>(command, ct);
                return Results.Ok(tokens);
            }
            catch (AuthDomainException ex) when (ex.ErrorCode is "INVALID_GOOGLE_TOKEN" or "GOOGLE_AUDIENCE_MISMATCH" or "GOOGLE_TOKEN_EXPIRED" or "GOOGLE_EMAIL_UNVERIFIED" or "USER_DISABLED" or "DEV_GOOGLE_TOKENS_DISABLED")
            {
                return Results.Json(new { errorCode = ex.ErrorCode, message = ex.Message }, statusCode: StatusCodes.Status401Unauthorized);
            }
            catch (AuthDomainException ex) when (ex.ErrorCode == "TENANT_NOT_FOUND")
            {
                return Results.NotFound(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
            catch (AuthDomainException ex)
            {
                return Results.BadRequest(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
        })
        .AllowAnonymous()
        .WithName("AuthenticateWithGoogle")
        .WithOpenApi();

        // Refresh access token (rotates refresh token)
        app.MapPost("/api/auth/refresh", async ([FromBody] RefreshAccessTokenCommand command, ISender sender, CancellationToken ct) =>
        {
            try
            {
                var tokens = await sender.SendCommandAsync<RefreshAccessTokenCommand, AuthTokenResponseDto>(command, ct);
                return Results.Ok(tokens);
            }
            catch (AuthDomainException ex)
            {
                return Results.Json(new { errorCode = ex.ErrorCode, message = ex.Message }, statusCode: StatusCodes.Status401Unauthorized);
            }
        })
        .AllowAnonymous()
        .WithName("RefreshAccessToken")
        .WithOpenApi();

        // Logout / revoke refresh token
        app.MapPost("/api/auth/logout", async ([FromBody] LogoutUserCommand command, ISender sender, CancellationToken ct) =>
        {
            var revoked = await sender.SendCommandAsync<LogoutUserCommand, bool>(command, ct);
            return Results.Ok(new { revoked });
        })
        .RequireAuthorization(B2BPolicies.RequireAuthenticated)
        .WithName("LogoutUser")
        .WithOpenApi();

        // Current authenticated profile (with tenant & role)
        app.MapGet("/api/auth/me", async (ITenantContext tenantContext, ISender sender, CancellationToken ct) =>
        {
            if (!tenantContext.UserId.HasValue)
            {
                return Results.Unauthorized();
            }

            var profile = await sender.SendQueryAsync<GetCurrentUserQuery, UserProfileDto?>(
                new GetCurrentUserQuery(tenantContext.UserId.Value), ct);
            return profile is null ? Results.Unauthorized() : Results.Ok(profile);
        })
        .RequireAuthorization(B2BPolicies.RequireAuthenticated)
        .WithName("GetCurrentUser")
        .WithOpenApi();

        // Tenant Admin (active tenant), GroupAdmin (?tenantId=<child> or ?allGroupTenants=true), or SuperAdmin (?tenantId=<any> or ?allTenants=true): list users
        app.MapGet("/api/auth/users", async (
            [FromQuery] string? role,
            [FromQuery] string? search,
            [FromQuery] Guid? tenantId,
            [FromQuery] bool? allTenants,
            [FromQuery] bool? allGroupTenants,
            ISender sender,
            CancellationToken ct) =>
        {
            // Note: tenantId query parameter is validated & applied by UseB2BTenantResolution middleware
            // (allowed for SuperAdmins, allowed for GroupAdmins within their own group, 403 Forbidden otherwise).
            _ = tenantId;
            var users = await sender.SendQueryAsync<GetTenantUsersQuery, IReadOnlyList<UserProfileDto>>(
                new GetTenantUsersQuery(role, search, allTenants ?? false, allGroupTenants ?? false), ct);
            return Results.Ok(users);
        })
        .RequireAuthorization(B2BPolicies.TenantAdmin)
        .WithName("GetTenantUsers")
        .WithOpenApi();

        // Tenant Admin / SuperAdmin: get a specific user within active tenant scope (403 Forbidden if user belongs to another tenant)
        app.MapGet("/api/auth/users/{userId:guid}", async (
            Guid userId,
            [FromQuery] Guid? tenantId,
            ISender sender,
            CancellationToken ct) =>
        {
            _ = tenantId;
            var user = await sender.SendQueryAsync<GetTenantUserByIdQuery, UserProfileDto?>(
                new GetTenantUserByIdQuery(userId), ct);
            return user is null
                ? Results.NotFound(new { errorCode = "USER_NOT_FOUND", message = $"User {userId} was not found." })
                : Results.Ok(user);
        })
        .RequireAuthorization(B2BPolicies.TenantAdmin)
        .WithName("GetTenantUserById")
        .WithOpenApi();

        // Tenant Admin: create user with explicit role (Admin, Supplier, Customer)
        app.MapPost("/api/auth/users", async ([FromBody] CreateTenantUserCommand command, ISender sender, CancellationToken ct) =>
        {
            try
            {
                var created = await sender.SendCommandAsync<CreateTenantUserCommand, UserProfileDto>(command, ct);
                return Results.Created($"/api/auth/users/{created.Id}", created);
            }
            catch (AuthDomainException ex) when (ex.ErrorCode == "EMAIL_ALREADY_EXISTS")
            {
                return Results.Conflict(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
            catch (AuthDomainException ex) when (ex.ErrorCode == "FORBIDDEN_ROLE_ASSIGNMENT")
            {
                return Results.Json(new { errorCode = ex.ErrorCode, message = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (AuthDomainException ex)
            {
                return Results.BadRequest(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
        })
        .RequireAuthorization(B2BPolicies.TenantAdmin)
        .WithName("CreateTenantUser")
        .WithOpenApi();

        // Tenant Admin: update a user's role / active status / linked CustomerId
        app.MapPatch("/api/auth/users/{userId:guid}/role", async (
            Guid userId,
            [FromBody] UpdateTenantUserRoleCommand command,
            ISender sender,
            CancellationToken ct) =>
        {
            try
            {
                var updated = await sender.SendCommandAsync<UpdateTenantUserRoleCommand, UserProfileDto>(
                    command with { UserId = userId }, ct);
                return Results.Ok(updated);
            }
            catch (AuthDomainException ex) when (ex.ErrorCode == "USER_NOT_FOUND")
            {
                return Results.NotFound(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
            catch (AuthDomainException ex) when (ex.ErrorCode == "FORBIDDEN_ROLE_ASSIGNMENT")
            {
                return Results.Json(new { errorCode = ex.ErrorCode, message = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (AuthDomainException ex)
            {
                return Results.BadRequest(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
        })
        .RequireAuthorization(B2BPolicies.TenantAdmin)
        .WithName("UpdateTenantUserRole")
        .WithOpenApi();

        // GroupAdmin (own group) / SuperAdmin (all groups): list TenantGroups
        app.MapGet("/api/auth/tenant-groups", async (ISender sender, CancellationToken ct) =>
        {
            var groups = await sender.SendQueryAsync<GetTenantGroupsQuery, IReadOnlyList<TenantGroupDto>>(
                new GetTenantGroupsQuery(), ct);
            return Results.Ok(groups);
        })
        .RequireAuthorization(B2BPolicies.GroupAdminOrAbove)
        .WithName("GetTenantGroups")
        .WithOpenApi();

        // SuperAdmin: create a new TenantGroup
        app.MapPost("/api/auth/tenant-groups", async ([FromBody] CreateTenantGroupCommand command, ISender sender, CancellationToken ct) =>
        {
            try
            {
                var created = await sender.SendCommandAsync<CreateTenantGroupCommand, TenantGroupDto>(command, ct);
                return Results.Created($"/api/auth/tenant-groups/{created.Id}", created);
            }
            catch (AuthDomainException ex) when (ex.ErrorCode == "DUPLICATE_TENANT_GROUP_SLUG")
            {
                return Results.Conflict(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
            catch (AuthDomainException ex)
            {
                return Results.BadRequest(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
        })
        .RequireAuthorization(B2BPolicies.SuperAdminOnly)
        .WithName("CreateTenantGroup")
        .WithOpenApi();

        // GroupAdmin (own group) / SuperAdmin (all or filtered by ?tenantGroupId=): list tenants
        app.MapGet("/api/auth/tenants", async ([FromQuery] Guid? tenantGroupId, ISender sender, CancellationToken ct) =>
        {
            var tenants = await sender.SendQueryAsync<GetTenantsQuery, IReadOnlyList<TenantDto>>(
                new GetTenantsQuery(tenantGroupId), ct);
            return Results.Ok(tenants);
        })
        .RequireAuthorization(B2BPolicies.GroupAdminOrAbove)
        .WithName("GetTenants")
        .WithOpenApi();

        // GroupAdmin (child tenants in own group) / SuperAdmin (any group): onboard a new SaaS tenant
        app.MapPost("/api/auth/tenants", async ([FromBody] CreateTenantCommand command, ISender sender, CancellationToken ct) =>
        {
            try
            {
                var created = await sender.SendCommandAsync<CreateTenantCommand, TenantDto>(command, ct);
                return Results.Created($"/api/auth/tenants/{created.Id}", created);
            }
            catch (AuthDomainException ex) when (ex.ErrorCode == "DUPLICATE_TENANT_SLUG")
            {
                return Results.Conflict(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
            catch (AuthDomainException ex) when (ex.ErrorCode == "TENANT_GROUP_NOT_FOUND")
            {
                return Results.NotFound(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
            catch (AuthDomainException ex)
            {
                return Results.BadRequest(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
        })
        .RequireAuthorization(B2BPolicies.GroupAdminOrAbove)
        .WithName("CreateTenant")
        .WithOpenApi();
    }
}
