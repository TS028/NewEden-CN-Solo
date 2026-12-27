using System.Globalization;
using System.Security.Claims;
using Eden.Server.Administration;
using Eden.Server.Administration.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace Eden.Protocol.Tests.Administration;

public sealed partial class AdministrationTests
{
    [Fact]
    public async Task GodModePageRequiresAuthenticationAndLoadsInteractiveAssetsOnlyAfterLogin()
    {
        await using var fixture = await Fixture.Start();
        using var redirect = await fixture.Client.GetAsync("/gm");
        Assert.Equal(System.Net.HttpStatusCode.Redirect, redirect.StatusCode);
        Assert.Contains("/login", redirect.Headers.Location!.OriginalString);
        string form = await fixture.Client.GetStringAsync("/login");
        Assert.Contains("/session/login", form);
        Assert.DoesNotContain("_framework/blazor.web.js", form);
        await fixture.SignIn();
        string page = await fixture.Client.GetStringAsync("/gm");
        Assert.Contains("_framework/blazor.web.js", page);
        Assert.Contains("god-mode.css", page);
        Assert.Contains("gm-pilot", page);
        Assert.Contains("gm-nav", await fixture.Client.GetStringAsync("/god-mode.css"));
    }

    [Fact]
    public Task GodModePageConfirmsItemQuantityAndKeepsSearchAcrossSections() =>
        WithGodModePage(
            async (renderer, operations, user) =>
            {
                var pilot = (await operations.GodModePilots(user))[0];
                string query = pilot.ActiveShipTypeId.ToString(CultureInfo.InvariantCulture);
                await renderer.InputText("gm-search", query);
                // The seed hull has no published flag. Include the special catalog for this lookup.
                await renderer.Change("gm-unpublished", true);
                await renderer.Change("gm-quantity", "2");
                await renderer.Click("搜索");
                await renderer.Click("发至机库");
                Assert.Contains("确认发放", renderer.Text);
                Assert.Contains($"#{query}", renderer.Text);
                Assert.Contains("× 2", renderer.Text);
                await renderer.Click("取消");
                await renderer.Click("维修与传送");
                await renderer.Click("舰船与物品");
                Assert.Equal(query, renderer.Input("gm-search").Attributes["value"]);
                Assert.Equal("2", renderer.Input("gm-quantity").Attributes["value"]);
                Assert.DoesNotContain("确认发放", renderer.Text);
                await renderer.Click("发至礼品队列");
                Assert.Contains("账号礼品队列", renderer.Text);
                await renderer.Click("取消");
            }
        );

    [Fact]
    public Task GodModePageCancellingAShipSwitchRetainsTheOriginalTargetAndName() =>
        WithGodModePage(
            async (renderer, operations, user) =>
            {
                var pilot = (await operations.GodModePilots(user))[0];
                await operations.CopyGodModeActiveShip(user, pilot.PilotId);
                var assets = await operations.GodModeCustomTargets(user, pilot.PilotId, pilot.ActiveShipId);
                var other = assets.Ships.First(ship => ship.ShipId != pilot.ActiveShipId);
                string id = other.ShipId.ToString(CultureInfo.InvariantCulture);
                await renderer.Click("舰船魔改");
                await renderer.InputText("gm-alias", "Uncommitted");
                await renderer.ChangeSelection("gm-ship", id);
                await renderer.Click("取消");
                Assert.Equal(pilot.ActiveShipId.ToString(CultureInfo.InvariantCulture), renderer.Input("gm-ship").Attributes["value"]);
                Assert.Equal("Uncommitted", renderer.Input("gm-alias").Attributes["value"]);
                await renderer.Click($"已装配装备 ({assets.FittedModules.Count})");
                await renderer.Click("取消");
                Assert.Equal("Uncommitted", renderer.Input("gm-alias").Attributes["value"]);
                await renderer.ChangeSelection("gm-ship", id);
                await renderer.Click("放弃并切换");
                Assert.Equal(id, renderer.Input("gm-ship").Attributes["value"]);
                Assert.DoesNotContain("有未保存修改", renderer.Text);
                Assert.NotEqual("Uncommitted", renderer.Input("gm-alias").Attributes["value"]);
            },
            liveWorld: true
        );

