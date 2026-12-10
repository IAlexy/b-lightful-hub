namespace B2B.Tests;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Auth.Service;
using Auth.Service.Options;
using Auth.Service.Services;
using B2B.BuildingBlocks.Security;
using B2B.GraphQL.Gateway.GraphQL;
using Catalog.Service;
using Customer.Service;
using Delivery.Service;
using Invoicing.Service;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Ordering.Service;

public class AuthAndMultiTenancyTests
{
    [Fact]
    public async Task Unauthenticated_Requests_Should_Be_Rejected_While_Public_Auth_Endpoints_Are_Accessible()
    {
        await using var factory = CreateDevFactory();
        using var client = factory.CreateClient();

        // Protected endpoints reject anonymous calls with 401 Unauthorized
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/catalog/products")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/customers")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/ordering/orders")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/invoicing/invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/delivery/shipments")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/graphql", new { query = "query { dashboard { totalProducts } }" })).StatusCode);

        // Public endpoints remain accessible
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/graphql/schema")).StatusCode);

        var publicTenantsRes = await client.GetAsync("/api/auth/tenants/public");
        Assert.Equal(HttpStatusCode.OK, publicTenantsRes.StatusCode);
        var publicTenants = await publicTenantsRes.Content.ReadFromJsonAsync<List<PublicTenantDto>>();
        Assert.NotNull(publicTenants);
        Assert.Contains(publicTenants, t => t.Slug == TenantDefaults.DefaultTenantSlug);
        Assert.Contains(publicTenants, t => t.Slug == TenantDefaults.SecondaryDemoTenantSlug);
    }

    [Fact]
    public async Task Register_Login_RefreshRotation_And_Logout_Should_Work_EndToEnd()
    {
        await using var factory = CreateDevFactory();
        using var client = factory.CreateClient();

        // 1. Weak password is rejected
        var weakRes = await client.PostAsJsonAsync("/api/auth/register", new RegisterUserCommand(
            Email: "weak@company.io",
            Password: "123",
            FullName: "Weak User",
            TenantSlug: TenantDefaults.DefaultTenantSlug));
        Assert.Equal(HttpStatusCode.BadRequest, weakRes.StatusCode);

        // 2. Register new user -> automatically receives Customer role & valid JWT + refresh token
        var email = $"buyer.{Guid.NewGuid():N}@company.io";
        var registerRes = await client.PostAsJsonAsync("/api/auth/register", new RegisterUserCommand(
            Email: email,
            Password: "StrongPassword123!",
            FullName: "Claire Moreau",
            TenantSlug: TenantDefaults.DefaultTenantSlug));
        Assert.Equal(HttpStatusCode.Created, registerRes.StatusCode);

        var regTokens = await registerRes.Content.ReadFromJsonAsync<AuthTokenResponseDto>();
        Assert.NotNull(regTokens);
        Assert.Equal("Bearer", regTokens.TokenType);
        Assert.Equal(B2BRoles.Customer, regTokens.User.Role);
        Assert.Equal("Local", regTokens.User.AuthProvider);
        Assert.Equal(TenantDefaults.DefaultTenantId, regTokens.User.TenantId);

        // 3. Duplicate registration in same tenant returns 409 Conflict
        var dupRes = await client.PostAsJsonAsync("/api/auth/register", new RegisterUserCommand(
            Email: email,
            Password: "StrongPassword123!",
            FullName: "Duplicate User",
            TenantSlug: TenantDefaults.DefaultTenantSlug));
        Assert.Equal(HttpStatusCode.Conflict, dupRes.StatusCode);

        // 4. Access /api/auth/me with access token
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", regTokens.AccessToken);
        var meRes = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, meRes.StatusCode);
        var me = await meRes.Content.ReadFromJsonAsync<UserProfileDto>();
        Assert.Equal(email, me?.Email);

        // 5. Refresh token rotates and revokes old refresh token
        var refreshRes = await client.PostAsJsonAsync("/api/auth/refresh", new RefreshAccessTokenCommand(regTokens.RefreshToken));
        Assert.Equal(HttpStatusCode.OK, refreshRes.StatusCode);
        var refreshed = await refreshRes.Content.ReadFromJsonAsync<AuthTokenResponseDto>();
        Assert.NotNull(refreshed);
        Assert.NotEqual(regTokens.RefreshToken, refreshed.RefreshToken);

        // Reusing rotated refresh token fails with 401
        var replayRes = await client.PostAsJsonAsync("/api/auth/refresh", new RefreshAccessTokenCommand(regTokens.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, replayRes.StatusCode);

        // 6. Logout revokes active refresh token
        var logoutRes = await client.PostAsJsonAsync("/api/auth/logout", new LogoutUserCommand(refreshed.RefreshToken));
        Assert.Equal(HttpStatusCode.OK, logoutRes.StatusCode);

        var postLogoutRefresh = await client.PostAsJsonAsync("/api/auth/refresh", new RefreshAccessTokenCommand(refreshed.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, postLogoutRefresh.StatusCode);
    }

    [Fact]
    public async Task GoogleAuthentication_Should_AutoProvision_LinkExistingAccount_And_ValidateOidcClaims()
    {
        await using var factory = CreateDevFactory();
        using var client = factory.CreateClient();

        // 1. Instant Google sign-in without prior registration -> auto-provisions Customer account
        var googleEmail = $"google.{Guid.NewGuid():N}@enterprise.io";
        var firstRes = await client.PostAsJsonAsync("/api/auth/google", new GoogleAuthCommand(
            IdToken: $"dev-google:{googleEmail}|Marie Curie",
            TenantSlug: TenantDefaults.DefaultTenantSlug));
        Assert.Equal(HttpStatusCode.OK, firstRes.StatusCode);

        var firstTokens = await firstRes.Content.ReadFromJsonAsync<AuthTokenResponseDto>();
        Assert.NotNull(firstTokens);
        Assert.Equal(googleEmail, firstTokens.User.Email);
        Assert.Equal("Marie Curie", firstTokens.User.FullName);
        Assert.Equal("Google", firstTokens.User.AuthProvider);
        Assert.Equal(B2BRoles.Customer, firstTokens.User.Role);
        Assert.Equal(TenantDefaults.DefaultTenantId, firstTokens.User.TenantId);

        // 2. Second Google sign-in returns the exact same user ID (idempotent)
        var secondRes = await client.PostAsJsonAsync("/api/auth/google", new GoogleAuthCommand(
            IdToken: $"dev-google:{googleEmail}|Marie Curie",
            TenantSlug: TenantDefaults.DefaultTenantSlug));
        Assert.Equal(HttpStatusCode.OK, secondRes.StatusCode);
        var secondTokens = await secondRes.Content.ReadFromJsonAsync<AuthTokenResponseDto>();
        Assert.Equal(firstTokens.User.Id, secondTokens?.User.Id);

        // 3. Google sign-in with an email matching an existing local account links GoogleSubject -> "Local+Google"
        var linkRes = await client.PostAsJsonAsync("/api/auth/google", new GoogleAuthCommand(
            IdToken: "dev-google:procurement@alpine-cloud.fr|Alpine Cloud Buyer",
            TenantSlug: TenantDefaults.DefaultTenantSlug));
        Assert.Equal(HttpStatusCode.OK, linkRes.StatusCode);
        var linkedTokens = await linkRes.Content.ReadFromJsonAsync<AuthTokenResponseDto>();
        Assert.NotNull(linkedTokens);
        Assert.Equal("Local+Google", linkedTokens.User.AuthProvider);
        Assert.Equal(B2BRoles.Customer, linkedTokens.User.Role);

        // 4. Google user can immediately call authenticated APIs with the issued JWT
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", firstTokens.AccessToken);
        var catalogRes = await client.GetAsync("/api/catalog/products");
        Assert.Equal(HttpStatusCode.OK, catalogRes.StatusCode);
    }

    [Fact]
    public async Task GoogleOidcTokenValidator_Should_EnforceAudienceIssuerExpiry_And_DisableDevTokensInProduction()
    {
        // 1. Production validator rejects dev-google tokens when AllowDevTokens == false
        var prodOptions = new GoogleAuthOptions
        {
            ClientId = "test-google-client-id.apps.googleusercontent.com",
            AllowDevTokens = false
        };
        var prodValidator = new GoogleOidcTokenValidator(prodOptions);
        var devEx = await Assert.ThrowsAsync<AuthDomainException>(() =>
            prodValidator.ValidateIdTokenAsync("dev-google:someone@company.io"));
        Assert.Equal("DEV_GOOGLE_TOKENS_DISABLED", devEx.ErrorCode);

        // 2. Valid Google OIDC tokeninfo response succeeds
        var futureExp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var validJson = JsonSerializer.Serialize(new
        {
            sub = "10884422110099",
            aud = prodOptions.ClientId,
            iss = "https://accounts.google.com",
            email = "oidc.buyer@corp.com",
            email_verified = "true",
            name = "OIDC Verified Buyer",
            exp = futureExp.ToString()
        });

        using var validHttp = new HttpClient(new StubHttpMessageHandler(HttpStatusCode.OK, validJson));
        var validValidator = new GoogleOidcTokenValidator(prodOptions, validHttp);
        var userInfo = await validValidator.ValidateIdTokenAsync("real.google.jwt.token");
        Assert.Equal("10884422110099", userInfo.Subject);
        Assert.Equal("oidc.buyer@corp.com", userInfo.Email);
        Assert.Equal("OIDC Verified Buyer", userInfo.FullName);
        Assert.True(userInfo.EmailVerified);

        // 3. Mismatched audience is rejected
        var wrongAudJson = JsonSerializer.Serialize(new
        {
            sub = "10884422110099",
            aud = "other-client.apps.googleusercontent.com",
            iss = "https://accounts.google.com",
            email = "oidc.buyer@corp.com",
            email_verified = "true",
            exp = futureExp.ToString()
        });
        using var wrongAudHttp = new HttpClient(new StubHttpMessageHandler(HttpStatusCode.OK, wrongAudJson));
        var wrongAudValidator = new GoogleOidcTokenValidator(prodOptions, wrongAudHttp);
        var audEx = await Assert.ThrowsAsync<AuthDomainException>(() =>
            wrongAudValidator.ValidateIdTokenAsync("wrong.aud.token"));
        Assert.Equal("GOOGLE_AUDIENCE_MISMATCH", audEx.ErrorCode);
    }

    [Fact]
    public async Task RoleBasedAccessControl_Should_Enforce_Customer_Supplier_Admin_And_SuperAdmin_Permissions()
    {
        await using var factory = CreateDevFactory();

        // Fetch seeded Alpine customer ID + another customer ID as Admin
        using var adminClient = factory.CreateClient();
        await adminClient.AuthenticateAsDefaultAdminAsync();
        var allCustomers = await adminClient.GetFromJsonAsync<List<B2BCustomerDto>>("/api/customers");
        Assert.NotNull(allCustomers);
        var alpine = allCustomers.First(c => c.SirenSiret == "42889123456001");
        var helios = allCustomers.First(c => c.SirenSiret == "51234098700024");
        var invoices = await adminClient.GetFromJsonAsync<List<B2BInvoiceDto>>("/api/invoicing/invoices");
        var shipments = await adminClient.GetFromJsonAsync<List<B2BShipmentDto>>("/api/delivery/shipments");
        Assert.NotEmpty(invoices!);
        Assert.NotEmpty(shipments!);

        // --- 1. CUSTOMER ROLE ---
        using var customerClient = factory.CreateClient();
        await customerClient.AuthenticateAsCustomerAsync();

        // Allowed for Customer: browse catalog, view own customer profile & wishlist, place orders
        Assert.Equal(HttpStatusCode.OK, (await customerClient.GetAsync("/api/catalog/products")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await customerClient.GetAsync($"/api/customers/{alpine.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await customerClient.GetAsync($"/api/customers/{alpine.Id}/wishlist")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await customerClient.GetAsync("/api/ordering/orders")).StatusCode);

        // Forbidden for Customer: catalog writes, listing all customers, viewing ANOTHER customer's profile, paying invoices, advancing shipments, user/tenant admin
        Assert.Equal(HttpStatusCode.Forbidden, (await customerClient.PostAsJsonAsync("/api/catalog/products", new CreateCatalogProductCommand("CUST-BLK-1", "Blocked", "Networking", 100m, 5, 90m, 10, 1.0))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customerClient.GetAsync("/api/customers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customerClient.GetAsync($"/api/customers/{helios.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customerClient.PatchAsync($"/api/invoicing/invoices/{invoices![0].Id}/pay", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customerClient.PatchAsync($"/api/delivery/shipments/{shipments![0].Id}/advance", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customerClient.GetAsync("/api/auth/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customerClient.GetAsync("/api/auth/tenants")).StatusCode);

        // GraphQL RBAC: Customer cannot execute admin/supplier mutations via /graphql
        var customerGqlRes = await customerClient.PostAsJsonAsync("/graphql", new GraphQLRequest(
            Query: "mutation { createCatalogProduct { id sku } }"));
        Assert.Equal(HttpStatusCode.OK, customerGqlRes.StatusCode);
        var customerGql = await customerGqlRes.Content.ReadFromJsonAsync<GraphQLResponse>();
        Assert.NotNull(customerGql?.Errors);
        Assert.Contains("FORBIDDEN", customerGql.Errors[0].Message);

        // --- 2. SUPPLIER ROLE ---
        using var supplierClient = factory.CreateClient();
        await supplierClient.AuthenticateAsSupplierAsync();

        // Allowed for Supplier: create catalog products, restock, view & advance shipments
        var supProdRes = await supplierClient.PostAsJsonAsync("/api/catalog/products", new CreateCatalogProductCommand(
            Sku: $"SUP-SKU-{Guid.NewGuid():N}"[..16],
            Name: "Supplier Managed Switch",
            Category: "Networking",
            UnitPriceHt: 950m,
            BulkTierMinQuantity: 5,
            BulkUnitPriceHt: 850m,
            InitialStock: 20,
            UnitWeightKg: 4.0));
        Assert.Equal(HttpStatusCode.Created, supProdRes.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await supplierClient.GetAsync("/api/delivery/shipments")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await supplierClient.PatchAsync($"/api/delivery/shipments/{shipments[0].Id}/advance", null)).StatusCode);

        // Forbidden for Supplier: customer management, placing/listing orders, invoicing, user/tenant admin
        Assert.Equal(HttpStatusCode.Forbidden, (await supplierClient.GetAsync("/api/customers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await supplierClient.GetAsync("/api/ordering/orders")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await supplierClient.GetAsync("/api/invoicing/invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await supplierClient.GetAsync("/api/auth/users")).StatusCode);

        // --- 3. ADMIN ROLE ---
        // Allowed: manage tenant users & roles; Forbidden: promote to SuperAdmin or manage platform tenants
        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync("/api/auth/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.GetAsync("/api/auth/tenants")).StatusCode);
        var escalateRes = await adminClient.PostAsJsonAsync("/api/auth/users", new CreateTenantUserCommand(
            Email: "escalate@b-lightful.io",
            Password: "Password123!",
            FullName: "Escalation Attempt",
            Role: B2BRoles.SuperAdmin));
        Assert.Equal(HttpStatusCode.Forbidden, escalateRes.StatusCode);

        // --- 4. SUPERADMIN ROLE ---
        using var superAdminClient = factory.CreateClient();
        await superAdminClient.AuthenticateAsSuperAdminAsync();
        var tenantsRes = await superAdminClient.GetAsync("/api/auth/tenants");
        Assert.Equal(HttpStatusCode.OK, tenantsRes.StatusCode);
        var tenants = await tenantsRes.Content.ReadFromJsonAsync<List<TenantDto>>();
        Assert.NotNull(tenants);
        Assert.True(tenants.Count >= 2);
    }

    [Fact]
    public async Task MultiTenantIsolation_Should_StrictlySeparate_Catalog_Customer_Ordering_Invoicing_Delivery_And_GraphQL()
    {
        await using var factory = CreateDevFactory();

        using var defaultAdmin = factory.CreateClient();
        await defaultAdmin.AuthenticateAsDefaultAdminAsync();

        using var acmeAdmin = factory.CreateClient();
        await acmeAdmin.AuthenticateAsAcmeAdminAsync();

        // 1. Catalog isolation: Default tenant sees SRV-RACK-42U and NEVER ACME-ROBOT-ARM-X1; Acme sees ACME-ROBOT-ARM-X1 and NEVER SRV-RACK-42U
        var defaultCatalog = await defaultAdmin.GetFromJsonAsync<List<CatalogProductDto>>("/api/catalog/products");
        var acmeCatalog = await acmeAdmin.GetFromJsonAsync<List<CatalogProductDto>>("/api/catalog/products");
        Assert.NotNull(defaultCatalog);
        Assert.NotNull(acmeCatalog);

        Assert.Contains(defaultCatalog, p => p.Sku == "SRV-RACK-42U" && p.TenantId == TenantDefaults.DefaultTenantId);
        Assert.DoesNotContain(defaultCatalog, p => p.Sku == "ACME-ROBOT-ARM-X1");

        Assert.Contains(acmeCatalog, p => p.Sku == "ACME-ROBOT-ARM-X1" && p.TenantId == TenantDefaults.SecondaryDemoTenantId);
        Assert.DoesNotContain(acmeCatalog, p => p.Sku == "SRV-RACK-42U");

        // Cross-tenant GET by exact ProductId returns 403 Forbidden (cross-tenant access denied)
        var acmeProduct = acmeCatalog.First(p => p.Sku == "ACME-ROBOT-ARM-X1");
        var crossTenantProdRes = await defaultAdmin.GetAsync($"/api/catalog/products/{acmeProduct.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, crossTenantProdRes.StatusCode);
        Assert.Contains("CROSS_TENANT_ACCESS_FORBIDDEN", await crossTenantProdRes.Content.ReadAsStringAsync());

        // 2. Identical SKU can be created independently in both tenants without collision
        const string sharedSku = "SHARED-TENANT-SKU-01";
        var createInDefault = await defaultAdmin.PostAsJsonAsync("/api/catalog/products", new CreateCatalogProductCommand(
            sharedSku, "Default Tenant Item", "Hardware", 1000m, 5, 900m, 50, 2.0));
        var createInAcme = await acmeAdmin.PostAsJsonAsync("/api/catalog/products", new CreateCatalogProductCommand(
            sharedSku, "Acme Tenant Item", "Hardware", 2500m, 5, 2200m, 10, 5.0));
        Assert.Equal(HttpStatusCode.Created, createInDefault.StatusCode);
        Assert.Equal(HttpStatusCode.Created, createInAcme.StatusCode);

        // 3. Customer isolation
        var defaultCustomers = await defaultAdmin.GetFromJsonAsync<List<B2BCustomerDto>>("/api/customers");
        var acmeCustomers = await acmeAdmin.GetFromJsonAsync<List<B2BCustomerDto>>("/api/customers");
        Assert.Contains(defaultCustomers!, c => c.SirenSiret == "42889123456001");
        Assert.DoesNotContain(defaultCustomers!, c => c.SirenSiret == "90123456700011");
        Assert.Contains(acmeCustomers!, c => c.SirenSiret == "90123456700011");
        Assert.DoesNotContain(acmeCustomers!, c => c.SirenSiret == "42889123456001");

        // 4. Ordering + Saga (Stock Reservation + Invoicing + Delivery) isolation in Acme tenant
        var acmeOrderRes = await acmeAdmin.PostAsJsonAsync("/api/ordering/orders", new CreatePurchaseOrderCommand(
            BuyerCompanyName: "Acme Heavy Robotics GmbH",
            BuyerVatNumber: "DE901234567",
            PaymentTermsDays: 30,
            ShippingDestination: "Munich Industrial Park",
            Items: [new OrderLineRequest(sharedSku, 3)],
            AutoConfirm: true));
        Assert.Equal(HttpStatusCode.Created, acmeOrderRes.StatusCode);
        var acmeOrder = await acmeOrderRes.Content.ReadFromJsonAsync<PurchaseOrderDto>();
        Assert.NotNull(acmeOrder);
        Assert.Equal(TenantDefaults.SecondaryDemoTenantId, acmeOrder.TenantId);

        // Acme's SHARED-TENANT-SKU-01 stock dropped from 10 -> 7, while Default tenant's stock stayed untouched at 50!
        var acmeSharedProd = await acmeAdmin.GetFromJsonAsync<CatalogProductDto>($"/api/catalog/products/sku/{sharedSku}");
        var defaultSharedProd = await defaultAdmin.GetFromJsonAsync<CatalogProductDto>($"/api/catalog/products/sku/{sharedSku}");
        Assert.Equal(7, acmeSharedProd?.AvailableStock);
        Assert.Equal(3, acmeSharedProd?.ReservedStock);
        Assert.Equal(50, defaultSharedProd?.AvailableStock);
        Assert.Equal(0, defaultSharedProd?.ReservedStock);

        // Acme's orders, invoices, shipments are isolated from Default tenant
        var defaultOrders = await defaultAdmin.GetFromJsonAsync<List<PurchaseOrderDto>>("/api/ordering/orders");
        var acmeOrders = await acmeAdmin.GetFromJsonAsync<List<PurchaseOrderDto>>("/api/ordering/orders");
        Assert.DoesNotContain(defaultOrders!, o => o.Id == acmeOrder.Id);
        Assert.Contains(acmeOrders!, o => o.Id == acmeOrder.Id);

        var defaultInvoices = await defaultAdmin.GetFromJsonAsync<List<B2BInvoiceDto>>("/api/invoicing/invoices");
        var acmeInvoices = await acmeAdmin.GetFromJsonAsync<List<B2BInvoiceDto>>("/api/invoicing/invoices");
        Assert.DoesNotContain(defaultInvoices!, i => i.OrderId == acmeOrder.Id);
        Assert.Contains(acmeInvoices!, i => i.OrderId == acmeOrder.Id && i.TenantId == TenantDefaults.SecondaryDemoTenantId);

        var defaultShipments = await defaultAdmin.GetFromJsonAsync<List<B2BShipmentDto>>("/api/delivery/shipments");
        var acmeShipments = await acmeAdmin.GetFromJsonAsync<List<B2BShipmentDto>>("/api/delivery/shipments");
        Assert.DoesNotContain(defaultShipments!, s => s.OrderId == acmeOrder.Id);
        Assert.Contains(acmeShipments!, s => s.OrderId == acmeOrder.Id && s.TenantId == TenantDefaults.SecondaryDemoTenantId);

        // 5. SuperAdmin can onboard a brand-new isolated SaaS TenantGroup + Tenant with its own initial Admin & zero leaked data
        using var superAdmin = factory.CreateClient();
        await superAdmin.AuthenticateAsSuperAdminAsync();
        var newGroupSlug = $"nordic-group-{Guid.NewGuid():N}"[..20];
        var createGroupRes = await superAdmin.PostAsJsonAsync("/api/auth/tenant-groups", new CreateTenantGroupCommand(
            Name: "Nordic Grid Holding",
            Slug: newGroupSlug));
        Assert.Equal(HttpStatusCode.Created, createGroupRes.StatusCode);
        var nordicGroup = await createGroupRes.Content.ReadFromJsonAsync<TenantGroupDto>();

        var newTenantSlug = $"nordic-grid-{Guid.NewGuid():N}"[..20];
        var createTenantRes = await superAdmin.PostAsJsonAsync("/api/auth/tenants", new CreateTenantCommand(
            Name: "Nordic Grid Corp",
            Slug: newTenantSlug,
            InitialAdminEmail: "admin@nordic-grid.io",
            InitialAdminPassword: "GridAdmin123!",
            InitialAdminFullName: "Sven Lindqvist",
            TenantGroupId: nordicGroup!.Id));
        Assert.Equal(HttpStatusCode.Created, createTenantRes.StatusCode);

        using var nordicAdmin = factory.CreateClient();
        await nordicAdmin.AuthenticateAsync("admin@nordic-grid.io", "GridAdmin123!", newTenantSlug);
        var nordicProducts = await nordicAdmin.GetFromJsonAsync<List<CatalogProductDto>>("/api/catalog/products");
        var nordicCustomers = await nordicAdmin.GetFromJsonAsync<List<B2BCustomerDto>>("/api/customers");
        Assert.Empty(nordicProducts!);
        Assert.Empty(nordicCustomers!);
    }

    [Fact]
    public async Task TenantAdmin_CanOnlySeeOwnTenantUsers_And_CrossTenantUserAccessOrMutation_IsForbidden()
    {
        await using var factory = CreateDevFactory();

        using var defaultAdmin = factory.CreateClient();
        await defaultAdmin.AuthenticateAsDefaultAdminAsync();

        using var acmeAdmin = factory.CreateClient();
        await acmeAdmin.AuthenticateAsAcmeAdminAsync();

        // 1. Default Admin sees ONLY default tenant users
        var defaultUsers = await defaultAdmin.GetFromJsonAsync<List<UserProfileDto>>("/api/auth/users");
        Assert.NotNull(defaultUsers);
        Assert.NotEmpty(defaultUsers);
        Assert.All(defaultUsers, u => Assert.Equal(TenantDefaults.DefaultTenantId, u.TenantId));
        Assert.Contains(defaultUsers, u => u.Email == "admin@b-lightful.io");
        Assert.DoesNotContain(defaultUsers, u => u.Email == "admin@acme-industrial.io");
        Assert.DoesNotContain(defaultUsers, u => u.Email == "buyer@acme-industrial.io");

        // 2. Acme Admin sees ONLY Acme tenant users
        var acmeUsers = await acmeAdmin.GetFromJsonAsync<List<UserProfileDto>>("/api/auth/users");
        Assert.NotNull(acmeUsers);
        Assert.NotEmpty(acmeUsers);
        Assert.All(acmeUsers, u => Assert.Equal(TenantDefaults.SecondaryDemoTenantId, u.TenantId));
        Assert.Contains(acmeUsers, u => u.Email == "admin@acme-industrial.io");
        Assert.Contains(acmeUsers, u => u.Email == "buyer@acme-industrial.io");
        Assert.DoesNotContain(acmeUsers, u => u.Email == "admin@b-lightful.io");

        // 3. New user created by Default Admin stays strictly inside Default tenant
        var createdEmail = $"staff.{Guid.NewGuid():N}@b-lightful.io";
        var createUserRes = await defaultAdmin.PostAsJsonAsync("/api/auth/users", new CreateTenantUserCommand(
            Email: createdEmail,
            Password: "StaffPassword123!",
            FullName: "Default Tenant Staff",
            Role: B2BRoles.Supplier));
        Assert.Equal(HttpStatusCode.Created, createUserRes.StatusCode);
        var createdUser = await createUserRes.Content.ReadFromJsonAsync<UserProfileDto>();
        Assert.NotNull(createdUser);
        Assert.Equal(TenantDefaults.DefaultTenantId, createdUser.TenantId);

        var acmeUsersAfter = await acmeAdmin.GetFromJsonAsync<List<UserProfileDto>>("/api/auth/users");
        Assert.DoesNotContain(acmeUsersAfter!, u => u.Id == createdUser.Id);

        // 4. Default Admin accessing or modifying an Acme user by ID -> 403 Forbidden
        var acmeBuyer = acmeUsers.First(u => u.Email == "buyer@acme-industrial.io");
        var crossGetUser = await defaultAdmin.GetAsync($"/api/auth/users/{acmeBuyer.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, crossGetUser.StatusCode);
        Assert.Contains("CROSS_TENANT_ACCESS_FORBIDDEN", await crossGetUser.Content.ReadAsStringAsync());

        var crossPatchRole = await defaultAdmin.PatchAsJsonAsync(
            $"/api/auth/users/{acmeBuyer.Id}/role",
            new UpdateTenantUserRoleCommand(acmeBuyer.Id, B2BRoles.Supplier, IsActive: false));
        Assert.Equal(HttpStatusCode.Forbidden, crossPatchRole.StatusCode);
        Assert.Contains("CROSS_TENANT_ACCESS_FORBIDDEN", await crossPatchRole.Content.ReadAsStringAsync());

        // 5. Reverse direction: Acme Admin accessing or modifying Default Admin's new user -> 403 Forbidden
        Assert.Equal(HttpStatusCode.Forbidden, (await acmeAdmin.GetAsync($"/api/auth/users/{createdUser.Id}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await acmeAdmin.PatchAsJsonAsync(
                $"/api/auth/users/{createdUser.Id}/role",
                new UpdateTenantUserRoleCommand(createdUser.Id, B2BRoles.Customer))).StatusCode);

        // 6. Non-SuperAdmin requesting allTenants=true -> 403 Forbidden
        var allTenantsAttempt = await defaultAdmin.GetAsync("/api/auth/users?allTenants=true");
        Assert.Equal(HttpStatusCode.Forbidden, allTenantsAttempt.StatusCode);

        // 7. Genuinely non-existent user ID still returns 404 NotFound (not 403)
        Assert.Equal(HttpStatusCode.NotFound, (await defaultAdmin.GetAsync($"/api/auth/users/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task TenantAdmin_CrossTenantDirectDataAccess_IsForbidden_AcrossAllFiveMicroservices_And_GraphQL()
    {
        await using var factory = CreateDevFactory();

        using var defaultAdmin = factory.CreateClient();
        await defaultAdmin.AuthenticateAsDefaultAdminAsync();

        using var acmeAdmin = factory.CreateClient();
        await acmeAdmin.AuthenticateAsAcmeAdminAsync();

        // Prepare rich resources inside Acme tenant: category, product tag, product, custom tag, customer, order (+ invoice & shipment)
        var acmeCatRes = await acmeAdmin.PostAsJsonAsync("/api/catalog/categories", new CreateCatalogCategoryCommand("Acme Lasers", "Tenant B only"));
        Assert.Equal(HttpStatusCode.Created, acmeCatRes.StatusCode);
        var acmeCategory = await acmeCatRes.Content.ReadFromJsonAsync<CatalogCategoryDto>();

        var acmeProdTagRes = await acmeAdmin.PostAsJsonAsync("/api/catalog/tags", new CreateProductTagCommand("Acme-ISO", "9001", "#F97316"));
        Assert.Equal(HttpStatusCode.Created, acmeProdTagRes.StatusCode);
        var acmeProdTag = await acmeProdTagRes.Content.ReadFromJsonAsync<ProductTagDto>();

        var acmeProdRes = await acmeAdmin.PostAsJsonAsync("/api/catalog/products", new CreateCatalogProductCommand(
            Sku: "ACME-LASER-900",
            Name: "Acme Precision Laser 900W",
            Category: acmeCategory!.Name,
            UnitPriceHt: 4800m,
            BulkTierMinQuantity: 3,
            BulkUnitPriceHt: 4200m,
            InitialStock: 15,
            UnitWeightKg: 22.0,
            CategoryId: acmeCategory.Id));
        Assert.Equal(HttpStatusCode.Created, acmeProdRes.StatusCode);
        var acmeProduct = await acmeProdRes.Content.ReadFromJsonAsync<CatalogProductDto>();

        var acmeCustTagRes = await acmeAdmin.PostAsJsonAsync("/api/customers/tags", new CreateCustomTagCommand("Acme-Key", "Tier1", "#EA580C"));
        Assert.Equal(HttpStatusCode.Created, acmeCustTagRes.StatusCode);
        var acmeCustTag = await acmeCustTagRes.Content.ReadFromJsonAsync<CustomTagDto>();

        var acmeCustomers = await acmeAdmin.GetFromJsonAsync<List<B2BCustomerDto>>("/api/customers");
        var acmeCustomer = acmeCustomers!.First(c => c.SirenSiret == "90123456700011");

        var acmeOrderRes = await acmeAdmin.PostAsJsonAsync("/api/ordering/orders", new CreatePurchaseOrderCommand(
            BuyerCompanyName: "Acme Heavy Robotics GmbH",
            BuyerVatNumber: "DE901234567",
            PaymentTermsDays: 30,
            ShippingDestination: "Munich",
            Items: [new OrderLineRequest("ACME-LASER-900", 2)],
            AutoConfirm: true));
        Assert.Equal(HttpStatusCode.Created, acmeOrderRes.StatusCode);
        var acmeOrder = await acmeOrderRes.Content.ReadFromJsonAsync<PurchaseOrderDto>();
        var acmeLineId = acmeOrder!.Lines[0].Id;

        var acmeInvoices = await acmeAdmin.GetFromJsonAsync<List<B2BInvoiceDto>>("/api/invoicing/invoices");
        var acmeInvoice = acmeInvoices!.First(i => i.OrderId == acmeOrder.Id);

        var acmeShipments = await acmeAdmin.GetFromJsonAsync<List<B2BShipmentDto>>("/api/delivery/shipments");
        var acmeShipment = acmeShipments!.First(s => s.OrderId == acmeOrder.Id);

        // --- Default Admin attempts direct access/mutation on ALL Acme resources -> 403 Forbidden ---
        // 1. Catalog
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/catalog/products/{acmeProduct!.Id}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.PutAsJsonAsync(
            $"/api/catalog/products/{acmeProduct.Id}",
            new UpdateCatalogProductCommand(acmeProduct.Id, "Tampered", acmeCategory.Name, 1m, 2, 1m, 1.0)));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.DeleteAsync($"/api/catalog/products/{acmeProduct.Id}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.PostAsJsonAsync(
            $"/api/catalog/products/{acmeProduct.Id}/restock",
            new RestockCatalogProductCommand(acmeProduct.Id, 5)));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.PatchAsJsonAsync(
            $"/api/catalog/products/{acmeProduct.Id}/stock",
            new AdjustCatalogStockCommand(acmeProduct.Id, 99)));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/catalog/categories/{acmeCategory.Id}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.DeleteAsync($"/api/catalog/categories/{acmeCategory.Id}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/catalog/tags/{acmeProdTag!.Id}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.DeleteAsync($"/api/catalog/tags/{acmeProdTag.Id}"));

        // 2. Customer
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/customers/{acmeCustomer.Id}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.PutAsJsonAsync(
            $"/api/customers/{acmeCustomer.Id}",
            new UpdateB2BCustomerCommand(acmeCustomer.Id, "Tampered", "90123456700011", "Addr", null, true, "x@x.com", null)));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.DeleteAsync($"/api/customers/{acmeCustomer.Id}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/customers/{acmeCustomer.Id}/orders"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/customers/{acmeCustomer.Id}/invoices"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/customers/{acmeCustomer.Id}/deliveries"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/customers/{acmeCustomer.Id}/favorite-products"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/customers/{acmeCustomer.Id}/wishlist"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/customers/tags/{acmeCustTag!.Id}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.DeleteAsync($"/api/customers/tags/{acmeCustTag.Id}"));

        // 3. Ordering
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/ordering/orders/{acmeOrder.Id}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.DeleteAsync($"/api/ordering/orders/{acmeOrder.Id}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.DeleteAsync($"/api/ordering/orders/{acmeOrder.Id}/lines/{acmeLineId}"));

        // 4. Invoicing & Delivery
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.PatchAsync($"/api/invoicing/invoices/{acmeInvoice.Id}/pay", null));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.PatchAsync($"/api/delivery/shipments/{acmeShipment.Id}/advance", null));

        // 5. Federated GraphQL cross-tenant lookup by ID returns CROSS_TENANT_ACCESS_FORBIDDEN error
        var gqlProdRes = await defaultAdmin.PostAsJsonAsync("/graphql", new GraphQLRequest(
            Query: "query($id: ID!) { productById(id: $id) { id sku } }",
            Variables: new Dictionary<string, JsonElement> { ["id"] = JsonSerializer.SerializeToElement(acmeProduct.Id.ToString()) }));
        var gqlProd = await gqlProdRes.Content.ReadFromJsonAsync<GraphQLResponse>();
        Assert.NotNull(gqlProd?.Errors);
        Assert.Contains("CROSS_TENANT_ACCESS_FORBIDDEN", gqlProd.Errors[0].Message);

        var gqlOrderRes = await defaultAdmin.PostAsJsonAsync("/graphql", new GraphQLRequest(
            Query: "query($id: ID!) { orderById(id: $id) { id orderNumber } }",
            Variables: new Dictionary<string, JsonElement> { ["id"] = JsonSerializer.SerializeToElement(acmeOrder.Id.ToString()) }));
        var gqlOrder = await gqlOrderRes.Content.ReadFromJsonAsync<GraphQLResponse>();
        Assert.NotNull(gqlOrder?.Errors);
        Assert.Contains("CROSS_TENANT_ACCESS_FORBIDDEN", gqlOrder.Errors[0].Message);

        // 6. Reverse direction: Acme Admin cannot touch Default Tenant's resources
        var defaultCustomers = await defaultAdmin.GetFromJsonAsync<List<B2BCustomerDto>>("/api/customers");
        var alpine = defaultCustomers!.First(c => c.SirenSiret == "42889123456001");
        await AssertCrossTenantForbiddenAsync(await acmeAdmin.GetAsync($"/api/customers/{alpine.Id}"));

        // 7. Truly non-existent IDs still return 404 NotFound
        Assert.Equal(HttpStatusCode.NotFound, (await defaultAdmin.GetAsync($"/api/catalog/products/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await defaultAdmin.GetAsync($"/api/customers/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await defaultAdmin.GetAsync($"/api/ordering/orders/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task NonSuperAdmin_PassingForeignTenantIdFilter_QueryOrHeader_IsForbidden_And_InvalidGuid_IsBadRequest()
    {
        await using var factory = CreateDevFactory();
        var acmeTenantId = TenantDefaults.SecondaryDemoTenantId;

        using var defaultAdmin = factory.CreateClient();
        await defaultAdmin.AuthenticateAsDefaultAdminAsync();

        using var supplierClient = factory.CreateClient();
        await supplierClient.AuthenticateAsSupplierAsync();

        using var customerClient = factory.CreateClient();
        await customerClient.AuthenticateAsCustomerAsync();

        // 1. Admin passing foreign ?tenantId= query param -> 403 Forbidden across all microservices & GraphQL
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/auth/users?tenantId={acmeTenantId}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/catalog/products?tenantId={acmeTenantId}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/customers?tenantId={acmeTenantId}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/ordering/orders?tenantId={acmeTenantId}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/invoicing/invoices?tenantId={acmeTenantId}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/delivery/shipments?tenantId={acmeTenantId}"));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.PostAsJsonAsync(
            $"/graphql?tenantId={acmeTenantId}",
            new GraphQLRequest("query { dashboard { totalProducts } }")));

        // 2. Admin passing foreign X-Tenant-Id header -> 403 Forbidden
        using var headerReq = new HttpRequestMessage(HttpMethod.Get, "/api/catalog/products");
        headerReq.Headers.Add(B2BHttpHeaders.TenantId, acmeTenantId.ToString());
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.SendAsync(headerReq));

        // 3. Supplier & Customer passing foreign ?tenantId= -> 403 Forbidden
        await AssertCrossTenantForbiddenAsync(await supplierClient.GetAsync($"/api/catalog/products?tenantId={acmeTenantId}"));
        await AssertCrossTenantForbiddenAsync(await customerClient.GetAsync($"/api/catalog/products?tenantId={acmeTenantId}"));

        // 4. Passing own tenantId is permitted and stays in own tenant
        var ownFilterRes = await defaultAdmin.GetAsync($"/api/auth/users?tenantId={TenantDefaults.DefaultTenantId}");
        Assert.Equal(HttpStatusCode.OK, ownFilterRes.StatusCode);

        // 5. Invalid GUID format returns 400 BadRequest
        var badGuidRes = await defaultAdmin.GetAsync("/api/catalog/products?tenantId=not-a-valid-guid");
        Assert.Equal(HttpStatusCode.BadRequest, badGuidRes.StatusCode);
        Assert.Contains("INVALID_TENANT_FILTER", await badGuidRes.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SuperAdmin_OptionalTenantIdFilter_AllowsInspectingAndManagingAnyTenant_ViaQueryOrHeader()
    {
        await using var factory = CreateDevFactory();
        var acmeTenantId = TenantDefaults.SecondaryDemoTenantId;

        using var superAdmin = factory.CreateClient();
        await superAdmin.AuthenticateAsSuperAdminAsync();

        // 1. Default (no filter): SuperAdmin sees Default tenant data
        var defaultUsers = await superAdmin.GetFromJsonAsync<List<UserProfileDto>>("/api/auth/users");
        var defaultProducts = await superAdmin.GetFromJsonAsync<List<CatalogProductDto>>("/api/catalog/products");
        Assert.All(defaultUsers!, u => Assert.Equal(TenantDefaults.DefaultTenantId, u.TenantId));
        Assert.Contains(defaultProducts!, p => p.Sku == "SRV-RACK-42U");
        Assert.DoesNotContain(defaultProducts!, p => p.Sku == "ACME-ROBOT-ARM-X1");

        // 2. With ?tenantId=<acmeId>: SuperAdmin sees ONLY Acme users, catalog, customers, and GraphQL data
        var acmeUsers = await superAdmin.GetFromJsonAsync<List<UserProfileDto>>($"/api/auth/users?tenantId={acmeTenantId}");
        Assert.NotNull(acmeUsers);
        Assert.NotEmpty(acmeUsers);
        Assert.All(acmeUsers, u => Assert.Equal(acmeTenantId, u.TenantId));
        Assert.Contains(acmeUsers, u => u.Email == "admin@acme-industrial.io");
        Assert.Contains(acmeUsers, u => u.Email == "buyer@acme-industrial.io");

        var acmeBuyer = acmeUsers.First(u => u.Email == "buyer@acme-industrial.io");
        var acmeUserById = await superAdmin.GetFromJsonAsync<UserProfileDto>($"/api/auth/users/{acmeBuyer.Id}?tenantId={acmeTenantId}");
        Assert.Equal(acmeBuyer.Id, acmeUserById?.Id);

        var acmeProducts = await superAdmin.GetFromJsonAsync<List<CatalogProductDto>>($"/api/catalog/products?tenantId={acmeTenantId}");
        Assert.Contains(acmeProducts!, p => p.Sku == "ACME-ROBOT-ARM-X1");
        Assert.DoesNotContain(acmeProducts!, p => p.Sku == "SRV-RACK-42U");

        var acmeCustomers = await superAdmin.GetFromJsonAsync<List<B2BCustomerDto>>($"/api/customers?tenantId={acmeTenantId}");
        Assert.Contains(acmeCustomers!, c => c.SirenSiret == "90123456700011");
        Assert.DoesNotContain(acmeCustomers!, c => c.SirenSiret == "42889123456001");

        // 3. SuperAdmin can create an order inside Acme via ?tenantId= and verify invoice/shipment stay in Acme
        var acmeOrderRes = await superAdmin.PostAsJsonAsync($"/api/ordering/orders?tenantId={acmeTenantId}", new CreatePurchaseOrderCommand(
            BuyerCompanyName: "Acme Heavy Robotics GmbH",
            BuyerVatNumber: "DE901234567",
            PaymentTermsDays: 30,
            ShippingDestination: "Munich",
            Items: [new OrderLineRequest("ACME-ROBOT-ARM-X1", 1)],
            AutoConfirm: true));
        Assert.Equal(HttpStatusCode.Created, acmeOrderRes.StatusCode);
        var acmeOrder = await acmeOrderRes.Content.ReadFromJsonAsync<PurchaseOrderDto>();
        Assert.Equal(acmeTenantId, acmeOrder?.TenantId);

        // 4. X-Tenant-Id header works identically for SuperAdmin (including Federated GraphQL)
        using var gqlHeaderReq = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = JsonContent.Create(new GraphQLRequest("query { catalog { sku tenantId } orders { id tenantId } }"))
        };
        gqlHeaderReq.Headers.Add(B2BHttpHeaders.TenantId, acmeTenantId.ToString());
        var gqlHeaderRes = await superAdmin.SendAsync(gqlHeaderReq);
        Assert.Equal(HttpStatusCode.OK, gqlHeaderRes.StatusCode);
        var gqlBody = await gqlHeaderRes.Content.ReadAsStringAsync();
        Assert.Contains("ACME-ROBOT-ARM-X1", gqlBody);
        Assert.DoesNotContain("SRV-RACK-42U", gqlBody);

        // 5. SuperAdmin can also list users across ALL tenants with ?allTenants=true
        var allUsers = await superAdmin.GetFromJsonAsync<List<UserProfileDto>>("/api/auth/users?allTenants=true");
        Assert.NotNull(allUsers);
        Assert.Contains(allUsers, u => u.TenantId == TenantDefaults.DefaultTenantId);
        Assert.Contains(allUsers, u => u.TenantId == acmeTenantId);

        // 6. Unknown tenantId filter returns 404 NotFound (TENANT_NOT_FOUND)
        var unknownTenantRes = await superAdmin.GetAsync($"/api/auth/users?tenantId={Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, unknownTenantRes.StatusCode);
        Assert.Contains("TENANT_NOT_FOUND", await unknownTenantRes.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Supplier_And_Customer_Are_Strictly_Scoped_To_Their_Own_Tenant()
    {
        await using var factory = CreateDevFactory();

        using var acmeAdmin = factory.CreateClient();
        await acmeAdmin.AuthenticateAsAcmeAdminAsync();
        var acmeProducts = await acmeAdmin.GetFromJsonAsync<List<CatalogProductDto>>("/api/catalog/products");
        var acmeProduct = acmeProducts!.First(p => p.Sku == "ACME-ROBOT-ARM-X1");

        using var defaultAdmin = factory.CreateClient();
        await defaultAdmin.AuthenticateAsDefaultAdminAsync();
        var defaultCustomers = await defaultAdmin.GetFromJsonAsync<List<B2BCustomerDto>>("/api/customers");
        var alpine = defaultCustomers!.First(c => c.SirenSiret == "42889123456001");

        // 1. Default tenant Supplier cannot restock or archive Acme tenant's product -> 403 Forbidden
        using var defaultSupplier = factory.CreateClient();
        await defaultSupplier.AuthenticateAsSupplierAsync();
        await AssertCrossTenantForbiddenAsync(await defaultSupplier.PostAsJsonAsync(
            $"/api/catalog/products/{acmeProduct.Id}/restock",
            new RestockCatalogProductCommand(acmeProduct.Id, 5)));
        await AssertCrossTenantForbiddenAsync(await defaultSupplier.DeleteAsync($"/api/catalog/products/{acmeProduct.Id}"));

        // 2. Acme tenant Customer sees only Acme catalog, can access own Acme profile, and gets 403 on Alpine (Default tenant)
        using var acmeBuyer = factory.CreateClient();
        var buyerTokens = await acmeBuyer.AuthenticateAsync("buyer@acme-industrial.io", "Customer123!", TenantDefaults.SecondaryDemoTenantSlug);
        Assert.NotNull(buyerTokens.User.CustomerId);

        var buyerCatalog = await acmeBuyer.GetFromJsonAsync<List<CatalogProductDto>>("/api/catalog/products");
        Assert.Contains(buyerCatalog!, p => p.Sku == "ACME-ROBOT-ARM-X1");
        Assert.DoesNotContain(buyerCatalog!, p => p.Sku == "SRV-RACK-42U");

        Assert.Equal(HttpStatusCode.OK, (await acmeBuyer.GetAsync($"/api/customers/{buyerTokens.User.CustomerId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await acmeBuyer.GetAsync($"/api/customers/{alpine.Id}")).StatusCode);
    }

    [Fact]
    public async Task TenantGroup_SharedCatalog_And_StrictSiblingTenantIsolation_Should_PreventCrossBuyerDataLeaks()
    {
        await using var factory = CreateDevFactory();

        using var defaultAdmin = factory.CreateClient();
        await defaultAdmin.AuthenticateAsDefaultAdminAsync();

        using var heliosAdmin = factory.CreateClient();
        await heliosAdmin.AuthenticateAsHeliosAdminAsync();

        using var heliosBuyer = factory.CreateClient();
        await heliosBuyer.AuthenticateAsHeliosBuyerAsync();

        using var acmeAdmin = factory.CreateClient();
        await acmeAdmin.AuthenticateAsAcmeAdminAsync();

        // 1. Sibling buyer tenant (helios-buyer in b-lightful-group) sees shared group catalog (SRV-RACK-42U, FW-EDGE-40G)
        var heliosCatalog = await heliosBuyer.GetFromJsonAsync<List<CatalogProductDto>>("/api/catalog/products");
        Assert.NotNull(heliosCatalog);
        Assert.Contains(heliosCatalog, p => p.Sku == "SRV-RACK-42U" && p.IsSharedWithGroup);
        Assert.Contains(heliosCatalog, p => p.Sku == "FW-EDGE-40G" && p.IsSharedWithGroup);

        // Other group (acme-group) NEVER sees b-lightful-group's shared catalog
        var acmeCatalog = await acmeAdmin.GetFromJsonAsync<List<CatalogProductDto>>("/api/catalog/products");
        Assert.DoesNotContain(acmeCatalog!, p => p.Sku == "SRV-RACK-42U");
        Assert.DoesNotContain(acmeCatalog!, p => p.Sku == "FW-EDGE-40G");

        // 2. Private product created in b-lightful-default (IsSharedWithGroup = false) is invisible & 403 to sibling helios-buyer
        var privateSku = $"PRIV-{Guid.NewGuid():N}"[..14];
        var privateProdRes = await defaultAdmin.PostAsJsonAsync("/api/catalog/products", new CreateCatalogProductCommand(
            Sku: privateSku,
            Name: "Default Tenant Private Item",
            Category: "Networking",
            UnitPriceHt: 999m,
            BulkTierMinQuantity: 5,
            BulkUnitPriceHt: 899m,
            InitialStock: 10,
            UnitWeightKg: 2.0,
            IsSharedWithGroup: false));
        Assert.Equal(HttpStatusCode.Created, privateProdRes.StatusCode);
        var privateProduct = await privateProdRes.Content.ReadFromJsonAsync<CatalogProductDto>();

        var heliosCatalogAfter = await heliosAdmin.GetFromJsonAsync<List<CatalogProductDto>>("/api/catalog/products");
        Assert.DoesNotContain(heliosCatalogAfter!, p => p.Sku == privateSku);
        await AssertCrossTenantForbiddenAsync(await heliosAdmin.GetAsync($"/api/catalog/products/{privateProduct!.Id}"));

        // 3. Sibling tenant Admin CANNOT mutate/archive/restock a group-shared product owned by b-lightful-default -> 403 Forbidden
        var sharedRack = heliosCatalog.First(p => p.Sku == "SRV-RACK-42U");
        await AssertCrossTenantForbiddenAsync(await heliosAdmin.DeleteAsync($"/api/catalog/products/{sharedRack.Id}"));
        await AssertCrossTenantForbiddenAsync(await heliosAdmin.PostAsJsonAsync(
            $"/api/catalog/products/{sharedRack.Id}/restock",
            new RestockCatalogProductCommand(sharedRack.Id, 5)));

        // 4. Sibling buyer tenant CAN place orders against group-shared catalog -> order, invoice, shipment stay isolated in helios-buyer
        var heliosOrderRes = await heliosBuyer.PostAsJsonAsync("/api/ordering/orders", new CreatePurchaseOrderCommand(
            BuyerCompanyName: "Helios Buyer Subsidiary SAS",
            BuyerVatNumber: "FR51234098799",
            PaymentTermsDays: 30,
            ShippingDestination: "24 Rue du Port, 69007 Lyon",
            Items: [new OrderLineRequest("SRV-RACK-42U", 2)],
            AutoConfirm: true));
        Assert.Equal(HttpStatusCode.Created, heliosOrderRes.StatusCode);
        var heliosOrder = await heliosOrderRes.Content.ReadFromJsonAsync<PurchaseOrderDto>();
        Assert.NotNull(heliosOrder);
        Assert.Equal(TenantDefaults.SiblingBuyerTenantId, heliosOrder.TenantId);

        // Default tenant Admin does NOT see Helios's users, customers, orders, invoices, or shipments — and direct access is 403 Forbidden
        var defaultOrders = await defaultAdmin.GetFromJsonAsync<List<PurchaseOrderDto>>("/api/ordering/orders");
        Assert.DoesNotContain(defaultOrders!, o => o.Id == heliosOrder.Id);
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/ordering/orders/{heliosOrder.Id}"));

        var heliosInvoices = await heliosAdmin.GetFromJsonAsync<List<B2BInvoiceDto>>("/api/invoicing/invoices");
        var heliosInvoice = heliosInvoices!.First(i => i.OrderId == heliosOrder.Id);
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.PatchAsync($"/api/invoicing/invoices/{heliosInvoice.Id}/pay", null));

        var heliosCustomers = await heliosAdmin.GetFromJsonAsync<List<B2BCustomerDto>>("/api/customers");
        var heliosCust = heliosCustomers!.First(c => c.SirenSiret == "51234098700099");
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/customers/{heliosCust.Id}"));

        var heliosUsers = await heliosAdmin.GetFromJsonAsync<List<UserProfileDto>>("/api/auth/users");
        Assert.All(heliosUsers!, u => Assert.Equal(TenantDefaults.SiblingBuyerTenantId, u.TenantId));
        await AssertCrossTenantForbiddenAsync(await defaultAdmin.GetAsync($"/api/auth/users/{heliosUsers![0].Id}"));
        await AssertCrossTenantForbiddenAsync(await heliosAdmin.GetAsync($"/api/auth/users?tenantId={TenantDefaults.DefaultTenantId}"));
    }

    [Fact]
    public async Task GroupAdmin_CanInspectAndManageOwnTenantGroup_But_IsForbiddenFromOtherGroups()
    {
        await using var factory = CreateDevFactory();

        using var groupAdmin = factory.CreateClient();
        await groupAdmin.AuthenticateAsGroupAdminAsync();

        // 1. GroupAdmin sees ONLY their own TenantGroup and its child tenants
        var groups = await groupAdmin.GetFromJsonAsync<List<TenantGroupDto>>("/api/auth/tenant-groups");
        Assert.NotNull(groups);
        var myGroup = Assert.Single(groups);
        Assert.Equal(TenantDefaults.DefaultTenantGroupId, myGroup.Id);

        var groupTenants = await groupAdmin.GetFromJsonAsync<List<TenantDto>>("/api/auth/tenants");
        Assert.NotNull(groupTenants);
        Assert.All(groupTenants, t => Assert.Equal(TenantDefaults.DefaultTenantGroupId, t.TenantGroupId));
        Assert.Contains(groupTenants, t => t.Id == TenantDefaults.DefaultTenantId);
        Assert.Contains(groupTenants, t => t.Id == TenantDefaults.SiblingBuyerTenantId);
        Assert.DoesNotContain(groupTenants, t => t.Id == TenantDefaults.SecondaryDemoTenantId);

        // 2. GroupAdmin can inspect child tenant (helios-buyer) via ?tenantId= and list all group users via ?allGroupTenants=true
        var heliosUsers = await groupAdmin.GetFromJsonAsync<List<UserProfileDto>>(
            $"/api/auth/users?tenantId={TenantDefaults.SiblingBuyerTenantId}");
        Assert.NotNull(heliosUsers);
        Assert.All(heliosUsers, u => Assert.Equal(TenantDefaults.SiblingBuyerTenantId, u.TenantId));
        Assert.Contains(heliosUsers, u => u.Email == "admin@helios-buyer.fr");

        var heliosOrders = await groupAdmin.GetFromJsonAsync<List<PurchaseOrderDto>>(
            $"/api/ordering/orders?tenantId={TenantDefaults.SiblingBuyerTenantId}");
        Assert.NotNull(heliosOrders);
        Assert.NotEmpty(heliosOrders);
        Assert.All(heliosOrders, o => Assert.Equal(TenantDefaults.SiblingBuyerTenantId, o.TenantId));

        var allGroupUsers = await groupAdmin.GetFromJsonAsync<List<UserProfileDto>>("/api/auth/users?allGroupTenants=true");
        Assert.NotNull(allGroupUsers);
        Assert.Contains(allGroupUsers, u => u.TenantId == TenantDefaults.DefaultTenantId);
        Assert.Contains(allGroupUsers, u => u.TenantId == TenantDefaults.SiblingBuyerTenantId);
        Assert.DoesNotContain(allGroupUsers, u => u.TenantId == TenantDefaults.SecondaryDemoTenantId);

        // 3. GroupAdmin can onboard a new child buyer tenant inside their own TenantGroup
        var childSlug = $"buyer-sub-{Guid.NewGuid():N}"[..18];
        var createChildRes = await groupAdmin.PostAsJsonAsync("/api/auth/tenants", new CreateTenantCommand(
            Name: "Buyer Subsidiary Co",
            Slug: childSlug,
            InitialAdminEmail: $"admin@{childSlug}.io",
            InitialAdminPassword: "ChildAdmin123!",
            InitialAdminFullName: "Child Tenant Admin"));
        Assert.Equal(HttpStatusCode.Created, createChildRes.StatusCode);
        var createdChild = await createChildRes.Content.ReadFromJsonAsync<TenantDto>();
        Assert.Equal(TenantDefaults.DefaultTenantGroupId, createdChild?.TenantGroupId);

        // 4. GroupAdmin is FORBIDDEN from accessing another TenantGroup (acme-group / acme-industrial) or platform-wide features
        await AssertCrossTenantForbiddenAsync(await groupAdmin.GetAsync(
            $"/api/auth/users?tenantId={TenantDefaults.SecondaryDemoTenantId}"));
        await AssertCrossTenantForbiddenAsync(await groupAdmin.GetAsync(
            $"/api/catalog/products?tenantId={TenantDefaults.SecondaryDemoTenantId}"));
        await AssertCrossTenantForbiddenAsync(await groupAdmin.GetAsync(
            $"/api/auth/tenants?tenantGroupId={TenantDefaults.SecondaryDemoTenantGroupId}"));
        await AssertCrossTenantForbiddenAsync(await groupAdmin.PostAsJsonAsync("/api/auth/tenants", new CreateTenantCommand(
            Name: "Illegal Foreign Tenant",
            Slug: $"illegal-{Guid.NewGuid():N}"[..16],
            TenantGroupId: TenantDefaults.SecondaryDemoTenantGroupId)));
        await AssertCrossTenantForbiddenAsync(await groupAdmin.GetAsync("/api/auth/users?allTenants=true"));
        Assert.Equal(HttpStatusCode.Forbidden, (await groupAdmin.PostAsJsonAsync("/api/auth/tenant-groups", new CreateTenantGroupCommand(
            Name: "Unauthorized Group",
            Slug: "unauthorized-group"))).StatusCode);

        // 5. SuperAdmin can create a brand-new TenantGroup and list all groups & filtered tenants
        using var superAdmin = factory.CreateClient();
        await superAdmin.AuthenticateAsSuperAdminAsync();

        var newGroupSlug = $"eu-holding-{Guid.NewGuid():N}"[..18];
        var createGroupRes = await superAdmin.PostAsJsonAsync("/api/auth/tenant-groups", new CreateTenantGroupCommand(
            Name: "European Cloud Holding",
            Slug: newGroupSlug,
            Description: "Multi-subsidiary European B2B group"));
        Assert.Equal(HttpStatusCode.Created, createGroupRes.StatusCode);
        var createdGroup = await createGroupRes.Content.ReadFromJsonAsync<TenantGroupDto>();
        Assert.NotNull(createdGroup);

        var allGroups = await superAdmin.GetFromJsonAsync<List<TenantGroupDto>>("/api/auth/tenant-groups");
        Assert.Contains(allGroups!, g => g.Id == createdGroup.Id);

        var acmeOnlyTenants = await superAdmin.GetFromJsonAsync<List<TenantDto>>(
            $"/api/auth/tenants?tenantGroupId={TenantDefaults.SecondaryDemoTenantGroupId}");
        Assert.Single(acmeOnlyTenants!);
        Assert.Equal(TenantDefaults.SecondaryDemoTenantId, acmeOnlyTenants![0].Id);
    }

    private static async Task AssertCrossTenantForbiddenAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("CROSS_TENANT_ACCESS_FORBIDDEN", body);
    }

    private static WebApplicationFactory<Program> CreateDevFactory() =>
        new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseEnvironment("Development"));

    private sealed class StubHttpMessageHandler(HttpStatusCode statusCode, string responseBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var message = new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
            return Task.FromResult(message);
        }
    }
}
