namespace Auth.Service;

public sealed class AuthDomainException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed record TenantGroupDto(
    Guid Id,
    string Name,
    string Slug,
    string? Description,
    bool IsActive,
    int TenantCount,
    DateTime CreatedAtUtc);

public sealed record TenantDto(
    Guid Id,
    string Name,
    string Slug,
    bool IsActive,
    DateTime CreatedAtUtc,
    Guid TenantGroupId = default,
    string TenantGroupSlug = "",
    string TenantGroupName = "");

public sealed record PublicTenantDto(
    Guid Id,
    string Name,
    string Slug,
    Guid TenantGroupId = default,
    string TenantGroupSlug = "");

public sealed record UserProfileDto(
    Guid Id,
    Guid TenantId,
    string TenantSlug,
    string TenantName,
    string Email,
    string FullName,
    string Role,
    string AuthProvider,
    Guid? CustomerId,
    bool IsActive,
    DateTime CreatedAtUtc,
    DateTime? LastLoginAtUtc,
    Guid? TenantGroupId = null,
    string? TenantGroupSlug = null);

public sealed record AuthTokenResponseDto(
    string AccessToken,
    string RefreshToken,
    string TokenType,
    DateTime ExpiresAtUtc,
    UserProfileDto User);

public sealed record GoogleUserInfo(
    string Subject,
    string Email,
    string FullName,
    bool EmailVerified);