    [Fact]
    public Task GodModePageCancellingWorldAndAccountChangesKeepsRulesAndPermissions() =>
        WithGodModePage(
            async (renderer, operations, user) =>
            {
                var owner = (await operations.GodModePilots(user))[0];
                await renderer.Click("游戏内指令");
                Assert.Contains("/gm menu", renderer.Text);
                await renderer.Click(owner.IsDeveloper ? "关闭 GM 指令（恢复普通玩家）" : "开启 GM 指令 + 永久欧米伽");
                Assert.Contains("确认修改", renderer.Text);
                await renderer.Click("取消");
                var after = (await operations.GodModePilots(user))[0];
                Assert.Equal(owner.IsDeveloper, after.IsDeveloper);
                Assert.Equal(owner.CloneGrade, after.CloneGrade);

                await renderer.Click("特殊舰船");
                bool unlocked = await operations.GetGodModeSupercapitalUnlock(user);
                await renderer.Click(unlocked ? "恢复原版超旗限制" : "开启玩家超旗普通站组装/停靠与高安通行");
                Assert.Contains("确认变更", renderer.Text);
                await renderer.Click("取消");
                Assert.Equal(unlocked, await operations.GetGodModeSupercapitalUnlock(user));
                await renderer.Click("吉他供货");
                var before = await operations.GetGodModeJitaMarketStatus(user);
                await renderer.Click("一键铺满吉他 4-4 全部可售商品");
                Assert.Contains("确认铺货", renderer.Text);
                await renderer.Click("取消");
                Assert.Equal(before, await operations.GetGodModeJitaMarketStatus(user));
            }
        );

    [Fact]
    public Task GodModePageGuardsNumericOverridesAndRestoresTheSavedBaseline() =>
        WithGodModePage(
            async (renderer, operations, user) =>
            {
                var pilot = (await operations.GodModePilots(user))[0];
                var target = await operations.InspectGodModeCustomTarget(user, pilot.PilotId, "ship", pilot.ActiveShipId);
                var attr = target.Attributes.First(row => row.IsRecommended && !row.IsResonance);
                string field = $"gm-attr-{attr.AttributeId}";
                await renderer.Click("舰船魔改");
                await renderer.Change(field, "");
                Assert.Contains("需要有效数字", renderer.Text);
                Assert.DoesNotContain("有未保存修改", renderer.Text);
                await renderer.Change(field, "4321");
                Assert.Contains("有未保存修改", renderer.Text);
                Assert.Contains("新增覆盖", renderer.Text);
                await renderer.Click("刷新资产");
                Assert.Contains("放弃并刷新", renderer.Text);
                await renderer.Click("取消");
                Assert.Equal("4321", renderer.Input(field).Attributes["value"]);
                await renderer.Click("保存修改");
                Assert.DoesNotContain("有未保存修改", renderer.Text);
                Assert.True(renderer.Button("保存全部修改").Disabled);
                await renderer.Change(field, "99");
                Assert.Contains("上次保存 4321", renderer.Text);
                await renderer.Click("放弃草稿");
                Assert.Equal("4321", renderer.Input(field).Attributes["value"]);
                await renderer.Click("一键恢复默认");
                await renderer.Click("取消");
                var saved = await operations.InspectGodModeCustomTarget(user, pilot.PilotId, "ship", pilot.ActiveShipId);
                Assert.Equal(4321d, saved.Attributes.Single(row => row.AttributeId == attr.AttributeId).CustomValue);
                await renderer.Click("一键恢复默认");
                await renderer.Click("确认恢复");
                var reset = await operations.InspectGodModeCustomTarget(user, pilot.PilotId, "ship", pilot.ActiveShipId);
                Assert.Null(reset.Attributes.Single(row => row.AttributeId == attr.AttributeId).CustomValue);
                Assert.DoesNotContain("有未保存修改", renderer.Text);
            }
        );

    [Fact]
    public Task GodModePageNavigatesAllSectionsWithoutLosingPilotContext() =>
        WithGodModePage(
            async (renderer, _, _) =>
            {
                var pilot = renderer.Input("gm-pilot").Attributes["value"];
                Assert.Contains("市场目录浏览", renderer.Text);
                Assert.DoesNotContain("直接设为余额", renderer.Text);
                (string Section, string Content)[] sections =
                [
                    ("技能与钱包", "直接设为余额"),
                    ("舰船魔改", "保存全部修改"),
                    ("维修与传送", "搜索地点"),
                    ("游戏内指令", "/createitem"),
                    ("建筑与月矿", "刷新建筑列表"),
                    ("特殊舰船", "紧急切回安全舰船"),
                    ("吉他供货", "刷新市场统计"),
                    ("舰船与物品", "市场目录浏览"),
                ];
                string previous = "市场目录浏览";
                foreach (var (section, content) in sections)
                {
                    await renderer.Click(section);
                    Assert.Contains(content, renderer.Text);
                    Assert.DoesNotContain(previous, renderer.Text);
                    Assert.Contains("所在位置", renderer.Text);
                    Assert.Contains("当前舰船", renderer.Text);
                    Assert.Contains("钱包余额", renderer.Text);
                    Assert.Equal(pilot, renderer.Input("gm-pilot").Attributes["value"]);
                    previous = content;
                }
            }
        );

