using Eden.Data.World.Combat.Npcs;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Flight;
using Eden.Protocol.Flight;
using Eden.Protocol.Serialization;
using Eden.Server.Administration;
using Eden.Server.Administration.Components;
using Eden.World.Catalog;
using Eden.World.Combat.Npcs;
using Eden.World.Combat.Sandbox;
using Eden.World.Runtime.Economy;
using Eden.World.Storage;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eden.Protocol.Tests.Combat;

public sealed class SandboxBattlefieldTests
{
    private const int HighsecSystem = 30000142;
    private const int LowsecSystem = 30002813;
    private const int NullsecSystem = 30004759;
    private const int PochvenSystem = 30000199;
    private const int WormholeSystem = 31000005;
    private const int NavyNpcType = 900101;
    private const int TrigNpcType = 900102;

    [Fact]
    public void OnlyOrdinaryNullsecSystemsAreEligible()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        WorldDatabase db = ConfigureCatalog(fixture);
        SandboxBattlefieldService sandbox = new(db, clock);

        Assert.False(sandbox.IsEligibleNullsec(HighsecSystem, out _));
        Assert.False(sandbox.IsEligibleNullsec(LowsecSystem, out _));
        Assert.False(sandbox.IsEligibleNullsec(PochvenSystem, out _));
        Assert.False(sandbox.IsEligibleNullsec(WormholeSystem, out _));
        Assert.True(sandbox.IsEligibleNullsec(NullsecSystem, out string reason));
        Assert.Empty(reason);
    }

    [Fact]
    public void RedVsBlueBattleRunsToCompletionWithoutPollutingWorldDatabase()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        WorldDatabase db = ConfigureCatalog(fixture);
        SandboxBattlefieldService sandbox = new(db, clock);
        NpcEncounterStore encounters = new(db, sandbox: sandbox);
        SpacePosition center = new(100_000, 0, 100_000);

        var deployed = sandbox.Deploy(
            new SandboxDeployRequest(
                NullsecSystem,
                center,
                SeparationMeters: 12_000,
                RedFleet: [new(TrigNpcType, 3)],
                BlueFleet: [new(NavyNpcType, 2)],
                MaxDurationSeconds: 180
            ),
            id => id == NavyNpcType ? "帝国海军巡洋舰" : "三神裔巡洋舰"
        );
        Assert.Equal(SandboxMatchPhase.Deployed, deployed.Phase);
        Assert.Equal(3, deployed.Red.AliveCount);
        Assert.Equal(2, deployed.Blue.AliveCount);

        var visible = encounters.ReadScene(NullsecSystem, center, clock.GetUtcNow().UtcDateTime.ToFileTimeUtc()).Visible;
        Assert.Equal(5, visible.Count);
        Assert.All(visible.Where(c => c.Name.StartsWith("[红队]")), c => Assert.Equal(11, c.StandingThresholds!.Hostile));
        Assert.All(visible.Where(c => c.Name.StartsWith("[蓝队]")), c => Assert.Equal(-11, c.StandingThresholds!.Hostile));

        Assert.Equal(SandboxMatchPhase.Running, sandbox.Start().Phase);
        long now = clock.GetUtcNow().UtcDateTime.ToFileTimeUtc();
        for (int tick = 0; tick < 180 && sandbox.Snapshot().Phase == SandboxMatchPhase.Running; tick++)
        {
            now += TimeSpan.TicksPerSecond;
            sandbox.Advance(now);
        }

        var finished = sandbox.Snapshot();
        Assert.Equal(SandboxMatchPhase.Finished, finished.Phase);
        Assert.NotNull(finished.Winner);
        Assert.True(finished.Red.TotalDamageDealt > 0);
        Assert.True(finished.Blue.TotalDamageDealt > 0);
        Assert.Contains(finished.Units, u => !u.Alive && sandbox.WasDestroyed(u.Id));
        Assert.Contains(finished.Units, u => !u.Alive && encounters.WasDestroyed(u.Id));

        // Zero world.sqlite pollution!
        int persistedNpcs = WorldActionScope.Inspect(db, world => world.Set<WorldNpc>().Count());
        Assert.Equal(0, persistedNpcs);

        // Rematch resets cleanly; Clear removes all units.
        var rematched = sandbox.Rematch();
        Assert.Equal(SandboxMatchPhase.Deployed, rematched.Phase);
        Assert.Equal(3, rematched.Red.AliveCount);
        Assert.Equal(2, rematched.Blue.AliveCount);

        var cleared = sandbox.Clear();
        Assert.Equal(SandboxMatchPhase.Idle, cleared.Phase);
        Assert.Empty(sandbox.ReadContacts(NullsecSystem, center, now));
        Assert.Empty(encounters.ReadScene(NullsecSystem, center, now).Visible);
    }

    [Fact]
    public async Task AdministrationHostWiresSandboxBattlefieldAndLoadsCatalogAndPresets()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        SeedSquads(ConfigureCatalog(fixture));

        const string password = "local administrator password";
        AdministratorAccounts accounts = new(fixture.Path);
        accounts.SetPassword("Admin", password);
        var user = accounts.Authenticate("Admin", password);
        Assert.NotNull(user);

        await using var app = AdministrationHost.Create(fixture.Services, fixture.Path, port: 0);
        using var scope = app.Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<AdministrationOperations>();

        int count = await operations.ReadSandboxCatalogCount(user);
        Assert.True(count >= 2);

        var presets = await operations.ReadSandboxPresets(user);
        Assert.NotEmpty(presets);

        var search = await operations.SearchSandboxNpcs(user, "all", "all", "");
        Assert.True(search.Items.Count >= 2);
        Assert.Equal(count, search.RawTotal);
        var squads = await operations.ReadSandboxSquads(user);
        Assert.Equal(5, squads.Squads.Count);
        Assert.All(squads.Squads, squad =>
        {
            Assert.All(squad.Fleet, slot => Assert.Contains(squads.Hulls, h => h.TypeId == slot.TypeId));
        });
        var fast = squads.Squads.Single(s => s.Key == "fast");
        Assert.Contains(fast.Fleet, ship => ship.TypeId == SandboxBattlefieldRules.ReconTypeId);
        var support = await operations.SearchSandboxNpcs(user, "diamond", "all", "", role: "support");
        Assert.NotEmpty(support.Items);
        Assert.All(support.Items, e => Assert.Equal(SandboxRole.Logistics, e.Role));
        var service = fixture.Services.GetRequiredService<ISandboxBattlefield>();
        var battle = service.Deploy(new(NullsecSystem, SpacePosition.Zero, 80_000, fast.Fleet, [new(11987, 1)]));
        var order = new SandboxOrder(SandboxPriority.Logistics, battle.Units.Single(u => u.Team == SandboxTeam.Blue).Id);
        var ordered = await operations.CommandSandbox(user, battle.MatchId, SandboxTeam.Red, order);
        Assert.Equal(order, ordered.RedOrder);
        Assert.Equal(order, service.Snapshot().RedOrder);
        var watch = await operations.ReadSandboxBattle(user);
        Assert.Equal(ordered.MatchId, watch.MatchId);
        Assert.Equal(order, watch.RedOrder);
        Assert.Equal(0, watch.Performance.TotalTicks);
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var controls = await renderer.RenderComponentAsync<BattlefieldOrders>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(BattlefieldOrders.Battle)] = ordered,
                    [nameof(BattlefieldOrders.Side)] = SandboxTeam.Red,
                }));
            string html = System.Net.WebUtility.HtmlDecode(controls.ToHtmlString());
            Assert.Contains("指定集火", html);
            Assert.Contains("解除集火", html);
            Assert.Contains(ordered.Units.Single(u => u.Team == SandboxTeam.Blue).Name, html);
            Assert.DoesNotContain(ordered.Units.First(u => u.Team == SandboxTeam.Red).Name, html);
            var report = await renderer.RenderComponentAsync<BattlefieldReport>(
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(BattlefieldReport.Battle)] = ordered }));
            string summary = System.Net.WebUtility.HtmlDecode(report.ToHtmlString());
            Assert.Contains("控制 / 被控", summary);
            Assert.Contains("后勤优先", summary);
            var map = await renderer.RenderComponentAsync<BattlefieldPerformance>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(BattlefieldPerformance.Battle)] = watch,
                    [nameof(BattlefieldPerformance.InitiallyExpanded)] = true,
                }));
            string view = System.Net.WebUtility.HtmlDecode(map.ToHtmlString());
            Assert.Contains("跟随交战中心", view);
            Assert.Contains("固定部署中心", view);
            Assert.Contains("在场舰船平面投影", view);
            Assert.All(watch.Units, u => Assert.Contains(u.Name, view));
        });
        var queued = await operations.ReinforceSandbox(user, new(battle.MatchId, SandboxTeam.Red, [new(19724, 1)], SandboxEntry.Cyno));
        await operations.CancelSandboxWave(user, battle.MatchId, Assert.Single(queued.Waves).Id);
        Assert.Empty(service.Snapshot().Waves);
        service.Clear();
        var logi = await operations.SearchSandboxNpcs(user, "diamond", "cruiser", "43569");
        Assert.Equal(SandboxRole.Logistics, Assert.Single(logi.Items).Role);
        foreach (var key in new[] { "concord", "edencom", "rogue_drone", "mordu" })
        {
            var page = await operations.SearchSandboxNpcs(user, key, "all", "");
            Assert.Contains(page.Items, e => e.FactionKey == key);
        }
    }

    [Fact]
    public async Task SandboxNpcCatalogDeduplicatesSameModelAndFiltersByShipClass()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        WorldDatabase db = ConfigureCatalog(fixture);
        using (CatalogDbContext catalog = new(db.CatalogPath, writable: true))
        {
            catalog.Database.ExecuteSqlRaw(
                """
                INSERT OR IGNORE INTO ItemGroup(Id,Name,CategoryId) VALUES
                    (903,'Empire Navy Frigate',11),
                    (904,'Empire Navy Battleship',11);
                INSERT OR IGNORE INTO ItemType(Id,Name,GroupId) VALUES
                    (900201,'Caldari Navy Caracal A',901),
                    (900202,'Mission Caldari Navy Caracal (Elite)',901),
                    (900203,'Caldari Navy Caracal',901),
                    (900204,'Serenity Only Spring Festival Osprey',901),
                    (900205,'Caldari Navy Raven',904),
                    (900206,'Caldari Navy Merlin',903);
                INSERT OR REPLACE INTO TypeAttribute VALUES
                    (900201,263,2000),(900201,265,1200),(900201,9,1200),(900201,37,240),(900201,552,130),(900201,51,2000),(900201,54,25000),(900201,158,10000),(900201,160,0.15),(900201,620,125),(900201,247,30000),(900201,64,1.0),(900201,114,120),(900201,118,120),
                    (900202,263,3200),(900202,265,1800),(900202,9,1800),(900202,37,240),(900202,552,130),(900202,51,2000),(900202,54,25000),(900202,158,10000),(900202,160,0.15),(900202,620,125),(900202,247,30000),(900202,64,1.0),(900202,114,180),(900202,118,180),
                    (900203,263,2800),(900203,265,1500),(900203,9,1500),(900203,37,250),(900203,552,130),(900203,51,2000),(900203,54,25000),(900203,158,10000),(900203,160,0.15),(900203,620,125),(900203,247,30000),(900203,64,1.0),(900203,114,150),(900203,118,150),
                    (900204,263,2500),(900204,265,1500),(900204,9,1500),(900204,37,250),(900204,552,130),(900204,51,2000),(900204,54,25000),(900204,158,10000),(900204,160,0.15),(900204,620,125),(900204,247,30000),(900204,64,1.0),(900204,114,150),(900204,118,150),
                    (900205,263,9000),(900205,265,6000),(900205,9,6000),(900205,37,120),(900205,552,400),(900205,51,2000),(900205,54,45000),(900205,158,15000),(900205,160,0.04),(900205,620,400),(900205,247,50000),(900205,64,1.0),(900205,114,450),(900205,118,450),
                    (900206,263,500),(900206,265,300),(900206,9,300),(900206,37,420),(900206,552,40),(900206,51,2000),(900206,54,12000),(900206,158,5000),(900206,160,0.35),(900206,620,40),(900206,247,15000),(900206,64,1.0),(900206,114,40),(900206,118,40);
                INSERT OR REPLACE INTO SourceRecord(Dataset,Key,Data) VALUES
                    ('client/types','900101',json_object('published',1,'mass',10000000,'radius',120,'factionID',500001,'graphicID',1001)),
                    ('client/types','900102',json_object('published',1,'mass',10000000,'radius',120,'factionID',500026,'graphicID',1002)),
                    ('client/types','900201',json_object('published',1,'mass',10000000,'radius',120,'factionID',500001,'graphicID',2001)),
                    ('client/types','900202',json_object('published',1,'mass',10000000,'radius',120,'factionID',500001,'graphicID',2001)),
                    ('client/types','900203',json_object('published',1,'mass',10000000,'radius',120,'factionID',500001,'graphicID',2001)),
                    ('client/types','900204',json_object('published',1,'mass',10000000,'radius',120,'factionID',500001,'graphicID',2002)),
                    ('client/types','900205',json_object('published',1,'mass',100000000,'radius',420,'factionID',500001,'graphicID',2003)),
                    ('client/types','900206',json_object('published',1,'mass',1200000,'radius',40,'factionID',500001,'graphicID',2004)),
                    ('client/typedogma','900201',json_object('dogmaAttributes',json_array(),'dogmaEffects',json_array(json_object('effectID',10,'isDefault',1)))),
                    ('client/typedogma','900202',json_object('dogmaAttributes',json_array(),'dogmaEffects',json_array(json_object('effectID',10,'isDefault',1)))),
                    ('client/typedogma','900203',json_object('dogmaAttributes',json_array(),'dogmaEffects',json_array(json_object('effectID',10,'isDefault',1)))),
                    ('client/typedogma','900204',json_object('dogmaAttributes',json_array(),'dogmaEffects',json_array(json_object('effectID',10,'isDefault',1)))),
                    ('client/typedogma','900205',json_object('dogmaAttributes',json_array(),'dogmaEffects',json_array(json_object('effectID',10,'isDefault',1)))),
                    ('client/typedogma','900206',json_object('dogmaAttributes',json_array(),'dogmaEffects',json_array(json_object('effectID',10,'isDefault',1))));
                """
            );
        }

        const string password = "local administrator password";
        AdministratorAccounts accounts = new(fixture.Path);
        accounts.SetPassword("Admin", password);
        var user = accounts.Authenticate("Admin", password)!;

        await using var app = AdministrationHost.Create(fixture.Services, fixture.Path, port: 0);
        using var scope = app.Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<AdministrationOperations>();

        var curated = await operations.SearchSandboxNpcs(user, "empire_navy", "cruiser", "", deduplicateModels: true);
        Assert.Equal(2, curated.Items.Count);
        Assert.DoesNotContain(curated.Items, e => e.TypeId == 900204); // event junk excluded
        var caracal = Assert.Single(curated.Items, e => e.GraphicId == 2001);
        Assert.Equal(900203, caracal.TypeId); // cleanest/representative variant picked
        Assert.Equal(3, caracal.VariantCount);

        var rawCruisers = await operations.SearchSandboxNpcs(user, "empire_navy", "cruiser", "", deduplicateModels: false);
        Assert.Equal(5, rawCruisers.Items.Count);

        var frigates = await operations.SearchSandboxNpcs(user, "empire_navy", "frigate", "", deduplicateModels: true);
        Assert.Equal(900206, Assert.Single(frigates.Items).TypeId);

        var sortedHp = await operations.SearchSandboxNpcs(user, "empire_navy", "all", "", deduplicateModels: true, sortBy: "hp_desc");
        Assert.Equal(900205, sortedHp.Items[0].TypeId);
        Assert.Equal(900206, sortedHp.Items[^1].TypeId);
    }

    [Fact]
    public void DiamondClassAndSupportSurviveCurationAndBehaveLikeTheirCatalog()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        var entries = sandbox.CatalogEntries().ToDictionary(e => e.TypeId);
        var support = entries[43569];
        Assert.Equal("diamond", support.FactionKey);
        Assert.Equal(SandboxRole.Logistics, support.Role);
        Assert.Equal(SandboxRepair.Shield, support.Repair);
        Assert.True(support.IsCurated);
        Assert.Equal(1462.5, support.RepairAmount);
        Assert.Equal(8000, support.RepairCycleMs);
        Assert.Equal(26_500, support.RepairRangeMeters);
        Assert.Equal(SandboxRepair.Armor, entries[42842].Repair);
        Assert.Equal(SandboxRepair.Armor, entries[45473].Repair);
        Assert.True(entries[45471].EstimatedFit);
        Assert.True(entries[45471].EstimatedDps > 0);
        Assert.Equal("frigate", entries[900311].ShipClassKey);
        Assert.Equal("destroyer", entries[900312].ShipClassKey);
        Assert.Equal("cruiser", entries[900313].ShipClassKey);
        Assert.Equal("diamond", entries[900314].FactionKey);
        Assert.True(entries[900314].IsCurated);
        Assert.Equal(entries[900314].GraphicId, support.GraphicId);
        Assert.Equal("concord", entries[900315].FactionKey);
        Assert.Equal("edencom", entries[900316].FactionKey);
        Assert.Equal("mordu", entries[900317].FactionKey);
        Assert.Equal("rogue_drone", entries[900318].FactionKey);
        Assert.True(entries[900315].IsCurated);
    }

    [Theory]
    [InlineData(43569, NpcWeaponVisual.ShieldTransfer)]
    [InlineData(42842, NpcWeaponVisual.ArmorTransfer)]
    public void DiamondLogisticsRepairsOtherLiveShipsAndPublishesHealth(int type, NpcWeaponVisual visual)
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, 9000, [new(type, 2)], [new(12011, 1)]));
        sandbox.Start();
        bool repaired = false;
        long now = clock.Now;
        for (int tick = 0; tick < 50 && !repaired; tick++)
        {
            sandbox.Advance(now += TimeSpan.TicksPerSecond);
            var contacts = sandbox.ReadContacts(NullsecSystem, SpacePosition.Zero, now);
            foreach (var healer in contacts.Where(c => c.Weapon?.Visual == visual))
            {
                var target = Assert.Single(contacts, c => c.Id == healer.Weapon!.TargetId);
                Assert.NotEqual(healer.Id, target.Id);
                Assert.Equal(type, target.TypeId);
                Assert.True(target.RepairRevision >= 2);
                var snapshot = sandbox.Snapshot();
                double actual = snapshot.Units.Single(u => u.Id == healer.Id).TotalRepaired;
                Assert.True(actual > 0);
                double damage = snapshot.Blue.TotalDamageDealt;
                var hp = target.Health;
                double missing = hp.Defense.Armor + hp.Defense.Shield + hp.Defense.Structure
                    - hp.Remaining.Armor - hp.Remaining.Shield - hp.Remaining.Structure;
                Assert.InRange(Math.Abs(damage - actual - missing), 0, 1);
                repaired = true;
            }
        }
        Assert.True(repaired);
    }

    [Fact]
    public void CloneSquadsFinishWithTackleRepairsAndNoDatabaseWrites()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        using var audit = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = fixture.Path,
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString()
        );
        audit.Open();
        using var version = audit.CreateCommand();
        // Covers all tables, including WAL commits to inventory, market, standings, combat and kill history.
        version.CommandText = "PRAGMA data_version";
        var before = version.ExecuteScalar();
        var options = sandbox.SquadOptions();
        Assert.Equal([6, 8, 8, 7, 6], options.Squads.Select(s => s.Fleet.Sum(e => e.Count)).ToArray());
        Assert.All(options.Hulls, entry => Assert.True(entry.GraphicId > 0));
        var red = options.Squads.Single(s => s.Key == "nano");
        var blue = options.Squads.Single(s => s.Key == "hac");
        var deployed = sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, 40_000, red.Fleet, blue.Fleet));
        var baseline = deployed.Units.ToDictionary(u => u.Id);
        Assert.Contains(deployed.Units, u => u.Name.Contains("[红队·收割队] 塞伯拉斯 · 飞行员#"));
        var contacts = sandbox.ReadContacts(NullsecSystem, SpacePosition.Zero, clock.Now);
        Assert.All(contacts, n =>
        {
            Assert.True(n.Id >= SandboxBattlefieldRules.FirstSandboxNpcId);
            Assert.Equal(6, n.CategoryId);
            Assert.Equal(0, n.BountyCents);
            var slim = Assert.IsType<BlueInstance>(BlueMarshal.Decode(BlueMarshal.Encode(new NpcSlimItem(n))));
            var fields = BlueRead.Fields(slim.State);
            Assert.Equal(n.Name, fields["name"]);
            Assert.Null(fields["charID"]);
            Assert.Equal(n.TypeId, Convert.ToInt32(fields["typeID"]));
            Assert.Equal(6, Convert.ToInt32(fields["categoryID"]));
            Assert.Equal(baseline[n.Id].Team == SandboxTeam.Red ? 11d : -11d, fields["hostile_response_threshold"]);
        });
        Assert.Equal(contacts.Count, Ballpark.AddNpcs(contacts, 0).Slims.Count);
        var state = sandbox.Start();
        long now = clock.Now;
        bool caught = false;
        for (int i = 0; i < 900 && state.Phase == SandboxMatchPhase.Running; i++)
        {
            sandbox.Advance(now += TimeSpan.TicksPerSecond);
            state = sandbox.Snapshot();
            foreach (var unit in state.Units.Where(u => u.Tackled))
            {
                Assert.InRange(unit.SpeedLimit / baseline[unit.Id].SpeedLimit, 0.39, 0.41);
                caught = true;
            }
        }
        Assert.True(caught);
        Assert.Equal(SandboxMatchPhase.Finished, state.Phase);
        Assert.NotNull(state.Winner);
        Assert.True(state.Red.AliveCount == 0 || state.Blue.AliveCount == 0);
        Assert.Contains(state.Units, u => u.Role == SandboxRole.Logistics && u.TotalRepaired > 0);
        Assert.Equal(state.Units.Count(u => !u.Alive), state.Units.Sum(u => u.Kills));
        Assert.InRange(Math.Abs(state.Units.Sum(u => u.DamageDealt - u.DamageTaken)), 0, state.Units.Count);
        Assert.InRange(Math.Abs(state.Units.Sum(u => u.TotalRepaired - u.RepairReceived)), 0, state.Units.Count * 0.1);
        Assert.Contains(state.Units, u => u.ControlledSeconds > 0);
        Assert.All(state.Units.Where(u => !u.Alive), u => Assert.NotNull(u.DestroyedAt));
        Assert.Contains(state.Highlights, e => e.Message == state.EndReason);
        Assert.Throws<InvalidDataException>(() => sandbox.Command(state.MatchId, SandboxTeam.Blue, default));
        Assert.All(state.Units.Where(u => u.Role == SandboxRole.Logistics), u => Assert.Equal(0, u.DamageDealt));
        sandbox.Clear();
        Assert.Empty(sandbox.Snapshot().Logs);
        Assert.Empty(sandbox.Snapshot().Units);
        Assert.Empty(sandbox.ReadContacts(NullsecSystem, SpacePosition.Zero, now));
        Assert.All(state.Units, u => Assert.False(sandbox.WasDestroyed(u.Id)));
        Assert.Throws<InvalidDataException>(() => sandbox.Rematch());
        Assert.Equal(before, version.ExecuteScalar());
    }

    [Fact]
    public void MixedSceneSendsMissilesRepairsHealthBarsAndRemovalThroughNativeWire()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        var pilot = fixture.Store.FindPilot(1000001)! with
        {
            CurrentSystem = new(NullsecSystem, 20000695, 10000060),
            Position = SpacePosition.Zero,
        };
        var commands = new List<DestinyCommand>();
        FlightNpcScene scene = new(
            new SharedSpace(clock: clock), clock, new NpcEncounterStore(database, sandbox: sandbox),
            new FlightEffects(commands.Add), commands.Add, _ => { }
        );
        FlightSceneContext context = new(pilot, true, true, 1);
        sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, 12_000, [new(11993, 2), new(12011, 2)], [new(43569, 2)]));
        scene.RefreshNpcs(context);
        sandbox.Start();
        for (int i = 0; i < 100 && sandbox.Snapshot().Phase == SandboxMatchPhase.Running; i++)
        {
            clock.Seconds++;
            sandbox.Advance();
            scene.RefreshNpcs(context);
        }
        Assert.Contains(commands.OfType<DestinyCommand.AddBalls>(), a => a.Addition.Slims.OfType<MissileSlimItem>().Any());
        Assert.Contains(commands.OfType<DestinyCommand.TimedSpecialEffect>(), fx => fx.Graphic == "effects.ShieldTransfer" && !fx.Offensive);
        Assert.Contains(commands.OfType<DestinyCommand.TimedSpecialEffect>(), fx => fx.Offensive && fx.Start);
        Assert.Contains(commands.OfType<DestinyCommand.OnDamageStateChange>(), fx => fx.Id >= SandboxBattlefieldRules.FirstSandboxNpcId);
        Assert.Contains(commands.OfType<DestinyCommand.RemoveBall>(), r => r.Explode && sandbox.WasDestroyed(r.Id));
        sandbox.Clear();
        scene.RefreshNpcs(context);
        Assert.Empty(scene.Contacts);
        var removed = commands.OfType<DestinyCommand.RemoveBall>().Select(x => x.Id).ToHashSet();
        foreach (var added in commands.OfType<DestinyCommand.AddBalls>().SelectMany(c => c.Addition.Slims))
        {
            var slim = Assert.IsType<BlueInstance>(BlueMarshal.Decode(BlueMarshal.Encode(added)));
            Assert.Contains(Convert.ToInt64(BlueRead.Fields(slim.State)["itemID"]), removed);
        }
    }

    [Fact]
    public void ReconBeaconAndWarpUseLocalContactsAndReleaseEveryTemporaryBall()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        var fast = sandbox.SquadOptions().Squads.Single(s => s.Key == "fast");
        Assert.Equal(7, fast.Fleet.Sum(e => e.Count));
        var match = sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, 140_000, fast.Fleet, [new(11987, 2)]));
        var pilot = fixture.Store.FindPilot(1000001)! with
        {
            CurrentSystem = new(NullsecSystem, 20000695, 10000060),
            Position = SpacePosition.Zero,
        };
        var commands = new List<DestinyCommand>();
        FlightNpcScene scene = new(new SharedSpace(clock: clock), clock, new NpcEncounterStore(database, sandbox: sandbox),
            new FlightEffects(commands.Add), commands.Add, _ => { });
        FlightSceneContext context = new(pilot, true, true, 1);
        scene.RefreshNpcs(context);
        var scout = Assert.Single(match.Units, u => u.Role == SandboxRole.Recon);
        Assert.Equal(11963, scout.TypeId);
        var state = sandbox.Start();
        sandbox.Reinforce(new(state.MatchId, SandboxTeam.Red, [new(19724, 2)], SandboxEntry.Cyno, ScoutId: scout.Id));
        sandbox.Reinforce(new(state.MatchId, SandboxTeam.Blue, [new(12011, 1)], SandboxEntry.Warp));
        Assert.Throws<InvalidDataException>(() =>
            sandbox.Reinforce(new(state.MatchId, SandboxTeam.Blue, [new(641, 1)], SandboxEntry.Cyno, ScoutId: scout.Id)));
        scene.RefreshNpcs(context);
        var moving = Assert.Single(scene.Contacts, c => c.Warp is not null);
        Assert.Equal(12011, moving.TypeId);
        Assert.Throws<InvalidDataException>(() =>
            sandbox.Command(match.MatchId, SandboxTeam.Red, new(SandboxPriority.Logistics, moving.Id)));
        var destination = moving.Warp!.Destination;
        var before = scene.Contacts.Single(c => c.Id == scout.Id).Position;
        long beaconId = 0;
        for (int second = 1; second <= 18; second++)
        {
            clock.Seconds++;
            sandbox.Advance();
            scene.RefreshNpcs(context);
            if (second == 3)
            {
                var source = scene.Contacts.Single(c => c.Id == scout.Id);
                Assert.Equal(before, source.Position);
                var beacon = Assert.IsType<StaticSpaceObject>(source.SandboxBeacon);
                Assert.Equal(CapitalTravelRules.StandardField, beacon.TypeId);
                Assert.False(beacon.IsGlobal);
                beaconId = beacon.Id;
                Assert.False(sandbox.Snapshot().Units.Single(u => u.Id == moving.Id).TargetId.HasValue);
                Assert.True(scene.Contacts.Single(c => c.Id == moving.Id).Position.DistanceTo(destination) < 320_000);
            }
            if (second == 5)
            {
                Assert.Single(scene.Contacts, c => c.TypeId == 19724 && c.SandboxJumpIn);
            }
        }
        Assert.Equal(2, commands.OfType<DestinyCommand.SpecialEffect>().Count(c => c.Graphic == "effects.JumpDriveIn"));
        Assert.Contains(commands.OfType<DestinyCommand.SpecialEffect>(), c => c.Graphic == "effects.Warping" && c.Start);
        Assert.Contains(commands.OfType<DestinyCommand.SpecialEffect>(), c => c.Graphic == "effects.Warping" && !c.Start);
        Assert.Contains(commands.OfType<DestinyCommand.RemoveBall>(), c => c.Id == beaconId && !c.Explode);
        Assert.Empty(sandbox.Snapshot().Waves);
        Assert.DoesNotContain(scene.Contacts, c => c.Warp is not null || c.SandboxBeacon is not null);
        Assert.Contains(scene.Contacts, c => c.Id == moving.Id);
        sandbox.Clear();
        scene.RefreshNpcs(context);
        Assert.Empty(scene.Contacts);
    }

    [Fact]
    public void DestroyedReconInterruptsQueuedCapitalJumpWithoutPersistence()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        var initial = sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, 9000,
            [new(11963, 1), new(11987, 2)], [new(19724, 3)]));
        var scout = initial.Units.Single(u => u.Role == SandboxRole.Recon);
        sandbox.Start();
        sandbox.Reinforce(new(initial.MatchId, SandboxTeam.Red, [new(641, 3)], SandboxEntry.Cyno));
        for (int i = 0; i < 8; i++)
        {
            clock.Seconds++;
            sandbox.Advance();
        }
        Assert.True(sandbox.WasDestroyed(scout.Id));
        var result = sandbox.Snapshot();
        Assert.Empty(result.Waves);
        Assert.DoesNotContain(result.Units, u => u.TypeId == 641);
        Assert.Contains(result.Logs, l => l.Message.Contains("增援中断"));
        Assert.Equal(0, WorldActionScope.Inspect(database, world => world.Set<WorldNpc>().Count()));
    }

    [Fact]
    public void WaveCapacityPauseCancellationAndRematchAreMatchScoped()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        var match = sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, 140_000, [new(11963, 1)], [new(11978, 1)]));
        var delayed = new SandboxWaveRequest(match.MatchId, SandboxTeam.Red, [new(641, 24)], SandboxEntry.Direct,
            DelaySeconds: 30, Stagger: false);
        var queued = sandbox.Reinforce(delayed);
        Assert.Throws<InvalidDataException>(() => sandbox.Reinforce(delayed with { Fleet = [new(641, 1)] }));
        sandbox.CancelWave(match.MatchId, Assert.Single(queued.Waves).Id);
        sandbox.Start();
        var order = delayed with { Fleet = [new(641, 2)], Entry = SandboxEntry.CovertBridge, DelaySeconds = 0 };
        sandbox.Reinforce(order);
        clock.Seconds += 2;
        sandbox.Advance();
        sandbox.Pause();
        clock.Seconds += 60;
        Assert.Equal(0, sandbox.Advance());
        Assert.Equal(2, sandbox.Snapshot().ElapsedSeconds);
        sandbox.Resume();
        clock.Seconds++;
        sandbox.Advance();
        var field = sandbox.ReadContacts(NullsecSystem, SpacePosition.Zero, clock.Now).Single(n => n.TypeId == 11963).SandboxBeacon;
        Assert.Equal(CapitalTravelRules.CovertField, field!.TypeId);
        sandbox.CancelWave(match.MatchId, Assert.Single(sandbox.Snapshot().Waves).Id);
        Assert.DoesNotContain(sandbox.ReadContacts(NullsecSystem, SpacePosition.Zero, clock.Now), c => c.SandboxBeacon is not null);
        sandbox.Reinforce(order);
        sandbox.Reinforce(delayed with { Fleet = [new(12011, 1)], Entry = SandboxEntry.Warp, DelaySeconds = 0 });
        var next = sandbox.Rematch();
        Assert.Empty(next.Waves);
        Assert.Equal(2, next.Units.Count);
        Assert.Throws<InvalidDataException>(() => sandbox.Reinforce(order));
        sandbox.Start();
        sandbox.Reinforce(order with { MatchId = next.MatchId, Entry = SandboxEntry.Bridge });
        sandbox.Clear();
        Assert.Empty(sandbox.Snapshot().Waves);
        Assert.Empty(sandbox.ReadContacts(NullsecSystem, SpacePosition.Zero, clock.Now));
    }

    [Fact]
    public void FormationsRespectHullClearanceAndOnlyMatchingTriggersFire()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        foreach (var shape in Enum.GetValues<SandboxFormation>())
        {
            sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, 5000, [new(45471, 3), new(11987, 2)], [new(11978, 2)],
                RedLayout: new(shape, 500, 30)));
            var contacts = sandbox.ReadContacts(NullsecSystem, SpacePosition.Zero, clock.Now);
            Assert.Equal(7, contacts.Count);
            foreach (var ship in contacts)
            {
                Assert.All(contacts.Where(c => c.Id != ship.Id), c =>
                    Assert.True(ship.Position.DistanceTo(c.Position) >= ship.Radius + c.Radius));
            }
        }
        var state = sandbox.Start();
        var order = new SandboxWaveRequest(state.MatchId, SandboxTeam.Blue, [new(11978, 1)], SandboxEntry.Direct,
            Trigger: SandboxTrigger.EnemyCapital);
        Assert.Equal(3, sandbox.Reinforce(order).Blue.AliveCount);
        sandbox.Reinforce(order with { Trigger = SandboxTrigger.LossPercent, Threshold = 50 });
        sandbox.Reinforce(order with { Trigger = SandboxTrigger.Survivors, Threshold = 2 });
        Assert.Equal(2, sandbox.Snapshot().Waves.Count);
        Assert.Throws<InvalidDataException>(() => sandbox.Reinforce(order with { RangeMeters = double.NaN }));
        Assert.Throws<InvalidDataException>(() => sandbox.Reinforce(order with { Fleet = [new(999999, 1)] }));
    }

    [Fact]
    public void PerformanceWindowFreezesOnPauseAndResetsWithTheBattle()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        var match = sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, 40_000,
            [new(11978, 1)], [new(11987, 1)], MaxDurationSeconds: 65));
        Assert.Equal(default, match.Performance);
        sandbox.Start();
        for (int i = 0; i < 64; i++)
        {
            clock.Seconds++;
            sandbox.Advance();
        }
        var stats = sandbox.Pause().Performance;
        Assert.Equal(64, stats.TotalTicks);
        Assert.Equal(SandboxBattlefieldRules.PerformanceWindow, stats.Samples);
        Assert.InRange(stats.P95Milliseconds, 0, stats.PeakMilliseconds);
        Assert.InRange(stats.LastMilliseconds, 0, stats.PeakMilliseconds);
        Assert.True(stats.AverageAllocatedBytes > 0);
        Assert.Equal(0, stats.Volleys);
        clock.Seconds += 10;
        Assert.Equal(0, sandbox.Advance());
        Assert.Equal(stats, sandbox.Snapshot().Performance);
        sandbox.Resume();
        clock.Seconds++;
        sandbox.Advance();
        var done = sandbox.Snapshot();
        Assert.Equal(SandboxMatchPhase.Finished, done.Phase);
        Assert.Equal(65, done.Performance.TotalTicks);
        Assert.Equal(default, sandbox.Rematch().Performance);
        Assert.Equal(default, sandbox.Clear().Performance);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(25)]
    public void MixedFleetsPublishConsistentObserverPositionsAndClearRepeatedly(int count)
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        var pilot = fixture.Store.FindPilot(1000001)! with
        {
            CurrentSystem = new(NullsecSystem, 20000695, 10000060),
            Position = SpacePosition.Zero,
        };
        int bursts = 0;
        void Observe(DestinyCommand command)
        {
            if (command is DestinyCommand.AddBalls add && add.Addition.Slims.OfType<MissileSlimItem>().Any())
            {
                bursts++;
            }
        }
        FlightNpcScene scene = new(new SharedSpace(clock: clock), clock, new NpcEncounterStore(database, sandbox: sandbox),
            new FlightEffects(Observe), Observe, _ => { });
        FlightSceneContext view = new(pilot, true, true, 1);
        SandboxFleetEntry[] red = [new(11993, count - 3), new(11198, 1), new(11978, 2)];
        SandboxFleetEntry[] blue = [new(12011, count - 3), new(11186, 1), new(11978, 2)];
        for (int round = 0; round < 3; round++)
        {
            sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, 35_000, red, blue));
            sandbox.Start();
            scene.RefreshNpcs(view);
            Assert.Equal(count * 2, scene.Contacts.Count);
            long firstId = scene.Contacts[0].Id;
            int prior = bursts;
            for (int i = 1; i <= 12; i++)
            {
                clock.Seconds++;
                sandbox.Advance();
                scene.RefreshNpcs(view);
                var state = sandbox.Snapshot();
                Assert.Equal(i, state.Performance.TotalTicks);
                if (i == 1)
                {
                    Assert.True(state.Performance.Volleys > 0);
                }
                var units = state.Units.Where(u => u.Alive).ToDictionary(u => u.Id);
                Assert.Equal(units.Count, scene.Contacts.Count);
                foreach (var contact in scene.Contacts)
                {
                    Assert.Equal(units[contact.Id].Position, contact.Position);
                }
            }
            Assert.True(bursts > prior);
            sandbox.Clear();
            scene.RefreshNpcs(view);
            Assert.Empty(scene.Contacts);
            Assert.Empty(sandbox.Clear().Units);
            Assert.False(sandbox.WasDestroyed(firstId));
        }
        Assert.Equal(0, WorldActionScope.Inspect(database, world => world.Set<WorldNpc>().Count()));
    }

    [Theory]
    [InlineData(15_000)]
    [InlineData(40_000)]
    [InlineData(80_000)]
    public void SwappingSidesPreservesCloneFleetOutcomes(int separation)
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        var squads = sandbox.SquadOptions().Squads;
        var fast = squads.Single(s => s.Key == "fast");
        var nano = squads.Single(s => s.Key == "nano");
        SandboxBattlefieldSnapshot Fight(bool swap)
        {
            sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, separation,
                swap ? nano.Fleet : fast.Fleet, swap ? fast.Fleet : nano.Fleet,
                RedPriority: swap ? SandboxPriority.Tackle : SandboxPriority.Logistics,
                BluePriority: swap ? SandboxPriority.Logistics : SandboxPriority.Tackle));
            var battle = sandbox.Start();
            for (int tick = 0; tick < 900 && battle.Phase == SandboxMatchPhase.Running; tick++)
            {
                clock.Seconds++;
                sandbox.Advance();
                battle = sandbox.Snapshot();
            }
            Assert.Equal(SandboxMatchPhase.Finished, battle.Phase);
            return battle;
        }
        var first = Fight(false);
        var second = Fight(true);
        Assert.Equal(first.ElapsedSeconds, second.ElapsedSeconds);
        Assert.Equal(first.Red.AliveCount, second.Blue.AliveCount);
        Assert.Equal(first.Blue.AliveCount, second.Red.AliveCount);
        Assert.Equal(first.Red.TotalDamageDealt, second.Blue.TotalDamageDealt);
        Assert.Equal(first.Blue.TotalDamageDealt, second.Red.TotalDamageDealt);
    }

    [Fact]
    public void MirrorDuelResolvesBothLethalVolleysInTheSameTick()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, 15_000, [new(19724, 1)], [new(19724, 1)]));
        var state = sandbox.Start();
        for (int tick = 0; tick < 30 && state.Phase == SandboxMatchPhase.Running; tick++)
        {
            clock.Seconds++;
            sandbox.Advance();
            state = sandbox.Snapshot();
            Assert.Equal(state.Red.TotalDamageDealt, state.Blue.TotalDamageDealt);
        }
        Assert.Equal(SandboxMatchPhase.Finished, state.Phase);
        Assert.Null(state.Winner);
        Assert.All(state.Units, u =>
        {
            Assert.False(u.Alive);
            Assert.Equal(1, u.Kills);
            Assert.Equal(state.ElapsedSeconds, u.DestroyedAt);
        });
    }

    [Fact]
    public void CynoPrioritySwitchesToTheLightingScoutAndReleasesOnCancellation()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        var initial = sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, 80_000, [new(12011, 1)],
            [new(11963, 1), new(11978, 1)], RedPriority: SandboxPriority.Cyno));
        long scout = initial.Units.Single(u => u.Role == SandboxRole.Recon).Id;
        long logistics = initial.Units.Single(u => u.Role == SandboxRole.Logistics).Id;
        long? AdvanceTarget()
        {
            clock.Seconds++;
            sandbox.Advance();
            return sandbox.Snapshot().Units.Single(u => u.Team == SandboxTeam.Red).TargetId;
        }

        sandbox.Start();
        Assert.Equal(logistics, AdvanceTarget());
        var wave = sandbox.Reinforce(new(initial.MatchId, SandboxTeam.Blue, [new(19724, 1)], SandboxEntry.Cyno));
        Assert.Equal(scout, AdvanceTarget());
        sandbox.CancelWave(initial.MatchId, Assert.Single(wave.Waves).Id);
        Assert.Equal(logistics, AdvanceTarget());
    }

    [Fact]
    public void IndependentOrdersFocusOnlyLiveEnemiesAndResetOnRematch()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        SandboxFleetEntry[] fleet = [new(12011, 1), new(11198, 1), new(11978, 1)];
        var request = new SandboxDeployRequest(NullsecSystem, SpacePosition.Zero, 80_000, fleet, fleet,
            RedPriority: SandboxPriority.Logistics, BluePriority: SandboxPriority.Tackle);
        var battle = sandbox.Deploy(request);
        var redPoint = battle.Units.Single(u => u.Team == SandboxTeam.Red && u.Role == SandboxRole.Tackle);
        var blueLogi = battle.Units.Single(u => u.Team == SandboxTeam.Blue && u.Role == SandboxRole.Logistics);
        var blueDps = battle.Units.Single(u => u.Team == SandboxTeam.Blue && u.Role == SandboxRole.Damage);
        Assert.Throws<InvalidDataException>(() => sandbox.Deploy(request with { RedPriority = (SandboxPriority)999 }));
        sandbox.Start();
        clock.Seconds++;
        sandbox.Advance();
        var units = sandbox.Snapshot().Units;
        Assert.All(units.Where(u => u.Role != SandboxRole.Logistics),
            u => Assert.Equal(u.Team == SandboxTeam.Red ? blueLogi.Id : redPoint.Id, u.TargetId));
        Assert.Throws<InvalidDataException>(() => sandbox.Command(battle.MatchId, SandboxTeam.Red, new(SandboxPriority.Nearest, redPoint.Id)));
        Assert.Throws<InvalidDataException>(() => sandbox.Command(battle.MatchId, (SandboxTeam)0, new(SandboxPriority.Nearest)));
        Assert.Throws<InvalidDataException>(() => sandbox.Command(battle.MatchId, SandboxTeam.Red, new((SandboxPriority)100)));
        sandbox.Pause();
        var manual = new SandboxOrder(SandboxPriority.Weakest, blueDps.Id);
        sandbox.Command(battle.MatchId, SandboxTeam.Red, manual);
        sandbox.Resume();
        clock.Seconds++;
        sandbox.Advance();
        var live = sandbox.Snapshot();
        Assert.Equal(manual, live.RedOrder);
        Assert.Equal(SandboxPriority.Tackle, live.BlueOrder.Priority);
        Assert.All(live.Units.Where(u => u.Team == SandboxTeam.Red && u.Role != SandboxRole.Logistics), u => Assert.Equal(blueDps.Id, u.TargetId));
        Assert.Contains(live.Highlights, e => e.Message.Contains("集火"));
        var again = sandbox.Rematch();
        Assert.Equal(new SandboxOrder(SandboxPriority.Logistics), again.RedOrder);
        Assert.Throws<InvalidDataException>(() => sandbox.Command(battle.MatchId, SandboxTeam.Red, manual));
        Assert.Throws<InvalidDataException>(() => sandbox.Command(again.MatchId, SandboxTeam.Red, manual));
        Assert.Empty(sandbox.Clear().Highlights);
        Assert.Throws<InvalidDataException>(() => sandbox.Command(again.MatchId, SandboxTeam.Red, default));
    }

    [Fact]
    public void LosingThePrimaryRestoresThePriorityWithoutClearingTheOtherSide()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        var battle = sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, 12_000,
            [new(19724, 1)], [new(12011, 1), new(11987, 1)], BluePriority: SandboxPriority.Nearest));
        long id = battle.Units.Single(u => u.TypeId == 12011).Id;
        var order = new SandboxOrder(SandboxPriority.Logistics, id);
        sandbox.Command(battle.MatchId, SandboxTeam.Red, order);
        sandbox.Start();
        for (int tick = 0; tick < 20 && !sandbox.WasDestroyed(id); tick++)
        {
            clock.Seconds++;
            sandbox.Advance();
        }
        var live = sandbox.Snapshot();
        Assert.NotNull(live.Units.Single(u => u.Id == id).DestroyedAt);
        Assert.Equal(SandboxMatchPhase.Running, live.Phase);
        Assert.Equal(new SandboxOrder(SandboxPriority.Logistics), live.RedOrder);
        Assert.Equal(SandboxPriority.Nearest, live.BlueOrder.Priority);
        Assert.Contains(live.Highlights, e => e.Message.Contains("恢复后勤优先"));
        Assert.Throws<InvalidDataException>(() => sandbox.Command(battle.MatchId, SandboxTeam.Red, order));
        clock.Seconds++;
        sandbox.Advance();
        var units = sandbox.Snapshot().Units;
        long logi = units.Single(u => u.TypeId == 11987).Id;
        Assert.All(units.Where(u => u.Team == SandboxTeam.Red), u => Assert.Equal(logi, u.TargetId));
    }

    [Fact]
    public void LongPointDoesNotSlowAndStackedWebsCountOnlyOncePerVictim()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        var initial = sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, 25_000, [new(11198, 2)], [new(11987, 1)]));
        var target = initial.Units.Single(u => u.Team == SandboxTeam.Blue);
        sandbox.Start();
        clock.Seconds++;
        sandbox.Advance();
        var pointed = sandbox.Snapshot().Units.Single(u => u.Id == target.Id);
        Assert.True(pointed.WarpDisrupted);
        Assert.False(pointed.Tackled);
        Assert.Equal(target.SpeedLimit, pointed.SpeedLimit);
        Assert.Equal(1, pointed.ControlledSeconds);
        for (int i = 0; i < 4; i++)
        {
            clock.Seconds++;
            sandbox.Advance();
        }
        var units = sandbox.Snapshot().Units;
        var webbed = units.Single(u => u.Id == target.Id);
        Assert.True(webbed.WarpDisrupted && webbed.Tackled);
        Assert.InRange(webbed.SpeedLimit / target.SpeedLimit, 0.39, 0.41);
        Assert.Equal(5, webbed.ControlledSeconds);
        Assert.All(units.Where(u => u.Team == SandboxTeam.Red), u => Assert.Equal(5, u.ControlSeconds));
        sandbox.Pause();
        clock.Seconds += 30;
        Assert.Equal(0, sandbox.Advance());
        Assert.Equal(5, sandbox.Snapshot().Units.Single(u => u.Id == target.Id).ControlledSeconds);
    }

    [Fact]
    public void LogisticsSplitRepairsAndMoveAwayFromCloseThreats()
    {
        TestClock clock = new();
        using TestWorld fixture = new(clock: clock, simulationObjects: false);
        var database = ConfigureCatalog(fixture);
        SeedSquads(database);
        var sandbox = new SandboxBattlefieldService(database, clock);
        var line = new SandboxLayout(SandboxFormation.Line, 3500);
        sandbox.Deploy(new(NullsecSystem, SpacePosition.Zero, 12_000, [new(12011, 2), new(11978, 2)], [new(12003, 2)],
            RedLayout: line, BlueLayout: new(SandboxFormation.Line, 10_000), BluePriority: SandboxPriority.Nearest));
        var before = sandbox.ReadContacts(NullsecSystem, SpacePosition.Zero, clock.Now).ToDictionary(c => c.Id);
        sandbox.Start();
        clock.Seconds++;
        sandbox.Advance();
        var ships = sandbox.Snapshot().Units;
        var medics = ships.Where(u => u.Role == SandboxRole.Logistics).ToArray();
        Assert.Equal(2, medics.Length);
        Assert.All(medics, u => Assert.True(u.TotalRepaired > 0 && u.TargetId.HasValue));
        Assert.NotEqual(medics[0].TargetId, medics[1].TargetId);
        Assert.Equal(ships.Sum(u => u.TotalRepaired), ships.Sum(u => u.RepairReceived), 1);
        Assert.All(ships.Where(u => u.RepairReceived > 0), u => Assert.True(u.DamageTaken >= u.RepairReceived - 1));
        var after = sandbox.ReadContacts(NullsecSystem, SpacePosition.Zero, clock.Now).ToDictionary(c => c.Id);
        Assert.All(medics, u => Assert.True(after[u.Id].Position.X < before[u.Id].Position.X));
    }

    private static void SeedSquads(WorldDatabase database)
    {
        using CatalogDbContext catalog = new(database.CatalogPath, writable: true);
        catalog.Database.ExecuteSqlRaw(
            """
            INSERT OR IGNORE INTO ItemCategory(Id,Name) VALUES (6,'Ship');
            INSERT OR IGNORE INTO ItemGroup(Id,Name,CategoryId) VALUES
                (1803,'♦ Frigate',11),(1813,'♦ Cruiser',11),(1878,'♦ Titan',11),(1879,'♦ Force Auxiliary',11),
                (905,'Pilot Hull',6),(906,'Skirmish',11),(671,'Mission Caldari State Frigate',11);
            INSERT OR IGNORE INTO DogmaAttribute(Id,Name) VALUES
                (68,'shieldBonus'),(84,'armorDamageAmount'),(2491,'behaviorRemoteArmorRepairDuration'),
                (2492,'behaviorRemoteArmorRepairRange'),(2495,'behaviorRemoteShieldBoostDuration'),(2496,'behaviorRemoteShieldBoostRange');
            INSERT OR REPLACE INTO ItemType(Id,Name,GroupId,Mass,Radius) VALUES
                (43569,'♦ Osprey',1813,11100000,174),(42842,'♦ Inquisitor',1803,1630000,20.5),
                (45471,'♦ Molok',1878,2400000000,6800),(45473,'♦ Dagon',1879,1310000000,3000),
                (900311,'State Nagasa',671,1000000,50),(900312,'Ravenous Kikimora',906,1500000,42),
                (900313,'Ravenous Vedmak',906,10000000,110),(900314,'Caracal',1813,10000000,110),
                (900315,'CONCORD Cruiser',906,10000000,110),(900316,'EDENCOM Cruiser',906,10000000,110),
                (900317,'Mordu Cruiser',906,10000000,110),(900318,'Rogue Drone Cruiser',906,10000000,110);
            INSERT OR REPLACE INTO SourceRecord(Dataset,Key,Data)
            SELECT 'client/types', CAST(Id AS TEXT), json_object('published',1,'graphicID',CASE
              WHEN Id IN (43569,900314,900315) THEN 333 ELSE Id END)
            FROM ItemType WHERE Id IN (43569,42842,45471,45473) OR Id BETWEEN 900311 AND 900318;
            INSERT OR REPLACE INTO TypeAttribute(ItemTypeId,AttributeId,Value)
            SELECT t.Id,a.AttributeId,a.Value FROM ItemType t CROSS JOIN TypeAttribute a
            WHERE t.Id BETWEEN 900311 AND 900318 AND a.ItemTypeId=900101;
            INSERT OR REPLACE INTO TypeAttribute VALUES (900311,9,75),(900311,37,440),(900311,263,100),(900311,265,50);
            INSERT OR REPLACE INTO SourceRecord(Dataset,Key,Data)
            SELECT 'client/typedogma',CAST(t.Id AS TEXT),r.Data FROM ItemType t CROSS JOIN SourceRecord r
            WHERE t.Id BETWEEN 900311 AND 900318 AND r.Dataset='client/typedogma' AND r.Key='900101';
            INSERT OR REPLACE INTO TypeAttribute VALUES
                (43569,9,1813),(43569,263,6950),(43569,265,1250),(43569,37,645),(43569,552,131),
                (43569,68,1462.5),(43569,2495,8000),(43569,2496,26500),
                (42842,9,413),(42842,263,281),(42842,265,2645),(42842,37,910),(42842,552,34),
                (42842,84,252),(42842,2491,3000),(42842,2492,10500);
            INSERT OR REPLACE INTO SourceRecord(Dataset,Key,Data) VALUES
                ('client/typedogma','42842',json_object('dogmaEffects',json_array(json_object('effectID',6741)))),
                ('client/typedogma','43569',json_object('dogmaEffects',json_array(json_object('effectID',6742))));
            """
        );
        foreach (var id in SandboxFleetFits.Hulls.Keys)
        {
            catalog.Database.ExecuteSqlInterpolated(
                $"""
                INSERT OR IGNORE INTO ItemType(Id,Name,GroupId,Mass,Radius) VALUES ({id},'Fleet hull',{905},10000000,110);
                UPDATE ItemType SET Mass=10000000,Radius=110 WHERE Id={id};
                INSERT OR REPLACE INTO SourceRecord(Dataset,Key,Data) VALUES
                    ('client/types',CAST({id} AS TEXT),json_object('published',1,'graphicID',{id}));
                INSERT OR REPLACE INTO TypeAttribute VALUES
                    ({id},9,1500),({id},263,2400),({id},265,1800),({id},37,275),({id},552,125);
                """
            );
        }
    }

    private static WorldDatabase ConfigureCatalog(TestWorld fixture)
    {
        WorldDatabase db = new(fixture.Path);
        using CatalogDbContext catalog = new(db.CatalogPath, writable: true);
        catalog.Database.ExecuteSqlRaw(
            $$"""
            INSERT OR IGNORE INTO Region(Id,Name) VALUES (10000060,'Delve'),(10000070,'Pochven');
            INSERT OR IGNORE INTO Constellation(Id,Name,RegionId) VALUES (20000695,'OK-FEM',10000060),(20000999,'Krai Veles',10000070);
            INSERT OR IGNORE INTO SolarSystem(Id,Name,ConstellationId) VALUES
                ({{LowsecSystem}},'Tama',20000695),
                ({{NullsecSystem}},'1DQ1-A',20000695),
                ({{PochvenSystem}},'Niarja',20000999),
                ({{WormholeSystem}},'Thera',20000695);
            INSERT OR REPLACE INTO SourceRecord(Dataset,Key,Data) VALUES
                ('client/solarsystemcontent','{{HighsecSystem}}',json_object('security',0.95,'factionID',500001)),
                ('client/solarsystemcontent','{{LowsecSystem}}',json_object('security',0.28,'factionID',500001)),
                ('client/solarsystemcontent','{{NullsecSystem}}',json_object('security',-0.5,'factionID',500012)),
                ('client/solarsystemcontent','{{PochvenSystem}}',json_object('security',-1.0,'factionID',500026));

            INSERT OR IGNORE INTO ItemCategory(Id,Name) VALUES (11,'Entity');
            INSERT OR IGNORE INTO ItemGroup(Id,Name,CategoryId) VALUES
                (901,'Empire Navy Cruiser',11),
                (902,'Triglavian Cruiser',11);
            INSERT OR IGNORE INTO ItemType(Id,Name,GroupId) VALUES
                ({{NavyNpcType}},'Caldari Navy Osprey',901),
                ({{TrigNpcType}},'Triglavian Vedmak',902);
            INSERT OR IGNORE INTO DogmaAttribute(Id,Name) VALUES
                (9,'hp'),(37,'maxVelocity'),(51,'speed'),(54,'maxRange'),(64,'damageMultiplier'),
                (114,'emDamage'),(116,'explosiveDamage'),(118,'thermalDamage'),(158,'falloff'),
                (160,'trackingSpeed'),(247,'entityAttackRange'),(263,'shieldCapacity'),(265,'armorHP'),
                (552,'signatureRadius'),(620,'optimalSigRadius');
            INSERT OR REPLACE INTO TypeAttribute VALUES
                ({{NavyNpcType}},263,2500),({{NavyNpcType}},265,1500),({{NavyNpcType}},9,1500),
                ({{NavyNpcType}},37,250),({{NavyNpcType}},552,140),({{NavyNpcType}},51,2000),
                ({{NavyNpcType}},54,25000),({{NavyNpcType}},158,10000),({{NavyNpcType}},160,0.15),
                ({{NavyNpcType}},620,125),({{NavyNpcType}},247,30000),({{NavyNpcType}},64,1.0),
                ({{NavyNpcType}},114,120),({{NavyNpcType}},118,180),
                ({{TrigNpcType}},263,1800),({{TrigNpcType}},265,2800),({{TrigNpcType}},9,1800),
                ({{TrigNpcType}},37,280),({{TrigNpcType}},552,130),({{TrigNpcType}},51,2000),
                ({{TrigNpcType}},54,22000),({{TrigNpcType}},158,12000),({{TrigNpcType}},160,0.15),
                ({{TrigNpcType}},620,125),({{TrigNpcType}},247,28000),({{TrigNpcType}},64,1.0),
                ({{TrigNpcType}},116,140),({{TrigNpcType}},118,220);
            INSERT OR REPLACE INTO SourceRecord(Dataset,Key,Data) VALUES
                ('client/types','{{NavyNpcType}}',json_object('published',1,'mass',10000000,'radius',120,'factionID',500001)),
                ('client/types','{{TrigNpcType}}',json_object('published',1,'mass',10000000,'radius',120,'factionID',500026)),
                ('client/typedogma','{{NavyNpcType}}',json_object('dogmaAttributes',json_array(
                    json_object('attributeID',263,'value',2500),
                    json_object('attributeID',265,'value',1500),
                    json_object('attributeID',9,'value',1500),
                    json_object('attributeID',37,'value',250),
                    json_object('attributeID',552,'value',140),
                    json_object('attributeID',51,'value',2000),
                    json_object('attributeID',54,'value',25000),
                    json_object('attributeID',158,'value',10000),
                    json_object('attributeID',160,'value',0.15),
                    json_object('attributeID',620,'value',125),
                    json_object('attributeID',247,'value',30000),
                    json_object('attributeID',64,'value',1.0),
                    json_object('attributeID',114,'value',120),
                    json_object('attributeID',118,'value',180)
                ),'dogmaEffects',json_array(json_object('effectID',10,'isDefault',1)))),
                ('client/typedogma','{{TrigNpcType}}',json_object('dogmaAttributes',json_array(
                    json_object('attributeID',263,'value',1800),
                    json_object('attributeID',265,'value',2800),
                    json_object('attributeID',9,'value',1800),
                    json_object('attributeID',37,'value',280),
                    json_object('attributeID',552,'value',130),
                    json_object('attributeID',51,'value',2000),
                    json_object('attributeID',54,'value',22000),
                    json_object('attributeID',158,'value',12000),
                    json_object('attributeID',160,'value',0.15),
                    json_object('attributeID',620,'value',125),
                    json_object('attributeID',247,'value',28000),
                    json_object('attributeID',64,'value',1.0),
                    json_object('attributeID',116,'value',140),
                    json_object('attributeID',118,'value',220)
                ),'dogmaEffects',json_array(json_object('effectID',6995,'isDefault',1))));
            """
        );
        return db;
    }
}
