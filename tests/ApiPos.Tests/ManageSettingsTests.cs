using Api.Contracts.SeniorPwd;
using Api.Middlewares;
using Applications.Interfaces;
using Applications.Manage;
using Applications.SeniorPwd;
using Applications.Services;
using Domains.Entities;
using Microsoft.AspNetCore.Http;

namespace ApiPos.Tests;

/// <summary>
/// The saved minimum weight and low-stock level are process-wide, so these tests run on their own, never beside
/// tests that read them.
/// </summary>
[CollectionDefinition(nameof(ProcessWideSettings), DisableParallelization = true)]
public sealed class ProcessWideSettings;

/// <summary>web-pos#164: Manage → Settings, its grants, and the settings it saves.</summary>
[Collection(nameof(ProcessWideSettings))]
public sealed class ManageSettingsTests : IDisposable
{
    private static readonly DateTime Dec15 = new(2026, 12, 15, 2, 0, 0, DateTimeKind.Utc);

    private static readonly CurrentUserContext Gm = Staff("portal-gm", "Gina Mendoza", "General Manager", super: true);
    private static readonly CurrentUserContext Mara = Staff("portal-mara", "Mara Cruz", "Manager");
    private static readonly CurrentUserContext Paolo = Staff("portal-paolo", "Paolo Reyes", "POS Manager");
    private static readonly CurrentUserContext Cass = Staff("portal-cass", "Cass Lim", "Cashier");
    private static readonly CurrentUserContext Owner = Staff("portal-ceo", "Olivia Tan", "CEO", super: true);
    private static readonly CurrentUserContext Admin = Staff("portal-admin", "Ada Okafor", "Admin", super: true);
    private static readonly CurrentUserContext LegacyAdmin = Staff("portal-sa", "Sam Uy", "Super Admin", super: true);

    private readonly PosHarness _pos = new();
    private readonly FakeStaffDirectory _directory = new(
        new PortalPosUser("portal-gm", "gina", "Gina", "Mendoza", "gina@example.com", "General Manager"),
        new PortalPosUser("portal-mara", "mara", "Mara", "Cruz", "mara@example.com", "Manager"),
        new PortalPosUser("portal-paolo", "paolo", "Paolo", "Reyes", "paolo@example.com", "POS Manager"),
        new PortalPosUser("portal-cass", "cass", "Cass", "Lim", "cass@example.com", "Cashier"));

    private static CurrentUserContext Staff(string id, string name, string role, bool super = false)
    {
        var user = PosHarness.Staff(id, name, role);
        user.IsSuperUser = super;
        return user;
    }

    private ManageSettingsService As(CurrentUserContext? user)
    {
        _pos.SignIn(user);
        return new ManageSettingsService(_pos.Db, _pos.Accessor, _pos.Audit, _directory, new FixedClock(Dec15));
    }

    private static System.Text.Json.JsonElement Json(string value) => System.Text.Json.JsonSerializer.SerializeToElement(value);

    public void Dispose()
    {
        ManageSettingsService.Apply(null);
        _pos.Dispose();
    }

    // ── Who may open what ──

    [Fact]
    public async Task The_general_manager_opens_every_subtab_and_nobody_else_opens_anything_ungranted()
    {
        Assert.Equal(["orders", "stocks", "reports", "pricing", "access"], (await As(Gm).AccessAsync()).Subtabs);
        Assert.Empty((await As(Mara).AccessAsync()).Subtabs);
        Assert.Empty((await As(Cass).AccessAsync()).Subtabs);
        // Admin opens everything like the General Manager (decided 2026-12-15); the CEO, the Owner, has no Manage.
        Assert.Equal(["orders", "stocks", "reports", "pricing", "access"], (await As(Admin).AccessAsync()).Subtabs);
        Assert.True((await As(Admin).AccessAsync()).IsGeneralManager);
        Assert.Equal(5, (await As(LegacyAdmin).AccessAsync()).Subtabs.Count);
        Assert.Empty((await As(Owner).AccessAsync()).Subtabs);
        Assert.Equal(StatusCodes.Status403Forbidden, (await As(Owner).RefuseAsync(ManageSubtabs.Orders))!.Value.Status);

        Assert.Equal(StatusCodes.Status403Forbidden, (await As(Mara).RefuseAsync(ManageSubtabs.Orders))!.Value.Status);
        Assert.Equal(StatusCodes.Status401Unauthorized, (await As(null).RefuseAsync(ManageSubtabs.Orders))!.Value.Status);
    }

