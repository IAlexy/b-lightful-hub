import { expect, test } from '@playwright/test';

test.describe('B-Lightful Hub — Development Environment Interface (UI) Tests', () => {
  test('Swagger UI loads and renders microservice endpoint groups', async ({ page }) => {
    await page.goto('/swagger/index.html');

    await expect(page.locator('#swagger-ui')).toBeVisible();
    await expect(page.locator('.swagger-ui .info .title')).toContainText('B2B.GraphQL.Gateway');
    await expect(page.getByText('/api/catalog/products').first()).toBeVisible();
    await expect(page.getByText('/api/customers').first()).toBeVisible();
    await expect(page.getByText('/graphql', { exact: true }).first()).toBeVisible();
  });

  test('Dev Portal (/dev-ui) loads seeded mockup data and KPIs', async ({ page }) => {
    await page.goto('/');
    await expect(page).toHaveURL(/\/dev-ui/);

    await expect(page.getByTestId('portal-title')).toHaveText('B-Lightful Hub — Dev Portal');
    await expect(page.getByTestId('env-badge')).toContainText('Development');
    await expect(page.getByTestId('seed-badge')).toContainText('Mockup Data: Ready');

    await expect(page.getByTestId('kpi-products')).not.toHaveText('-');
    const productsCount = Number(await page.getByTestId('kpi-products').textContent());
    expect(productsCount).toBeGreaterThanOrEqual(6);

    // Verify seeded mockup catalog rows are displayed
    await expect(page.getByTestId('catalog-row-SRV-RACK-42U')).toBeVisible();
    await expect(page.getByTestId('catalog-row-NVME-ARRAY-24TB')).toBeVisible();
    await expect(page.getByTestId('catalog-row-COOL-CDU-150KW')).toBeVisible();
  });

  test('Catalog tab filters by category and creates a product via UI form', async ({ page }) => {
    await page.goto('/dev-ui');
    await expect(page.getByTestId('catalog-row-NVME-ARRAY-24TB')).toBeVisible();

    // Filter by seeded category
    await page.getByTestId('catalog-category-filter').selectOption('Storage & NVMe');
    await expect(page.getByTestId('catalog-row-NVME-ARRAY-24TB')).toBeVisible();
    await expect(page.getByTestId('catalog-row-SRV-RACK-42U')).toHaveCount(0);

    // Reset filter and create a new product via the form
    await page.getByTestId('catalog-category-filter').selectOption('');
    const sku = `UI-SKU-${Date.now()}`;
    await page.getByTestId('product-sku-input').fill(sku);
    await page.getByTestId('product-name-input').fill('Playwright UI Optical Transceiver');
    await page.getByTestId('product-category-input').fill('Networking');
    await page.getByTestId('create-product-submit').click();

    await expect(page.getByTestId('product-status')).toContainText(`Product ${sku} created.`);
    await expect(page.getByTestId(`catalog-row-${sku}`)).toBeVisible();
  });

  test('Customers tab shows seeded B2B customers and creates a new customer', async ({ page }) => {
    await page.goto('/dev-ui');
    await page.getByTestId('tab-customers').click();
    await expect(page.getByTestId('panel-customers')).toBeVisible();

    await expect(page.getByTestId('customer-row-42889123456001')).toBeVisible();
    await expect(page.getByTestId('customer-row-51234098700024')).toBeVisible();
    await expect(page.getByTestId('customer-row-63490123400039')).toBeVisible();

    const siren = `771${Date.now().toString().slice(-11)}`;
    await page.getByTestId('customer-name-input').fill('Playwright UI Photonics SAS');
    await page.getByTestId('customer-siren-input').fill(siren);
    await page.getByTestId('customer-address-input').fill('15 Rue du Test UI, 31000 Toulouse');
    await page.getByTestId('customer-email-input').fill('ui-test@photonics.fr');
    await page.getByTestId('create-customer-submit').click();

    await expect(page.getByTestId('customer-status')).toContainText('Customer Playwright UI Photonics SAS created.');
    await expect(page.getByTestId(`customer-row-${siren}`)).toBeVisible();
  });

  test('Orders & GraphQL tabs allow placing an order and running a federated query', async ({ page }) => {
    await page.goto('/dev-ui');
    await page.getByTestId('tab-orders').click();
    await expect(page.getByTestId('panel-orders')).toBeVisible();
    await expect(page.locator('[data-testid^="order-row-"]').first()).toBeVisible();

    const initialOrderRows = await page.locator('[data-testid^="order-row-"]').count();
    expect(initialOrderRows).toBeGreaterThanOrEqual(3);

    await page.getByTestId('order-sku-input').fill('FW-EDGE-40G');
    await page.getByTestId('order-qty-input').fill('2');
    await page.getByTestId('create-order-submit').click();

    await expect(page.getByTestId('order-status')).toContainText('confirmed.');
    await expect(page.locator('[data-testid^="order-row-"]')).toHaveCount(initialOrderRows + 1);

    // Switch to GraphQL Explorer and execute federated query
    await page.getByTestId('tab-graphql').click();
    await page.getByTestId('graphql-run-btn').click();
    await expect(page.getByTestId('graphql-result')).toContainText('"dashboard"');
    await expect(page.getByTestId('graphql-result')).toContainText('"orders"');
    await expect(page.getByTestId('graphql-result')).toContainText('"errors": null');
  });

  test('Orders & Invoicing tab supports partial payment, credit notes & PDF export in Dev Portal', async ({ page }) => {
    await page.goto('/dev-ui');
    await expect(page.getByTestId('auth-user-badge')).toContainText('Admin · b-lightful-default');

    await page.getByTestId('tab-orders').click();
    await expect(page.locator('[data-testid^="invoice-row-"]').first()).toBeVisible();

    // Trigger partial payment, credit note & PDF export on the first unsettled invoice
    await page.locator('[data-testid^="partial-pay-btn-"]').first().click();
    await expect(page.getByTestId('invoicing-status')).toContainText('Recorded partial payment');

    await page.locator('[data-testid^="credit-note-btn-"]').first().click();
    await expect(page.getByTestId('invoicing-status')).toContainText('Credit note CN-2026-');
    await expect(page.locator('[data-testid^="credit-note-row-"]').first()).toBeVisible();

    // Trigger browser PDF file download using EU country profile
    await page.getByTestId('invoice-country-format').selectOption('EU');
    const [download] = await Promise.all([
      page.waitForEvent('download'),
      page.locator('[data-testid^="export-pdf-btn-"]').first().click()
    ]);
    expect(download.suggestedFilename()).toMatch(/^INV-2026-\d+-EU\.pdf$/);
    await expect(page.getByTestId('invoicing-status')).toContainText('Downloaded INV-2026-');
  });

  test('Catalog tab displays tags, out-of-stock status, and supports live search, restock & archive/unarchive', async ({ page }) => {
    await page.goto('/dev-ui');

    // Verify seeded tags and out-of-stock badge render in the Dev Portal
    await expect(page.getByTestId('catalog-row-NVME-ARRAY-24TB')).toContainText('All-Flash');
    await expect(page.getByTestId('catalog-row-OPTIC-QSFP-800G')).toContainText('Out of Stock');

    // Create a dedicated product for UI restock + archive/unarchive lifecycle
    const sku = `UI-LIFE-${Date.now()}`;
    await page.getByTestId('product-sku-input').fill(sku);
    await page.getByTestId('product-name-input').fill('Playwright Lifecycle Transceiver');
    await page.getByTestId('product-category-input').fill('Networking');
    await page.getByTestId('create-product-submit').click();
    await expect(page.getByTestId('product-status')).toContainText(`Product ${sku} created.`);

    // Filter with live search
    await page.getByTestId('catalog-search-input').fill(sku);
    await expect(page.getByTestId(`catalog-row-${sku}`)).toBeVisible();
    await expect(page.getByTestId('catalog-row-SRV-RACK-42U')).toHaveCount(0);

    // Restock +5 via row action
    await page.getByTestId(`restock-btn-${sku}`).click();
    await expect(page.getByTestId('product-status')).toContainText(`Restocked ${sku} (+5).`);

    // Archive -> disappears when Include Archived is unchecked, reappears when checked
    await page.getByTestId(`archive-btn-${sku}`).click();
    await expect(page.getByTestId('product-status')).toContainText(`Product ${sku} archived.`);
    await expect(page.getByTestId(`catalog-row-${sku}`)).toHaveCount(0);

    await page.getByTestId('catalog-include-archived').check();
    await expect(page.getByTestId(`catalog-row-${sku}`)).toContainText('Archived');

    // Unarchive restores product
    await page.getByTestId(`unarchive-btn-${sku}`).click();
    await expect(page.getByTestId('product-status')).toContainText(`Product ${sku} unarchived.`);
    await expect(page.getByTestId(`restock-btn-${sku}`)).toBeVisible();
  });

  test('Auth tab supports Google Sign-In, RBAC enforcement & Multi-Tenant workspace switching', async ({ page }) => {
    await page.goto('/dev-ui');
    await expect(page.getByTestId('auth-user-badge')).toContainText('Admin · b-lightful-default');

    // Open Auth, Google SSO & Multi-Tenancy tab
    await page.getByTestId('tab-auth').click();
    await expect(page.getByTestId('panel-auth')).toBeVisible();

    // 1. Continue with Google -> instant Customer sign-in
    const googleEmail = `ui.google.${Date.now()}@enterprise.io`;
    await page.getByTestId('google-email-input').fill(googleEmail);
    await page.getByTestId('google-name-input').fill('UI Google Buyer');
    await page.getByTestId('google-signin-btn').click();

    await expect(page.getByTestId('auth-status')).toContainText(`Google Sign-In succeeded: ${googleEmail}`);
    await expect(page.getByTestId('auth-user-badge')).toContainText(`Customer · b-lightful-default (Google)`);

    // Customer role cannot view all customers list (RBAC 403 notice shown)
    await page.getByTestId('tab-customers').click();
    await expect(page.getByTestId('customers-access-notice')).toContainText('403');

    // 2. Switch to Acme Industrial tenant Admin -> Catalog shows only Acme tenant products
    await page.getByTestId('tab-auth').click();
    await page.getByTestId('quick-login-acme').click();
    await expect(page.getByTestId('auth-user-badge')).toContainText('Admin · acme-industrial');

    await page.getByTestId('tab-catalog').click();
    await expect(page.getByTestId('catalog-row-ACME-ROBOT-ARM-X1')).toBeVisible();
    await expect(page.getByTestId('catalog-row-SRV-RACK-42U')).toHaveCount(0);

    // 3. SuperAdmin can use the optional tenant scope filter to inspect Acme tenant from Default session
    await page.getByTestId('tab-auth').click();
    await page.getByTestId('quick-login-superadmin').click();
    await expect(page.getByTestId('superadmin-tenant-filter-card')).toBeVisible();
    await page.getByTestId('superadmin-tenant-filter').selectOption('22222222-2222-2222-2222-222222222222');
    await page.getByTestId('superadmin-apply-tenant-btn').click();
    await expect(page.getByTestId('user-row-admin@acme-industrial.io')).toBeVisible();

    // 4. Helios Buyer sibling tenant sees shared group catalog (SRV-RACK-42U) while keeping its own isolated customers
    await page.getByTestId('quick-login-helios').click();
    await expect(page.getByTestId('auth-user-badge')).toContainText('Admin · helios-buyer');
    await page.getByTestId('tab-catalog').click();
    await expect(page.getByTestId('catalog-row-SRV-RACK-42U')).toBeVisible();
    await page.getByTestId('tab-customers').click();
    await expect(page.getByTestId('customer-row-51234098700099')).toBeVisible();
    await expect(page.getByTestId('customer-row-42889123456001')).toHaveCount(0);
  });
});
