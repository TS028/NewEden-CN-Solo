using System.Security.Claims;
using Eden.Data.World.Inventory;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Flight;
using Eden.World.Runtime.Economy;

namespace Eden.Server.Administration;

internal sealed record SandboxSystemOption(int SystemId, string Name, string RegionName, double Security);

internal sealed record SandboxContext(
    bool Available,
    long PilotId,
    string PilotName,
    bool IsOnline,
    bool Docked,
    int SystemId,
    string SystemName,
    string RegionName,
    double Security,
    bool IsEligibleNullsec,
    string EligibilityReason,
    SpacePosition? LivePosition,
    SandboxBattlefieldSnapshot Battle,
    IReadOnlyList<SandboxSystemOption> SuggestedNullsecSystems
);

internal sealed record SandboxPreset(
    string Key,
    string Label,
    string Description,
    IReadOnlyList<SandboxFleetEntry> RedFleet,
    IReadOnlyList<SandboxFleetEntry> BlueFleet,
    IReadOnlyDictionary<int, string> Names
);

internal sealed record SandboxNpcSearchPage(
    int MatchedCount,
    int CuratedTotal,
    int RawTotal,
    IReadOnlyList<SandboxNpcCatalogEntry> Items
);

internal sealed partial class AdministrationOperations
{
    private const int MaxSearchDisplayCount = 150;

    private static readonly string[] DefaultFactionOrder =
    [
        "diamond",
        "concord",
        "edencom",
        "rogue_drone",
        "mordu",
        "empire_navy",
        "triglavian",
        "sleeper_drifter",
        "sansha",
        "blood_raider",
        "guristas",
        "serpentis",
        "angel",
        "other",
    ];

    private static readonly Dictionary<string, int> ShipClassOrder = new(StringComparer.Ordinal)
    {
        ["frigate"] = 0,
        ["destroyer"] = 1,
        ["cruiser"] = 2,
        ["battlecruiser"] = 3,
        ["battleship"] = 4,
        ["capital"] = 5,
        ["boss"] = 6,
        ["other_ship"] = 7,
    };

    private ISandboxBattlefield RequireSandbox() =>
        sandboxBattlefield ?? throw new InvalidOperationException("沙盒战场服务未初始化。");

    internal async Task<SandboxContext> ReadSandboxContext(ClaimsPrincipal user, long pilotId)
    {
        await Authorize(user);
        var sb = RequireSandbox();
        var (name, accountId, shipId, systemId, docked, storedPos) = WorldActionScope.Inspect(
            database,
            world =>
            {
                var pilot = world.Pilots.Find(pilotId) ?? throw new InvalidDataException("找不到指定的玩家角色。");
                var ship = pilot.ActiveShip;
                var pos = ship?.Position is { } p ? new SpacePosition(p.X, p.Y, p.Z) : null;
                bool isDocked = pos is null;
                int sys = isDocked
                    ? catalog.Stations.GetValueOrDefault(ship?.StationId ?? 0)?.SolarSystemId ?? 0
                    : ship?.Position?.SystemId ?? 0;
                return (pilot.Name, pilot.AccountId, pilot.ActiveShipId, sys, isDocked, pos);
            }
        );

        SpacePosition? livePos = docked ? null : pilotPresence?.Find(systemId, shipId)?.Position ?? storedPos;
        bool eligible = !docked && sb.IsEligibleNullsec(systemId, out _);
        string reason = docked
            ? "当前角色停靠在空间站内。请先出站到普通 0.0 星系深空后再部署战场。"
            : sb.IsEligibleNullsec(systemId, out string sysReason)
                ? ""
                : sysReason;

        string sysName = catalog.Systems.GetValueOrDefault(systemId)?.Name ?? systemId.ToString();
        int regionId = catalog.Systems.GetValueOrDefault(systemId)?.RegionId ?? 0;
        string regionName = regionId > 0 ? (chineseNames.RegionName(regionId) ?? catalog.Regions.GetValueOrDefault(regionId) ?? "") : "";
        double sec = catalog.SystemContentSecurity(systemId) ?? catalog.SystemPolitics.GetValueOrDefault(systemId).Security ?? 1.0;

        var suggested = BuildSuggestedNullsecSystems(sb);
        return new(
            true,
            pilotId,
            name,
            pilotGate.IsOnline(accountId),
            docked,
            systemId,
            sysName,
            regionName,
            sec,
            eligible,
            reason,
            livePos,
            sb.Snapshot(),
            suggested
        );
    }