    [Fact]
    public async Task A_grant_opens_only_its_subtabs_and_a_revoke_closes_them_on_the_next_request()
    {
        var saved = await As(Gm).SaveGrantAsync("portal-mara", new SaveManagerGrantDto { Subtabs = ["pricing", "orders"] });
        Assert.Equal(["orders", "pricing"], saved.Value!.Subtabs);

        Assert.Equal(["orders", "pricing"], (await As(Mara).AccessAsync()).Subtabs);
        Assert.Empty((await As(Paolo).AccessAsync()).Subtabs);
        Assert.Null(await As(Mara).RefuseAsync(ManageSubtabs.Orders));
        Assert.NotNull(await As(Mara).RefuseAsync(ManageSubtabs.Stocks));
        Assert.NotNull(await As(Mara).RefuseAsync(ManageSubtabs.Reports));
        Assert.NotNull(await As(Mara).RefuseAsync(ManageSubtabs.Access));

        var ok = await As(Mara).SaveOrdersAsync(new SaveOrdersSettingDto { MinimumKg = 25 });
        Assert.Equal(25, ok.Value!.MinimumKg);
        var refused = await As(Mara).SaveStocksAsync(new SaveStocksSettingDto { Threshold = 5 });
        Assert.Equal(StatusCodes.Status403Forbidden, refused.Status);

        await As(Gm).SaveGrantAsync("portal-mara", new SaveManagerGrantDto { Subtabs = [] });
        Assert.Empty((await As(Mara).AccessAsync()).Subtabs);
        Assert.Equal(StatusCodes.Status403Forbidden, (await As(Mara).SaveOrdersAsync(new SaveOrdersSettingDto { MinimumKg = 30 })).Status);
        Assert.Equal(25, InstitutionalMinimumWeight.Kg);
        Assert.Empty(_pos.Db.ManageAccessGrants);
    }

    [Fact]
    public async Task Nobody_can_grant_access_or_reports_grant_themselves_or_change_grants_without_being_general_manager()
    {
        Assert.Equal(StatusCodes.Status400BadRequest,
            (await As(Gm).SaveGrantAsync("portal-mara", new SaveManagerGrantDto { Subtabs = ["orders", "access"] })).Status);
        Assert.Equal(StatusCodes.Status400BadRequest,
            (await As(Gm).SaveGrantAsync("portal-mara", new SaveManagerGrantDto { Subtabs = ["reports"] })).Status);
        Assert.Equal(StatusCodes.Status403Forbidden,
            (await As(Gm).SaveGrantAsync("portal-gm", new SaveManagerGrantDto { Subtabs = ["orders"] })).Status);
        Assert.Equal(StatusCodes.Status404NotFound,
            (await As(Gm).SaveGrantAsync("portal-cass", new SaveManagerGrantDto { Subtabs = ["orders"] })).Status);
        Assert.Equal(StatusCodes.Status404NotFound,
            (await As(Gm).SaveGrantAsync("someone-else", new SaveManagerGrantDto { Subtabs = ["orders"] })).Status);

        // A Manager with every grantable subtab still can't reach Access, for others or themselves.
        await As(Gm).SaveGrantAsync("portal-mara", new SaveManagerGrantDto { Subtabs = [.. ManageSubtabs.Grantable] });
        Assert.Equal(StatusCodes.Status403Forbidden,
            (await As(Mara).SaveGrantAsync("portal-paolo", new SaveManagerGrantDto { Subtabs = ["orders"] })).Status);
        Assert.Equal(StatusCodes.Status403Forbidden,
            (await As(Mara).SaveGrantAsync("portal-mara", new SaveManagerGrantDto { Subtabs = ["orders"] })).Status);
        Assert.Equal(StatusCodes.Status403Forbidden,
            (await As(Cass).SaveGrantAsync("portal-mara", new SaveManagerGrantDto { Subtabs = ["orders"] })).Status);

        var list = await As(Gm).ListGrantsAsync();
        Assert.Equal(["Mara Cruz", "Paolo Reyes"], list.Managers.Select(m => m.Name));
        Assert.Equal(["orders", "stocks", "pricing"], list.Managers[0].Subtabs);
        Assert.Equal("Gina Mendoza", list.Managers[0].GrantedByName);
    }

    // ── Orders ──

    [Fact]
    public async Task The_institutional_minimum_is_validated_and_a_failed_save_keeps_the_last_value()
    {
        var gm = As(Gm);
        Assert.Equal(InstitutionalMinimumWeight.EnvironmentDefault, (await gm.GetOrdersAsync()).MinimumKg);
        Assert.False((await gm.GetOrdersAsync()).Saved);

        Assert.True((await gm.SaveOrdersAsync(new SaveOrdersSettingDto { MinimumKg = 30 })).Value!.Saved);
        foreach (var bad in new decimal?[] { null, 0m, -1m, 12.5m, 10_001m })
            Assert.Equal(StatusCodes.Status400BadRequest, (await gm.SaveOrdersAsync(new SaveOrdersSettingDto { MinimumKg = bad })).Status);

        Assert.Equal(30, (await As(Gm).GetOrdersAsync()).MinimumKg);
        Assert.Equal(30, InstitutionalMinimumWeight.Kg);

        // Another instance (or a restart) loads the saved value.
        ManageSettingsService.Apply(null);
        Assert.Equal(InstitutionalMinimumWeight.EnvironmentDefault, InstitutionalMinimumWeight.Kg);
        await As(Gm).ApplySavedAsync();
        Assert.Equal(30, InstitutionalMinimumWeight.Kg);
    }

