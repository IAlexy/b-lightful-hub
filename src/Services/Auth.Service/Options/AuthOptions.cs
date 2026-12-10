namespace Auth.Service.Options;

public sealed class JwtAuthOptions
{
    public const string SectionName = "Auth:Jwt";

    /// <summary>
    /// HMAC-SHA256 signing secret (at least 32 characters). Configure via Auth__Jwt__SigningKey in production.
    /// </summary>
    public string SigningKey { get; set; } = "BLightfulHub-Dev-SigningKey-Change-In-Production-2026!";

    public string Issuer { get; set; } = "B-Lightful-Hub";
    public string Audience { get; set; } = "B-Lightful-Hub-Clients";
    public int AccessTokenMinutes { get; set; } = 60;
    public int RefreshTokenDays { get; set; } = 14;
}

public sealed class GoogleAuthOptions
{
    public const string SectionName = "Auth:Google";

    /// <summary>
    /// OAuth 2.0 Web Client ID from Google Cloud Console (Auth__Google__ClientId).
    /// When set, incoming Google ID tokens must match this audience.
    /// </summary>
    public string? ClientId { get; set; }

    /// <summary>
    /// Enables deterministic dev-google:&lt;email&gt;[|&lt;fullName&gt;[|&lt;sub&gt;]] tokens in Development/Test environments
    /// so /dev-ui and Playwright E2E can exercise Google Sign-In without live Google OAuth secrets.
    /// Disabled by default outside Development.
    /// </summary>
    public bool AllowDevTokens { get; set; }

    /// <summary>
    /// Google OIDC tokeninfo endpoint used to validate production Google ID tokens.
    /// </summary>
    public string TokenInfoEndpoint { get; set; } = "https://oauth2.googleapis.com/tokeninfo";
}
