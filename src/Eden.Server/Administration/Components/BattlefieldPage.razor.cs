using System.Security.Claims;
using Eden.Gameplay.Combat;

namespace Eden.Server.Administration.Components;

public partial class BattlefieldPage
{
    private sealed class RosterItem
    {
        public required int TypeId { get; init; }
        public required string Name { get; init; }
        public int Count { get; set; }
        public string? SquadKey { get; init; }
    }

    private ClaimsPrincipal User = new(new ClaimsIdentity());
    private IReadOnlyList<GodModePilotInfo> Pilots = [];
    private long SelectedPilotId;
    private SandboxContext? Context;
    private SandboxBattlefieldSnapshot? Battle;
    private IReadOnlyList<SandboxPreset> Presets = [];
    private IReadOnlyList<SandboxNpcCatalogEntry> SearchResults = [];
    private int CuratedNpcCount;
    private int RawNpcCount;
    private int MatchedNpcCount;
    private readonly List<RosterItem> RedRoster = [];
    private readonly List<RosterItem> BlueRoster = [];
    private string FactionFilter = "all";
    private string ShipClassFilter = "all";
    private string SortBy = "balanced";
    private bool DeduplicateModels = true;
    private string SearchQuery = "";
    private int AddCount = 1;
    private double SeparationKm = 40;
    private int MaxMinutes = 15;
    private bool SquadMode;
    private SandboxSquadOptions Squads = new([], []);
    private bool Busy;
    private string? Error;
    private string? Message;
    private PeriodicTimer? _pollTimer;
    private CancellationTokenSource? _pollCts;

    protected override async Task OnInitializedAsync()
    {
        User = (await Authentication.GetAuthenticationStateAsync()).User;
        await RefreshAll();
        StartPolling();
    }

    private void StartPolling()
    {
        _pollCts = new();
        _pollTimer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        _ = PollLoopAsync(_pollCts.Token);
    }