    // ── Stocks ──

    [Fact]
    public async Task The_low_stock_level_classifies_at_the_boundary_and_item_overrides_still_win()
    {
        _pos.Db.Stocks.Add(new Stock { StockId = 1, VariationId = 1, LocationId = 1, Quantity = 3, MinThreshold = 5 });
        _pos.Db.SaveChanges();

        var saved = await As(Gm).SaveStocksAsync(new SaveStocksSettingDto { Threshold = 20 });
        Assert.Equal(20, saved.Value!.Threshold);
        Assert.Equal(1, saved.Value.ItemOverrides);

        Assert.True(LowStockThreshold.IsLow(19, 0));
        Assert.False(LowStockThreshold.IsLow(20, 0));
        Assert.False(LowStockThreshold.IsLow(21, 0));
        Assert.True(LowStockThreshold.IsLow(4, 5));   // the item's own level of 5, not 20
        Assert.False(LowStockThreshold.IsLow(6, 5));
        Assert.Equal(5, _pos.Db.Stocks.Single().MinThreshold);

        Assert.Equal(0, (await As(Gm).SaveStocksAsync(new SaveStocksSettingDto { Threshold = 0 })).Value!.Threshold);
        Assert.False(LowStockThreshold.IsLow(1, 0)); // 0 turns the store-wide level off

        foreach (var bad in new decimal?[] { null, -1m, 2.5m, 100_001m })
            Assert.Equal(StatusCodes.Status400BadRequest, (await As(Gm).SaveStocksAsync(new SaveStocksSettingDto { Threshold = bad })).Status);
        Assert.Equal(0, (await As(Gm).GetStocksAsync()).Threshold);
    }

    // ── Reports ──

    [Fact]
    public async Task Report_days_save_with_a_history_entry_and_failed_or_unchanged_saves_add_none()
    {
        var gm = As(Gm);
        var initial = await gm.GetReportsAsync();
        Assert.Equal(7, initial.Days.Count);
        Assert.Equal("Every day", initial.Summary);

        var saved = await gm.SaveReportsAsync(new SaveReportsSettingDto { Days = ["friday", "Monday", "Wednesday"] });
        Assert.Equal(["Monday", "Wednesday", "Friday"], saved.Value!.Days);
        Assert.Equal("Monday, Wednesday and Friday", saved.Value.Summary);

        Assert.Equal(StatusCodes.Status400BadRequest, (await gm.SaveReportsAsync(new SaveReportsSettingDto { Days = ["Funday"] })).Status);
        Assert.Equal(StatusCodes.Status400BadRequest, (await gm.SaveReportsAsync(new SaveReportsSettingDto { Days = ["1"] })).Status);
        Assert.Equal(StatusCodes.Status400BadRequest, (await gm.SaveReportsAsync(new SaveReportsSettingDto { Days = ["Monday, Tuesday"] })).Status);
        Assert.Equal(StatusCodes.Status400BadRequest, (await gm.SaveReportsAsync(new SaveReportsSettingDto())).Status);
        await gm.SaveReportsAsync(new SaveReportsSettingDto { Days = ["Monday", "Wednesday", "Friday"] });
        var none = await gm.SaveReportsAsync(new SaveReportsSettingDto { Days = [] });
        Assert.Equal("No days", none.Value!.Summary);
        Assert.Null(none.Value.NextRunAt);

        var history = await As(Gm).ReportHistoryAsync();
        Assert.Equal(2, history.Count);
        Assert.Equal("Monday, Wednesday and Friday", history[0].PreviousSummary);
        Assert.Equal("No days", history[0].NewSummary);
        Assert.Equal("Every day", history[1].PreviousSummary);
        Assert.Equal(["Monday", "Wednesday", "Friday"], history[1].NewDays);
        Assert.All(history, h => Assert.Equal("Gina Mendoza", h.ActorName));
        Assert.All(history, h => Assert.Equal(Dec15, h.ChangedAt));

        // Reports stays with the General Manager, even for a Manager with every grant.
        await As(Gm).SaveGrantAsync("portal-mara", new SaveManagerGrantDto { Subtabs = [.. ManageSubtabs.Grantable] });
        Assert.Equal(StatusCodes.Status403Forbidden, (await As(Mara).SaveReportsAsync(new SaveReportsSettingDto { Days = ["Monday"] })).Status);
        Assert.NotNull(await As(Mara).RefuseAsync(ManageSubtabs.Reports));
    }

