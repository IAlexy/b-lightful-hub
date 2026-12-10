namespace B2B.GraphQL.Gateway.GraphQL;

using System.Text.Json;
using B2B.BuildingBlocks.Cqrs;
using B2B.BuildingBlocks.Security;
using Catalog.Service;
using Catalog.Service.GraphQL;
using Customer.Service;
using Customer.Service.GraphQL;
using Delivery.Service;
using Invoicing.Service;
using Ordering.Service;
using Ordering.Service.GraphQL;

public sealed record GraphQLRequest(
    string Query,
    string? OperationName = null,
    Dictionary<string, JsonElement>? Variables = null);

public sealed record GraphQLError(string Message);

public sealed record GraphQLResponse(
    Dictionary<string, object?>? Data,
    IReadOnlyList<GraphQLError>? Errors = null);

/// <summary>
/// Stitched GraphQL node combining data from Ordering.Service, Invoicing.Service, Delivery.Service, and Catalog.Service.
/// </summary>
public sealed record FederatedOrderNode(
    Guid Id,
    string OrderNumber,
    Guid CustomerId,
    CustomerDto Customer,
    string BuyerCompanyName,
    string BuyerVatNumber,
    int PaymentTermsDays,
    string ShippingDestination,
    string Status,
    decimal TotalAmountHt,
    int TotalUnits,
    IReadOnlyList<PurchaseOrderLineDto> Lines,
    B2BInvoiceDto? Invoice,
    B2BShipmentDto? Shipment,
    Guid TenantId = default);

public sealed record B2BDashboardMetrics(
    int TotalProducts,
    int LowStockProducts,
    int TotalOrders,
    decimal TotalOrderVolumeHt,
    int TotalInvoices,
    decimal TotalInvoicedTtc,
    int ActiveShipments);

