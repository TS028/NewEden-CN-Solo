using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Web;

namespace Eden.Server.Administration.Components;

public partial class GodModePage
{
    private IReadOnlyList<GodModePilotInfo> Pilots = [];
    private long SelectedPilotId;
    private GodModePilotInfo? CurrentPilot => Pilots.FirstOrDefault(p => p.PilotId == SelectedPilotId);

    private bool Busy;
    private string? Message;
    private string? Error;

    // Item browse & spawn
    private string BrowseMode = "market";
    private int? SelectedMarketGroupId;
    private GodModeMarketBrowse MarketBrowse = new([], []);
    private string ItemQuery = "";
    private string ItemCategory = "ship";
    private int SelectedGroupId;
    private IReadOnlyList<GodModeGroupOption> GroupOptions = [];
    private int SelectedMetaGroupId;
    private IReadOnlyList<(int Id, string Name)> MetaGroups = [];
    private bool IncludeUnpublished;
    private int ItemQuantity = 1;
    private GodModeItemPage? ItemPage;
    private int TotalItemPages => ItemPage is { TotalCount: > 0 } p ? (p.TotalCount - 1) / p.PageSize + 1 : 1;

    // Skills & SP
    private long CustomSp = 5_000_000;
    private string SkillQuery = "";
    private int TargetSkillLevel = 5;
    private IReadOnlyList<GodModeItemResult> SkillResults = [];

    // Wallet & LP
    private decimal CustomIsk = 1_000_000_000m;
    private string CorpQuery = "";
    private long LpAmount = 100_000;
    private IReadOnlyList<GodModeCorpResult> CorpResults = [];

    // Locations
    private string LocationQuery = "";
    private IReadOnlyList<GodModeLocationResult> LocationResults = [];

    // Phase 2A: Custom ship/module overrides & structures
    private GodModeCustomTargets CustomTargets = new([], [], []);
    private long CustomSelectedShipId;
    private string CustomTargetTab = "ship";
    private GodModeCustomInspect? CustomInspect;
    private List<GodModeAttributeRow> CustomAttributeRows = [];
    private Dictionary<int, double> DraftOverrides = [];
    private string CustomNameInput = "";
    private string AttrSearchQuery = "";
    private IReadOnlyList<DogmaAttributeMeta> ExtraAttrResults = [];
    private string SelectedAttrGroup = "ALL";
    private string AttrFilterText = "";
    private bool ShowAdvancedAttrs;
    private IReadOnlyList<GodModeStructureEntry> Structures = [];

    private static readonly string[] s_attrGroupOrder =
    [
        "装配与槽位",
        "护盾",
        "装甲",
        "结构",
        "电容",
        "航行与跃迁",
        "锁定与感应",
        "武器与导弹",
        "电子战与辅助",
        "无人机与舰载机",
        "货舱与采矿",
        "船体加成",
        "过载与热能",
        "其他",
    ];

    private IReadOnlyList<GodModeAttributeRow> BaseVisibleAttrRows =>
        CustomAttributeRows.Where(r => ShowAdvancedAttrs || r.IsRecommended || DraftOverrides.ContainsKey(r.AttributeId)).ToArray();

    private IReadOnlyList<(string Group, int Count)> AvailableAttrGroups =>
        BaseVisibleAttrRows
            .GroupBy(r => r.CategoryGroup)
            .Select(g => (Group: g.Key, Count: g.Count()))
            .OrderBy(x =>
            {
                int idx = Array.IndexOf(s_attrGroupOrder, x.Group);
                return idx >= 0 ? idx : 99;
            })
            .ToArray();

    private IReadOnlyList<GodModeAttributeRow> FilteredAttrRows
    {
        get
        {
            IEnumerable<GodModeAttributeRow> q = BaseVisibleAttrRows;
            if (SelectedAttrGroup == "MODIFIED")
            {
                q = q.Where(r => DraftOverrides.ContainsKey(r.AttributeId));
            }
            else if (SelectedAttrGroup != "ALL")
            {
                q = q.Where(r => r.CategoryGroup == SelectedAttrGroup);
            }
            string ft = AttrFilterText.Trim();
            if (ft.Length > 0)
            {
                q = q.Where(r =>
                    r.ChineseName.Contains(ft, StringComparison.OrdinalIgnoreCase)
                    || r.EnglishName.Contains(ft, StringComparison.OrdinalIgnoreCase)
                    || r.AttributeId.ToString(CultureInfo.InvariantCulture).Contains(ft, StringComparison.Ordinal)
                );
            }
            return q.ToArray();
        }
    }