    internal async Task<SandboxBattlefieldSnapshot> ReadSandboxBattle(ClaimsPrincipal user)
    {
        await Authorize(user);
        return RequireSandbox().Snapshot();
    }

    internal async Task<int> ReadSandboxCatalogCount(ClaimsPrincipal user)
    {
        await Authorize(user);
        return RequireSandbox().CatalogEntries().Count;
    }

    internal async Task<SandboxNpcSearchPage> SearchSandboxNpcs(
        ClaimsPrincipal user,
        string factionKey,
        string shipClassKey,
        string query,
        bool deduplicateModels = true,
        string sortBy = "balanced",
        string role = "all"
    )
    {
        await Authorize(user);
        var sb = RequireSandbox();
        string q = (query ?? "").Trim();
        var entries = sb.CatalogEntries();
        int rawTotal = entries.Count;
        int curatedTotal = entries.Count(e => e.IsCurated);

        IEnumerable<SandboxNpcCatalogEntry> pool = deduplicateModels ? entries.Where(e => e.IsCurated) : entries;
        if (!string.IsNullOrEmpty(factionKey) && factionKey != "all")
        {
            pool = pool.Where(e => e.FactionKey == factionKey);
        }
        if (!string.IsNullOrEmpty(shipClassKey) && shipClassKey != "all")
        {
            pool = pool.Where(e => e.ShipClassKey == shipClassKey);
        }

        pool = role switch
        {
            "damage" => pool.Where(e => e.Role == SandboxRole.Damage),
            "support" => pool.Where(e => e.Role == SandboxRole.Logistics),
            "point" => pool.Where(e => e.Role == SandboxRole.Tackle),
            "missile" => pool.Where(e => e.UsesMissiles),
            "gun" => pool.Where(e => !e.UsesMissiles && e.EstimatedDps > 0),
            _ => pool,
        };
        List<SandboxNpcCatalogEntry> matched = [];
        foreach (var entry in pool)
        {
            if (q.Length > 0)
            {
                string cnName = chineseNames.ItemName(entry.TypeId) ?? entry.Name;
                string cnGroup = chineseNames.GroupName(entry.GroupId) ?? entry.GroupName;
                bool match =
                    cnName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || entry.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || cnGroup.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || entry.FactionLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || entry.ShipClassLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || entry.TypeId.ToString().Contains(q, StringComparison.OrdinalIgnoreCase);
                if (!match)
                {
                    continue;
                }
            }
            matched.Add(entry);
        }

        int matchedCount = matched.Count;
        List<SandboxNpcCatalogEntry> selected = [];
        bool balancedDefault =
            sortBy == "balanced"
            && (string.IsNullOrEmpty(factionKey) || factionKey == "all")
            && (string.IsNullOrEmpty(shipClassKey) || shipClassKey == "all")
            && role == "all" && q.Length == 0;

        if (balancedDefault)
        {
            int perFaction = MaxSearchDisplayCount / DefaultFactionOrder.Length;
            var byFaction = matched.GroupBy(e => e.FactionKey).ToDictionary(g => g.Key, g => g.OrderBy(ClassRank).ThenBy(e => e.TotalHp).ToArray());
            foreach (string key in DefaultFactionOrder)
            {
                if (!byFaction.TryGetValue(key, out var group) || group.Length == 0)
                {
                    continue;
                }
                int take = Math.Min(perFaction, group.Length);
                for (int i = 0; i < take; i++)
                {
                    int index = take == 1 ? 0 : (int)Math.Round(i * (group.Length - 1) / (double)(take - 1));
                    selected.Add(group[index]);
                    if (selected.Count >= MaxSearchDisplayCount)
                    {
                        break;
                    }
                }
                if (selected.Count >= MaxSearchDisplayCount)
                {
                    break;
                }
            }
        }
        else
        {
            IEnumerable<SandboxNpcCatalogEntry> sorted = sortBy switch
            {
                "hp_desc" => matched.OrderByDescending(e => e.TotalHp).ThenBy(e => e.TypeId),
                "hp_asc" => matched.OrderBy(e => e.TotalHp).ThenBy(e => e.TypeId),
                "dps_desc" => matched.OrderByDescending(e => e.EstimatedDps).ThenBy(e => e.TypeId),
                "speed_desc" => matched.OrderByDescending(e => e.MaxSpeed).ThenBy(e => e.TypeId),
                _ => matched.OrderBy(ClassRank).ThenBy(e => e.TotalHp).ThenBy(e => e.TypeId),
            };
            selected.AddRange(sorted.Take(MaxSearchDisplayCount));
        }

        var localized = selected
            .Select(entry =>
                entry with
                {
                    Name = chineseNames.ItemName(entry.TypeId) ?? entry.Name,
                    GroupName = chineseNames.GroupName(entry.GroupId) ?? entry.GroupName,
                }
            )
            .ToArray();

        return new(matchedCount, curatedTotal, rawTotal, localized);
    }

