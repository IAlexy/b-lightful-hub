namespace Auth.Service.Services;

using System.Text.RegularExpressions;
using Auth.Service.Entities;
using Auth.Service.Persistence;
using B2B.BuildingBlocks.Security;
using Microsoft.EntityFrameworkCore;

public interface IAuthService
{
    Task<AuthTokenResponseDto> RegisterAsync(RegisterUserCommand command, CancellationToken ct = default);
    Task<AuthTokenResponseDto> LoginAsync(LoginUserCommand command, CancellationToken ct = default);
    Task<AuthTokenResponseDto> AuthenticateWithGoogleAsync(GoogleAuthCommand command, CancellationToken ct = default);
    Task<AuthTokenResponseDto> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct = default);
    Task<bool> LogoutAsync(string refreshToken, CancellationToken ct = default);

    Task<IReadOnlyList<PublicTenantDto>> GetPublicTenantsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<TenantGroupDto>> GetTenantGroupsAsync(CancellationToken ct = default);
    Task<TenantGroupDto> CreateTenantGroupAsync(CreateTenantGroupCommand command, CancellationToken ct = default);
    Task<IReadOnlyList<TenantDto>> GetTenantsAsync(Guid? tenantGroupId = null, CancellationToken ct = default);
    Task<TenantDto> CreateTenantAsync(CreateTenantCommand command, CancellationToken ct = default);

    Task<IReadOnlyList<UserProfileDto>> GetTenantUsersAsync(
        string? role = null,
        string? search = null,
        bool allTenants = false,
        bool allGroupTenants = false,
        CancellationToken ct = default);
    Task<UserProfileDto?> GetTenantUserByIdAsync(Guid userId, CancellationToken ct = default);
    Task<UserProfileDto?> GetCurrentUserAsync(Guid userId, CancellationToken ct = default);
    Task<UserProfileDto> CreateTenantUserAsync(CreateTenantUserCommand command, CancellationToken ct = default);
    Task<UserProfileDto> UpdateTenantUserRoleAsync(UpdateTenantUserRoleCommand command, CancellationToken ct = default);
    Task LinkCustomerToUserAsync(Guid tenantId, string email, Guid customerId, CancellationToken ct = default);
}