    private int HiddenAttrCount => CustomAttributeRows.Count - BaseVisibleAttrRows.Count;
    private bool HasResonanceRows => BaseVisibleAttrRows.Any(r => r.IsResonance);

    private void SetAllResonancesFull()
    {
        foreach (var r in BaseVisibleAttrRows.Where(x => x.IsResonance))
        {
            DraftOverrides[r.AttributeId] = 0;
        }
    }

    private static string FormatResistancePercent(double resonance) => $"{Math.Clamp((1.0 - resonance) * 100.0, -999, 100):0.#}%";

    // Phase 2B: Supercapital & special ship unlocks
    private bool SupercapitalUnlocked;

    // Jita 4-4 full market stocking
    private GodModeJitaMarketStatus? JitaMarketStatus;
    private string JitaPriceMode = "reference";
    private decimal JitaPriceIsk = 100_000m;
    private int JitaStockQuantity = 1000;
    private bool JitaOverwriteExisting;

    private async Task<ClaimsPrincipal> User() => (await Authentication.GetAuthenticationStateAsync()).User;

    private async Task Run(Func<ClaimsPrincipal, Task<string?>> action)
    {
        if (Busy || Pending is not null)
        {
            return;
        }
        Busy = true;
        Error = null;
        Message = null;
        try
        {
            var user = await User();
            Message = await action(user);
        }
        catch (Exception ex)
            when (ex is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or OverflowException)
        {
            Error = ex.Message;
            Message = null;
        }
        finally
        {
            Busy = false;
        }
    }

    private Task SwitchBrowseMode(string mode) =>
        Run(async user =>
        {
            BrowseMode = mode;
            if (mode == "market")
            {
                MarketBrowse = await Operations.GodModeMarketChildren(user, SelectedMarketGroupId, IncludeUnpublished);
                if (SelectedMarketGroupId is not null || !string.IsNullOrWhiteSpace(ItemQuery) || SelectedMetaGroupId > 0)
                {
                    ItemPage = await FetchItemPage(user, 0);
                }
                else
                {
                    ItemPage = null;
                }
            }
            else
            {
                GroupOptions = await Operations.GodModeCategoryGroups(user, ItemCategory, IncludeUnpublished);
                SelectedGroupId = 0;
                ItemPage = await FetchItemPage(user, 0);
            }
            return null;
        });

    private Task SelectMarketGroup(int? groupId) =>
        Run(async user =>
        {
            SelectedMarketGroupId = groupId;
            MarketBrowse = await Operations.GodModeMarketChildren(user, groupId, IncludeUnpublished);
            ItemPage =
                groupId is not null || !string.IsNullOrWhiteSpace(ItemQuery) || SelectedMetaGroupId > 0
                    ? await FetchItemPage(user, 0)
                    : null;
            return null;
        });

    private Task OnCategoryChanged() =>
        Run(async user =>
        {
            SelectedGroupId = 0;
            GroupOptions = await Operations.GodModeCategoryGroups(user, ItemCategory, IncludeUnpublished);
            ItemPage = await FetchItemPage(user, 0);
            return null;
        });

    private Task OnFilterChanged() => LoadItems(0);

    private Task OnIncludeUnpublishedChanged() =>
        Run(async user =>
        {
            if (BrowseMode == "market")
            {
                MarketBrowse = await Operations.GodModeMarketChildren(user, SelectedMarketGroupId, IncludeUnpublished);
            }
            else
            {
                GroupOptions = await Operations.GodModeCategoryGroups(user, ItemCategory, IncludeUnpublished);
                if (SelectedGroupId > 0 && GroupOptions.All(g => g.GroupId != SelectedGroupId))
                {
                    SelectedGroupId = 0;
                }
            }
            if (ItemPage is not null || BrowseMode == "catalog")
            {
                ItemPage = await FetchItemPage(user, 0);
            }
            return null;
        });

    private Task ClearItemFilters() =>
        Run(async user =>
        {
            ItemQuery = "";
            SelectedMetaGroupId = 0;
            SelectedGroupId = 0;
            if (BrowseMode == "market")
            {
                SelectedMarketGroupId = null;
                MarketBrowse = await Operations.GodModeMarketChildren(user, null, IncludeUnpublished);
                ItemPage = null;
            }
            else
            {
                ItemPage = await FetchItemPage(user, 0);
            }
            return null;
        });

    private Task OnItemSearchKeyUp(KeyboardEventArgs e) => e.Key == "Enter" ? LoadItems(0) : Task.CompletedTask;

