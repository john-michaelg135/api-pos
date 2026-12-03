using Applications.Services;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace ApiPos.Tests;

/// <summary>
/// Ticket #29 against real Postgres: readable PINs from before the migration survive it and the
/// backfill, leading zeros included, and afterwards the table holds only hashes.
/// Set POS_TEST_POSTGRES (e.g. <c>Host=localhost;Port=5432;Username=postgres;Password=...</c>);
/// without it these tests return immediately.
/// </summary>
public class ManagerPinMigrationPostgresTests
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("POS_TEST_POSTGRES");
    private const string BeforeHashing = "20261203213146_SalesReportSubmissions";

    private sealed class Scratch : IAsyncDisposable
    {
        private readonly string _admin;
        private readonly string _name = $"pos_pin_test_{Guid.NewGuid():N}";
        public string ConnectionString { get; }

        public Scratch(string server)
        {
            _admin = new NpgsqlConnectionStringBuilder(server) { Database = "postgres", Pooling = false }.ConnectionString;
            ConnectionString = new NpgsqlConnectionStringBuilder(server) { Database = _name, Pooling = false }.ConnectionString;
        }

        public PosDbContext Context() => new(new DbContextOptionsBuilder<PosDbContext>().UseNpgsql(ConnectionString).Options);

        public async Task ExecAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(_admin);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Legacy_pins_survive_the_migration_and_only_hashes_remain()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);

        await using (var db = scratch.Context())
            await db.GetService<IMigrator>().MigrateAsync(BeforeHashing);

        // Written the way the pre-#29 app wrote them, including an inactive manager.
        await scratch.ExecAsync("""
            INSERT INTO "PosUserPins" ("AuthUserId", "PinCode", "CreatedAt", "UpdatedAt") VALUES
              ('portal-a', '012345', now(), now()),
              ('portal-b', '482913', now(), now()),
              ('portal-inactive', '000777', now(), now());
            """);

        await using (var db = scratch.Context())
            await db.Database.MigrateAsync();

        // An older app instance can no longer store a readable PIN.
        await Assert.ThrowsAsync<PostgresException>(() => scratch.ExecAsync(
            """INSERT INTO "PosUserPins" ("AuthUserId", "PinCode", "CreatedAt", "UpdatedAt") VALUES ('portal-old', '123456', now(), now());"""));
        // Nor a row with no credential at all.
        await Assert.ThrowsAsync<PostgresException>(() => scratch.ExecAsync(
            """INSERT INTO "PosUserPins" ("AuthUserId", "CreatedAt", "UpdatedAt") VALUES ('portal-empty', now(), now());"""));

        await using (var db = scratch.Context())
        {
            var result = await ManagerPinBackfill.RunAsync(db, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Assert.Equal(3, result.Converted);
            Assert.True(result.Complete);
        }

        await using (var db = scratch.Context())
        {
            var rows = await db.PosUserPins.AsNoTracking().ToListAsync();
            Assert.All(rows, r => Assert.Null(r.LegacyPinCode));
            Assert.True(ManagerPins.Verify(rows.Single(r => r.AuthUserId == "portal-a"), "012345"));
            Assert.False(ManagerPins.Verify(rows.Single(r => r.AuthUserId == "portal-a"), "12345"));
            Assert.True(ManagerPins.Verify(rows.Single(r => r.AuthUserId == "portal-b"), "482913"));
            Assert.True(ManagerPins.Verify(rows.Single(r => r.AuthUserId == "portal-inactive"), "000777"));
            Assert.DoesNotContain(rows, r => r.PinHash!.Contains("012345") || r.PinHash.Contains("482913"));
        }
    }
}
