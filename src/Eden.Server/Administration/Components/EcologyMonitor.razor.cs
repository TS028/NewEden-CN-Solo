using Eden.Gameplay.Capsuleers;
using Microsoft.AspNetCore.Components;

namespace Eden.Server.Administration.Components;

public partial class EcologyMonitor
{
    [Parameter, EditorRequired] public CapsuleerEcology Snapshot { get; set; } = CapsuleerEcology.Empty;
    [Parameter, EditorRequired] public ServerPerformanceSnapshot Performance { get; set; } = null!;
    [Parameter, EditorRequired] public Func<int, string> SystemName { get; set; } = id => id.ToString();

    private const int PageSize = 30;
    private string Query = "";
    private int? SelectedSystem;
    private long? SelectedPilot;
    private CapsuleerDuty? Duty;
    private CapsuleerCareer? Career;
    private CapsuleerRunState? State;
    private bool ObservedOnly;
    private int Page;
    private static readonly CapsuleerEventKind[] Kinds = Enum.GetValues<CapsuleerEventKind>().Where(k => k != CapsuleerEventKind.None).ToArray();

    private bool Recent(CapsuleerActivityRow row) =>
        Snapshot.Active && row.LastActionTicks is long at && Snapshot.ElapsedTicks - at <= TimeSpan.TicksPerSecond * 10;

    private static bool Problem(CapsuleerActivityRow row) => row.State is CapsuleerRunState.Blocked or CapsuleerRunState.Failed;

    private bool Matches(int system, long pilot) =>
        (SelectedSystem is null || system == SelectedSystem) && (SelectedPilot is null || pilot == SelectedPilot)
        && (string.IsNullOrWhiteSpace(Query) || SystemName(system).Contains(Query.Trim(), StringComparison.OrdinalIgnoreCase)
            || system.ToString().Contains(Query.Trim(), StringComparison.Ordinal)
            || pilot.ToString().Contains(Query.Trim(), StringComparison.Ordinal));

    private CapsuleerActivityRow[] Filtered() =>
        Snapshot.Pilots.Where(p => Matches(p.SystemId, p.PilotId)
            && (Career is null || p.Career == Career) && (Duty is null || p.Duty == Duty)
            && (State is null || p.State == State) && (!ObservedOnly || p.ObservedSystem))
        .OrderByDescending(Problem).ThenByDescending(p => p.State == CapsuleerRunState.Due)
        .ThenBy(p => p.SystemId).ThenBy(p => p.PilotId).ToArray();

    private void ResetPage() => Page = 0;

    private void Reset()
    {
        Query = "";
        Career = null;
        State = null;
        Duty = null;
        SelectedSystem = null;
        SelectedPilot = null;
        ObservedOnly = false;
        ResetPage();
    }

    private void FollowPilot(long pilot)
    {
        Reset();
        SelectedPilot = pilot;
    }

    private void SelectSystem(int system)
    {
        SelectedSystem = system;
        ResetPage();
    }

    private string Schedule(CapsuleerActivityRow pilot)
    {
        if (pilot.State == CapsuleerRunState.Standby || pilot.DueTicks is not long due)
        {
            return "—";
        }
        if (pilot.State is CapsuleerRunState.Failed)
        {
            return "等待重试";
        }
        double delta = (due - Snapshot.ElapsedTicks) / (double)TimeSpan.TicksPerSecond;
        return delta > 0 ? $"{delta:0.#} 秒后" : delta < -1 ? $"已到期 {-delta:0.#} 秒" : "已到期";
    }

    internal static string StateName(CapsuleerRunState state) => state switch
    {
        CapsuleerRunState.Starting => "恢复中",
        CapsuleerRunState.Waiting => "等待",
        CapsuleerRunState.Due => "已到期",
        CapsuleerRunState.Blocked => "受阻",
        CapsuleerRunState.Failed => "执行异常",
        _ => "未调度",
    };

    internal static string TaskName(CapsuleerDuty duty) => duty switch
    {
        CapsuleerDuty.Mining => "采矿",
        CapsuleerDuty.Hauling => "运输与出行",
        CapsuleerDuty.Freight => "货运",
        CapsuleerDuty.Exploration => "探索",
        CapsuleerDuty.Ratting => "刷怪",
        CapsuleerDuty.Scouting => "侦察",
        CapsuleerDuty.Rally => "集结",
        CapsuleerDuty.Roaming => "游荡作战",
        CapsuleerDuty.Escort => "护航",
        CapsuleerDuty.Militia => "民兵巡逻",
        CapsuleerDuty.Defense => "区域防御",
        CapsuleerDuty.Industry => "工业",
        CapsuleerDuty.Supply => "补给",
        CapsuleerDuty.Replacement => "舰船采购",
        CapsuleerDuty.Sovereignty => "主权行动",
        CapsuleerDuty.Response => "支援队",
        CapsuleerDuty.MiningFreight => "矿石运输",
        _ => "待观察",
    };

    private static string ActionName(CapsuleerAction? action) => action switch
    {
        CapsuleerAction.Prepare => "准备",
        CapsuleerAction.Arrival => "到达",
        CapsuleerAction.GateTransfer => "过门",
        CapsuleerAction.Lock => "锁定",
        CapsuleerAction.Collect => "采集",
        CapsuleerAction.Trade => "交易",
        CapsuleerAction.Retry => "重试",
        _ => "—",
    };

    private static string KindName(CapsuleerEventKind kind) => kind switch
    {
        CapsuleerEventKind.Departure => "出站",
        CapsuleerEventKind.Arrival => "到站",
        CapsuleerEventKind.Gate => "过门",
        CapsuleerEventKind.Mining => "采矿结算",
        CapsuleerEventKind.Delivery => "货物交付",
        CapsuleerEventKind.ScoutReport => "侦察报告",
        CapsuleerEventKind.Rally => "集结",
        CapsuleerEventKind.Combat => "接战",
        CapsuleerEventKind.Escort => "护航",
        CapsuleerEventKind.Failure => "异常",
        CapsuleerEventKind.Loaded => "发现货单",
        CapsuleerEventKind.Distress => "遇袭求援",
        CapsuleerEventKind.Responding => "前往支援",
        _ => "—",
    };

    private static string EventName(CapsuleerEventKind kinds) =>
        string.Join(" · ", Kinds.Where(k => (kinds & k) != 0).Select(KindName));
}
