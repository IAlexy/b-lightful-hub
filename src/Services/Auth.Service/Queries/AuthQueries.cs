namespace Auth.Service;

using B2B.BuildingBlocks.Cqrs;

public sealed record GetPublicTenantsQuery : IQuery<IReadOnlyList<PublicTenantDto>>;

public sealed record GetTenantGroupsQuery : IQuery<IReadOnlyList<TenantGroupDto>>;

public sealed record GetTenantsQuery(Guid? TenantGroupId = null) : IQuery<IReadOnlyList<TenantDto>>;

public sealed record GetTenantUsersQuery(
    string? Role = null,
    string? Search = null,
    bool AllTenants = false,
    bool AllGroupTenants = false) : IQuery<IReadOnlyList<UserProfileDto>>;

public sealed record GetTenantUserByIdQuery(Guid UserId) : IQuery<UserProfileDto?>;

public sealed record GetCurrentUserQuery(Guid UserId) : IQuery<UserProfileDto?>;
