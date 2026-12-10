namespace Ordering.Service;

using AutoMapper;
using B2B.BuildingBlocks.Cqrs;
using B2B.BuildingBlocks.Messaging;
using B2B.BuildingBlocks.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Ordering.Service.GraphQL;
using Ordering.Service.Mapping;
using Ordering.Service.Persistence;

public sealed class OrderingSequenceGenerator
{
    private int _sequence = 1001;
    public string NextOrderNumber() => $"PO-2026-{Interlocked.Increment(ref _sequence)}";
}

public static class OrderingServiceRegistration
{
    public static IServiceCollection AddOrderingMicroservice(
        this IServiceCollection services,
        string? sqliteConnectionString = null)
    {
        services.TryAddSingleton<ITenantContext, AsyncLocalTenantContext>();
        services.AddSingleton<OrderingSequenceGenerator>();

        // Register AutoMapper with OrderingAutoMapperProfile
        services.AddAutoMapper(new OrderingAutoMapperProfile());

        // Register EF Core OrderingDbContext backed by SQLite relational engine (Customers, Orders, OrderLines)
        var connString = string.IsNullOrWhiteSpace(sqliteConnectionString)
            ? $"DataSource=ordering_{Guid.NewGuid():N};Mode=Memory;Cache=Shared"
            : sqliteConnectionString;

        var keepAliveConnection = new SqliteConnection(connString);
        keepAliveConnection.Open();
        services.AddSingleton(keepAliveConnection);

        // Pass connString (not the shared keepAliveConnection) so concurrent requests each get
        // an isolated SqliteConnection backed by the same shared-cache in-memory database.
        services.AddDbContext<OrderingDbContext>(options =>
            options.UseSqlite(connString),
            contextLifetime: ServiceLifetime.Transient,
            optionsLifetime: ServiceLifetime.Singleton);

        // Ensure relational tables (Customers, Orders, OrderLines) are created in SQLite
        using (var tempProvider = services.BuildServiceProvider())
        using (var db = tempProvider.GetRequiredService<OrderingDbContext>())
        {
            db.Database.EnsureCreated();
        }

        // Register Order Cancellation Service & CQRS Command/Query Handlers + Ordering GraphQL Subgraph Resolver
        services.AddTransient<IOrderCancellationService, OrderCancellationService>();
        services.AddTransient<ICommandHandler<CreatePurchaseOrderCommand, PurchaseOrderDto>, CreatePurchaseOrderCommandHandler>();
        services.AddTransient<ICommandHandler<CancelPurchaseOrderCommand, OrderCancellationResultDto>, CancelPurchaseOrderCommandHandler>();
        services.AddTransient<ICommandHandler<CancelOrderLineCommand, OrderCancellationResultDto>, CancelOrderLineCommandHandler>();
        services.AddTransient<ICommandHandler<RecordOrderPaymentCommand, PurchaseOrderDto>, RecordOrderPaymentCommandHandler>();
        services.AddTransient<IQueryHandler<GetPurchaseOrdersQuery, IReadOnlyList<PurchaseOrderDto>>, GetPurchaseOrdersQueryHandler>();
        services.AddTransient<IQueryHandler<GetPurchaseOrderByIdQuery, PurchaseOrderDto?>, GetPurchaseOrderByIdQueryHandler>();
        services.AddTransient<IIntegrationEventHandler<InvoicePaymentRecordedIntegrationEvent>, InvoicePaymentRecordedOrderHandler>();
        services.AddTransient<OrderingGraphQLResolver>();

        return services;
    }
}
