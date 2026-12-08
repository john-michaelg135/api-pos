using Api.Contracts.Location;
using Applications.Interfaces;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace ApiPos.Tests;

/// <summary>
/// Issue #72: "Allow multiple employees" per branch, the one-employee-per-role limit when it is off,
/// and who rang up each sale in a shared shift's Money Audit detail.
/// </summary>
public class MultiEmployeeBranchTests
{
    private static readonly Dictionary<string, PortalPosUser> Staff = new[]
    {
        new PortalPosUser("cashier-a", "cashier.a", "Ana", "Cruz", "a@test", "Cashier"),
        new PortalPosUser("cashier-b", "cashier.b", "Ben", "Reyes", "b@test", "Cashier"),
        new PortalPosUser("manager-m", "manager.m", "Mia", "Lim", "m@test", "Manager"),
        new PortalPosUser("manager-n", "manager.n", "Noel", "Tan", "n@test", "Manager"),
    }.ToDictionary(u => u.Id);

    private static async Task<UserLocationResponseDto> Assign(LocationService service, string user, int locationId) =>
        await service.AssignUserLocationAsync(new AssignUserLocationDto { AuthUserId = user, LocationId = locationId, IsPrimary = true },
            Staff[user].FirstName, Staff);

    private static List<string> Roster(PosDbContext db, int locationId) =>
        db.PosUserLocations.Where(ul => ul.LocationId == locationId).Select(ul => ul.AuthUserId).OrderBy(id => id).ToList();

    [Fact]
    public async Task Bazaars_default_to_multiple_employees_and_other_branches_do_not()
    {
        using var pos = new PosHarness();
        var service = new LocationService(pos.Db, pos.Audit);

        var bazaar = await service.CreateLocationAsync(new CreateLocationDto { LocationName = "Weekend Bazaar", LocationType = "Bazaar" });
        var store = await service.CreateLocationAsync(new CreateLocationDto { LocationName = "Makati", LocationType = "Store" });
        var overridden = await service.CreateLocationAsync(new CreateLocationDto { LocationName = "Busy Mall", LocationType = "Store", AllowMultipleEmployees = true });

        Assert.True(bazaar.AllowMultipleEmployees);
        Assert.False(store.AllowMultipleEmployees);
        Assert.True(overridden.AllowMultipleEmployees);

        // The saved value comes back when the form is reopened.
        var reloaded = (await service.GetAllLocationsAsync()).ToDictionary(l => l.LocationId);
        Assert.True(reloaded[bazaar.LocationId].AllowMultipleEmployees);
        Assert.False(reloaded[store.LocationId].AllowMultipleEmployees);
        Assert.True(reloaded[overridden.LocationId].AllowMultipleEmployees);
    }

    [Fact]
    public async Task Off_takes_one_employee_per_role_and_refuses_a_second_without_touching_the_first()
    {
        using var pos = new PosHarness();
        var service = new LocationService(pos.Db, pos.Audit);
        var store = await service.CreateLocationAsync(new CreateLocationDto { LocationName = "Makati", LocationType = "Store" });

        await Assign(service, "cashier-a", store.LocationId);
        await Assign(service, "manager-m", store.LocationId); // a cashier and a manager is within the limit

        var refused = await Assert.ThrowsAsync<RosterLimitException>(() => Assign(service, "cashier-b", store.LocationId));
        var conflict = Assert.Single(refused.Conflicts);
        Assert.Equal("Cashier", conflict.Role);
        Assert.Equal("cashier-a", Assert.Single(conflict.Employees).AuthUserId);
        Assert.Equal(["cashier-a", "manager-m"], Roster(pos.Db, store.LocationId));
    }

    [Fact]
    public async Task On_keeps_two_cashiers_and_two_managers_and_reassigning_one_keeps_the_others()
    {
        using var pos = new PosHarness();
        var service = new LocationService(pos.Db, pos.Audit);
        var busy = await service.CreateLocationAsync(new CreateLocationDto { LocationName = "Busy Mall", LocationType = "Store", AllowMultipleEmployees = true });
        var other = await service.CreateLocationAsync(new CreateLocationDto { LocationName = "Bazaar", LocationType = "Bazaar" });

        foreach (var user in Staff.Keys) await Assign(service, user, busy.LocationId);
        Assert.Equal(["cashier-a", "cashier-b", "manager-m", "manager-n"], Roster(pos.Db, busy.LocationId));

        await Assign(service, "cashier-b", other.LocationId);
        Assert.Equal(["cashier-a", "manager-m", "manager-n"], Roster(pos.Db, busy.LocationId));
        Assert.Equal(["cashier-b"], Roster(pos.Db, other.LocationId));
    }

