using System.Text.Json;
using Eden.Gameplay.Combat;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Eden.Server.Administration.Components;

public partial class BattlefieldPage
{
    [Inject]
    private IJSRuntime Browser { get; set; } = null!;
    private const string TemplateKey = "eden.battlefield.formations.v1";
    private string RoleFilter = "all";
    private IReadOnlyDictionary<int, SandboxNpcCatalogEntry> Library = new Dictionary<int, SandboxNpcCatalogEntry>();
    private List<Blueprint> Templates = [];
    private string TemplateName = "";
    private string TemplateJson = "";
    private FormationPlan RedPlan = new();
    private FormationPlan BluePlan = new();
    private bool TemplatesReady;
    private string? StorageNotice;

    private sealed record Blueprint(string Name, SandboxFleetEntry[] Fleet, SandboxLayout Layout,
        SandboxPriority Priority = SandboxPriority.Balanced);

    private sealed class FormationPlan
    {
        public SandboxPriority Priority { get; set; }
        public SandboxFormation Shape { get; set; }
        public double SpacingKm { get; set; } = 1.5;
        public int Heading { get; set; }
        public SandboxLayout Layout => new(Shape, SpacingKm * 1000, Heading);

        public static FormationPlan From(SandboxLayout source, SandboxPriority priority) =>
            new() { Priority = priority, Shape = source.Shape, SpacingKm = source.Spacing / 1000, Heading = source.Heading };
    }