    private Task LoadItems(int page) =>
        Run(async user =>
        {
            ItemPage = await FetchItemPage(user, page);
            return null;
        });

    private Task<GodModeItemPage> FetchItemPage(ClaimsPrincipal user, int page) =>
        Operations.BrowseGodModeItems(
            user,
            ItemQuery,
            BrowseMode,
            SelectedMarketGroupId,
            ItemCategory,
            SelectedGroupId > 0 ? SelectedGroupId : null,
            SelectedMetaGroupId > 0 ? SelectedMetaGroupId : null,
            IncludeUnpublished,
            page
        );

    private Task GrantItem(int typeId, int quantity, string destination) =>
        Run(async user =>
        {
            string msg = await Operations.GrantGodModeItem(user, SelectedPilotId, typeId, quantity, destination);
            Pilots = await Operations.GodModePilots(user);
            return msg;
        });

    private Task GrantSp(long amount) =>
        Run(async user =>
        {
            string msg = await Operations.GrantGodModeFreeSp(user, SelectedPilotId, amount);
            Pilots = await Operations.GodModePilots(user);
            return msg;
        });

    private Task OnSkillSearchKeyUp(KeyboardEventArgs e) => e.Key == "Enter" ? SearchSkills() : Task.CompletedTask;

    private Task SearchSkills() =>
        Run(async user =>
        {
            SkillResults = await Operations.SearchGodModeSkills(user, SkillQuery);
            return null;
        });

    private Task ManageSkills(string mode, int? skillTypeId, int level) =>
        Run(async user =>
        {
            string msg = await Operations.ManageGodModeSkills(user, SelectedPilotId, mode, skillTypeId, level);
            Pilots = await Operations.GodModePilots(user);
            return msg;
        });

    private Task AdjustIsk(decimal amount, bool setExact) =>
        Run(async user =>
        {
            string msg = await Operations.AdjustGodModeIsk(user, SelectedPilotId, amount, setExact);
            Pilots = await Operations.GodModePilots(user);
            return msg;
        });

    private Task OnCorpSearchKeyUp(KeyboardEventArgs e) => e.Key == "Enter" ? SearchCorps() : Task.CompletedTask;

    private Task SearchCorps() =>
        Run(async user =>
        {
            CorpResults = await Operations.SearchGodModeLpCorps(user, CorpQuery);
            return null;
        });

    private Task GrantLp(int corpId) =>
        Run(async user =>
        {
            string msg = await Operations.GrantGodModeLp(user, SelectedPilotId, corpId, LpAmount);
            Pilots = await Operations.GodModePilots(user);
            return msg;
        });

    private Task SetAccess(bool enableGm, bool? permanentOmega) =>
        Run(async user =>
        {
            string msg = await Operations.SetGodModeAccountAccess(user, SelectedPilotId, enableGm, permanentOmega);
            Pilots = await Operations.GodModePilots(user);
            return msg;
        });

    private Task RepairShip() => Run(async user => (string?)await Operations.RepairGodModeShip(user, SelectedPilotId));

    private Task OnLocationSearchKeyUp(KeyboardEventArgs e) => e.Key == "Enter" ? SearchLocations() : Task.CompletedTask;

    private Task SearchLocations() =>
        Run(async user =>
        {
            LocationResults = await Operations.SearchGodModeLocations(user, LocationQuery);
            return null;
        });

    private Task Teleport(long targetId) =>
        Run(async user =>
        {
            string msg = await Operations.TeleportGodModePilot(user, SelectedPilotId, targetId);
            Pilots = await Operations.GodModePilots(user);
            return msg;
        });

    private async Task LoadEditor(ClaimsPrincipal user, long shipId, string tab)
    {
        var targets = await Operations.GodModeCustomTargets(user, SelectedPilotId, shipId > 0 ? shipId : null);
        if (targets.Ships.All(ship => ship.ShipId != shipId))
        {
            shipId = targets.Ships.FirstOrDefault(ship => ship.IsActive)?.ShipId ?? targets.Ships.FirstOrDefault()?.ShipId ?? 0;
        }
        var inspect =
            tab == "ship" && shipId > 0 ? await Operations.InspectGodModeCustomTarget(user, SelectedPilotId, "ship", shipId) : null;
        // Commit one consistent selection only after both reads succeed.
        CustomTargets = targets;
        CustomSelectedShipId = shipId;
        CustomTargetTab = tab;
        ClearEditor(inspect);
    }

