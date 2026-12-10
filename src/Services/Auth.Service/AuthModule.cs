namespace Auth.Service;

using Auth.Service.Entities;
using Auth.Service.Handlers;
using Auth.Service.Options;
using Auth.Service.Persistence;
using Auth.Service.Services;
using B2B.BuildingBlocks.Cqrs;
using B2B.BuildingBlocks.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

public static class AuthServiceRegistration
{
    public static IServiceCollection AddAuthMicroservice(
        this IServiceCollection services,
        JwtAuthOptions? jwtOptions = null,
        GoogleAuthOptions? googleOptions = null,
        string? sqliteConnectionString = null)
    {
        services.TryAddSingleton<ITenantContext, AsyncLocalTenantContext>();

        var resolvedJwtOptions = jwtOptions ?? new JwtAuthOptions();
        var resolvedGoogleOptions = googleOptions ?? new GoogleAuthOptions();

        services.AddSingleton(resolvedJwtOptions);
        services.AddSingleton(resolvedGoogleOptions);
        services.TryAddSingleton<IPasswordHasher, Pbkdf2PasswordHasher>();
        services.TryAddSingleton<IJwtTokenService, JwtTokenService>();
        services.TryAddSingleton<IGoogleTokenValidator>(_ => new GoogleOidcTokenValidator(resolvedGoogleOptions));

        var connString = string.IsNullOrWhiteSpace(sqliteConnectionString)
            ? $"DataSource=auth_{Guid.NewGuid():N};Mode=Memory;Cache=Shared"
            : sqliteConnectionString;

        var keepAliveConnection = new SqliteConnection(connString);
        keepAliveConnection.Open();
        services.AddSingleton(keepAliveConnection);

        services.AddDbContext<AuthDbContext>(options =>
            options.UseSqlite(connString),
            contextLifetime: ServiceLifetime.Transient,
            optionsLifetime: ServiceLifetime.Singleton);

        using (var tempProvider = services.BuildServiceProvider())
        using (var db = tempProvider.GetRequiredService<AuthDbContext>())
        {
            db.Database.EnsureCreated();
            SeedDefaultTenantsAndUsers(db, tempProvider.GetRequiredService<IPasswordHasher>());
        }

        services.AddTransient<IAuthService, AuthService>();

        services.AddTransient<ICommandHandler<RegisterUserCommand, AuthTokenResponseDto>, RegisterUserCommandHandler>();
        services.AddTransient<ICommandHandler<LoginUserCommand, AuthTokenResponseDto>, LoginUserCommandHandler>();
        services.AddTransient<ICommandHandler<GoogleAuthCommand, AuthTokenResponseDto>, GoogleAuthCommandHandler>();
        services.AddTransient<ICommandHandler<RefreshAccessTokenCommand, AuthTokenResponseDto>, RefreshAccessTokenCommandHandler>();
        services.AddTransient<ICommandHandler<LogoutUserCommand, bool>, LogoutUserCommandHandler>();
        services.AddTransient<ICommandHandler<CreateTenantGroupCommand, TenantGroupDto>, CreateTenantGroupCommandHandler>();
        services.AddTransient<ICommandHandler<CreateTenantCommand, TenantDto>, CreateTenantCommandHandler>();
        services.AddTransient<ICommandHandler<CreateTenantUserCommand, UserProfileDto>, CreateTenantUserCommandHandler>();
        services.AddTransient<ICommandHandler<UpdateTenantUserRoleCommand, UserProfileDto>, UpdateTenantUserRoleCommandHandler>();

        services.AddTransient<IQueryHandler<GetPublicTenantsQuery, IReadOnlyList<PublicTenantDto>>, GetPublicTenantsQueryHandler>();
        services.AddTransient<IQueryHandler<GetTenantGroupsQuery, IReadOnlyList<TenantGroupDto>>, GetTenantGroupsQueryHandler>();
        services.AddTransient<IQueryHandler<GetTenantsQuery, IReadOnlyList<TenantDto>>, GetTenantsQueryHandler>();
        services.AddTransient<IQueryHandler<GetTenantUsersQuery, IReadOnlyList<UserProfileDto>>, GetTenantUsersQueryHandler>();
        services.AddTransient<IQueryHandler<GetTenantUserByIdQuery, UserProfileDto?>, GetTenantUserByIdQueryHandler>();
        services.AddTransient<IQueryHandler<GetCurrentUserQuery, UserProfileDto?>, GetCurrentUserQueryHandler>();

        return services;
    }

    public static void SeedDefaultTenantsAndUsers(AuthDbContext db, IPasswordHasher hasher)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(hasher);

        var now = DateTime.UtcNow;

