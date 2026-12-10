namespace B2B.Tests;

using System.Net.Http.Headers;
using System.Net.Http.Json;
using Auth.Service;

internal static class TestAuthHelper
{
    public static async Task<AuthTokenResponseDto> AuthenticateAsync(
        this HttpClient client,
        string email,
        string password,
        string? tenantSlug = "b-lightful-default")
    {
        var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginUserCommand(email, password, tenantSlug));
        response.EnsureSuccessStatusCode();

        var tokens = await response.Content.ReadFromJsonAsync<AuthTokenResponseDto>();
        Assert.NotNull(tokens);

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", tokens.AccessToken);

        return tokens;
    }

    public static Task<AuthTokenResponseDto> AuthenticateAsDefaultAdminAsync(this HttpClient client) =>
        client.AuthenticateAsync("admin@b-lightful.io", "Admin123!", "b-lightful-default");

    public static Task<AuthTokenResponseDto> AuthenticateAsSuperAdminAsync(this HttpClient client) =>
        client.AuthenticateAsync("superadmin@b-lightful.io", "SuperAdmin123!", "b-lightful-default");

    public static Task<AuthTokenResponseDto> AuthenticateAsGroupAdminAsync(this HttpClient client) =>
        client.AuthenticateAsync("groupadmin@b-lightful.io", "GroupAdmin123!", "b-lightful-default");

    public static Task<AuthTokenResponseDto> AuthenticateAsHeliosAdminAsync(this HttpClient client) =>
        client.AuthenticateAsync("admin@helios-buyer.fr", "Admin123!", "helios-buyer");

    public static Task<AuthTokenResponseDto> AuthenticateAsHeliosBuyerAsync(this HttpClient client) =>
        client.AuthenticateAsync("buyer@helios-buyer.fr", "Customer123!", "helios-buyer");

    public static Task<AuthTokenResponseDto> AuthenticateAsSupplierAsync(this HttpClient client) =>
        client.AuthenticateAsync("supplier@b-lightful.io", "Supplier123!", "b-lightful-default");

    public static Task<AuthTokenResponseDto> AuthenticateAsCustomerAsync(this HttpClient client) =>
        client.AuthenticateAsync("procurement@alpine-cloud.fr", "Customer123!", "b-lightful-default");

    public static Task<AuthTokenResponseDto> AuthenticateAsAcmeAdminAsync(this HttpClient client) =>
        client.AuthenticateAsync("admin@acme-industrial.io", "Admin123!", "acme-industrial");
}
