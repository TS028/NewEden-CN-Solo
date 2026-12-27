using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;

namespace Eden.Server.Administration.Components;

public partial class GodModePage
{
    private enum Section
    {
        Items,
        Skills,
        Editor,
        Travel,
        Commands,
        Structures,
        Special,
        Market,
    }

    private static readonly (Section Page, string Label)[] s_sections =
    [
        (Section.Items, "舰船与物品"),
        (Section.Skills, "技能与钱包"),
        (Section.Editor, "舰船魔改"),
        (Section.Travel, "维修与传送"),
        (Section.Commands, "游戏内指令"),
        (Section.Structures, "建筑与月矿"),
        (Section.Special, "特殊舰船"),
        (Section.Market, "吉他供货"),
    ];

    private sealed record Confirmation(
        string Title,
        string Detail,
        string Button,
        long PilotId,
        Section Page,
        long? TargetId,
        string Scope,
        Func<Task> Accept
    );

    private Section ActiveSection;
    private bool SectionReady;
    private bool ItemsReady;
    private Confirmation? Pending;
    private ElementReference CancelButton;
    private bool FocusCancel;
    private ElementReference SectionTitle;
    private bool FocusSection;
    private Dictionary<int, double> SavedOverrides = [];

    private bool HasDraftChanges =>
        CustomInspect is { } target
        && (
            CustomNameInput != (target.CustomName ?? "")
            || DraftOverrides.Count != SavedOverrides.Count
            || DraftOverrides.Any(pair => !SavedOverrides.TryGetValue(pair.Key, out var value) || value != pair.Value)
        );