    private async Task PollLoopAsync(CancellationToken token)
    {
        try
        {
            while (_pollTimer is not null && await _pollTimer.WaitForNextTickAsync(token))
            {
                if (Battle?.Phase == SandboxMatchPhase.Running && !Busy && SelectedPilotId > 0)
                {
                    await InvokeAsync(async () =>
                    {
                        try
                        {
                            if (Busy || Battle is not { Phase: SandboxMatchPhase.Running } previous)
                            {
                                return;
                            }
                            var next = await Operations.ReadSandboxBattle(User);
                            if (!Busy && ReferenceEquals(previous, Battle))
                            {
                                Battle = next;
                                StateHasChanged();
                            }
                        }
                        catch
                        {
                            // Ignore transient poll errors while navigating or restarting.
                        }
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RefreshAll()
    {
        await RunAsync(async () =>
        {
            string? contextError = null;
            Pilots = await Operations.GodModePilots(User);
            if (SelectedPilotId == 0 && Pilots.Count > 0)
            {
                SelectedPilotId = Pilots.FirstOrDefault(p => p.IsOnline)?.PilotId ?? Pilots[0].PilotId;
            }
            if (SelectedPilotId > 0)
            {
                try
                {
                    Context = await Operations.ReadSandboxContext(User, SelectedPilotId);
                    Battle = Context.Battle;
                }
                catch (Exception ex)
                {
                    contextError = ex.Message;
                }
            }
            Presets = await Operations.ReadSandboxPresets(User);
            Squads = await Operations.ReadSandboxSquads(User);
            Library = (await Operations.ReadSandboxLibrary(User)).Concat(Squads.Hulls).ToDictionary(h => h.TypeId);
            if (Presets.Count > 0 && RedRoster.Count == 0 && BlueRoster.Count == 0)
            {
                LoadPresetIntoRoster(Presets[0]);
            }
            ApplySearchPage(
                await Operations.SearchSandboxNpcs(User, FactionFilter, ShipClassFilter, SearchQuery, DeduplicateModels, SortBy, RoleFilter)
            );
            if (contextError is not null)
            {
                Error = contextError;
            }
        });
    }

    private async Task RefreshContext()
    {
        if (SelectedPilotId <= 0)
        {
            return;
        }
        await RunAsync(async () =>
        {
            Context = await Operations.ReadSandboxContext(User, SelectedPilotId);
            Battle = Context.Battle;
        });
    }

    private async Task SearchNpcs()
    {
        try
        {
            Error = null;
            ApplySearchPage(
                await Operations.SearchSandboxNpcs(User, FactionFilter, ShipClassFilter, SearchQuery, DeduplicateModels, SortBy, RoleFilter)
            );
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    private void ApplySearchPage(SandboxNpcSearchPage page)
    {
        MatchedNpcCount = page.MatchedCount;
        CuratedNpcCount = page.CuratedTotal;
        RawNpcCount = page.RawTotal;
        SearchResults = page.Items;
    }

    private Task ApplyPreset(SandboxPreset preset)
    {
        Error = null;
        LoadPresetIntoRoster(preset);
        Message = $"已填入预设编队：{preset.Label}。";
        return Task.CompletedTask;
    }

    private void LoadPresetIntoRoster(SandboxPreset preset)
    {
        RedRoster.Clear();
        BlueRoster.Clear();
        foreach (var entry in preset.RedFleet)
        {
            RedRoster.Add(new() { TypeId = entry.TypeId, Name = preset.Names.GetValueOrDefault(entry.TypeId, $"NPC #{entry.TypeId}"), Count = entry.Count });
        }
        foreach (var entry in preset.BlueFleet)
        {
            BlueRoster.Add(new() { TypeId = entry.TypeId, Name = preset.Names.GetValueOrDefault(entry.TypeId, $"NPC #{entry.TypeId}"), Count = entry.Count });
        }
    }

    internal static string RoleLabel(SandboxRole role, SandboxTactic tactic = SandboxTactic.Orbit) =>
        role switch
        {
            SandboxRole.Tackle => "反跳",
            SandboxRole.Recon => "侦察 · 诱导",
            SandboxRole.Logistics => "后勤",
            _ when tactic == SandboxTactic.Kite => "输出 · 风筝",
            _ when tactic == SandboxTactic.Brawl => "输出 · 近战",
            _ => "输出",
        };

    private static string FitLabel(SandboxNpcCatalogEntry entry) =>
        entry.Role switch
        {
            SandboxRole.Logistics => $"{(entry.Repair == SandboxRepair.Shield ? "修盾" : "修甲")} {entry.RepairAmount:N1} HP"
                + $" / {entry.RepairCycleMs / 1000:0.#} s · {entry.RepairRangeMeters / 1000:0.#} km",
            SandboxRole.Tackle => (entry.TackleRangeMeters > 0 ? $"反跳 {entry.TackleRangeMeters / 1000:0.#} km · " : "")
                + (entry.WebRangeMeters > 0 ? $"网子 {entry.WebRangeMeters / 1000:0.#} km · " : "")
                + $"{entry.MaxSpeed:N0} m/s",
            _ => $"{entry.EstimatedDps:N0} DPS · {entry.EffectiveRangeMeters / 1000:0.#} km",
        };

    private void FillSquad(SandboxTeam team, SandboxSquad squad)
    {
        Error = null;
        var roster = team == SandboxTeam.Red ? RedRoster : BlueRoster;
        roster.Clear();
        foreach (var entry in squad.Fleet)
        {
            var hull = Squads.Hulls.Single(h => h.TypeId == entry.TypeId);
            roster.Add(new()
            {
                TypeId = entry.TypeId,
                Name = $"{hull.Name} · {RoleLabel(hull.Role, hull.Tactic)}",
                Count = entry.Count,
                SquadKey = squad.Key,
            });
        }
        Message = $"{(team == SandboxTeam.Red ? "红队" : "蓝队")}已填入{squad.Label}，另一队保持不变。";
    }

    private void AddToTeam(SandboxTeam team, SandboxNpcCatalogEntry entry, int? count = null)
    {
        Error = null;
        int qty = Math.Clamp(count ?? AddCount, 1, SandboxBattlefieldRules.MaxUnitsPerTeam);
        var list = team == SandboxTeam.Red ? RedRoster : BlueRoster;
        int current = list.Sum(r => r.Count);
        if (current + qty > SandboxBattlefieldRules.MaxUnitsPerTeam)
        {
            Error = $"每队最多部署 {SandboxBattlefieldRules.MaxUnitsPerTeam} 艘舰船。";
            return;
        }
        var existing = list.FirstOrDefault(r => r.TypeId == entry.TypeId);
        if (existing is not null)
        {
            existing.Count += qty;
        }
        else
        {
            list.Add(new() { TypeId = entry.TypeId, Name = $"{entry.Name} · {RoleLabel(entry.Role, entry.Tactic)}", Count = qty });
        }
        Message = $"已向{(team == SandboxTeam.Red ? "红队" : "蓝队")}添加 {entry.Name} × {qty}。";
    }

    private void RemoveFromTeam(SandboxTeam team, int typeId)
    {
        var list = team == SandboxTeam.Red ? RedRoster : BlueRoster;
        list.RemoveAll(r => r.TypeId == typeId);
    }

    private void ClearTeam(SandboxTeam team)
    {
        var list = team == SandboxTeam.Red ? RedRoster : BlueRoster;
        list.Clear();
        Message = $"已清空{(team == SandboxTeam.Red ? "红队" : "蓝队")}编队。";
    }

    private async Task Deploy()
    {
        await RunAsync(async () =>
        {
            ValidateRoster(ToFleet(RedRoster));
            ValidateRoster(ToFleet(BlueRoster));
            Battle = await Operations.DeploySandboxBattlefield(
                User,
                SelectedPilotId,
                RedRoster.Select(r => new SandboxFleetEntry(r.TypeId, r.Count, r.SquadKey)).ToArray(),
                BlueRoster.Select(b => new SandboxFleetEntry(b.TypeId, b.Count, b.SquadKey)).ToArray(),
                SeparationKm,
                MaxMinutes,
                RedPlan.Layout,
                BluePlan.Layout,
                RedPlan.Priority,
                BluePlan.Priority
            );
            Message = "已在当前 0.0 深空（你前方约 40 km 处）部署红蓝舰队！请在游戏内确认编队后点击「开始交战」。";
        });
    }

    private Task IssueOrder((long Match, SandboxTeam Team, SandboxOrder Order) request) => RunAsync(async () =>
    {
        Battle = await Operations.CommandSandbox(User, request.Match, request.Team, request.Order);
        Message = $"{(request.Team == SandboxTeam.Red ? "红" : "蓝")}队指令已更新。";
    });

    private async Task StartBattle()
    {
        await RunAsync(async () =>
        {
            Battle = await Operations.StartSandboxBattlefield(User);
            Message = "红蓝舰队已开始交战！";
        });
    }

    private async Task PauseBattle()
    {
        await RunAsync(async () =>
        {
            Battle = await Operations.PauseSandboxBattlefield(User);
            Message = "已暂停交战。";
        });
    }

    private async Task ResumeBattle()
    {
        await RunAsync(async () =>
        {
            Battle = await Operations.ResumeSandboxBattlefield(User);
            Message = "已继续交战。";
        });
    }

    private async Task RematchBattle()
    {
        await RunAsync(async () =>
        {
            Battle = await Operations.RematchSandboxBattlefield(User);
            Message = "已原地重新部署红蓝舰队，点击「开始交战」开打！";
        });
    }

    private async Task ClearBattle()
    {
        await RunAsync(async () =>
        {
            Battle = await Operations.ClearSandboxBattlefield(User);
            Message = "已清除本场所有临时单位和战报。";
        });
    }

    private async Task RunAsync(Func<Task> action)
    {
        Busy = true;
        Error = null;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            Busy = false;
        }
    }

    private static string PhaseLabel(SandboxMatchPhase phase) =>
        phase switch
        {
            SandboxMatchPhase.Deployed => "已部署待命",
            SandboxMatchPhase.Running => "● 交战中",
            SandboxMatchPhase.Paused => "已暂停",
            SandboxMatchPhase.Finished => "已结束",
            _ => "○ 空闲",
        };

    public void Dispose()
    {
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollTimer?.Dispose();
    }
}