    [Fact]
    public Task GodModePageRequiresConfirmationAndOnlyChangesTheSelectedWallet() =>
        WithGodModePage(
            async (renderer, operations, user) =>
            {
                var before = await operations.GodModePilots(user);
                var pilot = before[0];
                var other = before[1];
                await renderer.Click("技能与钱包");
                await renderer.Click("恢复种族初始技能");
                Assert.Contains("确认重置", renderer.Text);
                await renderer.Click("取消");
                Assert.DoesNotContain("确认重置", renderer.Text);

                await renderer.Change("gm-isk", "12345.67");
                await renderer.Click("直接设为余额");
                Assert.Contains("确认改写", renderer.Text);
                Assert.Equal(pilot.WalletIsk, (await operations.GodModePilots(user))[0].WalletIsk);
                await renderer.Click("取消");
                Assert.DoesNotContain("确认改写", renderer.Text);
                Assert.Equal(pilot.WalletIsk, (await operations.GodModePilots(user))[0].WalletIsk);

                await renderer.Click("直接设为余额");
                await renderer.Click("确认改写");
                Assert.DoesNotContain("确认改写", renderer.Text);
                Assert.Contains("已更新", renderer.Text);
                var after = await operations.GodModePilots(user);
                Assert.Equal(12345.67m, after.Single(p => p.PilotId == pilot.PilotId).WalletIsk);
                Assert.Equal(other.WalletIsk, after.Single(p => p.PilotId == other.PilotId).WalletIsk);
            }
        );

    [Fact]
    public Task GodModePageProtectsUnsavedShipChangesAcrossSectionAndPilotSwitches() =>
        WithGodModePage(
            async (renderer, operations, user) =>
            {
                var pilots = await operations.GodModePilots(user);
                var first = pilots[0];
                var second = pilots[1];
                await renderer.Click("舰船魔改");
                await renderer.InputText("gm-alias", "Draft hull");
                Assert.Contains("有未保存修改", renderer.Text);
                await renderer.Click("维修与传送");
                Assert.Contains("放弃并切换", renderer.Text);
                Assert.DoesNotContain("搜索地点", renderer.Text);
                await renderer.Click("取消");
                Assert.Equal("Draft hull", renderer.Input("gm-alias").Attributes["value"]);

                string nextPilot = second.PilotId.ToString(CultureInfo.InvariantCulture);
                await renderer.ChangeSelection("gm-pilot", nextPilot);
                Assert.Contains("放弃并切换", renderer.Text);
                await renderer.Click("取消");
                Assert.Equal(first.PilotId, Selected("gm-pilot"));
                Assert.Equal(first.ActiveShipId, Selected("gm-ship"));
                Assert.Equal("Draft hull", renderer.Input("gm-alias").Attributes["value"]);

                await renderer.ChangeSelection("gm-pilot", nextPilot);
                await renderer.Click("放弃并切换");
                Assert.Equal(second.PilotId, Selected("gm-pilot"));
                Assert.Equal(second.ActiveShipId, Selected("gm-ship"));
                Assert.DoesNotContain("有未保存修改", renderer.Text);
                Assert.NotEqual("Draft hull", renderer.Input("gm-alias").Attributes["value"]);
                Assert.Equal(first.ActiveShipName, (await operations.GodModePilots(user))[0].ActiveShipName);

                long Selected(string name) => Convert.ToInt64(renderer.Input(name).Attributes["value"], CultureInfo.InvariantCulture);
            }
        );

    private static async Task WithGodModePage(
        Func<InteractionRenderer, AdministrationOperations, ClaimsPrincipal, Task> exercise,
        bool liveWorld = false
    )
    {
        await using Fixture fixture = new(liveWorld);
        var principal = fixture.Accounts.Authenticate("Corey", Password)!;
        using var scope = fixture.App.Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<AdministrationOperations>();
        var browser = new GmTestBrowser();
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(operations)
            .AddSingleton<NavigationManager>(browser)
            .AddSingleton<IJSRuntime>(browser)
            .AddSingleton<AuthenticationStateProvider>(new AdministratorAuthentication(principal))
            .BuildServiceProvider();
        await using InteractionRenderer renderer = new(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.Mount<GodModePage>();
            await exercise(renderer, operations, principal);
        });
    }

    private sealed class GmTestBrowser : NavigationManager, IJSRuntime
    {
        internal GmTestBrowser() => Initialize("http://localhost/", "http://localhost/gm");

        protected override void SetNavigationLockState(bool value) { }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult<TValue>(default!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }
}