    private async Task LoadInspect(ClaimsPrincipal user, string kind, long targetId) =>
        ClearEditor(await Operations.InspectGodModeCustomTarget(user, SelectedPilotId, kind, targetId));

    private void ClearEditor(GodModeCustomInspect? inspect = null)
    {
        CustomInspect = inspect;
        CustomAttributeRows = inspect?.Attributes.ToList() ?? [];
        SavedOverrides = CustomAttributeRows.Where(r => r.CustomValue.HasValue).ToDictionary(r => r.AttributeId, r => r.CustomValue!.Value);
        DraftOverrides = new(SavedOverrides);
        CustomNameInput = inspect?.CustomName ?? "";
        ExtraAttrResults = [];
        AttrSearchQuery = "";
        SelectedAttrGroup = "ALL";
        AttrFilterText = "";
    }

    private void DiscardDraft()
    {
        if (Busy || Pending is not null)
        {
            return;
        }
        ClearEditor(CustomInspect);
        Message = "已放弃草稿，保留上次保存的属性和名称。";
        Error = null;
    }

    private Task RefreshCustomTargets() => ChangeEditor(CustomSelectedShipId, CustomTargetTab, refresh: true);

    private Task OnCustomShipChanged(long shipId) =>
        CustomTargets.Ships.Any(ship => ship.ShipId == shipId) ? ChangeEditor(shipId, CustomTargetTab) : Task.CompletedTask;

    private Task SwitchCustomTab(string tab) => ChangeEditor(CustomSelectedShipId, tab);

    private Task ChangeEditor(long shipId, string tab, bool refresh = false)
    {
        if (!refresh && shipId == CustomSelectedShipId && tab == CustomTargetTab)
        {
            return Task.CompletedTask;
        }
        return BeforeSwitch(
            () =>
                Run(async user =>
                {
                    await LoadEditor(user, shipId, tab);
                    return refresh ? "已刷新资产。" : null;
                }),
            refresh ? "放弃并刷新" : "放弃并切换"
        );
    }

    private Task InspectCustomTarget(string kind, long targetId) =>
        CustomInspect?.TargetKind == kind && CustomInspect.TargetId == targetId
            ? Task.CompletedTask
            : BeforeSwitch(() =>
                Run(async user =>
                {
                    await LoadInspect(user, kind, targetId);
                    return null;
                })
            );

    private Task UnpackAndInspect(long itemId) =>
        BeforeSwitch(
            () =>
                Run(async user =>
                {
                    long singleId = await Operations.UnpackGodModeItemForCustom(user, SelectedPilotId, itemId);
                    CustomTargets = await Operations.GodModeCustomTargets(
                        user,
                        SelectedPilotId,
                        CustomSelectedShipId > 0 ? CustomSelectedShipId : null
                    );
                    await LoadInspect(user, "item", singleId);
                    return $"已拆出单件装备 #{singleId}，现在可直接编辑属性并保存。";
                }),
            "放弃并拆出"
        );

    private Task OnAttrSearchKeyUp(KeyboardEventArgs e) => e.Key == "Enter" ? SearchExtraAttributes() : Task.CompletedTask;

    private Task SearchExtraAttributes() =>
        Run(async user =>
        {
            ExtraAttrResults = await Operations.SearchGodModeDogmaAttributes(user, AttrSearchQuery);
            return null;
        });

    private Task AddExtraAttribute(int attrId) =>
        Run(async user =>
        {
            if (CustomAttributeRows.All(r => r.AttributeId != attrId))
            {
                var row = await Operations.BuildGodModeAttributePreview(user, attrId);
                CustomAttributeRows.Insert(0, row);
            }
            DraftOverrides[attrId] = GetDraftValue(CustomAttributeRows.First(r => r.AttributeId == attrId));
            return null;
        });

    private double GetDraftValue(GodModeAttributeRow row) => DraftOverrides.TryGetValue(row.AttributeId, out double v) ? v : row.BaseValue;