    private static int ClassRank(SandboxNpcCatalogEntry entry) =>
        ShipClassOrder.GetValueOrDefault(entry.ShipClassKey, 99);

    internal async Task<SandboxSquadOptions> ReadSandboxSquads(ClaimsPrincipal user)
    {
        await Authorize(user);
        return RequireSandbox().SquadOptions();
    }

    internal async Task<IReadOnlyList<SandboxPreset>> ReadSandboxPresets(ClaimsPrincipal user)
    {
        await Authorize(user);
        var allEntries = RequireSandbox().CatalogEntries();
        var entries = allEntries.Where(e => e.IsCurated).ToArray();
        if (entries.Length == 0)
        {
            entries = allEntries.ToArray();
        }
        SandboxNpcCatalogEntry? PickMid(string factionKey, double targetHp) =>
            entries
                .Where(e => e.FactionKey == factionKey)
                .OrderBy(e => Math.Abs(e.TotalHp - targetHp))
                .FirstOrDefault()
            ?? allEntries
                .Where(e => e.FactionKey == factionKey)
                .OrderBy(e => Math.Abs(e.TotalHp - targetHp))
                .FirstOrDefault();

        List<SandboxPreset> presets = [];
        var navy = PickMid("empire_navy", 18_000);
        var trig = PickMid("triglavian", 18_000);
        var sansha = PickMid("sansha", 18_000);
        var sleeper = PickMid("sleeper_drifter", 18_000);
        var blood = PickMid("blood_raider", 18_000);
        var guristas = PickMid("guristas", 18_000);

        string Label(int typeId) => chineseNames.ItemName(typeId) ?? catalog.Items.GetValueOrDefault(typeId)?.Name ?? $"NPC #{typeId}";
        if (navy is not null && trig is not null)
        {
            Dictionary<int, string> names = new() { [trig.TypeId] = Label(trig.TypeId), [navy.TypeId] = Label(navy.TypeId) };
            presets.Add(new("navy_vs_trig_1v1", "1v1 帝国海军 vs 三神裔", "先用 1 对 1 验证出现、开火、爆船与清场", [new(trig.TypeId, 1)], [new(navy.TypeId, 1)], names));
            presets.Add(new("navy_vs_trig_5v5", "5v5 帝国海军 vs 三神裔", "标准巡洋/战巡级小队会战", [new(trig.TypeId, 5)], [new(navy.TypeId, 5)], names));
        }
        if (sansha is not null && sleeper is not null)
        {
            Dictionary<int, string> names = new() { [sansha.TypeId] = Label(sansha.TypeId), [sleeper.TypeId] = Label(sleeper.TypeId) };
            presets.Add(new("sansha_vs_sleeper_5v5", "5v5 萨沙 vs 冬眠者", "高火力护盾/全抗对抗", [new(sansha.TypeId, 5)], [new(sleeper.TypeId, 5)], names));
        }
        if (blood is not null && guristas is not null)
        {
            Dictionary<int, string> names = new() { [blood.TypeId] = Label(blood.TypeId), [guristas.TypeId] = Label(guristas.TypeId) };
            presets.Add(new("blood_vs_guristas_5v5", "5v5 血袭者 vs 古斯塔斯", "海盗势力导弹/激光对决", [new(blood.TypeId, 5)], [new(guristas.TypeId, 5)], names));
        }
        return presets;
    }