public sealed class AuthService(
    AuthDbContext dbContext,
    IPasswordHasher passwordHasher,
    IJwtTokenService jwtTokenService,
    IGoogleTokenValidator googleTokenValidator,
    ITenantContext tenantContext) : IAuthService
{
    private static readonly Regex BasicEmailRegex = new(
        @"^[^@\s]+@[^@\s]+\.[^@\s]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex SlugRegex = new(
        @"^[a-z0-9]+(?:-[a-z0-9]+)*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    public async Task<AuthTokenResponseDto> RegisterAsync(RegisterUserCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var email = ValidateAndNormalizeEmail(command.Email);
        ValidatePassword(command.Password);
        var fullName = ValidateFullName(command.FullName);

        var tenant = await ResolveActiveTenantAsync(command.TenantId, command.TenantSlug, ct);

        var exists = await dbContext.Users
            .AnyAsync(u => u.TenantId == tenant.Id && u.NormalizedEmail == email, ct);

        if (exists)
        {
            throw new AuthDomainException(
                "EMAIL_ALREADY_EXISTS",
                $"An account with email '{email}' already exists in tenant '{tenant.Slug}'.");
        }

        var now = DateTime.UtcNow;
        var user = new UserEntity
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            Tenant = tenant,
            Email = email,
            NormalizedEmail = email,
            FullName = fullName,
            PasswordHash = passwordHasher.HashPassword(command.Password),
            Role = B2BRoles.Customer,
            AuthProvider = "Local",
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            LastLoginAtUtc = now
        };

        dbContext.Users.Add(user);
        await dbContext.SaveChangesAsync(ct);

        return await IssueTokenPairAsync(user, tenant, ct);
    }

    public async Task<AuthTokenResponseDto> LoginAsync(LoginUserCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var email = ValidateAndNormalizeEmail(command.Email);
        if (string.IsNullOrWhiteSpace(command.Password))
        {
            throw new AuthDomainException("INVALID_CREDENTIALS", "Invalid email or password.");
        }

        var tenant = await ResolveActiveTenantAsync(command.TenantId, command.TenantSlug, ct);

        var user = await dbContext.Users
            .Include(u => u.Tenant)
            .ThenInclude(t => t.TenantGroup)
            .FirstOrDefaultAsync(u => u.TenantId == tenant.Id && u.NormalizedEmail == email, ct);

        if (user is null || string.IsNullOrWhiteSpace(user.PasswordHash) || !passwordHasher.VerifyPassword(command.Password, user.PasswordHash))
        {
            throw new AuthDomainException("INVALID_CREDENTIALS", "Invalid email or password.");
        }

        if (!user.IsActive)
        {
            throw new AuthDomainException("USER_DISABLED", "This user account has been deactivated.");
        }

        user.LastLoginAtUtc = DateTime.UtcNow;
        user.UpdatedAtUtc = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(ct);

        return await IssueTokenPairAsync(user, user.Tenant, ct);
    }

    public async Task<AuthTokenResponseDto> AuthenticateWithGoogleAsync(GoogleAuthCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var googleUser = await googleTokenValidator.ValidateIdTokenAsync(command.IdToken, ct);
        var tenant = await ResolveActiveTenantAsync(command.TenantId, command.TenantSlug, ct);

        var normalizedEmail = googleUser.Email.Trim().ToLowerInvariant();
        var user = await dbContext.Users
            .Include(u => u.Tenant)
            .ThenInclude(t => t.TenantGroup)
            .FirstOrDefaultAsync(u =>
                u.TenantId == tenant.Id &&
                (u.GoogleSubject == googleUser.Subject || u.NormalizedEmail == normalizedEmail), ct);

        var now = DateTime.UtcNow;
        if (user is null)
        {
            var resolvedName = !string.IsNullOrWhiteSpace(command.FullName)
                ? command.FullName.Trim()
                : googleUser.FullName;

            user = new UserEntity
            {
                Id = Guid.NewGuid(),
                TenantId = tenant.Id,
                Tenant = tenant,
                Email = normalizedEmail,
                NormalizedEmail = normalizedEmail,
                FullName = resolvedName,
                PasswordHash = null,
                Role = B2BRoles.Customer,
                AuthProvider = "Google",
                GoogleSubject = googleUser.Subject,
                IsActive = true,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                LastLoginAtUtc = now
            };

            dbContext.Users.Add(user);
            await dbContext.SaveChangesAsync(ct);
        }
        else
        {
            if (!user.IsActive)
            {
                throw new AuthDomainException("USER_DISABLED", "This user account has been deactivated.");
            }

            if (string.IsNullOrWhiteSpace(user.GoogleSubject))
            {
                user.GoogleSubject = googleUser.Subject;
                user.AuthProvider = string.IsNullOrWhiteSpace(user.PasswordHash) ? "Google" : "Local+Google";
            }

            user.LastLoginAtUtc = now;
            user.UpdatedAtUtc = now;
            await dbContext.SaveChangesAsync(ct);
        }

        return await IssueTokenPairAsync(user, tenant, ct);
    }

    public async Task<AuthTokenResponseDto> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            throw new AuthDomainException("INVALID_REFRESH_TOKEN", "Refresh token is required.");
        }

        var tokenHash = jwtTokenService.ComputeTokenHash(refreshToken.Trim());
        var stored = await dbContext.RefreshTokens
            .Include(r => r.User)
            .ThenInclude(u => u.Tenant)
            .ThenInclude(t => t.TenantGroup)
            .FirstOrDefaultAsync(r => r.TokenHash == tokenHash, ct);

        if (stored is null || stored.RevokedAtUtc.HasValue || stored.ExpiresAtUtc <= DateTime.UtcNow)
        {
            throw new AuthDomainException("INVALID_REFRESH_TOKEN", "Refresh token is invalid, revoked, or expired.");
        }

        if (!stored.User.IsActive || !stored.User.Tenant.IsActive)
        {
            throw new AuthDomainException("USER_DISABLED", "User or tenant account is inactive.");
        }

        stored.RevokedAtUtc = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(ct);

        return await IssueTokenPairAsync(stored.User, stored.User.Tenant, ct);
    }

    public async Task<bool> LogoutAsync(string refreshToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return false;
        }

        var tokenHash = jwtTokenService.ComputeTokenHash(refreshToken.Trim());
        var stored = await dbContext.RefreshTokens
            .FirstOrDefaultAsync(r => r.TokenHash == tokenHash && r.RevokedAtUtc == null, ct);

        if (stored is null)
        {
            return false;
        }

        stored.RevokedAtUtc = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<PublicTenantDto>> GetPublicTenantsAsync(CancellationToken ct = default)
    {
        var tenants = await dbContext.Tenants
            .AsNoTracking()
            .Include(t => t.TenantGroup)
            .Where(t => t.IsActive && t.TenantGroup.IsActive)
            .OrderBy(t => t.TenantGroup.Name)
            .ThenBy(t => t.Name)
            .ToListAsync(ct);

        return tenants.Select(t => new PublicTenantDto(t.Id, t.Name, t.Slug, t.TenantGroupId, t.TenantGroup.Slug)).ToList();
    }

    public async Task<IReadOnlyList<TenantGroupDto>> GetTenantGroupsAsync(CancellationToken ct = default)
    {
        IQueryable<TenantGroupEntity> query = dbContext.TenantGroups
            .AsNoTracking()
            .Include(g => g.Tenants);

        if (tenantContext.IsAuthenticated && !tenantContext.IsSuperAdmin)
        {
            if (!tenantContext.TenantGroupId.HasValue)
            {
                return [];
            }

            var myGroupId = tenantContext.TenantGroupId.Value;
            query = query.Where(g => g.Id == myGroupId);
        }

        var groups = await query.OrderBy(g => g.Name).ToListAsync(ct);
        return groups.Select(MapTenantGroup).ToList();
    }

    public async Task<TenantGroupDto> CreateTenantGroupAsync(CreateTenantGroupCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var name = command.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new AuthDomainException("INVALID_TENANT_GROUP_DATA", "Tenant group name is required.");
        }

        var slug = NormalizeAndValidateSlug(command.Slug, "INVALID_TENANT_GROUP_SLUG");
        var exists = await dbContext.TenantGroups.AnyAsync(g => g.Slug == slug, ct);
        if (exists)
        {
            throw new AuthDomainException("DUPLICATE_TENANT_GROUP_SLUG", $"A tenant group with slug '{slug}' already exists.");
        }

        var entity = new TenantGroupEntity
        {
            Id = Guid.NewGuid(),
            Name = name,
            Slug = slug,
            Description = string.IsNullOrWhiteSpace(command.Description) ? null : command.Description.Trim(),
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow
        };

        dbContext.TenantGroups.Add(entity);
        await dbContext.SaveChangesAsync(ct);
        return MapTenantGroup(entity);
    }

    public async Task<IReadOnlyList<TenantDto>> GetTenantsAsync(Guid? tenantGroupId = null, CancellationToken ct = default)
    {
        IQueryable<TenantEntity> query = dbContext.Tenants
            .AsNoTracking()
            .Include(t => t.TenantGroup);

        if (tenantContext.IsAuthenticated && !tenantContext.IsSuperAdmin)
        {
            if (!tenantContext.TenantGroupId.HasValue)
            {
                return [];
            }

            var myGroupId = tenantContext.TenantGroupId.Value;
            if (tenantGroupId.HasValue && tenantGroupId.Value != myGroupId)
            {
                throw new TenantAccessDeniedException("Cannot list tenants belonging to another TenantGroup.");
            }

            query = query.Where(t => t.TenantGroupId == myGroupId);
        }
        else if (tenantGroupId.HasValue && tenantGroupId.Value != Guid.Empty)
        {
            query = query.Where(t => t.TenantGroupId == tenantGroupId.Value);
        }

        var tenants = await query.OrderBy(t => t.Name).ToListAsync(ct);
        return tenants.Select(MapTenant).ToList();
    }

    public async Task<TenantDto> CreateTenantAsync(CreateTenantCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var name = command.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new AuthDomainException("INVALID_TENANT_DATA", "Tenant name is required.");
        }

        var slug = NormalizeAndValidateSlug(command.Slug, "INVALID_TENANT_SLUG");
        var exists = await dbContext.Tenants.AnyAsync(t => t.Slug == slug, ct);
        if (exists)
        {
            throw new AuthDomainException("DUPLICATE_TENANT_SLUG", $"A tenant with slug '{slug}' already exists.");
        }

        var group = await ResolveTargetGroupForTenantCreateAsync(command.TenantGroupId, ct);

        var now = DateTime.UtcNow;
        var tenant = new TenantEntity
        {
            Id = Guid.NewGuid(),
            TenantGroupId = group.Id,
            TenantGroup = group,
            Name = name,
            Slug = slug,
            IsActive = true,
            CreatedAtUtc = now
        };

        dbContext.Tenants.Add(tenant);

        if (!string.IsNullOrWhiteSpace(command.InitialAdminEmail))
        {
            var adminEmail = ValidateAndNormalizeEmail(command.InitialAdminEmail);
            ValidatePassword(command.InitialAdminPassword ?? string.Empty);
            var adminFullName = string.IsNullOrWhiteSpace(command.InitialAdminFullName)
                ? $"{name} Admin"
                : command.InitialAdminFullName.Trim();

            dbContext.Users.Add(new UserEntity
            {
                Id = Guid.NewGuid(),
                TenantId = tenant.Id,
                Tenant = tenant,
                Email = adminEmail,
                NormalizedEmail = adminEmail,
                FullName = adminFullName,
                PasswordHash = passwordHasher.HashPassword(command.InitialAdminPassword!),
                Role = B2BRoles.Admin,
                AuthProvider = "Local",
                IsActive = true,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
        }

        await dbContext.SaveChangesAsync(ct);
        return MapTenant(tenant);
    }

    public async Task<IReadOnlyList<UserProfileDto>> GetTenantUsersAsync(
        string? role = null,
        string? search = null,
        bool allTenants = false,
        bool allGroupTenants = false,
        CancellationToken ct = default)
    {
        if (allTenants && !tenantContext.IsSuperAdmin)
        {
            throw new TenantAccessDeniedException("Only a SuperAdmin can list users across all tenants.");
        }

        if (allGroupTenants && !tenantContext.IsSuperAdmin && !tenantContext.IsGroupAdmin)
        {
            throw new TenantAccessDeniedException("Only a GroupAdmin or SuperAdmin can list users across all tenants in a TenantGroup.");
        }

        IQueryable<UserEntity> query = dbContext.Users
            .AsNoTracking()
            .Include(u => u.Tenant)
            .ThenInclude(t => t.TenantGroup);

        if (allGroupTenants && !allTenants)
        {
            if (!tenantContext.TenantGroupId.HasValue)
            {
                return [];
            }

            var activeGroupId = tenantContext.TenantGroupId.Value;
            query = query.Where(u => u.Tenant.TenantGroupId == activeGroupId);
        }
        else if (!allTenants)
        {
            var activeTenantId = tenantContext.TenantId;
            query = query.Where(u => u.TenantId == activeTenantId);
        }

        if (!string.IsNullOrWhiteSpace(role))
        {
            var normalizedRole = role.Trim().ToLowerInvariant();
            query = query.Where(u => u.Role.ToLower() == normalizedRole);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            query = query.Where(u =>
                u.Email.ToLower().Contains(term) ||
                u.FullName.ToLower().Contains(term));
        }

        var users = await query.OrderBy(u => u.Email).ToListAsync(ct);
        return users.Select(u => MapUserProfile(u, u.Tenant)).ToList();
    }

    public async Task<UserProfileDto?> GetTenantUserByIdAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await dbContext.Users
            .AsNoTracking()
            .Include(u => u.Tenant)
            .ThenInclude(t => t.TenantGroup)
            .FirstOrDefaultAsync(u => u.Id == userId, ct);

        if (user is null)
        {
            return null;
        }

        if (user.TenantId != tenantContext.TenantId)
        {
            throw new TenantAccessDeniedException($"Access to user {userId} outside your tenant scope is forbidden.");
        }

        return MapUserProfile(user, user.Tenant);
    }

    public async Task<UserProfileDto?> GetCurrentUserAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await dbContext.Users
            .AsNoTracking()
            .Include(u => u.Tenant)
            .ThenInclude(t => t.TenantGroup)
            .FirstOrDefaultAsync(u => u.Id == userId, ct);

        return user is null ? null : MapUserProfile(user, user.Tenant);
    }

    public async Task<UserProfileDto> CreateTenantUserAsync(CreateTenantUserCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var email = ValidateAndNormalizeEmail(command.Email);
        ValidatePassword(command.Password);
        var fullName = ValidateFullName(command.FullName);
        var normalizedRole = ValidateAssignableRole(command.Role);

        var activeTenantId = tenantContext.TenantId;
        var tenant = await dbContext.Tenants
            .Include(t => t.TenantGroup)
            .FirstOrDefaultAsync(t => t.Id == activeTenantId, ct);
        if (tenant is null || !tenant.IsActive)
        {
            throw new AuthDomainException("TENANT_NOT_FOUND", $"Active tenant {activeTenantId} was not found.");
        }

        var exists = await dbContext.Users.AnyAsync(u => u.TenantId == tenant.Id && u.NormalizedEmail == email, ct);
        if (exists)
        {
            throw new AuthDomainException(
                "EMAIL_ALREADY_EXISTS",
                $"A user with email '{email}' already exists in tenant '{tenant.Slug}'.");
        }

        var now = DateTime.UtcNow;
        var user = new UserEntity
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            Tenant = tenant,
            Email = email,
            NormalizedEmail = email,
            FullName = fullName,
            PasswordHash = passwordHasher.HashPassword(command.Password),
            Role = normalizedRole,
            AuthProvider = "Local",
            CustomerId = command.CustomerId,
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        dbContext.Users.Add(user);
        await dbContext.SaveChangesAsync(ct);
        return MapUserProfile(user, tenant);
    }

    public async Task<UserProfileDto> UpdateTenantUserRoleAsync(UpdateTenantUserRoleCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var normalizedRole = ValidateAssignableRole(command.Role);
        var activeTenantId = tenantContext.TenantId;

        var user = await dbContext.Users
            .Include(u => u.Tenant)
            .ThenInclude(t => t.TenantGroup)
            .FirstOrDefaultAsync(u => u.Id == command.UserId, ct);

        if (user is null)
        {
            throw new AuthDomainException("USER_NOT_FOUND", $"User {command.UserId} was not found in the active tenant.");
        }

        if (user.TenantId != activeTenantId)
        {
            throw new TenantAccessDeniedException($"Modifying user {command.UserId} outside your tenant scope is forbidden.");
        }

        user.Role = normalizedRole;
        if (command.IsActive.HasValue)
        {
            user.IsActive = command.IsActive.Value;
        }

        if (command.CustomerId.HasValue)
        {
            user.CustomerId = command.CustomerId.Value;
        }

        user.UpdatedAtUtc = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(ct);
        return MapUserProfile(user, user.Tenant);
    }

    public async Task LinkCustomerToUserAsync(Guid tenantId, string email, Guid customerId, CancellationToken ct = default)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var user = await dbContext.Users
            .FirstOrDefaultAsync(u => u.TenantId == tenantId && u.NormalizedEmail == normalized, ct);

        if (user is not null && user.CustomerId != customerId)
        {
            user.CustomerId = customerId;
            user.UpdatedAtUtc = DateTime.UtcNow;
            await dbContext.SaveChangesAsync(ct);
        }
    }

    private async Task<TenantGroupEntity> ResolveTargetGroupForTenantCreateAsync(Guid? requestedGroupId, CancellationToken ct)
    {
        Guid targetGroupId;
        if (tenantContext.IsAuthenticated && !tenantContext.IsSuperAdmin)
        {
            var callerGroupId = tenantContext.TenantGroupId
                ?? throw new TenantAccessDeniedException("Caller does not belong to a TenantGroup.");

            if (requestedGroupId.HasValue && requestedGroupId.Value != Guid.Empty && requestedGroupId.Value != callerGroupId)
            {
                throw new TenantAccessDeniedException("GroupAdmin can only create child tenants inside their own TenantGroup.");
            }

            targetGroupId = callerGroupId;
        }
        else if (requestedGroupId.HasValue && requestedGroupId.Value != Guid.Empty)
        {
            targetGroupId = requestedGroupId.Value;
        }
        else
        {
            targetGroupId = TenantDefaults.DefaultTenantGroupId;
        }

        var group = await dbContext.TenantGroups.FirstOrDefaultAsync(g => g.Id == targetGroupId, ct);
        if (group is null)
        {
            throw new AuthDomainException("TENANT_GROUP_NOT_FOUND", $"TenantGroup {targetGroupId} was not found.");
        }

        return group;
    }

    private async Task<TenantEntity> ResolveActiveTenantAsync(Guid? tenantId, string? tenantSlug, CancellationToken ct)
    {
        IQueryable<TenantEntity> query = dbContext.Tenants.Include(t => t.TenantGroup);
        TenantEntity? tenant;
        if (tenantId.HasValue && tenantId.Value != Guid.Empty)
        {
            tenant = await query.FirstOrDefaultAsync(t => t.Id == tenantId.Value, ct);
        }
        else if (!string.IsNullOrWhiteSpace(tenantSlug))
        {
            var slug = tenantSlug.Trim().ToLowerInvariant();
            tenant = await query.FirstOrDefaultAsync(t => t.Slug == slug, ct);
        }
        else
        {
            tenant = await query.FirstOrDefaultAsync(t => t.Id == TenantDefaults.DefaultTenantId, ct);
        }

        if (tenant is null)
        {
            throw new AuthDomainException("TENANT_NOT_FOUND", "The requested tenant workspace was not found.");
        }

        if (!tenant.IsActive || !tenant.TenantGroup.IsActive)
        {
            throw new AuthDomainException("TENANT_INACTIVE", $"Tenant workspace '{tenant.Slug}' is inactive.");
        }

        return tenant;
    }

    private async Task<AuthTokenResponseDto> IssueTokenPairAsync(
        UserEntity user,
        TenantEntity tenant,
        CancellationToken ct)
    {
        var (accessToken, expiresAtUtc) = jwtTokenService.GenerateAccessToken(user, tenant);
        var (rawRefreshToken, refreshHash, refreshExpiresAtUtc) = jwtTokenService.GenerateRefreshToken();

        dbContext.RefreshTokens.Add(new RefreshTokenEntity
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            UserId = user.Id,
            TokenHash = refreshHash,
            ExpiresAtUtc = refreshExpiresAtUtc,
            CreatedAtUtc = DateTime.UtcNow
        });

        await dbContext.SaveChangesAsync(ct);

        return new AuthTokenResponseDto(
            AccessToken: accessToken,
            RefreshToken: rawRefreshToken,
            TokenType: "Bearer",
            ExpiresAtUtc: expiresAtUtc,
            User: MapUserProfile(user, tenant));
    }

    private string ValidateAssignableRole(string role)
    {
        if (!B2BRoles.IsValid(role))
        {
            throw new AuthDomainException(
                "INVALID_ROLE",
                $"Unsupported role '{role}'. Allowed roles: {string.Join(", ", B2BRoles.All)}.");
        }

        var normalized = B2BRoles.Normalize(role);
        if (tenantContext.IsAuthenticated)
        {
            if (string.Equals(normalized, B2BRoles.SuperAdmin, StringComparison.Ordinal) && !tenantContext.IsSuperAdmin)
            {
                throw new AuthDomainException(
                    "FORBIDDEN_ROLE_ASSIGNMENT",
                    "Only a SuperAdmin can assign the SuperAdmin role.");
            }

            if (string.Equals(normalized, B2BRoles.GroupAdmin, StringComparison.Ordinal) &&
                !tenantContext.IsSuperAdmin &&
                !tenantContext.IsGroupAdmin)
            {
                throw new AuthDomainException(
                    "FORBIDDEN_ROLE_ASSIGNMENT",
                    "Only a SuperAdmin or GroupAdmin can assign the GroupAdmin role.");
            }
        }

        return normalized;
    }

    private static string ValidateAndNormalizeEmail(string? rawEmail)
    {
        var trimmed = rawEmail?.Trim().ToLowerInvariant() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed) || !BasicEmailRegex.IsMatch(trimmed))
        {
            throw new AuthDomainException("INVALID_EMAIL", "A valid email address is required.");
        }

        return trimmed;
    }

    private static void ValidatePassword(string? password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 8)
        {
            throw new AuthDomainException(
                "WEAK_PASSWORD",
                "Password must be at least 8 characters long.");
        }
    }

    private static string ValidateFullName(string? fullName)
    {
        var trimmed = fullName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new AuthDomainException("INVALID_USER_DATA", "Full name is required.");
        }

        return trimmed;
    }

    private static string NormalizeAndValidateSlug(string? rawSlug, string errorCode)
    {
        var slug = rawSlug?.Trim().ToLowerInvariant() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(slug) || !SlugRegex.IsMatch(slug))
        {
            throw new AuthDomainException(
                errorCode,
                "Slug must contain only lowercase letters, numbers, and hyphens (e.g., 'acme-industrial').");
        }

        return slug;
    }

    private static TenantGroupDto MapTenantGroup(TenantGroupEntity g) =>
        new(g.Id, g.Name, g.Slug, g.Description, g.IsActive, g.Tenants.Count, g.CreatedAtUtc);

    private static TenantDto MapTenant(TenantEntity t) =>
        new(
            t.Id,
            t.Name,
            t.Slug,
            t.IsActive,
            t.CreatedAtUtc,
            t.TenantGroupId,
            t.TenantGroup?.Slug ?? string.Empty,
            t.TenantGroup?.Name ?? string.Empty);

    private static UserProfileDto MapUserProfile(UserEntity u, TenantEntity t) =>
        new(
            Id: u.Id,
            TenantId: u.TenantId,
            TenantSlug: t.Slug,
            TenantName: t.Name,
            Email: u.Email,
            FullName: u.FullName,
            Role: u.Role,
            AuthProvider: u.AuthProvider,
            CustomerId: u.CustomerId,
            IsActive: u.IsActive,
            CreatedAtUtc: u.CreatedAtUtc,
            LastLoginAtUtc: u.LastLoginAtUtc,
            TenantGroupId: t.TenantGroupId,
            TenantGroupSlug: t.TenantGroup?.Slug);
}