    protected override Task OnInitializedAsync() => LoadPilots(refresh: false);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (FocusCancel && Pending is not null)
        {
            FocusCancel = false;
            if (CancelButton.Context is not null)
            {
                await CancelButton.FocusAsync(preventScroll: true);
            }
        }
        else if (FocusSection && SectionReady)
        {
            FocusSection = false;
            if (SectionTitle.Context is not null)
            {
                await SectionTitle.FocusAsync();
            }
        }
    }

    private Task RefreshPilots() => BeforeSwitch(() => LoadPilots(refresh: true), "放弃并刷新");

    private Task LoadPilots(bool refresh) =>
        Run(async user =>
        {
            if (refresh)
            {
                Operations.RetryChineseCatalogIfNeeded();
                ItemsReady = false;
            }
            Pilots = await Operations.GodModePilots(user);
            long next = CurrentPilot?.PilotId ?? Pilots.FirstOrDefault()?.PilotId ?? 0;
            bool switched = SelectedPilotId != next;
            if (switched)
            {
                SelectPilot(next);
            }
            await LoadSection(user);
            return refresh && CurrentPilot is { } pilot
                ? switched
                    ? $"当前操作角色已切换为「{pilot.PilotName}」。"
                    : $"已刷新「{pilot.PilotName}」的状态。"
                : null;
        });

    private void SelectPilot(long pilotId)
    {
        SelectedPilotId = pilotId;
        ClearEditor();
        CustomSelectedShipId = 0;
        CustomTargetTab = "ship";
        CustomTargets = new([], [], []);
        Structures = [];
    }

    private Task OnPilotChanged(long pilotId)
    {
        if (pilotId == SelectedPilotId || Pilots.All(p => p.PilotId != pilotId))
        {
            return Task.CompletedTask;
        }
        return BeforeSwitch(() =>
            Run(async user =>
            {
                SelectPilot(pilotId);
                await LoadSection(user);
                return $"当前操作角色已切换为「{CurrentPilot?.PilotName}」。";
            })
        );
    }

    private Task SwitchSection(Section section)
    {
        if (section == ActiveSection && SectionReady)
        {
            return Task.CompletedTask;
        }
        return BeforeSwitch(() =>
            Run(async user =>
            {
                ClearEditor();
                ActiveSection = section;
                await LoadSection(user);
                FocusSection = true;
                return null;
            })
        );
    }

    // Load the visible workspace only. Never leave the previous pilot's controls enabled after a failed read.
    private async Task LoadSection(ClaimsPrincipal user)
    {
        SectionReady = false;
        if (CurrentPilot is null)
        {
            return;
        }
        switch (ActiveSection)
        {
            case Section.Items when !ItemsReady:
                MetaGroups = await Operations.GodModeMetaGroups(user);
                if (BrowseMode == "market")
                {
                    MarketBrowse = await Operations.GodModeMarketChildren(user, SelectedMarketGroupId, IncludeUnpublished);
                }
                else
                {
                    GroupOptions = await Operations.GodModeCategoryGroups(user, ItemCategory, IncludeUnpublished);
                }
                if (ItemPage is not null)
                {
                    ItemPage = await FetchItemPage(user, ItemPage.Page);
                }
                ItemsReady = true;
                break;
            case Section.Travel:
                LocationResults = await Operations.SearchGodModeLocations(user, LocationQuery);
                break;
            case Section.Editor:
                await LoadEditor(user, CustomSelectedShipId, CustomTargetTab);
                break;
            case Section.Structures:
                Structures = await Operations.GodModeStructures(user, SelectedPilotId);
                break;
            case Section.Special:
                SupercapitalUnlocked = await Operations.GetGodModeSupercapitalUnlock(user);
                break;
            case Section.Market:
                bool firstVisit = JitaMarketStatus is null;
                JitaMarketStatus = await Operations.GetGodModeJitaMarketStatus(user);
                if (firstVisit && JitaMarketStatus.DefaultInstitutionalStock > 0)
                {
                    JitaStockQuantity = JitaMarketStatus.DefaultInstitutionalStock;
                }
                break;
        }
        SectionReady = true;
    }

    private Task Ask(string title, string detail, string button, Func<Task> accept, string? scope = null)
    {
        if (!Busy && Pending is null && CurrentPilot is { } pilot)
        {
            scope ??= ActiveSection switch
            {
                Section.Market => "全服市场 · 吉他 4-4",
                Section.Structures => "世界建筑",
                Section.Commands => $"账号权限 · {pilot.PilotName} 所属账号",
                _ => $"操作角色 · {pilot.PilotName}",
            };
            Pending = new(title, detail, button, SelectedPilotId, ActiveSection, CustomInspect?.TargetId, scope, accept);
            FocusCancel = true;
        }
        return Task.CompletedTask;
    }

    private async Task Confirm(Confirmation request)
    {
        if (Busy || !ReferenceEquals(request, Pending))
        {
            return;
        }
        Pending = null;
        if (CurrentPilot?.PilotId != request.PilotId || ActiveSection != request.Page || CustomInspect?.TargetId != request.TargetId)
        {
            Error = "操作目标已改变，请重新核对。";
            Message = null;
            return;
        }
        await request.Accept();
    }

    private void Cancel()
    {
        Pending = null;
        FocusCancel = false;
        Error = null;
        Message = "已取消，未执行操作。";
    }

    private void OnConfirmationKey(KeyboardEventArgs args)
    {
        if (args.Key == "Escape" && Pending is not null)
        {
            Cancel();
        }
    }

    private Task BeforeSwitch(Func<Task> change, string button = "放弃并切换") =>
        HasDraftChanges && CustomInspect is { } target
            ? Ask("放弃未保存的修改？", $"{target.DisplayTitle}（#{target.TargetId}）的名称或属性尚未保存。", button, change)
            : change();

    private Task ProtectNavigation(LocationChangingContext context)
    {
        if (HasDraftChanges || Pending is not null || Busy)
        {
            context.PreventNavigation();
            Error = HasDraftChanges ? "请先保存修改或放弃草稿，再离开上帝模式。" : "请先完成或取消当前操作。";
            Message = null;
            StateHasChanged();
        }
        return Task.CompletedTask;
    }

    private Task RequestGrant(GodModeItemResult item, string destination)
    {
        int quantity = ItemQuantity;
        if (quantity <= 1)
        {
            return GrantItem(item.TypeId, quantity, destination);
        }
        string name = item.ChineseName.Length > 0 ? item.ChineseName : item.EnglishName;
        string place = destination == "redeem" ? "账号礼品队列" : $"{CurrentPilot?.LocationName} 机库";
        return Ask(
            "核对批量发放",
            $"{name}（#{item.TypeId}） × {quantity:N0} → {place}",
            "确认发放",
            () => GrantItem(item.TypeId, quantity, destination)
        );
    }

    private Task RequestIsk(decimal amount, bool setExact)
    {
        if (amount is < -1_000_000_000_000_000m or > 1_000_000_000_000_000m || (setExact && amount < 0))
        {
            Error = "请输入有效的 ISK 数值，钱包余额不能设为负数。";
            Message = null;
            return Task.CompletedTask;
        }
        if (!setExact && amount >= 0)
        {
            return AdjustIsk(amount, false);
        }
        decimal balance = CurrentPilot?.WalletIsk ?? 0;
        decimal next = setExact ? amount : balance + amount;
        return Ask(
            setExact ? "直接改写钱包余额？" : "从钱包扣除 ISK？",
            $"{balance:N2} ISK → {next:N2} ISK",
            setExact ? "确认改写" : "确认扣除",
            () => AdjustIsk(amount, setExact)
        );
    }

    private Task RequestAccess(bool developer, bool? omega) =>
        Ask(
            "修改账号权限？",
            $"此变更影响同一账号的角色。GM 指令将{(developer ? "开启" : "关闭")}，"
                + (omega == true ? "克隆等级将设为永久欧米伽。" : "克隆等级保持不变。"),
            "确认修改",
            () => SetAccess(developer, omega)
        );

    private Task RequestAllSkills() =>
        Ask("全部原版技能设为 5 级？", "将修改此角色的全部已发布原版技能。", "确认设为全 5 级", () => ManageSkills("all5", null, 5));

    private Task RequestStarterSkills() =>
        Ask("恢复种族初始技能？", "将按当前角色种族重新应用初始技能。", "确认重置", () => ManageSkills("starter", null, 0));

    private Task RequestRemoveSkill(GodModeItemResult skill) =>
        Ask("移除此技能？", $"{skill.EnglishName}（#{skill.TypeId}）", "确认移除", () => ManageSkills("remove", skill.TypeId, 0));

    private Task RequestUnanchor(GodModeStructureEntry structure) =>
        Ask(
            "将解锚计时缩短至 5 秒？",
            $"{structure.Name}（#{structure.StructureId}）",
            "确认解锚",
            () => ControlStructure(structure.StructureId, "unanchor5s")
        );

    private Task RequestSafeShip() =>
        Ask("切回安全舰船？", $"将为「{CurrentPilot?.PilotName}」换用普通船或应急太空舱。", "确认切换", EmergencySwitchSafeShip);

    private Task RequestClearMarket() =>
        Ask(
            "下架吉他 4-4 的 GM 补货卖单？",
            $"GM 补货记录共 {JitaMarketStatus?.GmAddedTypeCount:N0} 种。下架后将停止自动恢复。",
            "确认下架",
            ClearJitaMarket
        );

    private Task RequestTeleport(GodModeLocationResult location) =>
        Ask(
            "传送离线角色？",
            $"{CurrentPilot?.LocationName} → {location.Name}（#{location.TargetId}）",
            "确认传送",
            () => Teleport(location.TargetId)
        );

    private Task RequestSupercapital(bool enabled) =>
        Ask(
            "变更全服玩家超旗规则？",
            enabled ? "普通站组装、停靠与高安通行将对全部玩家开放。" : "全部玩家将恢复原版限制。",
            "确认变更",
            () => ToggleSupercapitalUnlock(enabled),
            scope: "全服玩家"
        );

    private Task RequestStock(string mode, decimal price, int quantity, bool overwrite)
    {
        string pricing = mode == "fixed" ? "统一单价" : "参考价缺失时单价";
        string coverage = overwrite ? "同时覆盖已有 NPC 卖单的价格与库存" : "保留已有卖单";
        return Ask(
            "在吉他 4-4 铺货？",
            $"每件库存 {quantity:N0}，{pricing} {price:N2} ISK。{coverage}。",
            "确认铺货",
            () => StockJitaMarket(mode, price, quantity, overwrite)
        );
    }

    private Task RequestBoard() =>
        Ask("离线强制登舰？", $"将当前座驾切换为舰船 #{CustomSelectedShipId}。已保存的资产保留。", "确认登舰", ForceBoardSelectedShip);

    private Task RequestReset(GodModeCustomInspect target) =>
        Ask(
            "恢复默认属性？",
            $"将清除 {target.DisplayTitle}（#{target.TargetId}）的属性覆盖、GM 别名和当前草稿。"
                + (target.TargetKind == "ship" ? "特殊舰船的单船限制豁免也会清除。" : ""),
            "确认恢复",
            ResetCustomOverride
        );
}