    internal async Task<SandboxBattlefieldSnapshot> DeploySandboxBattlefield(
        ClaimsPrincipal user,
        long pilotId,
        IReadOnlyList<SandboxFleetEntry> redFleet,
        IReadOnlyList<SandboxFleetEntry> blueFleet,
        double separationKm,
        int maxMinutes,
        SandboxLayout? redLayout = null,
        SandboxLayout? blueLayout = null,
        SandboxPriority redPriority = SandboxPriority.Balanced,
        SandboxPriority bluePriority = SandboxPriority.Balanced
    )
    {
        await Authorize(user);
        var sb = RequireSandbox();
        var ctx = await ReadSandboxContext(user, pilotId);
        if (ctx.Docked || ctx.LivePosition is not { } pilotPos)
        {
            throw new InvalidDataException("请先出站到普通 0.0 星系深空后再部署舰队。");
        }
        if (!sb.IsEligibleNullsec(ctx.SystemId, out string reason))
        {
            throw new InvalidDataException(reason);
        }

        // Place arena 40 km ahead of observer so spectator sees both fleets clearly in frame.
        SpacePosition center = pilotPos + new SpacePosition(0, 0, 40_000);
        return sb.Deploy(
            new SandboxDeployRequest(ctx.SystemId, center, separationKm * 1000.0, redFleet, blueFleet, maxMinutes * 60,
                redLayout, blueLayout, redPriority, bluePriority),
            typeId => chineseNames.ItemName(typeId) ?? catalog.Items.GetValueOrDefault(typeId)?.Name ?? $"NPC #{typeId}"
        );
    }

    internal async Task<IReadOnlyList<SandboxNpcCatalogEntry>> ReadSandboxLibrary(ClaimsPrincipal user)
    {
        await Authorize(user);
        return RequireSandbox().CatalogEntries();
    }

    internal async Task<SandboxBattlefieldSnapshot> ReinforceSandbox(ClaimsPrincipal user, SandboxWaveRequest request)
    {
        await Authorize(user);
        return RequireSandbox().Reinforce(request);
    }

    internal async Task<SandboxBattlefieldSnapshot> CancelSandboxWave(ClaimsPrincipal user, long matchId, long waveId)
    {
        await Authorize(user);
        return RequireSandbox().CancelWave(matchId, waveId);
    }

    internal async Task<SandboxBattlefieldSnapshot> CommandSandbox(
        ClaimsPrincipal user, long matchId, SandboxTeam team, SandboxOrder order
    )
    {
        await Authorize(user);
        return RequireSandbox().Command(matchId, team, order);
    }

    internal async Task<SandboxBattlefieldSnapshot> StartSandboxBattlefield(ClaimsPrincipal user)
    {
        await Authorize(user);
        return RequireSandbox().Start();
    }

    internal async Task<SandboxBattlefieldSnapshot> PauseSandboxBattlefield(ClaimsPrincipal user)
    {
        await Authorize(user);
        return RequireSandbox().Pause();
    }

    internal async Task<SandboxBattlefieldSnapshot> ResumeSandboxBattlefield(ClaimsPrincipal user)
    {
        await Authorize(user);
        return RequireSandbox().Resume();
    }

    internal async Task<SandboxBattlefieldSnapshot> RematchSandboxBattlefield(ClaimsPrincipal user)
    {
        await Authorize(user);
        return RequireSandbox().Rematch(typeId =>
            chineseNames.ItemName(typeId) ?? catalog.Items.GetValueOrDefault(typeId)?.Name ?? $"NPC #{typeId}"
        );
    }

    internal async Task<SandboxBattlefieldSnapshot> ClearSandboxBattlefield(ClaimsPrincipal user)
    {
        await Authorize(user);
        return RequireSandbox().Clear();
    }

    private IReadOnlyList<SandboxSystemOption> BuildSuggestedNullsecSystems(ISandboxBattlefield sb)
    {
        int[] candidates = [30004759, 30004608, 30001198, 30001887, 30001363, 30003284, 30000994];
        List<SandboxSystemOption> list = [];
        foreach (int id in candidates)
        {
            if (catalog.Systems.TryGetValue(id, out var sys) && sb.IsEligibleNullsec(id, out _))
            {
                string regionName = chineseNames.RegionName(sys.RegionId) ?? catalog.Regions.GetValueOrDefault(sys.RegionId) ?? "";
                double sec = catalog.SystemContentSecurity(id) ?? catalog.SystemPolitics.GetValueOrDefault(id).Security ?? 0;
                list.Add(new(id, sys.Name, regionName, sec));
            }
        }
        return list;
    }
}