public sealed class B2BFederatedGraphQLService(
    ISender sender,
    ITenantContext? tenantContext = null)
{
    private readonly ITenantContext _tenantContext = tenantContext ?? new AsyncLocalTenantContext();
    public const string SdlSchema = """
        schema {
          query: Query
          mutation: Mutation
        }

        type Query {
          dashboard: B2BDashboardMetrics!
          catalog(category: String, search: String, tag: String, lowStockOnly: Boolean, inStockOnly: Boolean, includeArchived: Boolean = false): [CatalogProduct!]!
          productById(id: ID!, includeArchived: Boolean = true): CatalogProduct
          productBySku(sku: String!, includeArchived: Boolean = false): CatalogProduct
          validateProductAvailability(sku: String!, requestedQuantity: Int!): ProductAvailabilityCheck!
          catalogCategories(search: String): [CatalogCategory!]!
          productTags(search: String): [ProductTag!]!
          customers(search: String, tag: String): [B2BCustomer!]!
          customerById(id: ID!): B2BCustomer
          customerOrders(customerId: ID!): [PurchaseOrder!]!
          customerInvoices(customerId: ID!): [B2BInvoice!]!
          customerDeliveries(customerId: ID!): [B2BShipment!]!
          customerFavoriteProducts(customerId: ID!): [CustomerFavoriteProduct!]!
          customerWishlist(customerId: ID!): [CustomerWishlistItem!]!
          orders: [FederatedOrderNode!]!
          orderById(id: ID!): FederatedOrderNode
          invoices(status: String, overdueOnly: Boolean, search: String): [B2BInvoice!]!
          invoiceById(id: ID!): B2BInvoice
          creditNotes(invoiceId: ID): [CreditNote!]!
          invoicingSummary: InvoicingSummary!
          shipments: [B2BShipment!]!
        }

        type Mutation {
          createCatalogProduct(sku: String!, name: String!, category: String!, unitPriceHt: Float!, bulkTierMinQuantity: Int!, bulkUnitPriceHt: Float!, initialStock: Int!, unitWeightKg: Float!, description: String, volumePriceTiers: [VolumePriceTierInput!], tagIds: [ID!], tags: [ProductTagInput!]): CatalogProduct!
          archiveCatalogProduct(productId: ID!): CatalogProduct!
          unarchiveCatalogProduct(productId: ID!): CatalogProduct!
          restockCatalogProduct(productId: ID!, quantityAdded: Int!): RestockResult!
          subscribeStockRefillAlert(productId: ID!, email: String!, customerId: ID): StockRefillAlert!
          createCustomer(name: String!, sirenSiret: String!, invoicingAddress: String!, deliveryAddress: String, useInvoicingAddressForDelivery: Boolean = false, contactEmail: String, tags: [CustomTagInput!]): B2BCustomer!
          updateCustomer(customerId: ID!, name: String!, sirenSiret: String!, invoicingAddress: String!, deliveryAddress: String, useInvoicingAddressForDelivery: Boolean = false, contactEmail: String, tags: [CustomTagInput!]): B2BCustomer!
          deleteCustomer(customerId: ID!): Boolean!
          addFavoriteProduct(customerId: ID!, productId: ID!): CustomerFavoriteProduct!
          removeFavoriteProduct(customerId: ID!, productId: ID!): Boolean!
          addToWishlist(customerId: ID!, productId: ID!, note: String, priority: Int = 3): CustomerWishlistItem!
          removeFromWishlist(customerId: ID!, productId: ID!): Boolean!
          createPurchaseOrder(buyerCompanyName: String!, buyerVatNumber: String!, paymentTermsDays: Int!, shippingDestination: String!): FederatedOrderNode!
          cancelOrder(orderId: ID!, reason: String): OrderCancellationResult!
          cancelOrderLine(orderId: ID!, lineId: ID!, reason: String): OrderCancellationResult!
          markInvoicePaid(invoiceId: ID!): B2BInvoice
          recordInvoicePayment(invoiceId: ID!, amountTtc: Float!, paymentMethod: String, reference: String): B2BInvoice!
          issueCreditNote(invoiceId: ID!, amountHt: Float!, reason: String!): CreditNote!
          advanceShipmentStatus(shipmentId: ID!): B2BShipment
        }

        type FederatedOrderNode {
          id: ID!
          orderNumber: String!
          buyerCompanyName: String!
          buyerVatNumber: String!
          paymentTermsDays: Int!
          shippingDestination: String!
          status: String!
          totalAmountHt: Float!
          totalUnits: Int!
          lines: [PurchaseOrderLine!]!
          invoice: B2BInvoice
          shipment: B2BShipment
        }
        """;

    public async Task<GraphQLResponse> ExecuteAsync(GraphQLRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request?.Query))
        {
            return new GraphQLResponse(null, [new GraphQLError("GraphQL query string cannot be empty.")]);
        }

        var q = request.Query.Trim();
        var vars = request.Variables ?? new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (q.StartsWith("mutation", StringComparison.OrdinalIgnoreCase))
            {
                return await ExecuteMutationAsync(q, vars, ct);
            }

            return await ExecuteQueryAsync(q, vars, ct);
        }
        catch (TenantAccessDeniedException ex)
        {
            return new GraphQLResponse(null, [new GraphQLError($"{ex.ErrorCode}: {ex.Message}")]);
        }
        catch (Exception ex)
        {
            return new GraphQLResponse(null, [new GraphQLError(ex.Message)]);
        }
    }

    private async Task<GraphQLResponse> ExecuteQueryAsync(
        string queryText,
        Dictionary<string, JsonElement> vars,
        CancellationToken ct)
    {
        var data = new Dictionary<string, object?>();

        if (ContainsRootField(queryText, "__schema"))
        {
            data["__schema"] = new
            {
                queryType = new { name = "Query" },
                mutationType = new { name = "Mutation" },
                sdl = SdlSchema
            };
        }

        if (ContainsRootField(queryText, "dashboard"))
        {
            var products = await sender.SendQueryAsync<GetCatalogProductsQuery, IReadOnlyList<CatalogProductDto>>(new GetCatalogProductsQuery(), ct);
            var orders = await sender.SendQueryAsync<GetPurchaseOrdersQuery, IReadOnlyList<PurchaseOrderDto>>(new GetPurchaseOrdersQuery(), ct);
            var invoices = await sender.SendQueryAsync<GetInvoicesQuery, IReadOnlyList<B2BInvoiceDto>>(new GetInvoicesQuery(), ct);
            var shipments = await sender.SendQueryAsync<GetShipmentsQuery, IReadOnlyList<B2BShipmentDto>>(new GetShipmentsQuery(), ct);

            data["dashboard"] = new B2BDashboardMetrics(
                TotalProducts: products.Count,
                LowStockProducts: products.Count(p => p.IsLowStock),
                TotalOrders: orders.Count,
                TotalOrderVolumeHt: orders.Sum(o => o.TotalAmountHt),
                TotalInvoices: invoices.Count,
                TotalInvoicedTtc: invoices.Sum(i => i.TotalTtc),
                ActiveShipments: shipments.Count(s => s.Status != "Delivered"));
        }

        if (ContainsRootField(queryText, "catalog"))
        {
            data["catalog"] = await sender.SendQueryAsync<GetCatalogProductsQuery, IReadOnlyList<CatalogProductDto>>(
                new GetCatalogProductsQuery(
                    Category: TryGetStringVar(vars, "category"),
                    Search: TryGetStringVar(vars, "search"),
                    Tag: TryGetStringVar(vars, "tag"),
                    LowStockOnly: TryGetNullableBoolVar(vars, "lowStockOnly"),
                    InStockOnly: TryGetNullableBoolVar(vars, "inStockOnly"),
                    IncludeArchived: vars.TryGetValue("includeArchived", out var incEl) && incEl.ValueKind == JsonValueKind.True), ct);
        }

        if (ContainsRootField(queryText, "productById"))
        {
            var idStr = TryGetStringVar(vars, "id") ?? TryGetStringVar(vars, "productId");
            data["productById"] = Guid.TryParse(idStr, out var pid)
                ? await sender.SendQueryAsync<GetCatalogProductByIdQuery, CatalogProductDto?>(new GetCatalogProductByIdQuery(pid), ct)
                : null;
        }

        if (ContainsRootField(queryText, "productBySku"))
        {
            var sku = TryGetStringVar(vars, "sku") ?? "SRV-RACK-42U";
            data["productBySku"] = await sender.SendQueryAsync<GetCatalogProductBySkuQuery, CatalogProductDto?>(
                new GetCatalogProductBySkuQuery(sku), ct);
        }

        if (ContainsRootField(queryText, "validateProductAvailability"))
        {
            var sku = TryGetStringVar(vars, "sku") ?? string.Empty;
            var qty = TryGetIntVar(vars, "requestedQuantity", 1);
            data["validateProductAvailability"] = await sender.SendQueryAsync<ValidateProductAvailabilityQuery, ProductAvailabilityCheckDto>(
                new ValidateProductAvailabilityQuery(sku, qty), ct);
        }

        if (ContainsRootField(queryText, "catalogCategories"))
        {
            data["catalogCategories"] = await sender.SendQueryAsync<GetCatalogCategoriesQuery, IReadOnlyList<CatalogCategoryDto>>(
                new GetCatalogCategoriesQuery(TryGetStringVar(vars, "search")), ct);
        }

        if (ContainsRootField(queryText, "productTags"))
        {
            data["productTags"] = await sender.SendQueryAsync<GetProductTagsQuery, IReadOnlyList<ProductTagDto>>(
                new GetProductTagsQuery(TryGetStringVar(vars, "search")), ct);
        }

        if (ContainsRootField(queryText, "customers"))
        {
            EnsureRole("customers", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin);
            var search = TryGetStringVar(vars, "search");
            var tag = TryGetStringVar(vars, "tag");
            data["customers"] = await sender.SendQueryAsync<GetB2BCustomersQuery, IReadOnlyList<B2BCustomerDto>>(
                new GetB2BCustomersQuery(search, tag), ct);
        }

        if (ContainsRootField(queryText, "customerById"))
        {
            var idStr = TryGetStringVar(vars, "id") ?? TryGetStringVar(vars, "customerId");
            data["customerById"] = Guid.TryParse(idStr, out var cid)
                ? await sender.SendQueryAsync<GetB2BCustomerByIdQuery, B2BCustomerDto?>(new GetB2BCustomerByIdQuery(cid), ct)
                : null;
        }

        if (ContainsRootField(queryText, "customerOrders"))
        {
            var idStr = TryGetStringVar(vars, "customerId") ?? TryGetStringVar(vars, "id");
            if (!Guid.TryParse(idStr, out var cid))
            {
                throw new ArgumentException("Valid customerId variable is required for customerOrders.");
            }
            data["customerOrders"] = await sender.SendQueryAsync<GetCustomerOrdersQuery, IReadOnlyList<PurchaseOrderDto>>(
                new GetCustomerOrdersQuery(cid), ct);
        }

        if (ContainsRootField(queryText, "customerInvoices"))
        {
            var idStr = TryGetStringVar(vars, "customerId") ?? TryGetStringVar(vars, "id");
            if (!Guid.TryParse(idStr, out var cid))
            {
                throw new ArgumentException("Valid customerId variable is required for customerInvoices.");
            }
            data["customerInvoices"] = await sender.SendQueryAsync<GetCustomerInvoicesQuery, IReadOnlyList<B2BInvoiceDto>>(
                new GetCustomerInvoicesQuery(cid), ct);
        }

        if (ContainsRootField(queryText, "customerDeliveries"))
        {
            var idStr = TryGetStringVar(vars, "customerId") ?? TryGetStringVar(vars, "id");
            if (!Guid.TryParse(idStr, out var cid))
            {
                throw new ArgumentException("Valid customerId variable is required for customerDeliveries.");
            }
            data["customerDeliveries"] = await sender.SendQueryAsync<GetCustomerDeliveriesQuery, IReadOnlyList<B2BShipmentDto>>(
                new GetCustomerDeliveriesQuery(cid), ct);
        }

        if (ContainsRootField(queryText, "customerFavoriteProducts"))
        {
            var idStr = TryGetStringVar(vars, "customerId") ?? TryGetStringVar(vars, "id");
            if (!Guid.TryParse(idStr, out var cid))
            {
                throw new ArgumentException("Valid customerId variable is required for customerFavoriteProducts.");
            }
            data["customerFavoriteProducts"] = await sender.SendQueryAsync<GetCustomerFavoriteProductsQuery, IReadOnlyList<CustomerFavoriteProductDto>>(
                new GetCustomerFavoriteProductsQuery(cid), ct);
        }

        if (ContainsRootField(queryText, "customerWishlist"))
        {
            var idStr = TryGetStringVar(vars, "customerId") ?? TryGetStringVar(vars, "id");
            if (!Guid.TryParse(idStr, out var cid))
            {
                throw new ArgumentException("Valid customerId variable is required for customerWishlist.");
            }
            data["customerWishlist"] = await sender.SendQueryAsync<GetCustomerWishlistQuery, IReadOnlyList<CustomerWishlistItemDto>>(
                new GetCustomerWishlistQuery(cid), ct);
        }

        if (ContainsRootField(queryText, "orders"))
        {
            var buyerVat = TryGetStringVar(vars, "buyerVatNumber");
            var orders = await sender.SendQueryAsync<GetPurchaseOrdersQuery, IReadOnlyList<PurchaseOrderDto>>(
                new GetPurchaseOrdersQuery(buyerVat), ct);
            var federated = new List<FederatedOrderNode>(orders.Count);

            foreach (var order in orders)
            {
                federated.Add(await StitchOrderNodeAsync(order, ct));
            }

            data["orders"] = federated;
        }

        if (ContainsRootField(queryText, "orderById"))
        {
            var idStr = TryGetStringVar(vars, "id");
            if (Guid.TryParse(idStr, out var orderId))
            {
                var order = await sender.SendQueryAsync<GetPurchaseOrderByIdQuery, PurchaseOrderDto?>(new GetPurchaseOrderByIdQuery(orderId), ct);
                data["orderById"] = order is null ? null : await StitchOrderNodeAsync(order, ct);
            }
            else
            {
                data["orderById"] = null;
            }
        }

        if (ContainsRootField(queryText, "invoices"))
        {
            data["invoices"] = await sender.SendQueryAsync<GetInvoicesQuery, IReadOnlyList<B2BInvoiceDto>>(
                new GetInvoicesQuery(
                    Status: TryGetStringVar(vars, "status"),
                    OverdueOnly: TryGetNullableBoolVar(vars, "overdueOnly"),
                    Search: TryGetStringVar(vars, "search")), ct);
        }

        if (ContainsRootField(queryText, "invoiceById"))
        {
            var idStr = TryGetStringVar(vars, "id") ?? TryGetStringVar(vars, "invoiceId");
            data["invoiceById"] = Guid.TryParse(idStr, out var iid)
                ? await sender.SendQueryAsync<GetInvoiceByIdQuery, B2BInvoiceDto?>(new GetInvoiceByIdQuery(iid), ct)
                : null;
        }

        if (ContainsRootField(queryText, "creditNotes"))
        {
            var invStr = TryGetStringVar(vars, "invoiceId");
            Guid? invId = Guid.TryParse(invStr, out var parsed) ? parsed : null;
            data["creditNotes"] = await sender.SendQueryAsync<GetCreditNotesQuery, IReadOnlyList<CreditNoteDto>>(
                new GetCreditNotesQuery(invId), ct);
        }

        if (ContainsRootField(queryText, "invoicingSummary"))
        {
            data["invoicingSummary"] = await sender.SendQueryAsync<GetInvoicingSummaryQuery, InvoicingSummaryDto>(
                new GetInvoicingSummaryQuery(), ct);
        }

        if (ContainsRootField(queryText, "shipments"))
        {
            data["shipments"] = await sender.SendQueryAsync<GetShipmentsQuery, IReadOnlyList<B2BShipmentDto>>(new GetShipmentsQuery(), ct);
        }

        if (data.Count == 0)
        {
            return new GraphQLResponse(null, [new GraphQLError("Unknown GraphQL query root field.")]);
        }

        return new GraphQLResponse(data);
    }

    private async Task<GraphQLResponse> ExecuteMutationAsync(
        string mutationText,
        Dictionary<string, JsonElement> vars,
        CancellationToken ct)
    {
        var data = new Dictionary<string, object?>();

        if (ContainsRootField(mutationText, "createCatalogProduct"))
        {
            EnsureRole("createCatalogProduct", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin, B2BRoles.Supplier);
            var cmd = new CreateCatalogProductCommand(
                Sku: TryGetStringVar(vars, "sku") ?? "NEW-SKU-01",
                Name: TryGetStringVar(vars, "name") ?? "New B2B Equipment",
                Category: TryGetStringVar(vars, "category") ?? "Hardware",
                UnitPriceHt: TryGetDecimalVar(vars, "unitPriceHt", 1000m),
                BulkTierMinQuantity: TryGetIntVar(vars, "bulkTierMinQuantity", 5),
                BulkUnitPriceHt: TryGetDecimalVar(vars, "bulkUnitPriceHt", 850m),
                InitialStock: TryGetIntVar(vars, "initialStock", 25),
                UnitWeightKg: TryGetDoubleVar(vars, "unitWeightKg", 10.0),
                Description: TryGetStringVar(vars, "description"),
                VolumePriceTiers: CatalogGraphQLResolver.ParseVolumeTiers(vars, "volumePriceTiers"),
                TagIds: CatalogGraphQLResolver.ParseGuidList(vars, "tagIds"),
                Tags: CatalogGraphQLResolver.ParseProductTags(vars));

            data["createCatalogProduct"] = await sender.SendCommandAsync<CreateCatalogProductCommand, CatalogProductDto>(cmd, ct);
        }

        await ExecuteCatalogAndWishlistMutationsAsync(mutationText, vars, data, ct);

        if (ContainsRootField(mutationText, "createCustomer"))
        {
            EnsureRole("createCustomer", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin);
            var cmd = new CreateB2BCustomerCommand(
                Name: TryGetStringVar(vars, "name") ?? string.Empty,
                SirenSiret: TryGetStringVar(vars, "sirenSiret") ?? string.Empty,
                InvoicingAddress: TryGetStringVar(vars, "invoicingAddress") ?? string.Empty,
                DeliveryAddress: TryGetStringVar(vars, "deliveryAddress"),
                UseInvoicingAddressForDelivery: vars.TryGetValue("useInvoicingAddressForDelivery", out var bEl) && bEl.ValueKind == JsonValueKind.True,
                ContactEmail: TryGetStringVar(vars, "contactEmail"),
                PhoneNumber: TryGetStringVar(vars, "phoneNumber"),
                TagIds: CustomerGraphQLResolver.ParseGuidList(vars, "tagIds"),
                Tags: CustomerGraphQLResolver.ParseTags(vars));

            data["createCustomer"] = await sender.SendCommandAsync<CreateB2BCustomerCommand, B2BCustomerDto>(cmd, ct);
        }

        if (ContainsRootField(mutationText, "updateCustomer"))
        {
            EnsureRole("updateCustomer", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin);
            var cidStr = TryGetStringVar(vars, "customerId") ?? TryGetStringVar(vars, "id");
            if (!Guid.TryParse(cidStr, out var cid))
            {
                throw new ArgumentException("Valid customerId variable is required for updateCustomer.");
            }

            var cmd = new UpdateB2BCustomerCommand(
                CustomerId: cid,
                Name: TryGetStringVar(vars, "name") ?? string.Empty,
                SirenSiret: TryGetStringVar(vars, "sirenSiret") ?? string.Empty,
                InvoicingAddress: TryGetStringVar(vars, "invoicingAddress") ?? string.Empty,
                DeliveryAddress: TryGetStringVar(vars, "deliveryAddress"),
                UseInvoicingAddressForDelivery: vars.TryGetValue("useInvoicingAddressForDelivery", out var bEl) && bEl.ValueKind == JsonValueKind.True,
                ContactEmail: TryGetStringVar(vars, "contactEmail"),
                PhoneNumber: TryGetStringVar(vars, "phoneNumber"),
                TagIds: CustomerGraphQLResolver.ParseGuidList(vars, "tagIds"),
                Tags: CustomerGraphQLResolver.ParseTags(vars));

            data["updateCustomer"] = await sender.SendCommandAsync<UpdateB2BCustomerCommand, B2BCustomerDto>(cmd, ct);
        }

        if (ContainsRootField(mutationText, "deleteCustomer"))
        {
            EnsureRole("deleteCustomer", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin);
            var cidStr = TryGetStringVar(vars, "customerId") ?? TryGetStringVar(vars, "id");
            if (!Guid.TryParse(cidStr, out var cid))
            {
                throw new ArgumentException("Valid customerId variable is required for deleteCustomer.");
            }

            data["deleteCustomer"] = await sender.SendCommandAsync<DeleteB2BCustomerCommand, bool>(
                new DeleteB2BCustomerCommand(cid), ct);
        }

        if (ContainsRootField(mutationText, "createPurchaseOrder") || ContainsRootField(mutationText, "createOrder"))
        {
            EnsureRole("createPurchaseOrder", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin, B2BRoles.Customer);
            var items = ParseOrderLineRequests(vars);
            var cmd = new CreatePurchaseOrderCommand(
                BuyerCompanyName: TryGetStringVar(vars, "buyerCompanyName") ?? "Enterprise Corp SAS",
                BuyerVatNumber: TryGetStringVar(vars, "buyerVatNumber") ?? "FR9988776655",
                PaymentTermsDays: TryGetIntVar(vars, "paymentTermsDays", 30),
                ShippingDestination: TryGetStringVar(vars, "shippingDestination") ?? "Lyon Hub Logistique, France",
                Items: items,
                AutoConfirm: true,
                ContactEmail: TryGetStringVar(vars, "contactEmail"));

            var createdOrder = await sender.SendCommandAsync<CreatePurchaseOrderCommand, PurchaseOrderDto>(cmd, ct);
            var stitched = await StitchOrderNodeAsync(createdOrder, ct);

            if (ContainsRootField(mutationText, "createOrder"))
            {
                data["createOrder"] = stitched;
            }
            if (ContainsRootField(mutationText, "createPurchaseOrder"))
            {
                data["createPurchaseOrder"] = stitched;
            }
        }

        if (ContainsRootField(mutationText, "cancelOrder"))
        {
            EnsureRole("cancelOrder", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin, B2BRoles.Customer);
            var orderIdStr = TryGetStringVar(vars, "orderId") ?? TryGetStringVar(vars, "id");
            if (!Guid.TryParse(orderIdStr, out var orderId))
            {
                throw new ArgumentException("Valid orderId variable is required for cancelOrder.");
            }

            var reason = TryGetStringVar(vars, "reason");
            data["cancelOrder"] = await sender.SendCommandAsync<CancelPurchaseOrderCommand, OrderCancellationResultDto>(
                new CancelPurchaseOrderCommand(orderId, reason), ct);
        }

        if (ContainsRootField(mutationText, "cancelOrderLine"))
        {
            EnsureRole("cancelOrderLine", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin, B2BRoles.Customer);
            var orderIdStr = TryGetStringVar(vars, "orderId");
            var lineIdStr = TryGetStringVar(vars, "lineId") ?? TryGetStringVar(vars, "orderLineId");
            if (!Guid.TryParse(orderIdStr, out var orderId) || !Guid.TryParse(lineIdStr, out var lineId))
            {
                throw new ArgumentException("Valid orderId and lineId variables are required for cancelOrderLine.");
            }

            var reason = TryGetStringVar(vars, "reason");
            data["cancelOrderLine"] = await sender.SendCommandAsync<CancelOrderLineCommand, OrderCancellationResultDto>(
                new CancelOrderLineCommand(orderId, lineId, reason), ct);
        }

        if (ContainsRootField(mutationText, "markInvoicePaid"))
        {
            EnsureRole("markInvoicePaid", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin);
            var invoiceIdStr = TryGetStringVar(vars, "invoiceId");
            if (Guid.TryParse(invoiceIdStr, out var invoiceId))
            {
                data["markInvoicePaid"] = await sender.SendCommandAsync<MarkInvoicePaidCommand, B2BInvoiceDto?>(
                    new MarkInvoicePaidCommand(invoiceId), ct);
            }
        }

        if (ContainsRootField(mutationText, "recordInvoicePayment"))
        {
            EnsureRole("recordInvoicePayment", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin);
            var invoiceId = ParseRequiredGuid(vars, "invoiceId", "id", "recordInvoicePayment");
            var amountTtc = TryGetDecimalVar(vars, "amountTtc", 0m);
            var method = TryGetStringVar(vars, "paymentMethod") ?? "BankTransfer";
            var reference = TryGetStringVar(vars, "reference");
            data["recordInvoicePayment"] = await sender.SendCommandAsync<RecordInvoicePaymentCommand, B2BInvoiceDto>(
                new RecordInvoicePaymentCommand(invoiceId, amountTtc, method, reference), ct);
        }

        if (ContainsRootField(mutationText, "issueCreditNote"))
        {
            EnsureRole("issueCreditNote", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin);
            var invoiceId = ParseRequiredGuid(vars, "invoiceId", "id", "issueCreditNote");
            var amountHt = TryGetDecimalVar(vars, "amountHt", 0m);
            var reason = TryGetStringVar(vars, "reason") ?? string.Empty;
            data["issueCreditNote"] = await sender.SendCommandAsync<IssueCreditNoteCommand, CreditNoteDto>(
                new IssueCreditNoteCommand(invoiceId, amountHt, reason), ct);
        }

        if (ContainsRootField(mutationText, "advanceShipmentStatus"))
        {
            EnsureRole("advanceShipmentStatus", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin, B2BRoles.Supplier);
            var shipmentIdStr = TryGetStringVar(vars, "shipmentId");
            if (Guid.TryParse(shipmentIdStr, out var shipmentId))
            {
                data["advanceShipmentStatus"] = await sender.SendCommandAsync<AdvanceShipmentStatusCommand, B2BShipmentDto?>(
                    new AdvanceShipmentStatusCommand(shipmentId), ct);
            }
        }

        if (data.Count == 0)
        {
            return new GraphQLResponse(null, [new GraphQLError("Unknown GraphQL mutation field.")]);
        }

        return new GraphQLResponse(data);
    }

    private async Task ExecuteCatalogAndWishlistMutationsAsync(
        string mutationText,
        Dictionary<string, JsonElement> vars,
        Dictionary<string, object?> data,
        CancellationToken ct)
    {
        if (ContainsRootField(mutationText, "archiveCatalogProduct"))
        {
            EnsureRole("archiveCatalogProduct", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin, B2BRoles.Supplier);
            var pid = ParseRequiredGuid(vars, "productId", "id", "archiveCatalogProduct");
            data["archiveCatalogProduct"] = await sender.SendCommandAsync<ArchiveCatalogProductCommand, CatalogProductDto>(
                new ArchiveCatalogProductCommand(pid), ct);
        }

        if (ContainsRootField(mutationText, "unarchiveCatalogProduct"))
        {
            EnsureRole("unarchiveCatalogProduct", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin, B2BRoles.Supplier);
            var pid = ParseRequiredGuid(vars, "productId", "id", "unarchiveCatalogProduct");
            data["unarchiveCatalogProduct"] = await sender.SendCommandAsync<UnarchiveCatalogProductCommand, CatalogProductDto>(
                new UnarchiveCatalogProductCommand(pid), ct);
        }

        if (ContainsRootField(mutationText, "restockCatalogProduct"))
        {
            EnsureRole("restockCatalogProduct", B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin, B2BRoles.Supplier);
            var pid = ParseRequiredGuid(vars, "productId", "id", "restockCatalogProduct");
            var qty = TryGetIntVar(vars, "quantityAdded", 0);
            data["restockCatalogProduct"] = await sender.SendCommandAsync<RestockCatalogProductCommand, RestockResultDto>(
                new RestockCatalogProductCommand(pid, qty), ct);
        }

        if (ContainsRootField(mutationText, "subscribeStockRefillAlert"))
        {
            var pid = ParseRequiredGuid(vars, "productId", "id", "subscribeStockRefillAlert");
            var email = TryGetStringVar(vars, "email") ?? string.Empty;
            var cidStr = TryGetStringVar(vars, "customerId");
            Guid? cid = Guid.TryParse(cidStr, out var parsedCid) ? parsedCid : null;
            data["subscribeStockRefillAlert"] = await sender.SendCommandAsync<SubscribeStockRefillAlertCommand, StockRefillAlertDto>(
                new SubscribeStockRefillAlertCommand(pid, email, cid), ct);
        }

        if (ContainsRootField(mutationText, "addFavoriteProduct"))
        {
            var cid = ParseRequiredGuid(vars, "customerId", "id", "addFavoriteProduct");
            var pid = ParseRequiredGuid(vars, "productId", "productId", "addFavoriteProduct");
            data["addFavoriteProduct"] = await sender.SendCommandAsync<AddManualFavoriteProductCommand, CustomerFavoriteProductDto>(
                new AddManualFavoriteProductCommand(cid, pid), ct);
        }

        if (ContainsRootField(mutationText, "removeFavoriteProduct"))
        {
            var cid = ParseRequiredGuid(vars, "customerId", "id", "removeFavoriteProduct");
            var pid = ParseRequiredGuid(vars, "productId", "productId", "removeFavoriteProduct");
            data["removeFavoriteProduct"] = await sender.SendCommandAsync<RemoveManualFavoriteProductCommand, bool>(
                new RemoveManualFavoriteProductCommand(cid, pid), ct);
        }

        if (ContainsRootField(mutationText, "addToWishlist"))
        {
            var cid = ParseRequiredGuid(vars, "customerId", "id", "addToWishlist");
            var pid = ParseRequiredGuid(vars, "productId", "productId", "addToWishlist");
            var note = TryGetStringVar(vars, "note");
            var priority = TryGetIntVar(vars, "priority", 3);
            data["addToWishlist"] = await sender.SendCommandAsync<AddProductToWishlistCommand, CustomerWishlistItemDto>(
                new AddProductToWishlistCommand(cid, pid, note, priority), ct);
        }

        if (ContainsRootField(mutationText, "removeFromWishlist"))
        {
            var cid = ParseRequiredGuid(vars, "customerId", "id", "removeFromWishlist");
            var pid = ParseRequiredGuid(vars, "productId", "productId", "removeFromWishlist");
            data["removeFromWishlist"] = await sender.SendCommandAsync<RemoveProductFromWishlistCommand, bool>(
                new RemoveProductFromWishlistCommand(cid, pid), ct);
        }
    }

    private static Guid ParseRequiredGuid(Dictionary<string, JsonElement> vars, string primaryKey, string fallbackKey, string operationName)
    {
        var raw = TryGetStringVar(vars, primaryKey) ?? TryGetStringVar(vars, fallbackKey);
        if (!Guid.TryParse(raw, out var parsed))
        {
            throw new ArgumentException($"Valid {primaryKey} variable is required for {operationName}.");
        }

        return parsed;
    }

    private static bool? TryGetNullableBoolVar(Dictionary<string, JsonElement> vars, string key) =>
        vars.TryGetValue(key, out var el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
            ? el.GetBoolean()
            : null;

    private async Task<FederatedOrderNode> StitchOrderNodeAsync(PurchaseOrderDto order, CancellationToken ct)
    {
        var invoice = await sender.SendQueryAsync<GetInvoiceByOrderIdQuery, B2BInvoiceDto?>(
            new GetInvoiceByOrderIdQuery(order.Id), ct);
        var shipment = await sender.SendQueryAsync<GetShipmentByOrderIdQuery, B2BShipmentDto?>(
            new GetShipmentByOrderIdQuery(order.Id), ct);

        return new FederatedOrderNode(
            order.Id,
            order.OrderNumber,
            order.CustomerId,
            order.Customer,
            order.BuyerCompanyName,
            order.BuyerVatNumber,
            order.PaymentTermsDays,
            order.ShippingDestination,
            order.Status,
            order.TotalAmountHt,
            order.TotalUnits,
            order.Lines,
            invoice,
            shipment,
            order.TenantId);
    }

    private void EnsureRole(string operationName, params string[] allowedRoles)
    {
        if (!_tenantContext.IsAuthenticated)
        {
            return;
        }

        if (!_tenantContext.IsInRole(allowedRoles))
        {
            throw new UnauthorizedAccessException(
                $"FORBIDDEN: Role '{_tenantContext.Role ?? "Unknown"}' is not permitted to execute '{operationName}'.");
        }
    }

    private static bool ContainsRootField(string query, string fieldName) =>
        System.Text.RegularExpressions.Regex.IsMatch(
            query,
            $@"\b{System.Text.RegularExpressions.Regex.Escape(fieldName)}\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(1));

    private static string? TryGetStringVar(Dictionary<string, JsonElement> vars, string key) =>
        vars.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int TryGetIntVar(Dictionary<string, JsonElement> vars, string key, int fallback) =>
        vars.TryGetValue(key, out var el) && el.TryGetInt32(out var val) ? val : fallback;

    private static decimal TryGetDecimalVar(Dictionary<string, JsonElement> vars, string key, decimal fallback) =>
        vars.TryGetValue(key, out var el) && el.TryGetDecimal(out var val) ? val : fallback;

    private static double TryGetDoubleVar(Dictionary<string, JsonElement> vars, string key, double fallback) =>
        vars.TryGetValue(key, out var el) && el.TryGetDouble(out var val) ? val : fallback;

    private static IReadOnlyList<OrderLineRequest> ParseOrderLineRequests(Dictionary<string, JsonElement> vars)
    {
        if (vars.TryGetValue("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
        {
            var list = new List<OrderLineRequest>();
            foreach (var item in itemsEl.EnumerateArray())
            {
                var sku = item.TryGetProperty("sku", out var s) ? s.GetString() ?? "SRV-RACK-42U" : "SRV-RACK-42U";
                var qty = item.TryGetProperty("quantity", out var q) && q.TryGetInt32(out var qv) ? qv : 1;
                list.Add(new OrderLineRequest(sku, qty));
            }
            if (list.Count > 0) return list;
        }

        return [new OrderLineRequest("SRV-RACK-42U", 5)];
    }
}
