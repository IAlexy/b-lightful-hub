namespace Auth.Service.Handlers;

using Auth.Service.Services;
using B2B.BuildingBlocks.Cqrs;

public sealed class RegisterUserCommandHandler(IAuthService authService)
    : ICommandHandler<RegisterUserCommand, AuthTokenResponseDto>
{
    public Task<AuthTokenResponseDto> HandleAsync(RegisterUserCommand command, CancellationToken ct = default) =>
        authService.RegisterAsync(command, ct);
}

public sealed class LoginUserCommandHandler(IAuthService authService)
    : ICommandHandler<LoginUserCommand, AuthTokenResponseDto>
{
    public Task<AuthTokenResponseDto> HandleAsync(LoginUserCommand command, CancellationToken ct = default) =>
        authService.LoginAsync(command, ct);
}

public sealed class GoogleAuthCommandHandler(IAuthService authService)
    : ICommandHandler<GoogleAuthCommand, AuthTokenResponseDto>
{
    public Task<AuthTokenResponseDto> HandleAsync(GoogleAuthCommand command, CancellationToken ct = default) =>
        authService.AuthenticateWithGoogleAsync(command, ct);
}

public sealed class RefreshAccessTokenCommandHandler(IAuthService authService)
    : ICommandHandler<RefreshAccessTokenCommand, AuthTokenResponseDto>
{
    public Task<AuthTokenResponseDto> HandleAsync(RefreshAccessTokenCommand command, CancellationToken ct = default) =>
        authService.RefreshAccessTokenAsync(command.RefreshToken, ct);
}

public sealed class LogoutUserCommandHandler(IAuthService authService)
    : ICommandHandler<LogoutUserCommand, bool>
{
    public Task<bool> HandleAsync(LogoutUserCommand command, CancellationToken ct = default) =>
        authService.LogoutAsync(command.RefreshToken, ct);
}

public sealed class CreateTenantGroupCommandHandler(IAuthService authService)
    : ICommandHandler<CreateTenantGroupCommand, TenantGroupDto>
{
    public Task<TenantGroupDto> HandleAsync(CreateTenantGroupCommand command, CancellationToken ct = default) =>
        authService.CreateTenantGroupAsync(command, ct);
}

public sealed class CreateTenantCommandHandler(IAuthService authService)
    : ICommandHandler<CreateTenantCommand, TenantDto>
{
    public Task<TenantDto> HandleAsync(CreateTenantCommand command, CancellationToken ct = default) =>
        authService.CreateTenantAsync(command, ct);
}

public sealed class CreateTenantUserCommandHandler(IAuthService authService)
    : ICommandHandler<CreateTenantUserCommand, UserProfileDto>
{
    public Task<UserProfileDto> HandleAsync(CreateTenantUserCommand command, CancellationToken ct = default) =>
        authService.CreateTenantUserAsync(command, ct);
}

public sealed class UpdateTenantUserRoleCommandHandler(IAuthService authService)
    : ICommandHandler<UpdateTenantUserRoleCommand, UserProfileDto>
{
    public Task<UserProfileDto> HandleAsync(UpdateTenantUserRoleCommand command, CancellationToken ct = default) =>
        authService.UpdateTenantUserRoleAsync(command, ct);
}

public sealed class GetPublicTenantsQueryHandler(IAuthService authService)
    : IQueryHandler<GetPublicTenantsQuery, IReadOnlyList<PublicTenantDto>>
{
    public Task<IReadOnlyList<PublicTenantDto>> HandleAsync(GetPublicTenantsQuery query, CancellationToken ct = default) =>
        authService.GetPublicTenantsAsync(ct);
}

public sealed class GetTenantGroupsQueryHandler(IAuthService authService)
    : IQueryHandler<GetTenantGroupsQuery, IReadOnlyList<TenantGroupDto>>
{
    public Task<IReadOnlyList<TenantGroupDto>> HandleAsync(GetTenantGroupsQuery query, CancellationToken ct = default) =>
        authService.GetTenantGroupsAsync(ct);
}

public sealed class GetTenantsQueryHandler(IAuthService authService)
    : IQueryHandler<GetTenantsQuery, IReadOnlyList<TenantDto>>
{
    public Task<IReadOnlyList<TenantDto>> HandleAsync(GetTenantsQuery query, CancellationToken ct = default) =>
        authService.GetTenantsAsync(query.TenantGroupId, ct);
}

public sealed class GetTenantUsersQueryHandler(IAuthService authService)
    : IQueryHandler<GetTenantUsersQuery, IReadOnlyList<UserProfileDto>>
{
    public Task<IReadOnlyList<UserProfileDto>> HandleAsync(GetTenantUsersQuery query, CancellationToken ct = default) =>
        authService.GetTenantUsersAsync(query.Role, query.Search, query.AllTenants, query.AllGroupTenants, ct);
}

public sealed class GetTenantUserByIdQueryHandler(IAuthService authService)
    : IQueryHandler<GetTenantUserByIdQuery, UserProfileDto?>
{
    public Task<UserProfileDto?> HandleAsync(GetTenantUserByIdQuery query, CancellationToken ct = default) =>
        authService.GetTenantUserByIdAsync(query.UserId, ct);
}

public sealed class GetCurrentUserQueryHandler(IAuthService authService)
    : IQueryHandler<GetCurrentUserQuery, UserProfileDto?>
{
    public Task<UserProfileDto?> HandleAsync(GetCurrentUserQuery query, CancellationToken ct = default) =>
        authService.GetCurrentUserAsync(query.UserId, ct);
}