        // 1. Seed TenantGroups (hierarchical B2B networks)
        var seedGroups = new (Guid Id, string Name, string Slug, string Description)[]
        {
            (TenantDefaults.DefaultTenantGroupId, TenantDefaults.DefaultTenantGroupName, TenantDefaults.DefaultTenantGroupSlug,
                "Primary B-Lightful B2B supplier network sharing a group catalog across isolated buyer workspaces."),
            (TenantDefaults.SecondaryDemoTenantGroupId, TenantDefaults.SecondaryDemoTenantGroupName, TenantDefaults.SecondaryDemoTenantGroupSlug,
                "Independent Acme Industrial supply group isolated from B-Lightful Core Network.")
        };

        foreach (var (id, name, slug, desc) in seedGroups)
        {
            if (!db.TenantGroups.Any(g => g.Id == id))
            {
                db.TenantGroups.Add(new TenantGroupEntity
                {
                    Id = id,
                    Name = name,
                    Slug = slug,
                    Description = desc,
                    IsActive = true,
                    CreatedAtUtc = now
                });
            }
        }

        db.SaveChanges();

        // 2. Seed Tenants inside their respective TenantGroups
        var seedTenants = new (Guid Id, Guid GroupId, string Name, string Slug)[]
        {
            (TenantDefaults.DefaultTenantId, TenantDefaults.DefaultTenantGroupId, TenantDefaults.DefaultTenantName, TenantDefaults.DefaultTenantSlug),
            (TenantDefaults.SiblingBuyerTenantId, TenantDefaults.DefaultTenantGroupId, TenantDefaults.SiblingBuyerTenantName, TenantDefaults.SiblingBuyerTenantSlug),
            (TenantDefaults.SecondaryDemoTenantId, TenantDefaults.SecondaryDemoTenantGroupId, TenantDefaults.SecondaryDemoTenantName, TenantDefaults.SecondaryDemoTenantSlug)
        };

        foreach (var (id, groupId, name, slug) in seedTenants)
        {
            if (!db.Tenants.Any(t => t.Id == id))
            {
                db.Tenants.Add(new TenantEntity
                {
                    Id = id,
                    TenantGroupId = groupId,
                    Name = name,
                    Slug = slug,
                    IsActive = true,
                    CreatedAtUtc = now
                });
            }
        }

        db.SaveChanges();

        // 3. Seed Users across TenantGroups & Tenants
        var seedUsers = new (Guid TenantId, string Email, string FullName, string Role, string SeedPass)[]
        {
            (TenantDefaults.DefaultTenantId, "superadmin@b-lightful.io", "Platform SuperAdmin", B2BRoles.SuperAdmin, "SuperAdmin123!"),
            (TenantDefaults.DefaultTenantId, "groupadmin@b-lightful.io", "B-Lightful Group Admin", B2BRoles.GroupAdmin, "GroupAdmin123!"),
            (TenantDefaults.DefaultTenantId, "admin@b-lightful.io", "Workspace Admin", B2BRoles.Admin, "Admin123!"),
            (TenantDefaults.DefaultTenantId, "supplier@b-lightful.io", "Industrial Catalog Supplier", B2BRoles.Supplier, "Supplier123!"),
            (TenantDefaults.DefaultTenantId, "procurement@alpine-cloud.fr", "Alpine Cloud Buyer", B2BRoles.Customer, "Customer123!"),
            (TenantDefaults.SiblingBuyerTenantId, "admin@helios-buyer.fr", "Helios Buyer Tenant Admin", B2BRoles.Admin, "Admin123!"),
            (TenantDefaults.SiblingBuyerTenantId, "buyer@helios-buyer.fr", "Helios Procurement Buyer", B2BRoles.Customer, "Customer123!"),
            (TenantDefaults.SecondaryDemoTenantId, "admin@acme-industrial.io", "Acme Tenant Admin", B2BRoles.Admin, "Admin123!"),
            (TenantDefaults.SecondaryDemoTenantId, "buyer@acme-industrial.io", "Acme B2B Buyer", B2BRoles.Customer, "Customer123!")
        };

        foreach (var (tenantId, email, fullName, role, seedPass) in seedUsers)
        {
            var normalized = email.ToLowerInvariant();
            if (!db.Users.Any(u => u.TenantId == tenantId && u.NormalizedEmail == normalized))
            {
                db.Users.Add(new UserEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    Email = normalized,
                    NormalizedEmail = normalized,
                    FullName = fullName,
                    PasswordHash = hasher.HashPassword(seedPass),
                    Role = role,
                    AuthProvider = "Local",
                    IsActive = true,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
            }
        }

        db.SaveChanges();
    }
}
