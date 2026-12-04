using Applications.CourierTracking;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace ApiPos.Tests;

/// <summary>
/// Courier tracking's database guarantees against a real PostgreSQL (unique event IDs and booking IDs,
/// the booking's concurrency token). Opt-in like the other Postgres tests: set POS_TEST_POSTGRES.
/// </summary>
public class CourierTrackingPostgresTests
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("POS_TEST_POSTGRES");

    private sealed class Scratch : IAsyncDisposable
    {
        private readonly string _admin;
        private readonly string _name = $"pos_courier_test_{Guid.NewGuid():N}";
        public string ConnectionString { get; }

        public Scratch(string server)
        {
            _admin = new NpgsqlConnectionStringBuilder(server) { Database = "postgres", Pooling = false }.ConnectionString;
            ConnectionString = new NpgsqlConnectionStringBuilder(server) { Database = _name, Pooling = false }.ConnectionString;
        }

        public PosDbContext Context() => new(new DbContextOptionsBuilder<PosDbContext>().UseNpgsql(ConnectionString).Options);

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(_admin);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static readonly LalamoveOptions On = new() { Requested = true, ApiKey = "pk_test_x", ApiSecret = "sk_test_y" };

    private sealed class NoLookups : ILalamoveClient
    {
        public Task<LalamoveLookup> GetOrderAsync(string providerOrderId, CancellationToken cancellationToken = default) =>
            Task.FromResult(LalamoveLookup.Fail(LalamoveLookupOutcome.Unavailable, "test"));
    }

    private static CourierTrackingService Service(PosDbContext db)
    {
        var accessor = new HttpContextAccessor();
        return new CourierTrackingService(db, new NoLookups(), On, accessor, new FakeStaffIdentity(accessor), NullLogger.For<CourierTrackingService>());
    }

    private static async Task<Scratch?> SeededAsync()
    {
        if (string.IsNullOrWhiteSpace(Server)) return null;
        var scratch = new Scratch(Server);
        await using var db = scratch.Context();
        await db.GetService<IMigrator>().MigrateAsync();
        db.Locations.Add(new Location { LocationId = 8, LocationName = "Makati Branch", CreatedAt = DateTime.UtcNow });
        foreach (var (id, number) in new[] { (700, "ORD-1"), (701, "ORD-2") })
        {
            db.Orders.Add(new Order
            {
                OrderId = id, OrderNumber = number, OrderType = "Institutional", OrderSource = "POS", LocationId = 8,
                PaymentStatus = "Paid", OrderStatus = "Shipped", TotalAmount = 800m, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
        }
        var booking = new CourierBooking
        {
            OrderId = 700, ProviderOrderId = "1000", Status = LalamoveStatuses.OnGoing, LinkedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        booking.References.Add(new CourierBookingReference { ProviderOrderId = "1000", AddedAt = DateTime.UtcNow });
        db.CourierBookings.Add(booking);
        await db.SaveChangesAsync();
        return scratch;
    }

    [Fact]
    public async Task The_same_event_delivered_concurrently_is_applied_once()
    {
        await using var scratch = await SeededAsync();
        if (scratch is null) return;

        var ev = new LalamoveWebhookEvent("evt-1", LalamoveWebhook.StatusChanged, "1000", LalamoveStatuses.PickedUp, null, DateTime.UtcNow);
        await using var a = scratch.Context();
        await using var b = scratch.Context();
        var results = await Task.WhenAll(Service(a).HandleWebhookAsync(ev), Service(b).HandleWebhookAsync(ev));

        Assert.Single(results, r => r == CourierTrackingService.WebhookResult.Applied);
        Assert.Single(results, r => r == CourierTrackingService.WebhookResult.Duplicate);
        await using var check = scratch.Context();
        Assert.Equal(1, await check.CourierBookingEvents.CountAsync(e => e.EventId == "evt-1"));
        Assert.Equal(LalamoveStatuses.PickedUp, (await check.CourierBookings.SingleAsync()).Status);
    }

    [Fact]
    public async Task Different_events_racing_on_one_booking_both_land_in_history()
    {
        await using var scratch = await SeededAsync();
        if (scratch is null) return;

        var at = DateTime.UtcNow;
        await using var a = scratch.Context();
        await using var b = scratch.Context();
        await Task.WhenAll(
            Service(a).HandleWebhookAsync(new LalamoveWebhookEvent("e1", LalamoveWebhook.StatusChanged, "1000", LalamoveStatuses.PickedUp, null, at)),
            Service(b).HandleWebhookAsync(new LalamoveWebhookEvent("e2", LalamoveWebhook.StatusChanged, "1000", LalamoveStatuses.Completed, null, at.AddMinutes(1))));

        await using var check = scratch.Context();
        Assert.Equal(2, await check.CourierBookingEvents.CountAsync(e => e.EventId != null));
        Assert.Equal(LalamoveStatuses.Completed, (await check.CourierBookings.SingleAsync()).Status);
    }

    [Fact]
    public async Task The_database_refuses_one_booking_id_on_two_orders()
    {
        await using var scratch = await SeededAsync();
        if (scratch is null) return;

        await using var db = scratch.Context();
        var second = new CourierBooking { OrderId = 701, ProviderOrderId = "1000", LinkedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        second.References.Add(new CourierBookingReference { ProviderOrderId = "1000", AddedAt = DateTime.UtcNow });
        db.CourierBookings.Add(second);
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(CourierBookingIndexes.Reference, (ex.InnerException as PostgresException)?.ConstraintName);
    }
}