    [Fact]
    public async Task Turning_it_off_is_refused_while_two_share_a_role_and_succeeds_once_resolved()
    {
        using var pos = new PosHarness();
        var service = new LocationService(pos.Db, pos.Audit);
        var busy = await service.CreateLocationAsync(new CreateLocationDto { LocationName = "Busy Mall", LocationType = "Store", AllowMultipleEmployees = true });
        await Assign(service, "cashier-a", busy.LocationId);
        var second = await Assign(service, "cashier-b", busy.LocationId);
        await Assign(service, "manager-m", busy.LocationId);

        var refused = await Assert.ThrowsAsync<RosterLimitException>(() =>
            service.UpdateLocationAsync(busy.LocationId, new UpdateLocationDto { AllowMultipleEmployees = false }, Staff));
        var conflict = Assert.Single(refused.Conflicts);
        Assert.Equal("Cashier", conflict.Role);
        Assert.Equal(["Ana Cruz", "Ben Reyes"], conflict.Employees.Select(e => e.Name).OrderBy(n => n));

        // Nothing changed: the setting and the roster are as they were.
        pos.Db.ChangeTracker.Clear();
        Assert.True((await pos.Db.Locations.FindAsync(busy.LocationId))!.AllowMultipleEmployees);
        Assert.Equal(["cashier-a", "cashier-b", "manager-m"], Roster(pos.Db, busy.LocationId));

        await service.UnassignUserLocationAsync(second.Id);
        var saved = await service.UpdateLocationAsync(busy.LocationId, new UpdateLocationDto { AllowMultipleEmployees = false }, Staff);
        Assert.False(saved!.AllowMultipleEmployees);
    }
}