    internal static string ShapeName(SandboxFormation shape) => shape switch
    {
        SandboxFormation.Line => "横排",
        SandboxFormation.Wedge => "楔形",
        SandboxFormation.Guard => "环形护卫",
        SandboxFormation.Spread => "分散",
        SandboxFormation.Tactical => "智能站位",
        _ => "方阵",
    };

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
        {
            return;
        }
        try
        {
            string? saved = await Browser.InvokeAsync<string?>("localStorage.getItem", TemplateKey);
            if (saved is { Length: > 0 and <= 24000 })
            {
                var savedPlans = JsonSerializer.Deserialize<Blueprint[]>(saved) ?? [];
                foreach (var plan in savedPlans.Take(20))
                {
                    ValidateBlueprint(plan);
                    Templates.Add(plan);
                }
            }
        }
        catch (Exception ex) when (ex is JSException or JsonException or InvalidDataException)
        {
            StorageNotice = "本机模板读取失败或含已下架的船型。可以手动导入编队 JSON。";
        }
        TemplatesReady = true;
        StateHasChanged();
    }

    private static SandboxFleetEntry[] ToFleet(List<RosterItem> roster) =>
        roster.Select(r => new SandboxFleetEntry(r.TypeId, r.Count, r.SquadKey)).ToArray();

    private void ValidateRoster(SandboxFleetEntry[]? fleet)
    {
        if (fleet is not { Length: > 0 and <= SandboxBattlefieldRules.MaxUnitsPerTeam }
            || fleet.Any(e => e is null || e.Count is < 1 or > SandboxBattlefieldRules.MaxUnitsPerTeam
                || !Library.ContainsKey(e.TypeId) || e.SquadKey is not null && !Squads.Squads.Any(s =>
                    s.Key == e.SquadKey && s.Fleet.Any(f => f.TypeId == e.TypeId)))
            || fleet.Sum(e => e.Count) > SandboxBattlefieldRules.MaxUnitsPerTeam
            || fleet.Select(e => e.TypeId).Distinct().Count() != fleet.Length)
        {
            throw new InvalidDataException("请检查编队中的船型、预设与数量。每队 1–25 艘，相同船型请合并数量。");
        }
    }

    private void ValidateBlueprint(Blueprint? plan)
    {
        if (plan is null || string.IsNullOrWhiteSpace(plan.Name) || plan.Name.Length > 32 || plan.Layout is null
            || !Enum.IsDefined(plan.Priority) || !Enum.IsDefined(plan.Layout.Shape) || plan.Layout.Heading is < -180 or > 180
            || !double.IsFinite(plan.Layout.Spacing) || plan.Layout.Spacing is < 500 or > 10_000)
        {
            throw new InvalidDataException("模板名称须为 1–32 字，舰间距 0.5–10 km，朝向 -180° 至 180°。");
        }
        ValidateRoster(plan.Fleet);
    }

    private async Task WriteTemplates(List<Blueprint> next)
    {
        var json = JsonSerializer.Serialize(next);
        if (json.Length > 24000 || next.Count > 20)
        {
            throw new InvalidDataException("已达到本机模板容量，请删除不用的模板后再试。");
        }
        Templates = next;
        try
        {
            await Browser.InvokeVoidAsync("localStorage.setItem", TemplateKey, json);
            StorageNotice = null;
        }
        catch (JSException)
        {
            StorageNotice = "浏览器存储不可用，本次模板仅在当前页面有效，请复制 JSON 留存。";
        }
    }

    private Task SaveTemplate(SandboxTeam? team) => RunAsync(async () =>
    {
        Blueprint plan;
        if (team is { } side)
        {
            bool red = side == SandboxTeam.Red;
            var formation = red ? RedPlan : BluePlan;
            plan = new(TemplateName.Trim(), ToFleet(red ? RedRoster : BlueRoster), formation.Layout, formation.Priority);
        }
        else
        {
            if (TemplateJson.Length is 0 or > 6000)
            {
                throw new InvalidDataException("请粘贴不超过 6000 字符的单个模板。");
            }
            plan = JsonSerializer.Deserialize<Blueprint>(TemplateJson) ?? throw new InvalidDataException("空模板。");
        }
        ValidateBlueprint(plan);
        await WriteTemplates([.. Templates.Where(t => t.Name != plan.Name), plan]);
        Message = $"已保存「{plan.Name}」。";
    });

    private Task DeleteTemplate(Blueprint plan) => RunAsync(async () =>
    {
        await WriteTemplates(Templates.Where(t => t != plan).ToList());
        Message = $"已移除「{plan.Name}」。";
    });

    private void FillBlueprint(Blueprint plan, SandboxTeam team)
    {
        bool red = team == SandboxTeam.Red;
        var roster = red ? RedRoster : BlueRoster;
        roster.Clear();
        foreach (var entry in plan.Fleet)
        {
            var hull = Library[entry.TypeId];
            roster.Add(new()
            {
                TypeId = entry.TypeId, Count = entry.Count, SquadKey = entry.SquadKey,
                Name = $"{hull.Name} · {RoleLabel(hull.Role, hull.Tactic)}",
            });
        }
        if (red)
        {
            RedPlan = FormationPlan.From(plan.Layout, plan.Priority);
        }
        else
        {
            BluePlan = FormationPlan.From(plan.Layout, plan.Priority);
        }
        TemplateName = plan.Name;
        Error = null;
        Message = "编队、阵型和策略已填入草稿，现有战斗不受影响。";
    }

    private void Exchange()
    {
        var red = RedRoster.ToArray();
        RedRoster.Clear();
        RedRoster.AddRange(BlueRoster);
        BlueRoster.Clear();
        BlueRoster.AddRange(red);
        (RedPlan, BluePlan) = (BluePlan, RedPlan);
    }

    private void Mirror(bool fromRed)
    {
        var origin = fromRed ? RedRoster : BlueRoster;
        var target = fromRed ? BlueRoster : RedRoster;
        if (origin.Count == 0)
        {
            Error = "请先选择要复制的舰队。";
            return;
        }
        target.Clear();
        foreach (var item in origin)
        {
            target.Add(new() { TypeId = item.TypeId, Name = item.Name, Count = item.Count, SquadKey = item.SquadKey });
        }
        if (fromRed)
        {
            BluePlan = FormationPlan.From(RedPlan.Layout, RedPlan.Priority);
        }
        else
        {
            RedPlan = FormationPlan.From(BluePlan.Layout, BluePlan.Priority);
        }
        Error = null;
    }

    private void Resize(List<RosterItem> roster, bool doubleSize)
    {
        Error = null;
        if (roster.Any(r => r.Count is < 1 or > 25) || doubleSize && roster.Sum(r => r.Count) > 12)
        {
            Error = "调整后将超过每队 25 艘，请先减少数量。";
            return;
        }
        foreach (var entry in roster)
        {
            entry.Count = doubleSize ? entry.Count * 2 : (entry.Count + 1) / 2;
        }
    }

    private void Randomize(SandboxTeam team)
    {
        if (SearchResults.Count == 0)
        {
            Error = "当前搜索没有可用的舰船。";
            return;
        }
        ClearTeam(team);
        for (int i = 0; i < Math.Clamp(AddCount, 1, 25); i++)
        {
            AddToTeam(team, SearchResults[Random.Shared.Next(SearchResults.Count)], 1);
        }
        Message = "已从当前显示的搜索结果中随机编队。";
    }

    private string Forecast(List<RosterItem> roster)
    {
        double hp = 0, dps = 0, repairs = 0;
        int support = 0, tackle = 0, recon = 0;
        foreach (var row in roster)
        {
            if (!Library.TryGetValue(row.TypeId, out var entry))
            {
                continue;
            }
            hp += entry.TotalHp * row.Count;
            if (entry.Role == SandboxRole.Logistics)
            {
                support += row.Count;
                repairs += row.Count * entry.RepairAmount * 1000 / Math.Max(1, entry.RepairCycleMs);
            }
            else
            {
                dps += entry.EstimatedDps * row.Count;
            }
            tackle += entry.Role == SandboxRole.Tackle ? row.Count : 0;
            recon += entry.Role == SandboxRole.Recon ? row.Count : 0;
        }
        return $"理论值 · HP {hp:N0} / DPS {dps:N0} / 遥修 {repairs:N0} HP/s · 后勤 {support} / 反跳 {tackle} / 侦察 {recon}";
    }

    private Task QueueWave(SandboxWaveRequest order) => RunAsync(async () =>
    {
        ValidateRoster(order.Fleet.ToArray());
        Battle = await Operations.ReinforceSandbox(User, order);
        Message = "增援命令已接受，请查看波次队列与战况日志。";
    });

    private Task CancelWave((long Match, long Id) wave) => RunAsync(async () =>
    {
        Battle = await Operations.CancelSandboxWave(User, wave.Match, wave.Id);
        Message = "已撤销该波尚未出发的增援。";
    });
}
