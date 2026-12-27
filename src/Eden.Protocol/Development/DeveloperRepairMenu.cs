using Eden.Gameplay.Exploration;
using Eden.Protocol.PilotSessions;
using Eden.Protocol.Serialization;

namespace Eden.Protocol.Development;

internal sealed record DeveloperRepairMenu : PilotClientDialog
{
    private const int ValidSeconds = 60;
    private readonly long _shipId;
    private readonly Func<bool, PilotCallResult> _apply;
    private int _consumed;

    private DeveloperRepairMenu(long shipId, Func<bool, PilotCallResult> apply)
    {
        _shipId = shipId;
        _apply = apply;
    }

    internal override string Method => "SingleChoiceBox";

    // Use the build 3662168 agents dialog shape and the non-mission identity used by travel filaments.
    public override object ToBlue() =>
        new object?[]
        {
            1,
            Method,
            new object?[]
            {
                new BlueUnicode("Eden GM · 舰船维护"),
                new BlueUnicode($"当前舰船 {_shipId}。请保持当前位置，在 {ValidSeconds} 秒内选择并确认。"),
                new List<object?> { new BlueUnicode("修复舰船与装备并充满电容"), new BlueUnicode("仅充满电容") },
                0L,
                null,
                null,
            },
            BlueEmpty.Dictionary,
        };

    internal static bool Available(PilotCallContext context) =>
        context.Selected
        && (context.Roles & (long)DeveloperCommands.Roles["/heal"]) != 0
        && context.ControlledStructureId is null
        && context.Pilot.SystemId is not (DungeonPlaytestRules.SystemId or AbyssalPlaytestRules.SystemId)
        && !context.Flight.Translocating
        && (context.Pilot.Position is null || context.Flight.CanUseSelfModules && !context.Flight.InWarp && !context.Flight.PreparingWarp);

    internal static PilotCallResult Open(PilotCallContext context, TimeProvider clock, DeveloperCommandHandler commands)
    {
        if (!Available(context))
        {
            return new PilotCallResult.Failure("当前权限或舰船状态无法使用维修菜单。输入 /gm 查看可用指令。");
        }
        var flight = context.Flight;
        var pilot = context.Pilot;
        long revision = flight.PilotNavigationRevision;
        long opened = clock.GetTimestamp();
        return new PilotCallResult.ClientCall(new DeveloperRepairMenu(pilot.ShipId, Apply));

        PilotCallResult Apply(bool capacitorOnly)
        {
            var elapsed = clock.GetElapsedTime(opened);
            if (
                !Available(context)
                || elapsed < TimeSpan.Zero
                || elapsed >= TimeSpan.FromSeconds(ValidSeconds)
                || !ReferenceEquals(context.ActiveFlight, flight)
                || flight.PilotNavigationRevision != revision
                || context.Pilot.PilotId != pilot.PilotId
                || context.Pilot.ShipId != pilot.ShipId
                || context.Pilot.LocationId != pilot.LocationId
                || context.Pilot.SystemId != pilot.SystemId
                || context.Pilot.Position != pilot.Position
            )
            {
                return new PilotCallResult.Failure("菜单已过期或舰船状态已变化。请重新输入 /gm menu。");
            }

            // Only fixed, self-targeted commands may re-enter the existing authorization and repair path.
            var result = commands.Call(context, "slash", "SlashCmd", [capacitorOnly ? "/heal me capac=1" : "/heal me"]);
            if (result is PilotCallResult.Success)
            {
                context.Notifications.Add(new RepairNotice(capacitorOnly));
            }
            return result;
        }
    }

    internal override PilotCallResult Complete(object? answer)
    {
        if (Interlocked.Exchange(ref _consumed, 1) != 0)
        {
            return new PilotCallResult.Failure("该菜单已关闭。");
        }
        if (answer is null or false || answer is object?[] and [false, _])
        {
            return PilotCallResult.None;
        }
        if (answer is object?[] and [true, (string or byte[]) and var choice])
        {
            switch (BlueRead.Text(choice))
            {
                case "radioboxOption1Selected":
                    return _apply(false);
                case "radioboxOption2Selected":
                    return _apply(true);
            }
        }
        return new PilotCallResult.Failure("未识别菜单选项。输入 /gm 查看指令。");
    }

    private sealed record RepairNotice(bool CapacitorOnly) : PilotNotification("OnRemoteMessage")
    {
        public override object?[] Arguments =>
            [
                "CustomNotify",
                new Dictionary<string, object?>
                {
                    ["notify"] = new BlueUnicode(CapacitorOnly ? "已充满当前舰船电容。" : "已修复当前舰船和装备并充满电容。"),
                },
            ];
    }
}
