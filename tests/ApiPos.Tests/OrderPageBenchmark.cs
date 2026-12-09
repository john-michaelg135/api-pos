using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Api.Contracts.OrderManagement;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit.Abstractions;

namespace ApiPos.Tests;

/// <summary>
/// Issue #101: measures one Order Management page (commands, database time, answer size) on a seeded scratch
/// PostgreSQL database shaped like the deployed branch (about 900 completed orders, some with long histories).
/// Opt-in: set POS_BENCH_POSTGRES to a server connection string. POS_BENCH_RTT_MS adds that delay to every command,
/// as a stand-in for the round trip to a remote database (the deployed one measured about 141 ms a command).
/// </summary>
public class OrderPageBenchmark(ITestOutputHelper output)
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("POS_BENCH_POSTGRES");
    private static readonly int RttMs = int.TryParse(Environment.GetEnvironmentVariable("POS_BENCH_RTT_MS"), out var ms) ? ms : 0;

    private sealed class Meter(int rttMs) : DbCommandInterceptor
    {
        public int Commands;
        public double DbMs;
        public readonly List<string> Sql = [];

        private async Task Wait() { if (rttMs > 0) await Task.Delay(rttMs); }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await Wait();
            return result;
        }

        public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            await Wait();
            return result;
        }

        public readonly List<double> Full = [];

        public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            Full.Add(eventData.Duration.TotalMilliseconds);
            return result;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            Commands++;
            DbMs += eventData.Duration.TotalMilliseconds;
            Sql.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result,
            CancellationToken cancellationToken = default)
        {
            Commands++;
            DbMs += eventData.Duration.TotalMilliseconds;
            Sql.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private static readonly DateTime T0 = new(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);

    private static void Seed(PosDbContext db)
    {
        var random = new Random(101);
        db.Locations.Add(new Location { LocationId = 1, LocationName = "Antipolo", CreatedAt = T0 });
        db.Locations.Add(new Location { LocationId = 2, LocationName = "Makati", CreatedAt = T0 });
        for (var p = 1; p <= 20; p++)
        {
            db.Products.Add(new Product { ProductId = p, ProductName = $"Product {p}", ProductCategory = "Spreads" });
            db.ProductVariations.Add(new ProductVariation { VariationId = p, ProductId = p, VariationName = $"SKU-{p}|Jar|250g" });
        }
        db.PosUserLocations.Add(new PosUserLocation { AuthUserId = "portal-1", LocationId = 1, IsPrimary = true });
        for (var s = 1; s <= 8; s++)
            db.PosStaffUsers.Add(new PosStaffUser { Id = s, AuthUserId = $"portal-{s}", Username = $"staff{s}", DisplayName = $"Staff {s}", FirstSeenAt = T0, LastSeenAt = T0 });

        string[] statuses = ["Completed", "Completed", "Completed", "Completed", "Completed", "Delivered", "Processing", "Shipped", "Paid", "Refunded", "Voided", "Cancelled", "Refund Requested", "Void Requested"];
        var id = 0;
        for (var n = 0; n < 1300; n++)
        {
            id++;
            var location = n % 10 == 9 ? 2 : 1;
            var status = n < 900 ? "Completed" : statuses[random.Next(statuses.Length)];
            var type = n % 7 == 0 ? "Institutional" : "Walk-in";
            var created = T0.AddMinutes(n * 180);
            var order = new Order
            {
                OrderId = id, OrderNumber = $"ORD-{id:00000}", OrderType = type, OrderSource = "POS", LocationId = location,
                PaymentMethod = n % 5 == 0 ? "GCash" : "Cash", PaymentStatus = "Paid", OrderStatus = status, TotalAmount = 0,
                ContactPerson = type == "Institutional" ? $"Contact {n}" : null, CreatedAt = created, UpdatedAt = created,
                SubmittedBy = 1 + n % 8,
            };
            db.Orders.Add(order);
            var lines = 1 + random.Next(4);
            for (var l = 0; l < lines; l++)
            {
                var variation = 1 + random.Next(20);
                db.OrderItems.Add(new OrderItem { OrderId = id, VariationId = variation, Quantity = 1 + random.Next(5), UnitPrice = 120m, Subtotal = 120m });
            }
            order.TotalAmount = 120m * lines;
            db.Payments.Add(new Payment { PaymentId = id, OrderId = id, AmountPaid = order.TotalAmount, PaymentChannel = order.PaymentMethod, PaymentStatus = "Success", PaidAt = created });
            // Ordinary orders carry 3 status changes; every 25th has a long history (30 changes).
            var changes = n % 25 == 0 ? 30 : 3;
            for (var h = 0; h < changes; h++)
                db.OrderStatusHistories.Add(new OrderStatusHistory
                {
                    OrderId = id, OldStatus = h == 0 ? "Pending" : "Processing", NewStatus = h == changes - 1 ? status : "Processing",
                    ChangedBy = 1 + (n + h) % 8, Remarks = n % 25 == 0 ? $"Step {h}" : null, CreatedAt = created.AddMinutes(h + 1),
                });
            if (n % 11 == 0)
            {
                db.OrderStatusHistories.Add(new OrderStatusHistory { OrderId = id, OldStatus = "Refund Requested", NewStatus = "Completed", Remarks = n % 22 == 0 ? "Refund rejected: no receipt" : "Partial refund approved", CreatedAt = created.AddHours(5) });
                db.RefundRequests.Add(new RefundRequest { OrderId = id, VariationId = 1, LocationId = location, QuantityToReturn = 1, Reason = "Damaged", Status = n % 22 == 0 ? "Rejected" : "Approved", RefundAmount = 120m, CreatedAt = created.AddHours(4), UpdatedAt = created.AddHours(5) });
                db.OrderRefundProofs.Add(new OrderRefundProof { OrderId = id, ProofFileId = Guid.NewGuid(), CreatedAt = created.AddHours(4) });
            }
            if (type == "Institutional" && status is "Completed" or "Delivered")
                db.OrderDeliveryConfirmations.Add(new OrderDeliveryConfirmation { OrderId = id, ReceivedBy = "Receiver", DeliveredAt = created.AddHours(3), ProofFileId = Guid.NewGuid(), ConfirmedBy = 2, ConfirmedByName = "Staff 2", CreatedAt = created.AddHours(3) });
            if (order.PaymentMethod == "GCash")
                db.GcashPaymentEvidence.Add(new GcashPaymentEvidence { OrderId = id, PaymentId = id, Stage = GcashPaymentStages.Full, Amount = order.TotalAmount, ReferenceNumber = $"REF{id:0000000000}", ReceiptFileId = Guid.NewGuid(), ConfirmedAt = created, ConfirmedByName = "Staff 3" });
        }
        db.SaveChanges();
        db.Database.ExecuteSqlRaw("ANALYZE");
    }

    [Fact]
    public async Task Completed_pages_one_to_three()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        var name = $"pos_order_bench_{Guid.NewGuid():N}";
        var admin = new NpgsqlConnectionStringBuilder(Server) { Database = "postgres", Pooling = false }.ConnectionString;
        var connection = new NpgsqlConnectionStringBuilder(Server) { Database = name }.ConnectionString;
        try
        {
            await using (var setup = new PosDbContext(new DbContextOptionsBuilder<PosDbContext>().UseNpgsql(connection).Options))
            {
                await setup.GetService<IMigrator>().MigrateAsync();
                Seed(setup);
            }

            var manager = PosHarness.Staff("portal-1", "Mira Reyes", "Manager", 1);
            output.WriteLine($"rtt per command (simulated): {RttMs} ms");
            foreach (var (tab, page) in new[] { ("completed", 1), ("completed", 1), ("completed", 2), ("completed", 3), ("active", 1), ("refunds", 1) })
            {
                var meter = new Meter(RttMs);
                await using var db = new PosDbContext(new DbContextOptionsBuilder<PosDbContext>().UseNpgsql(connection).AddInterceptors(meter).Options);
                var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
                Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, db);
                var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext
                {
                    RequestServices = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services),
                } };
                accessor.HttpContext.Items["CurrentUser"] = manager;
                var audit = new AuditLogService(new FakeAuditWriter(), accessor,
                    new Applications.Audit.AuditDeliveryOptions { Requested = false }, new ListLogger<AuditLogService>());
                var service = new OrderManagementService(db, new NoopInventory(), accessor, audit, new PosStaffIdentity(db, accessor));
                var clock = Stopwatch.StartNew();
                var answer = await service.GetOrderPageAsync(new OrderPageQueryDto { Tab = tab, Page = page, PageSize = 12, LocationId = 1 });
                clock.Stop();
                var bytes = JsonSerializer.SerializeToUtf8Bytes(answer, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Length;
                output.WriteLine($"{tab} p{page}: total {answer.Total}, rows {answer.Items.Count}, app {clock.Elapsed.TotalMilliseconds:0.0} ms, " +
                                 $"db {meter.DbMs:0.0} ms, {meter.Commands} commands, {bytes:N0} bytes; per command incl. reading: {string.Join(", ", meter.Full.Select(f => f.ToString("0.0")))}");
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var conn = new NpgsqlConnection(admin);
            await conn.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", conn);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