    // ── Pricing ──

    [Fact]
    public async Task Pricing_saves_the_same_senior_pwd_rule_checkout_uses()
    {
        _pos.Db.SeniorPwdDiscountSettings.Add(new SeniorPwdDiscountSetting());
        _pos.Db.SaveChanges();
        await As(Gm).SaveGrantAsync("portal-mara", new SaveManagerGrantDto { Subtabs = ["pricing"] });

        var manage = As(Mara);
        Assert.Null(await manage.RefuseAsync(ManageSubtabs.Pricing));
        var result = await new SeniorPwdDiscountService(_pos.Db, _pos.Accessor, _pos.Audit)
            .SaveAsync(new SaveSeniorPwdDiscountDto { Kind = Json("percent"), Amount = Json("10"), Limit = Json("200"), Per = Json("week") });
        Assert.Equal("10% off, up to ₱200 per week", result.Saved!.Summary);
        Assert.Equal(1000, _pos.Db.SeniorPwdDiscountSettings.Single().DiscountHundredths);
    }

    // ── Load speed ──

    private sealed class CountingDirectory(IPortalUserDirectory inner) : IPortalUserDirectory
    {
        public int Lists { get; private set; }
        public Task<IReadOnlyList<PortalPosUser>> ListEligiblePosUsersAsync(CancellationToken ct) { Lists++; return inner.ListEligiblePosUsersAsync(ct); }
        public Task<PortalPosUser?> FindEligiblePosUserAsync(string userId, CancellationToken ct) => inner.FindEligiblePosUserAsync(userId, ct);
    }

    [Fact]
    public async Task The_access_list_reuses_the_portal_directory_for_a_minute_but_always_shows_fresh_grants()
    {
        var directory = new CountingDirectory(_directory);
        var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        ManageSettingsService Gm2()
        {
            _pos.SignIn(Gm);
            return new ManageSettingsService(_pos.Db, _pos.Accessor, _pos.Audit, directory, new FixedClock(Dec15), cache);
        }

        Assert.Empty((await Gm2().ListGrantsAsync()).Managers[0].Subtabs);
        await Gm2().SaveGrantAsync("portal-mara", new SaveManagerGrantDto { Subtabs = ["orders"] });
        Assert.Equal(["orders"], (await Gm2().ListGrantsAsync()).Managers[0].Subtabs);
        Assert.Equal(1, directory.Lists);
    }

    [Fact]
    public async Task An_admin_changes_settings_and_grants_like_the_general_manager_and_the_ceo_cannot()
    {
        Assert.Equal(25, (await As(Admin).SaveOrdersAsync(new SaveOrdersSettingDto { MinimumKg = 25 })).Value!.MinimumKg);
        Assert.Equal("Monday", (await As(Admin).SaveReportsAsync(new SaveReportsSettingDto { Days = ["Monday"] })).Value!.Summary);
        Assert.Equal("Ada Okafor", (await As(Gm).ReportHistoryAsync()).Single().ActorName);

        var grant = await As(Admin).SaveGrantAsync("portal-paolo", new SaveManagerGrantDto { Subtabs = ["stocks"] });
        Assert.Equal(["stocks"], grant.Value!.Subtabs);
        Assert.Equal(["stocks"], (await As(Paolo).AccessAsync()).Subtabs);
        Assert.Equal(2, (await As(Admin).ListGrantsAsync()).Managers.Count);

        Assert.Equal(StatusCodes.Status403Forbidden, (await As(Owner).SaveOrdersAsync(new SaveOrdersSettingDto { MinimumKg = 30 })).Status);
        Assert.Equal(StatusCodes.Status403Forbidden,
            (await As(Owner).SaveGrantAsync("portal-paolo", new SaveManagerGrantDto { Subtabs = [] })).Status);
        Assert.Equal(25, InstitutionalMinimumWeight.Kg);

        _pos.Db.SeniorPwdDiscountSettings.Add(new SeniorPwdDiscountSetting());
        _pos.Db.SaveChanges();
        var rules = new SeniorPwdDiscountService(_pos.Db, _pos.Accessor, _pos.Audit);
        _pos.SignIn(Admin);
        Assert.NotNull((await rules.SaveAsync(new SaveSeniorPwdDiscountDto { Kind = Json("percent"), Amount = Json("8"), Limit = Json("200"), Per = Json("week") })).Saved);
        _pos.SignIn(Owner);
        Assert.Equal(StatusCodes.Status403Forbidden,
            (await rules.SaveAsync(new SaveSeniorPwdDiscountDto { Kind = Json("percent"), Amount = Json("9"), Limit = Json("200"), Per = Json("week") })).Status);
    }
}