/// <summary>
/// The SQL half of issue #72, against real Postgres (set POS_TEST_POSTGRES; without it these return).
/// </summary>
public class MultiEmployeeBranchPostgresTests
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("POS_TEST_POSTGRES");

    private sealed class Scratch(string server) : IAsyncDisposable
    {
        private readonly string _admin = new NpgsqlConnectionStringBuilder(server) { Database = "postgres", Pooling = false }.ConnectionString;
        private readonly string _name = $"pos_multi_test_{Guid.NewGuid():N}";
        public PosDbContext Context() => new(new DbContextOptionsBuilder<PosDbContext>()
            .UseNpgsql(new NpgsqlConnectionStringBuilder(server) { Database = _name, Pooling = false }.ConnectionString).Options);

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(_admin);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static readonly Dictionary<string, PortalPosUser> Staff = new[]
    {
        new PortalPosUser("cashier-a", "cashier.a", "Cashier", "A", "a@test", "Cashier"),
        new PortalPosUser("cashier-b", "cashier.b", "Cashier", "B", "b@test", "Cashier"),
    }.ToDictionary(u => u.Id);

    [Fact]
    public async Task Three_receipts_from_two_cashiers_reconcile_one_drawer_and_keep_who_rang_each_up()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await using (var setup = scratch.Context()) await setup.Database.MigrateAsync();

        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
        var opened = today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddHours(-8).AddMinutes(5);

        await using (var db = scratch.Context())
        {
            db.Locations.Add(new Location { LocationId = 8, LocationName = "Weekend Bazaar", LocationType = "Bazaar", AllowMultipleEmployees = true, CreatedAt = DateTime.UtcNow });
            db.PosStaffUsers.AddRange(
                new PosStaffUser { Id = 1001, AuthUserId = "cashier-a", Username = "cashier.a", DisplayName = "Cashier A", FirstSeenAt = opened, LastSeenAt = opened },
                new PosStaffUser { Id = 1002, AuthUserId = "cashier-b", Username = "cashier.b", DisplayName = "Cashier B", FirstSeenAt = opened, LastSeenAt = opened });
            db.StartingCashEntries.Add(new StartingCash
            {
                Id = 1, AuthUserId = "cashier-a", CashierName = "Cashier A", LocationId = 8,
                BusinessDate = today, Amount = 1000m, CreatedAt = opened,
            });
            void Sale(int id, int? staff, string method, decimal total, int minute)
            {
                var at = opened.AddMinutes(minute);
                db.Orders.Add(new Order
                {
                    OrderId = id, OrderNumber = $"00{id}", OrderType = "Walk-in", OrderSource = "POS", LocationId = 8,
                    SubmittedBy = staff, PaymentMethod = method, PaymentStatus = "Paid", OrderStatus = "Completed",
                    TotalAmount = total, AmountTendered = method == "Cash" ? total : null, CreatedAt = at, UpdatedAt = at,
                });
                db.Payments.Add(new Payment { OrderId = id, AmountPaid = total, PaymentChannel = method, PaymentStatus = "Success", PaidAt = at });
            }
            Sale(1, 1001, "Cash", 200m, 1);
            Sale(2, 1002, "GCash", 150m, 2);
            Sale(3, 1002, "Cash", 300m, 3);
            Sale(4, null, "Cash", 50m, 4); // an older sale with no recorded operator still counts
            await db.SaveChangesAsync();
        }

        await using (var db = scratch.Context())
        {
            var totals = (await ShiftCashCalculator.CalculateAsync(db, [1], DateTime.UtcNow))[1];
            Assert.Equal(550m, totals.CashSales);
            Assert.Equal(150m, totals.NonCashSales);
            Assert.Equal(1550m, totals.ExpectedCash(1000m));

            var sales = await ShiftCashCalculator.ListSalesAsync(db, 1, DateTime.UtcNow);
            Assert.Equal(["001", "002", "003", "004"], sales.Select(s => s.OrderNumber));
            Assert.Equal(["Cashier A", "Cashier B", "Cashier B", null], sales.Select(s => s.StaffDisplayName));
            Assert.Equal(totals.CashSales, sales.Where(s => s.IsCash).Sum(s => s.Amount));
            Assert.Equal(totals.NonCashSales, sales.Where(s => !s.IsCash).Sum(s => s.Amount));
        }
    }

    [Fact]
    public async Task Simultaneous_assignments_to_a_one_per_role_branch_let_only_one_cashier_in()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await using (var setup = scratch.Context())
        {
            await setup.Database.MigrateAsync();
            setup.Locations.Add(new Location { LocationId = 8, LocationName = "Makati", LocationType = "Store", CreatedAt = DateTime.UtcNow });
            await setup.SaveChangesAsync();
        }

        async Task<bool> TryAssign(string user)
        {
            using var pos = new PosHarness();
            await using var db = scratch.Context();
            var service = new LocationService(db, pos.Audit);
            try
            {
                await service.AssignUserLocationAsync(new AssignUserLocationDto { AuthUserId = user, LocationId = 8, IsPrimary = true }, user, Staff);
                return true;
            }
            catch (RosterLimitException)
            {
                return false;
            }
        }

        var results = await Task.WhenAll(TryAssign("cashier-a"), TryAssign("cashier-b"));
        Assert.Single(results, ok => ok);
        await using var check = scratch.Context();
        Assert.Equal(1, await check.PosUserLocations.CountAsync(ul => ul.LocationId == 8));
    }

    [Fact]
    public async Task Migration_turns_the_option_on_for_bazaars_and_for_branches_with_several_employees()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await using var db = scratch.Context();
        var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        var migrations = db.Database.GetMigrations().ToList();
        var target = migrations.Single(m => m.EndsWith("_AllowMultipleEmployeesPerLocation"));
        await migrator.MigrateAsync(migrations[migrations.IndexOf(target) - 1]);

        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO public."Locations" ("LocationId", "LocationName", "LocationType", "IsActive", "CreatedAt") VALUES
              (1, 'Bazaar', 'Bazaar', TRUE, now()), (2, 'Solo store', 'Store', TRUE, now()), (3, 'Busy store', 'Store', TRUE, now());
            INSERT INTO public."PosUserLocations" ("AuthUserId", "LocationId", "IsPrimary", "AssignedAt") VALUES
              ('u1', 2, TRUE, now()), ('u2', 3, TRUE, now()), ('u3', 3, TRUE, now());
            """);
        await migrator.MigrateAsync(target);

        var allowed = await db.Locations.AsNoTracking().OrderBy(l => l.LocationId).Select(l => l.AllowMultipleEmployees).ToListAsync();
        Assert.Equal([true, false, true], allowed);
        Assert.Equal(3, await db.PosUserLocations.CountAsync());
    }
}
