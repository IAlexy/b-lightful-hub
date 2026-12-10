namespace Auth.Service;

using B2B.BuildingBlocks.Cqrs;

public sealed record RegisterUserCommand(
    string Email,
    string Password,
    string FullName,
    string? TenantSlug = null,
    Guid? TenantId = null) : ICommand<AuthTokenResponseDto>;

public sealed record LoginUserCommand(
    string Email,
    string Password,
    string? TenantSlug = null,
    Guid? TenantId = null) : ICommand<AuthTokenResponseDto>;

public sealed record GoogleAuthCommand(
    string IdToken,
    string? TenantSlug = null,
    Guid? TenantId = null,
    string? FullName = null) : ICommand<AuthTokenResponseDto>;

public sealed record RefreshAccessTokenCommand(
    string RefreshToken) : ICommand<AuthTokenResponseDto>;

public sealed record LogoutUserCommand(
    string RefreshToken) : ICommand<bool>;

public sealed record CreateTenantGroupCommand(
    string Name,
    string Slug,
    string? Description = null) : ICommand<TenantGroupDto>;

public sealed record CreateTenantCommand(
    string Name,
    string Slug,
    string? InitialAdminEmail = null,
    string? InitialAdminPassword = null,
    string? InitialAdminFullName = null,
    Guid? TenantGroupId = null) : ICommand<TenantDto>;

public sealed record CreateTenantUserCommand(
    string Email,
    string Password,
    string FullName,
    string Role,
    Guid? CustomerId = null) : ICommand<UserProfileDto>;

public sealed record UpdateTenantUserRoleCommand(
    Guid UserId,
    string Role,
    bool? IsActive = null,
    Guid? CustomerId = null) : ICommand<UserProfileDto>;