    private static string FormatAttrVal(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private void OnAttrInputChanged(GodModeAttributeRow row, string? raw)
    {
        Message = null;
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) && double.IsFinite(val))
        {
            DraftOverrides[row.AttributeId] = val;
            Error = null;
        }
        else
        {
            Error = $"属性 #{row.AttributeId} 需要有效数字，已保留编辑前的值。";
        }
    }

    private void SetDraftValue(GodModeAttributeRow row, double val) => DraftOverrides[row.AttributeId] = val;

    private void ScaleDraftValue(GodModeAttributeRow row, double factor)
    {
        double current = GetDraftValue(row);
        double next = current * factor;
        if (double.IsFinite(next))
        {
            DraftOverrides[row.AttributeId] = Math.Round(next, 6, MidpointRounding.AwayFromZero);
        }
    }

    private void ClearDraftAttr(int attrId) => DraftOverrides.Remove(attrId);

    private Task SaveCustomOverride() =>
        Run(async user =>
        {
            if (CustomInspect is not { } ci)
            {
                return null;
            }
            string msg = await Operations.SaveGodModeCustomOverride(
                user,
                SelectedPilotId,
                ci.TargetKind,
                ci.TargetId,
                CustomNameInput,
                new(DraftOverrides)
            );
            Pilots = await Operations.GodModePilots(user);
            CustomTargets = await Operations.GodModeCustomTargets(
                user,
                SelectedPilotId,
                CustomSelectedShipId > 0 ? CustomSelectedShipId : null
            );
            await LoadInspect(user, ci.TargetKind, ci.TargetId);
            return msg;
        });

    private Task ResetCustomOverride() =>
        Run(async user =>
        {
            if (CustomInspect is not { } ci)
            {
                return null;
            }
            string msg = await Operations.ResetGodModeCustomOverride(user, SelectedPilotId, ci.TargetKind, ci.TargetId);
            Pilots = await Operations.GodModePilots(user);
            CustomTargets = await Operations.GodModeCustomTargets(
                user,
                SelectedPilotId,
                CustomSelectedShipId > 0 ? CustomSelectedShipId : null
            );
            await LoadInspect(user, ci.TargetKind, ci.TargetId);
            return msg;
        });

    private Task CopyActiveShip() => Run(async user => await Operations.CopyGodModeActiveShip(user, SelectedPilotId));

    private Task ForceOnlineActiveShip() => Run(async user => await Operations.OnlineGodModeActiveShip(user, SelectedPilotId));

    private Task RefreshStructures() =>
        Run(async user =>
        {
            Structures = await Operations.GodModeStructures(user, SelectedPilotId);
            return null;
        });

    private Task ControlStructure(long structureId, string action) =>
        Run(async user =>
        {
            string msg = await Operations.ControlGodModeStructure(user, structureId, action);
            Structures = await Operations.GodModeStructures(user, SelectedPilotId);
            return msg;
        });

    private Task AdvanceMoon(long structureId, string phase) =>
        Run(async user =>
        {
            string msg = await Operations.AdvanceGodModeMoonExtraction(user, SelectedPilotId, structureId, phase);
            Structures = await Operations.GodModeStructures(user, SelectedPilotId);
            return msg;
        });

    private Task ToggleSupercapitalUnlock(bool enabled) =>
        Run(async user =>
        {
            string msg = await Operations.SetGodModeSupercapitalUnlock(user, enabled);
            SupercapitalUnlocked = enabled;
            return msg;
        });

    private Task SpawnSpecialShip(int typeId) =>
        Run(async user => await Operations.SpawnAndAssembleSpecialShip(user, SelectedPilotId, typeId, boardIfOffline: false));

    private Task EmergencySwitchSafeShip() =>
        Run(async user =>
        {
            string msg = await Operations.EmergencySwitchToSafeShip(user, SelectedPilotId);
            Pilots = await Operations.GodModePilots(user);
            CustomSelectedShipId = 0;
            CustomTargetTab = "ship";
            return msg;
        });

    private Task ForceBoardSelectedShip() =>
        Run(async user =>
        {
            string msg = await Operations.ForceBoardShipOffline(user, SelectedPilotId, CustomSelectedShipId);
            Pilots = await Operations.GodModePilots(user);
            CustomTargets = await Operations.GodModeCustomTargets(user, SelectedPilotId, CustomSelectedShipId);
            return msg;
        });

    private Task RefreshJitaMarket() =>
        Run(async user =>
        {
            JitaMarketStatus = await Operations.GetGodModeJitaMarketStatus(user);
            return null;
        });

    private Task StockJitaMarket(string priceMode, decimal price, int quantity, bool overwrite) =>
        Run(async user =>
        {
            string msg = await Operations.StockJitaFourFourMarket(user, priceMode, price, quantity, overwrite);
            JitaMarketStatus = await Operations.GetGodModeJitaMarketStatus(user);
            return msg;
        });

    private Task ClearJitaMarket() =>
        Run(async user =>
        {
            string msg = await Operations.ClearGmJitaMarketOrders(user);
            JitaMarketStatus = await Operations.GetGodModeJitaMarketStatus(user);
            return msg;
        });
}
