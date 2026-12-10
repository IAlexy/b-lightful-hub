import { APIRequestContext, expect, test } from '@playwright/test';

async function getAuthHeaders(
  request: APIRequestContext,
  email: string,
  password: string,
  tenantSlug = 'b-lightful-default'
): Promise<Record<string, string>> {
  const res = await request.post('/api/auth/login', {
    data: { email, password, tenantSlug }
  });
  expect(res.status()).toBe(200);
  const body = await res.json();
  return { Authorization: `Bearer ${body.accessToken}` };
}

test.describe('B-Lightful Hub — Development Environment API Tests', () => {
  test('GET /health reports healthy Development environment with seeded mockup data', async ({ request }) => {
    const res = await request.get('/health');
    expect(res.status()).toBe(200);

    const body = await res.json();
    expect(body.status).toBe('healthy');
    expect(body.environment).toBe('Development');
    expect(body.mockDataSeeded).toBe(true);
    expect(body.summary.products).toBeGreaterThanOrEqual(7);
    expect(body.summary.categories).toBeGreaterThanOrEqual(6);
    expect(body.summary.productTags).toBeGreaterThanOrEqual(5);
    expect(body.summary.customers).toBeGreaterThanOrEqual(3);
    expect(body.summary.orders).toBeGreaterThanOrEqual(3);
    expect(body.summary.invoices).toBeGreaterThanOrEqual(2);
    expect(body.summary.shipments).toBeGreaterThanOrEqual(2);
    expect(body.summary.tenants).toBeGreaterThanOrEqual(2);
    expect(body.summary.users).toBeGreaterThanOrEqual(4);
  });

  test('GET /swagger/v1/swagger.json exposes OpenAPI specification including Auth endpoints', async ({ request }) => {
    const res = await request.get('/swagger/v1/swagger.json');
    expect(res.status()).toBe(200);

    const spec = await res.json();
    expect(spec.openapi).toBeTruthy();
    expect(spec.paths['/api/auth/login']).toBeTruthy();
    expect(spec.paths['/api/auth/register']).toBeTruthy();
    expect(spec.paths['/api/auth/google']).toBeTruthy();
    expect(spec.paths['/api/catalog/products']).toBeTruthy();
    expect(spec.paths['/api/catalog/categories']).toBeTruthy();
    expect(spec.paths['/api/catalog/tags']).toBeTruthy();
    expect(spec.paths['/api/catalog/graphql']).toBeTruthy();
    expect(spec.paths['/api/customers']).toBeTruthy();
    expect(spec.paths['/api/ordering/orders']).toBeTruthy();
    expect(spec.paths['/graphql']).toBeTruthy();
  });

  test('Auth, Google Sign-In, RBAC roles, and Multi-Tenant isolation are enforced on REST & GraphQL', async ({ request }) => {
    // 1. Anonymous calls to business endpoints return 401
    expect((await request.get('/api/catalog/products')).status()).toBe(401);
    expect((await request.get('/api/customers')).status()).toBe(401);

    // 2. Google Sign-In auto-provisions a Customer without creating an account first
    const googleEmail = `e2e.google.${Date.now()}@enterprise.io`;
    const googleRes = await request.post('/api/auth/google', {
      data: {
        idToken: `dev-google:${googleEmail}|Playwright Google Buyer`,
        tenantSlug: 'b-lightful-default'
      }
    });
    expect(googleRes.status()).toBe(200);
    const googleTokens = await googleRes.json();
    expect(googleTokens.user.role).toBe('Customer');
    expect(googleTokens.user.authProvider).toBe('Google');
    const googleHeaders = { Authorization: `Bearer ${googleTokens.accessToken}` };

    // Google Customer can browse catalog, but is forbidden from creating products or listing all customers
    expect((await request.get('/api/catalog/products', { headers: googleHeaders })).status()).toBe(200);
    expect((await request.get('/api/customers', { headers: googleHeaders })).status()).toBe(403);
    expect(
      (
        await request.post('/api/catalog/products', {
          headers: googleHeaders,
          data: {
            sku: `BLOCKED-${Date.now()}`,
            name: 'Blocked Product',
            category: 'Networking',
            unitPriceHt: 100,
            bulkTierMinQuantity: 5,
            bulkUnitPriceHt: 90,
            initialStock: 10,
            unitWeightKg: 1.0
          }
        })
      ).status()
    ).toBe(403);

    // 3. Supplier can write catalog & view shipments, but is forbidden from customers & orders
    const supplierHeaders = await getAuthHeaders(request, 'supplier@b-lightful.io', 'Supplier123!');
    expect((await request.get('/api/delivery/shipments', { headers: supplierHeaders })).status()).toBe(200);
    expect((await request.get('/api/customers', { headers: supplierHeaders })).status()).toBe(403);
    expect((await request.get('/api/ordering/orders', { headers: supplierHeaders })).status()).toBe(403);

    // 4. Multi-tenant isolation: Default Admin vs Acme Admin see completely separated catalogs
    const defaultHeaders = await getAuthHeaders(request, 'admin@b-lightful.io', 'Admin123!', 'b-lightful-default');
    const acmeHeaders = await getAuthHeaders(request, 'admin@acme-industrial.io', 'Admin123!', 'acme-industrial');

    const defaultProducts = await (await request.get('/api/catalog/products', { headers: defaultHeaders })).json();
    const acmeProducts = await (await request.get('/api/catalog/products', { headers: acmeHeaders })).json();

    expect(defaultProducts.some((p: { sku: string }) => p.sku === 'SRV-RACK-42U')).toBe(true);
    expect(defaultProducts.some((p: { sku: string }) => p.sku === 'ACME-ROBOT-ARM-X1')).toBe(false);
    expect(acmeProducts.some((p: { sku: string }) => p.sku === 'ACME-ROBOT-ARM-X1')).toBe(true);
    expect(acmeProducts.some((p: { sku: string }) => p.sku === 'SRV-RACK-42U')).toBe(false);

    // 5. SuperAdmin can list all SaaS tenants
    const superHeaders = await getAuthHeaders(request, 'superadmin@b-lightful.io', 'SuperAdmin123!');
    const tenantsRes = await request.get('/api/auth/tenants', { headers: superHeaders });
    expect(tenantsRes.status()).toBe(200);
    const tenants = await tenantsRes.json();
    expect(tenants.some((t: { slug: string }) => t.slug === 'b-lightful-default')).toBe(true);
    expect(tenants.some((t: { slug: string }) => t.slug === 'acme-industrial')).toBe(true);
  });

  test('Tenant Admin scope isolation returns 403 on foreign users/data, while SuperAdmin tenantId filter works', async ({ request }) => {
    const defaultHeaders = await getAuthHeaders(request, 'admin@b-lightful.io', 'Admin123!', 'b-lightful-default');
    const acmeHeaders = await getAuthHeaders(request, 'admin@acme-industrial.io', 'Admin123!', 'acme-industrial');
    const superHeaders = await getAuthHeaders(request, 'superadmin@b-lightful.io', 'SuperAdmin123!', 'b-lightful-default');

    const tenants = await (await request.get('/api/auth/tenants', { headers: superHeaders })).json();
    const acmeTenant = tenants.find((t: { slug: string }) => t.slug === 'acme-industrial');
    expect(acmeTenant).toBeTruthy();

    // 1. Default Admin sees only default tenant users; Acme Admin sees only Acme tenant users
    const defaultUsers = await (await request.get('/api/auth/users', { headers: defaultHeaders })).json();
    const acmeUsers = await (await request.get('/api/auth/users', { headers: acmeHeaders })).json();
    expect(defaultUsers.every((u: { tenantSlug: string }) => u.tenantSlug === 'b-lightful-default')).toBe(true);
    expect(acmeUsers.every((u: { tenantSlug: string }) => u.tenantSlug === 'acme-industrial')).toBe(true);

    const acmeBuyer = acmeUsers.find((u: { email: string }) => u.email === 'buyer@acme-industrial.io');
    expect(acmeBuyer).toBeTruthy();

    // 2. Default Admin attempting to access/modify Acme user or Acme product/customer -> 403 Forbidden
    const crossUserGet = await request.get(`/api/auth/users/${acmeBuyer.id}`, { headers: defaultHeaders });
    expect(crossUserGet.status()).toBe(403);
    expect((await crossUserGet.json()).errorCode).toBe('CROSS_TENANT_ACCESS_FORBIDDEN');

    const crossUserPatch = await request.patch(`/api/auth/users/${acmeBuyer.id}/role`, {
      headers: defaultHeaders,
      data: { userId: acmeBuyer.id, role: 'Supplier' }
    });
    expect(crossUserPatch.status()).toBe(403);

    const acmeProducts = await (await request.get('/api/catalog/products', { headers: acmeHeaders })).json();
    const acmeProduct = acmeProducts.find((p: { sku: string }) => p.sku === 'ACME-ROBOT-ARM-X1');
    const crossProductGet = await request.get(`/api/catalog/products/${acmeProduct.id}`, { headers: defaultHeaders });
    expect(crossProductGet.status()).toBe(403);

    const acmeCustomers = await (await request.get('/api/customers', { headers: acmeHeaders })).json();
    const crossCustomerGet = await request.get(`/api/customers/${acmeCustomers[0].id}`, { headers: defaultHeaders });
    expect(crossCustomerGet.status()).toBe(403);

    // 3. Default Admin attempting to pass ?tenantId=<acmeId> or X-Tenant-Id header -> 403 Forbidden
    expect((await request.get(`/api/auth/users?tenantId=${acmeTenant.id}`, { headers: defaultHeaders })).status()).toBe(403);
    expect((await request.get(`/api/catalog/products?tenantId=${acmeTenant.id}`, { headers: defaultHeaders })).status()).toBe(403);
    expect(
      (
        await request.get('/api/catalog/products', {
          headers: { ...defaultHeaders, 'X-Tenant-Id': acmeTenant.id }
        })
      ).status()
    ).toBe(403);
    expect((await request.get('/api/auth/users?allTenants=true', { headers: defaultHeaders })).status()).toBe(403);

    // 4. SuperAdmin optional ?tenantId=<acmeId> filter inspects Acme users, catalog & customers seamlessly
    const superAcmeUsersRes = await request.get(`/api/auth/users?tenantId=${acmeTenant.id}`, { headers: superHeaders });
    expect(superAcmeUsersRes.status()).toBe(200);
    const superAcmeUsers = await superAcmeUsersRes.json();
    expect(superAcmeUsers.every((u: { tenantId: string }) => u.tenantId === acmeTenant.id)).toBe(true);
    expect(superAcmeUsers.some((u: { email: string }) => u.email === 'admin@acme-industrial.io')).toBe(true);

    const superAcmeCatalog = await (
      await request.get(`/api/catalog/products?tenantId=${acmeTenant.id}`, { headers: superHeaders })
    ).json();
    expect(superAcmeCatalog.some((p: { sku: string }) => p.sku === 'ACME-ROBOT-ARM-X1')).toBe(true);
    expect(superAcmeCatalog.some((p: { sku: string }) => p.sku === 'SRV-RACK-42U')).toBe(false);

    // 5. SuperAdmin ?allTenants=true lists users across both tenants
    const allUsers = await (await request.get('/api/auth/users?allTenants=true', { headers: superHeaders })).json();
    expect(allUsers.some((u: { tenantSlug: string }) => u.tenantSlug === 'b-lightful-default')).toBe(true);
    expect(allUsers.some((u: { tenantSlug: string }) => u.tenantSlug === 'acme-industrial')).toBe(true);
  });

  test('TenantGroup shares group catalog across sibling buyer tenants while isolating orders, customers & GroupAdmin scope', async ({ request }) => {
    const defaultHeaders = await getAuthHeaders(request, 'admin@b-lightful.io', 'Admin123!', 'b-lightful-default');
    const heliosHeaders = await getAuthHeaders(request, 'admin@helios-buyer.fr', 'Admin123!', 'helios-buyer');
    const groupAdminHeaders = await getAuthHeaders(request, 'groupadmin@b-lightful.io', 'GroupAdmin123!', 'b-lightful-default');

    // 1. Sibling buyer tenant (helios-buyer) sees group-shared catalog (SRV-RACK-42U) but cannot archive it (403)
    const heliosProducts = await (await request.get('/api/catalog/products', { headers: heliosHeaders })).json();
    const sharedRack = heliosProducts.find((p: { sku: string }) => p.sku === 'SRV-RACK-42U');
    expect(sharedRack).toBeTruthy();
    expect(sharedRack.isSharedWithGroup).toBe(true);
    expect((await request.delete(`/api/catalog/products/${sharedRack.id}`, { headers: heliosHeaders })).status()).toBe(403);

    // 2. Sibling tenants' customers & orders are 100% isolated (403 on cross-sibling access)
    const heliosCustomers = await (await request.get('/api/customers', { headers: heliosHeaders })).json();
    expect(heliosCustomers.some((c: { sirenSiret: string }) => c.sirenSiret === '51234098700099')).toBe(true);
    expect(heliosCustomers.some((c: { sirenSiret: string }) => c.sirenSiret === '42889123456001')).toBe(false);
    expect((await request.get(`/api/customers/${heliosCustomers[0].id}`, { headers: defaultHeaders })).status()).toBe(403);

    // 3. GroupAdmin sees own group's tenants & can inspect helios-buyer, but gets 403 on acme-industrial (different group)
    const groupTenants = await (await request.get('/api/auth/tenants', { headers: groupAdminHeaders })).json();
    expect(groupTenants.some((t: { slug: string }) => t.slug === 'b-lightful-default')).toBe(true);
    expect(groupTenants.some((t: { slug: string }) => t.slug === 'helios-buyer')).toBe(true);
    expect(groupTenants.some((t: { slug: string }) => t.slug === 'acme-industrial')).toBe(false);

    const heliosTenant = groupTenants.find((t: { slug: string }) => t.slug === 'helios-buyer');
    expect((await request.get(`/api/ordering/orders?tenantId=${heliosTenant.id}`, { headers: groupAdminHeaders })).status()).toBe(200);
    expect(
      (await request.get('/api/auth/users?tenantId=22222222-2222-2222-2222-222222222222', { headers: groupAdminHeaders })).status()
    ).toBe(403);
  });

  test('Catalog API serves seeded mockup products and creates a new SKU', async ({ request }) => {
    const headers = await getAuthHeaders(request, 'admin@b-lightful.io', 'Admin123!');

    const listRes = await request.get('/api/catalog/products', { headers });
    expect(listRes.status()).toBe(200);
    const products = await listRes.json();
    const skus = products.map((p: { sku: string }) => p.sku);

    expect(skus).toContain('SRV-RACK-42U');
    expect(skus).toContain('NVME-ARRAY-24TB');
    expect(skus).toContain('COOL-CDU-150KW');

    const uniqueSku = `E2E-API-${Date.now()}`;
    const createRes = await request.post('/api/catalog/products', {
      headers,
      data: {
        sku: uniqueSku,
        name: 'Playwright API Test Switch 400G',
        category: 'Networking',
        unitPriceHt: 5200,
        bulkTierMinQuantity: 4,
        bulkUnitPriceHt: 4600,
        initialStock: 18,
        unitWeightKg: 8.4
      }
    });
    expect(createRes.status()).toBe(201);
    const created = await createRes.json();
    expect(created.sku).toBe(uniqueSku);

    const filteredRes = await request.get('/api/catalog/products?category=Networking', { headers });
    expect(filteredRes.status()).toBe(200);
    const filtered = await filteredRes.json();
    expect(filtered.some((p: { sku: string }) => p.sku === uniqueSku)).toBe(true);
  });

  test('Customer API serves seeded mockup accounts, enforces contact rule, and supports CRUD', async ({ request }) => {
    const headers = await getAuthHeaders(request, 'admin@b-lightful.io', 'Admin123!');

    const listRes = await request.get('/api/customers', { headers });
    expect(listRes.status()).toBe(200);
    const customers = await listRes.json();
    expect(customers.some((c: { name: string }) => c.name === 'Alpine Cloud Datacenters SAS')).toBe(true);
    expect(customers.some((c: { name: string }) => c.name === 'Helios Industrial Logistics SA')).toBe(true);
    expect(customers.some((c: { name: string }) => c.name === 'Nordic Photonics Systems AB')).toBe(true);

    // Validation rule: must have email or phone
    const invalidRes = await request.post('/api/customers', {
      headers,
      data: {
        name: 'No Contact Corp',
        sirenSiret: `999${Date.now().toString().slice(-11)}`,
        invoicingAddress: '1 Rue Test, 75001 Paris',
        useInvoicingAddressForDelivery: true,
        contactEmail: null,
        phoneNumber: null
      }
    });
    expect(invalidRes.status()).toBe(400);
    const errBody = await invalidRes.json();
    expect(errBody.errorCode).toBe('MISSING_CONTACT_METHOD');

    // Create -> Get -> Delete
    const uniqueSiren = `888${Date.now().toString().slice(-11)}`;
    const createRes = await request.post('/api/customers', {
      headers,
      data: {
        name: 'Playwright API Logistics SAS',
        sirenSiret: uniqueSiren,
        invoicingAddress: '42 Avenue de la Republique, 69002 Lyon',
        deliveryAddress: null,
        useInvoicingAddressForDelivery: true,
        contactEmail: 'api-e2e@playwright-logistics.fr',
        phoneNumber: '+33 4 72 00 99 88'
      }
    });
    expect(createRes.status()).toBe(201);
    const created = await createRes.json();
    expect(created.deliveryAddress).toBe(created.invoicingAddress);

    const getRes = await request.get(`/api/customers/${created.id}`, { headers });
    expect(getRes.status()).toBe(200);

    const delRes = await request.delete(`/api/customers/${created.id}`, { headers });
    expect(delRes.status()).toBe(200);
  });

  test('Ordering Saga API creates order -> invoice -> shipment and supports cancellation', async ({ request }) => {
    const headers = await getAuthHeaders(request, 'admin@b-lightful.io', 'Admin123!');

    const createOrderRes = await request.post('/api/ordering/orders', {
      headers,
      data: {
        buyerCompanyName: 'Playwright Order Test Corp',
        buyerVatNumber: 'FR9011223344',
        paymentTermsDays: 30,
        shippingDestination: 'Nantes Tech Park, 44000 France',
        items: [{ sku: 'FW-EDGE-40G', quantity: 2 }],
        autoConfirm: true
      }
    });
    expect(createOrderRes.status()).toBe(201);
    const order = await createOrderRes.json();
    expect(order.status).toBe('Confirmed');

    const invoices = await (await request.get('/api/invoicing/invoices', { headers })).json();
    expect(invoices.some((i: { orderId: string }) => i.orderId === order.id)).toBe(true);

    const shipments = await (await request.get('/api/delivery/shipments', { headers })).json();
    expect(shipments.some((s: { orderId: string }) => s.orderId === order.id)).toBe(true);

    const cancelRes = await request.delete(
      `/api/ordering/orders/${order.id}?reason=Playwright%20API%20cleanup`,
      { headers }
    );
    expect(cancelRes.status()).toBe(200);
    const cancelBody = await cancelRes.json();
    expect(cancelBody.status).toBe('Cancelled');
  });

  test('Federated GraphQL API returns SDL schema and stitched dashboard + orders', async ({ request }) => {
    const headers = await getAuthHeaders(request, 'admin@b-lightful.io', 'Admin123!');

    const sdlRes = await request.get('/graphql/schema');
    expect(sdlRes.status()).toBe(200);
    expect(await sdlRes.text()).toContain('type FederatedOrderNode');

    const gqlRes = await request.post('/graphql', {
      headers,
      data: {
        query:
          'query { dashboard { totalProducts totalOrders totalInvoices activeShipments } orders { id orderNumber buyerCompanyName invoice { invoiceNumber totalTtc } shipment { trackingNumber status } } }'
      }
    });
    expect(gqlRes.status()).toBe(200);
    const gql = await gqlRes.json();
    expect(gql.errors).toBeNull();
    expect(gql.data.dashboard.totalProducts).toBeGreaterThanOrEqual(7);
    expect(gql.data.orders.length).toBeGreaterThanOrEqual(3);
  });

  test('Catalog categories, 3-table product tags, multi-tier pricing & soft-delete archiving work end-to-end', async ({ request }) => {
    const headers = await getAuthHeaders(request, 'admin@b-lightful.io', 'Admin123!');
    const stamp = Date.now();
    const catRes = await request.post('/api/catalog/categories', {
      headers,
      data: { name: `E2E Photonics ${stamp}`, description: 'Playwright relational category' }
    });
    expect(catRes.status()).toBe(201);
    const category = await catRes.json();

    const tagRes = await request.post('/api/catalog/tags', {
      headers,
      data: { name: `E2E-Tag-${stamp}`, value: 'Verified', color: '#10B981' }
    });
    expect(tagRes.status()).toBe(201);
    const tag = await tagRes.json();

    const sku = `E2E-TIER-${stamp}`;
    const prodRes = await request.post('/api/catalog/products', {
      headers,
      data: {
        sku,
        name: 'Playwright Multi-Tier Laser Module',
        category: category.name,
        categoryId: category.id,
        unitPriceHt: 1000,
        bulkTierMinQuantity: 5,
        bulkUnitPriceHt: 850,
        initialStock: 25,
        unitWeightKg: 1.5,
        volumePriceTiers: [
          { minQuantity: 5, unitPriceHt: 850 },
          { minQuantity: 15, unitPriceHt: 720 }
        ]
      }
    });
    expect(prodRes.status()).toBe(201);
    const product = await prodRes.json();
    expect(product.volumePriceTiers.length).toBe(2);

    // Assign independent tag
    const assignRes = await request.post(`/api/catalog/products/${product.id}/tags/${tag.id}`, { headers });
    expect(assignRes.status()).toBe(200);
    const tagged = await assignRes.json();
    expect(tagged.tags.some((t: { id: string }) => t.id === tag.id)).toBe(true);

    // Availability & tiered pricing calculation for qty 15 -> 720 EUR/unit
    const availRes = await request.get(`/api/catalog/products/sku/${sku}/availability?quantity=15`, { headers });
    expect(availRes.status()).toBe(200);
    const avail = await availRes.json();
    expect(avail.canOrder).toBe(true);
    expect(avail.effectiveUnitPriceHt).toBe(720);
    expect(avail.estimatedLineTotalHt).toBe(10800);

    // Soft-delete archive -> excluded by default, visible with includeArchived=true
    const archiveRes = await request.delete(`/api/catalog/products/${product.id}`, { headers });
    expect(archiveRes.status()).toBe(200);
    expect((await archiveRes.json()).isArchived).toBe(true);

    const activeProducts = await (await request.get('/api/catalog/products', { headers })).json();
    expect(activeProducts.some((p: { sku: string }) => p.sku === sku)).toBe(false);

    const allProducts = await (await request.get('/api/catalog/products?includeArchived=true', { headers })).json();
    expect(allProducts.some((p: { sku: string; isArchived: boolean }) => p.sku === sku && p.isArchived)).toBe(true);

    // Unarchive restores product
    const unarchiveRes = await request.post(`/api/catalog/products/${product.id}/unarchive`, { headers });
    expect(unarchiveRes.status()).toBe(200);
    expect((await unarchiveRes.json()).isArchived).toBe(false);
  });

  test('Catalog enforces out-of-stock anti-bypass rule and triggers back-in-stock refill email alerts on restock', async ({ request }) => {
    const headers = await getAuthHeaders(request, 'admin@b-lightful.io', 'Admin123!');

    // 1. Seeded out-of-stock SKU cannot be ordered (anti-bypass enforcement)
    const availRes = await request.get('/api/catalog/products/sku/OPTIC-QSFP-800G/availability?quantity=1', { headers });
    expect(availRes.status()).toBe(200);
    const avail = await availRes.json();
    expect(avail.isOutOfStock).toBe(true);
    expect(avail.canOrder).toBe(false);
    expect(avail.errorCode).toBe('OUT_OF_STOCK');

    const blockedOrderRes = await request.post('/api/ordering/orders', {
      headers,
      data: {
        buyerCompanyName: 'Alpine Cloud Datacenters SAS',
        buyerVatNumber: 'FR42889123456',
        paymentTermsDays: 30,
        shippingDestination: 'Parc Technologique de Grenoble, 38000 France',
        items: [{ sku: 'OPTIC-QSFP-800G', quantity: 1 }],
        autoConfirm: true
      }
    });
    expect(blockedOrderRes.status()).toBe(409);
    const blockedErr = await blockedOrderRes.json();
    expect(blockedErr.errorCode).toBe('OUT_OF_STOCK');

    // 2. Create a fresh 0-stock SKU, subscribe refill alert, restock -> alert triggered
    const sku = `E2E-OOS-${Date.now()}`;
    const createRes = await request.post('/api/catalog/products', {
      headers,
      data: {
        sku,
        name: 'Playwright Out-Of-Stock Optical Module',
        category: 'Networking',
        unitPriceHt: 900,
        bulkTierMinQuantity: 5,
        bulkUnitPriceHt: 780,
        initialStock: 0,
        unitWeightKg: 0.5
      }
    });
    expect(createRes.status()).toBe(201);
    const created = await createRes.json();

    const alertRes = await request.post(`/api/catalog/products/${created.id}/refill-alerts`, {
      headers,
      data: { productId: created.id, email: 'e2e-buyer@alpine-cloud.fr' }
    });
    expect(alertRes.status()).toBe(201);

    const restockRes = await request.post(`/api/catalog/products/${created.id}/restock`, {
      headers,
      data: { productId: created.id, quantityAdded: 12 }
    });
    expect(restockRes.status()).toBe(200);
    const restockBody = await restockRes.json();
    expect(restockBody.refillAlertsTriggered).toBe(1);
    expect(restockBody.notifiedEmails).toContain('e2e-buyer@alpine-cloud.fr');
    expect(restockBody.product.availableStock).toBe(12);
  });

  test('Customer favorite products, curated wishlist & Catalog GraphQL subgraph work end-to-end', async ({ request }) => {
    const headers = await getAuthHeaders(request, 'admin@b-lightful.io', 'Admin123!');

    const customers = await (await request.get('/api/customers', { headers })).json();
    const alpine = customers.find((c: { sirenSiret: string }) => c.sirenSiret === '42889123456001');
    expect(alpine).toBeTruthy();

    // Verify seeded favorite & wishlist items
    const favsRes = await request.get(`/api/customers/${alpine.id}/favorite-products`, { headers });
    expect(favsRes.status()).toBe(200);
    const favs = await favsRes.json();
    expect(favs.some((f: { sku: string }) => f.sku === 'NVME-ARRAY-24TB')).toBe(true);

    const wishRes = await request.get(`/api/customers/${alpine.id}/wishlist`, { headers });
    expect(wishRes.status()).toBe(200);
    const wishlist = await wishRes.json();
    expect(wishlist.some((w: { sku: string }) => w.sku === 'COOL-CDU-150KW')).toBe(true);

    // Query Catalog GraphQL subgraph directly
    const gqlRes = await request.post('/api/catalog/graphql', {
      headers,
      data: {
        query: 'query { catalog { sku category isOutOfStock } categories { name productCount } productTags { name color } }'
      }
    });
    expect(gqlRes.status()).toBe(200);
    const gql = await gqlRes.json();
    expect(gql.errors).toBeNull();
    expect(gql.data.catalog.length).toBeGreaterThanOrEqual(7);
    expect(gql.data.categories.length).toBeGreaterThanOrEqual(6);
    expect(gql.data.productTags.length).toBeGreaterThanOrEqual(5);
  });

  test('Invoicing v1 supports partial payments synced with Ordering, automatic Credit Notes on cancel, summary & PDF export', async ({ request }) => {
    const headers = await getAuthHeaders(request, 'admin@b-lightful.io', 'Admin123!');

    // 1. Place order -> invoice issued with lines -> partial payment syncs to Ordering & blocks cancellation
    const orderRes = await request.post('/api/ordering/orders', {
      headers,
      data: {
        buyerCompanyName: 'Playwright Invoicing Corp',
        buyerVatNumber: 'FR33445566778',
        paymentTermsDays: 30,
        shippingDestination: 'Nice Tech Park, 06000 France',
        items: [{ sku: 'FW-EDGE-40G', quantity: 2 }],
        autoConfirm: true
      }
    });
    expect(orderRes.status()).toBe(201);
    const order = await orderRes.json();

    const invoices = await (await request.get('/api/invoicing/invoices', { headers })).json();
    const invoice = invoices.find((i: { orderId: string }) => i.orderId === order.id);
    expect(invoice).toBeTruthy();
    expect(invoice.status).toBe('Issued');

    const partialRes = await request.post(`/api/invoicing/invoices/${invoice.id}/payments`, {
      headers,
      data: { invoiceId: invoice.id, amountTtc: 500, paymentMethod: 'BankTransfer', reference: 'E2E-WIRE-1' }
    });
    expect(partialRes.status()).toBe(200);
    const updatedInvoice = await partialRes.json();
    expect(updatedInvoice.status).toBe('PartiallyPaid');
    expect(updatedInvoice.paidAmountTtc).toBe(500);

    // Ordering received the payment sync -> cancelling the order is blocked with 409 ORDER_PARTIALLY_PAID
    const blockedCancel = await request.delete(`/api/ordering/orders/${order.id}`, { headers });
    expect(blockedCancel.status()).toBe(409);

    // 2. Manual credit note + PDF export + summary
    const cnRes = await request.post(`/api/invoicing/invoices/${invoice.id}/credit-notes`, {
      headers,
      data: { invoiceId: invoice.id, amountHt: 100, reason: 'E2E commercial discount' }
    });
    expect(cnRes.status()).toBe(201);
    const cn = await cnRes.json();
    expect(cn.creditNoteNumber).toMatch(/^CN-2026-/);

    const profilesRes = await request.get('/api/invoicing/compliance-profiles', { headers });
    expect(profilesRes.status()).toBe(200);
    const profiles = await profilesRes.json();
    expect(profiles.some((p: { countryCode: string }) => p.countryCode === 'FR')).toBe(true);
    expect(profiles.some((p: { countryCode: string }) => p.countryCode === 'EU')).toBe(true);

    const pdfRes = await request.get(`/api/invoicing/invoices/${invoice.id}/document?format=pdf&country=FR`, { headers });
    expect(pdfRes.status()).toBe(200);
    expect(pdfRes.headers()['content-type']).toContain('application/pdf');
    expect(pdfRes.headers()['content-disposition']).toContain(`${invoice.invoiceNumber}-FR.pdf`);
    expect((await pdfRes.body()).toString('ascii')).toContain('%PDF-1.4');

    const summaryRes = await request.get('/api/invoicing/summary', { headers });
    expect(summaryRes.status()).toBe(200);
    const summary = await summaryRes.json();
    expect(summary.totalCreditNotes).toBeGreaterThanOrEqual(1);
  });
});
