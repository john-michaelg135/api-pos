using Applications.Services;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace ApiPos.Tests;

/// <summary>
/// Ticket #29 against real Postgres: the readable PIN column is dropped only once every PIN has a
/// hash, and hashed PINs survive the drop.
/// Set POS_TEST_POSTGRES (e.g. <c>Host=localhost;Port=5432;Username=postgres;Password=...</c>);
/// without it these tests return immediately.
/// </summary>
public class ManagerPinMigrationPostgresTests
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("POS_TEST_POSTGRES");
    private const string HashedNotDropped = "20261203233452_HashManagerPins";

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
    public async Task The_drop_refuses_while_a_readable_pin_remains_and_changes_nothing()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);

        await using (var db = scratch.Context())
            await db.GetService<IMigrator>().MigrateAsync(HashedNotDropped);

        // A row the HashManagerPins backfill never reached.
        await scratch.ExecAsync("""
            INSERT INTO "PosUserPins" ("AuthUserId", "LegacyPinCode", "CreatedAt", "UpdatedAt") VALUES ('portal-a', '012345', now(), now());
            """);

        await using (var db = scratch.Context())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync());
            Assert.Contains("DropLegacyManagerPin", error.MessageText);
            Assert.DoesNotContain("012345", error.MessageText);
        }

        // Rolled back: the column and its row are still there for the backfill.
        await using (var db = scratch.Context())
            Assert.Contains("20261204001956_DropLegacyManagerPin", await db.Database.GetPendingMigrationsAsync());
        await scratch.ExecAsync("""SELECT "LegacyPinCode" FROM "PosUserPins";""");
    }

    [Fact]
    public async Task Hashed_pins_survive_the_drop_and_only_hashes_can_be_stored()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);

        await using (var db = scratch.Context())
            await db.GetService<IMigrator>().MigrateAsync(HashedNotDropped);

        var hash = ManagerPins.Hash("012345");
        await scratch.ExecAsync($"""
            INSERT INTO "PosUserPins" ("AuthUserId", "PinHash", "CreatedAt", "UpdatedAt") VALUES ('portal-a', '{hash}', now(), now());
            """);

        await using (var db = scratch.Context())
            await db.Database.MigrateAsync();

        await using (var db = scratch.Context())
        {
            var row = await db.PosUserPins.AsNoTracking().SingleAsync();
            Assert.True(ManagerPins.Verify(row, "012345"));
            Assert.False(ManagerPins.Verify(row, "12345"));
        }

        // Neither the readable column nor a row without a hash can come back.
        await Assert.ThrowsAsync<PostgresException>(() => scratch.ExecAsync(
            """INSERT INTO "PosUserPins" ("AuthUserId", "LegacyPinCode", "CreatedAt", "UpdatedAt") VALUES ('portal-old', '123456', now(), now());"""));
        await Assert.ThrowsAsync<PostgresException>(() => scratch.ExecAsync(
            """INSERT INTO "PosUserPins" ("AuthUserId", "CreatedAt", "UpdatedAt") VALUES ('portal-empty', now(), now());"""));
    }
}
