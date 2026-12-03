import { expect, test } from '@playwright/test';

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
  });

  test('GET /swagger/v1/swagger.json exposes OpenAPI specification in Development', async ({ request }) => {
    const res = await request.get('/swagger/v1/swagger.json');
    expect(res.status()).toBe(200);

    const spec = await res.json();
    expect(spec.openapi).toBeTruthy();
    expect(spec.paths['/api/catalog/products']).toBeTruthy();
    expect(spec.paths['/api/catalog/categories']).toBeTruthy();
    expect(spec.paths['/api/catalog/tags']).toBeTruthy();
    expect(spec.paths['/api/catalog/graphql']).toBeTruthy();
    expect(spec.paths['/api/customers']).toBeTruthy();
    expect(spec.paths['/api/ordering/orders']).toBeTruthy();
    expect(spec.paths['/graphql']).toBeTruthy();
  });

  test('Catalog API serves seeded mockup products and creates a new SKU', async ({ request }) => {
    const listRes = await request.get('/api/catalog/products');
    expect(listRes.status()).toBe(200);
    const products = await listRes.json();
    const skus = products.map((p: { sku: string }) => p.sku);

    expect(skus).toContain('SRV-RACK-42U');
    expect(skus).toContain('NVME-ARRAY-24TB');
    expect(skus).toContain('COOL-CDU-150KW');

    const uniqueSku = `E2E-API-${Date.now()}`;
    const createRes = await request.post('/api/catalog/products', {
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

    const filteredRes = await request.get('/api/catalog/products?category=Networking');
    expect(filteredRes.status()).toBe(200);
    const filtered = await filteredRes.json();
    expect(filtered.some((p: { sku: string }) => p.sku === uniqueSku)).toBe(true);
  });

  test('Customer API serves seeded mockup accounts, enforces contact rule, and supports CRUD', async ({ request }) => {
    const listRes = await request.get('/api/customers');
    expect(listRes.status()).toBe(200);
    const customers = await listRes.json();
    expect(customers.some((c: { name: string }) => c.name === 'Alpine Cloud Datacenters SAS')).toBe(true);
    expect(customers.some((c: { name: string }) => c.name === 'Helios Industrial Logistics SA')).toBe(true);
    expect(customers.some((c: { name: string }) => c.name === 'Nordic Photonics Systems AB')).toBe(true);

    // Validation rule: must have email or phone
    const invalidRes = await request.post('/api/customers', {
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

    const getRes = await request.get(`/api/customers/${created.id}`);
    expect(getRes.status()).toBe(200);

    const delRes = await request.delete(`/api/customers/${created.id}`);
    expect(delRes.status()).toBe(200);
  });

  test('Ordering Saga API creates order -> invoice -> shipment and supports cancellation', async ({ request }) => {
    const createOrderRes = await request.post('/api/ordering/orders', {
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

    const invoices = await (await request.get('/api/invoicing/invoices')).json();
    expect(invoices.some((i: { orderId: string }) => i.orderId === order.id)).toBe(true);

    const shipments = await (await request.get('/api/delivery/shipments')).json();
    expect(shipments.some((s: { orderId: string }) => s.orderId === order.id)).toBe(true);

    const cancelRes = await request.delete(
      `/api/ordering/orders/${order.id}?reason=Playwright%20API%20cleanup`
    );
    expect(cancelRes.status()).toBe(200);
    const cancelBody = await cancelRes.json();
    expect(cancelBody.status).toBe('Cancelled');
  });

  test('Federated GraphQL API returns SDL schema and stitched dashboard + orders', async ({ request }) => {
    const sdlRes = await request.get('/graphql/schema');
    expect(sdlRes.status()).toBe(200);
    expect(await sdlRes.text()).toContain('type FederatedOrderNode');

    const gqlRes = await request.post('/graphql', {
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
    const stamp = Date.now();
    const catRes = await request.post('/api/catalog/categories', {
      data: { name: `E2E Photonics ${stamp}`, description: 'Playwright relational category' }
    });
    expect(catRes.status()).toBe(201);
    const category = await catRes.json();

    const tagRes = await request.post('/api/catalog/tags', {
      data: { name: `E2E-Tag-${stamp}`, value: 'Verified', color: '#10B981' }
    });
    expect(tagRes.status()).toBe(201);
    const tag = await tagRes.json();

    const sku = `E2E-TIER-${stamp}`;
    const prodRes = await request.post('/api/catalog/products', {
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
    const assignRes = await request.post(`/api/catalog/products/${product.id}/tags/${tag.id}`);
    expect(assignRes.status()).toBe(200);
    const tagged = await assignRes.json();
    expect(tagged.tags.some((t: { id: string }) => t.id === tag.id)).toBe(true);

    // Availability & tiered pricing calculation for qty 15 -> 720 EUR/unit
    const availRes = await request.get(`/api/catalog/products/sku/${sku}/availability?quantity=15`);
    expect(availRes.status()).toBe(200);
    const avail = await availRes.json();
    expect(avail.canOrder).toBe(true);
    expect(avail.effectiveUnitPriceHt).toBe(720);
    expect(avail.estimatedLineTotalHt).toBe(10800);

    // Soft-delete archive -> excluded by default, visible with includeArchived=true
    const archiveRes = await request.delete(`/api/catalog/products/${product.id}`);
    expect(archiveRes.status()).toBe(200);
    expect((await archiveRes.json()).isArchived).toBe(true);

    const activeProducts = await (await request.get('/api/catalog/products')).json();
    expect(activeProducts.some((p: { sku: string }) => p.sku === sku)).toBe(false);

    const allProducts = await (await request.get('/api/catalog/products?includeArchived=true')).json();
    expect(allProducts.some((p: { sku: string; isArchived: boolean }) => p.sku === sku && p.isArchived)).toBe(true);

    // Unarchive restores product
    const unarchiveRes = await request.post(`/api/catalog/products/${product.id}/unarchive`);
    expect(unarchiveRes.status()).toBe(200);
    expect((await unarchiveRes.json()).isArchived).toBe(false);
  });

  test('Catalog enforces out-of-stock anti-bypass rule and triggers back-in-stock refill email alerts on restock', async ({ request }) => {
    // 1. Seeded out-of-stock SKU cannot be ordered (anti-bypass enforcement)
    const availRes = await request.get('/api/catalog/products/sku/OPTIC-QSFP-800G/availability?quantity=1');
    expect(availRes.status()).toBe(200);
    const avail = await availRes.json();
    expect(avail.isOutOfStock).toBe(true);
    expect(avail.canOrder).toBe(false);
    expect(avail.errorCode).toBe('OUT_OF_STOCK');

    const blockedOrderRes = await request.post('/api/ordering/orders', {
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
      data: { productId: created.id, email: 'e2e-buyer@alpine-cloud.fr' }
    });
    expect(alertRes.status()).toBe(201);

    const restockRes = await request.post(`/api/catalog/products/${created.id}/restock`, {
      data: { productId: created.id, quantityAdded: 12 }
    });
    expect(restockRes.status()).toBe(200);
    const restockBody = await restockRes.json();
    expect(restockBody.refillAlertsTriggered).toBe(1);
    expect(restockBody.notifiedEmails).toContain('e2e-buyer@alpine-cloud.fr');
    expect(restockBody.product.availableStock).toBe(12);
  });

  test('Customer favorite products, curated wishlist & Catalog GraphQL subgraph work end-to-end', async ({ request }) => {
    const customers = await (await request.get('/api/customers')).json();
    const alpine = customers.find((c: { sirenSiret: string }) => c.sirenSiret === '42889123456001');
    expect(alpine).toBeTruthy();

    // Verify seeded favorite & wishlist items
    const favsRes = await request.get(`/api/customers/${alpine.id}/favorite-products`);
    expect(favsRes.status()).toBe(200);
    const favs = await favsRes.json();
    expect(favs.some((f: { sku: string }) => f.sku === 'NVME-ARRAY-24TB')).toBe(true);

    const wishRes = await request.get(`/api/customers/${alpine.id}/wishlist`);
    expect(wishRes.status()).toBe(200);
    const wishlist = await wishRes.json();
    expect(wishlist.some((w: { sku: string }) => w.sku === 'COOL-CDU-150KW')).toBe(true);

    // Query Catalog GraphQL subgraph directly
    const gqlRes = await request.post('/api/catalog/graphql', {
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
});
