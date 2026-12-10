namespace Auth.Service.Services;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Auth.Service.Options;

public interface IGoogleTokenValidator
{
    Task<GoogleUserInfo> ValidateIdTokenAsync(string idToken, CancellationToken ct = default);
}

/// <summary>
/// Validates Google OIDC ID tokens via Google's tokeninfo endpoint in production.
/// When <see cref="GoogleAuthOptions.AllowDevTokens"/> is enabled (Development / CI E2E),
/// also supports deterministic "dev-google:&lt;email&gt;[|&lt;fullName&gt;[|&lt;sub&gt;]]" tokens so
/// users and automated tests can verify the complete Google Sign-In flow without live Google OAuth secrets.
/// </summary>
public sealed class GoogleOidcTokenValidator(
    GoogleAuthOptions options,
    HttpClient? httpClient = null) : IGoogleTokenValidator
{
    private const string DevTokenPrefix = "dev-google:";

    private static readonly Regex BasicEmailRegex = new(
        @"^[^@\s]+@[^@\s]+\.[^@\s]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private readonly HttpClient _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

    public async Task<GoogleUserInfo> ValidateIdTokenAsync(string idToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idToken))
        {
            throw new AuthDomainException("INVALID_GOOGLE_TOKEN", "Google ID token is required.");
        }

        var trimmed = idToken.Trim();
        if (trimmed.StartsWith(DevTokenPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return ValidateDevToken(trimmed);
        }

        return await ValidateWithGoogleEndpointAsync(trimmed, ct);
    }

    private GoogleUserInfo ValidateDevToken(string token)
    {
        if (!options.AllowDevTokens)
        {
            throw new AuthDomainException(
                "DEV_GOOGLE_TOKENS_DISABLED",
                "Development Google tokens are disabled in this environment.");
        }

        var payload = token[DevTokenPrefix.Length..].Trim();
        var segments = payload.Split('|', StringSplitOptions.TrimEntries);
        var email = segments.Length > 0 ? segments[0].ToLowerInvariant() : string.Empty;

        if (!BasicEmailRegex.IsMatch(email))
        {
            throw new AuthDomainException(
                "INVALID_GOOGLE_TOKEN",
                "Development Google token must contain a valid email address (format: dev-google:<email>[|<fullName>]).");
        }

        var fullName = segments.Length > 1 && !string.IsNullOrWhiteSpace(segments[1])
            ? segments[1]
            : DeriveDisplayNameFromEmail(email);

        var subject = segments.Length > 2 && !string.IsNullOrWhiteSpace(segments[2])
            ? segments[2]
            : $"google-dev-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email)))[..16].ToLowerInvariant()}";

        return new GoogleUserInfo(
            Subject: subject,
            Email: email,
            FullName: fullName,
            EmailVerified: true);
    }

    private async Task<GoogleUserInfo> ValidateWithGoogleEndpointAsync(string idToken, CancellationToken ct)
    {
        var requestUri = $"{options.TokenInfoEndpoint.TrimEnd('/')}?id_token={Uri.EscapeDataString(idToken)}";

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.GetAsync(requestUri, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new AuthDomainException(
                "GOOGLE_AUTH_UNAVAILABLE",
                $"Unable to reach Google token validation endpoint: {ex.Message}");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new AuthDomainException(
                "INVALID_GOOGLE_TOKEN",
                "Google rejected the provided ID token.");
        }

        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = document.RootElement;

        var audience = TryReadString(root, "aud");
        if (!string.IsNullOrWhiteSpace(options.ClientId) &&
            !string.Equals(audience, options.ClientId, StringComparison.Ordinal))
        {
            throw new AuthDomainException(
                "GOOGLE_AUDIENCE_MISMATCH",
                "Google ID token audience does not match the configured Google ClientId.");
        }

        var issuer = TryReadString(root, "iss");
        if (!string.IsNullOrWhiteSpace(issuer) &&
            !string.Equals(issuer, "https://accounts.google.com", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(issuer, "accounts.google.com", StringComparison.OrdinalIgnoreCase))
        {
            throw new AuthDomainException("INVALID_GOOGLE_TOKEN", "Google ID token issuer is invalid.");
        }

        var expRaw = TryReadString(root, "exp");
        if (long.TryParse(expRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var expUnix))
        {
            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(expUnix);
            if (expiresAt <= DateTimeOffset.UtcNow)
            {
                throw new AuthDomainException("GOOGLE_TOKEN_EXPIRED", "Google ID token has expired.");
            }
        }

        var emailVerifiedRaw = TryReadString(root, "email_verified");
        var emailVerified = string.Equals(emailVerifiedRaw, "true", StringComparison.OrdinalIgnoreCase);
        if (!emailVerified)
        {
            throw new AuthDomainException("GOOGLE_EMAIL_UNVERIFIED", "Google account email must be verified.");
        }

        var subject = TryReadString(root, "sub");
        var email = TryReadString(root, "email")?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(email) || !BasicEmailRegex.IsMatch(email))
        {
            throw new AuthDomainException("INVALID_GOOGLE_TOKEN", "Google ID token is missing required subject or email claims.");
        }

        var name = TryReadString(root, "name");
        var fullName = string.IsNullOrWhiteSpace(name) ? DeriveDisplayNameFromEmail(email) : name.Trim();

        return new GoogleUserInfo(
            Subject: subject,
            Email: email,
            FullName: fullName,
            EmailVerified: true);
    }

    private static string? TryReadString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var el))
        {
            return null;
        }

        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static string DeriveDisplayNameFromEmail(string email)
    {
        var localPart = email.Split('@')[0];
        var words = localPart
            .Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + (w.Length > 1 ? w[1..] : string.Empty));
        var display = string.Join(' ', words);
        return string.IsNullOrWhiteSpace(display) ? email : display;
    }
}
