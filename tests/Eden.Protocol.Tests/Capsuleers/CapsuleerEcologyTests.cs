using System.Net;
using System.Security.Claims;
using Eden.Gameplay.Capsuleers;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Inventory;
using Eden.Infrastructure.Diagnostics;
using Eden.Server;
using Eden.Server.Administration;
using Eden.Server.Administration.Components;
using Eden.Server.Maintenance;
using Eden.World.Capsuleers;
using Eden.World.Catalog;
using Eden.World.Configuration;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eden.Protocol.Tests.Capsuleers;

public sealed class CapsuleerEcologyTests
{
    private const int Source = 30000141;
    private const int Destination = 30000142;

    [Fact]
    public void RepeatedEcologyReadsDoNotRunJobsHydrateWorkersOrTouchSql()
    {
        using CapsuleerHaulerTests.Fixture fixture = new();
        using var host = ServerServices.Build(fixture.Database, fixture.Clock, liveWorld: true);
        var scheduler = host.GetRequiredService<CapsuleerScheduler>();
        var diagnostics = host.GetRequiredService<ICapsuleerDiagnostics>();
        Assert.Same(CapsuleerEcology.Empty, diagnostics.ReadEcology());
        using var observer = host.GetRequiredService<IHumanPresence>().Select(90000001, Source);
        scheduler.Run(0);
        var first = diagnostics.ReadEcology();
        Assert.True(first.Active);
        Assert.Contains(first.Pilots, p => p.ObservedSystem && p.SystemId == Source);
        Assert.Equal(first.Pilots.Length, first.Pilots.Select(p => p.PilotId).Distinct().Count());
        int workers = scheduler.RetainedRoleWorkers;
        long loaded = scheduler.PopulationRowsLoaded;
        long completed = diagnostics.Read().CompletedActions;
        using (var metrics = SessionPerformance.Begin("ecology snapshot reads", _ => { }, force: true)!)
        {
            for (int i = 0; i < 1000; i++)
            {
                Assert.Same(first, diagnostics.ReadEcology());
            }
            Assert.Equal(0, metrics.Commands);
            Assert.Equal(0, metrics.Connections);
            Assert.Equal(0, metrics.FittingCalculations);
        }
        Assert.Equal(workers, scheduler.RetainedRoleWorkers);
        Assert.Equal(loaded, scheduler.PopulationRowsLoaded);
        Assert.Equal(completed, diagnostics.Read().CompletedActions);
        fixture.Clock.Seconds++;
        scheduler.Run(1);
        Assert.Same(first, diagnostics.ReadEcology());
        fixture.Clock.Seconds += CapsuleerEcology.SampleSeconds;
        scheduler.Run(2);
        var later = diagnostics.ReadEcology();
        Assert.NotSame(first, later);
        Assert.True(later.SampledAt > first.SampledAt);
        Assert.True(later.ElapsedTicks > first.ElapsedTicks);
        Assert.Contains(later.Pilots, p => p.State != CapsuleerRunState.Standby);
    }

    [Fact]
    public void NullsecFreightTracksOneManifestThroughTheGateAndOneCommittedDelivery()
    {
        using CapsuleerHaulerTests.Fixture fixture = new(legacyFounders: false, isolateRoute: true);
        var config = new WorldConfigurationStore(fixture.Database, fixture.Clock);
        var state = config.Read();
        var draft = state.Active.Draft;
        var policy = draft.Settings.Capsuleers with
        {
            TradeGoodsFreight = true,
            GeneratedCombatPercent = 0,
            Freight = new(CargoTypeIds: "215"),
        };
        config.Save(state.Generation, draft with { Settings = draft.Settings with { Capsuleers = policy } }, "fixture");
        WorldConfigurationStore.Activate(fixture.Database);
        // This fixture isolates a civilian shipment. In nullsec the same roster slot may instead draw a combat patrol.
        using (CatalogDbContext catalog = new(fixture.Database.CatalogPath, writable: true))
        {
            catalog.Database.ExecuteSqlRaw(
                """
                INSERT OR REPLACE INTO SourceRecord(Dataset,Key,Data) VALUES
                    ('client/solarsystemcontent','30000141',json_object('security',-0.5)),
                    ('client/solarsystemcontent','30000142',json_object('security',-0.3));
                """
            );
        }
        var database = new WorldDatabase(fixture.Database.Path);
        using var provisioner = new CapsuleerProvisioner(database, fixture.Clock);
        provisioner.EnsureSystem(Source);
        var founder = fixture.Founder();
        var manifest = Assert.IsType<FreightManifest>(HaulerCheckpoint.Read(founder.Progress)!.Freight);
        Assert.NotEmpty(manifest.Stacks);
        using (CatalogDbContext check = new(database.CatalogPath))
        {
            Assert.True(check.SystemContentSecurity(Source) < 0);
            Assert.True(check.SystemContentSecurity(Destination) < 0);
        }
        using var host = ServerServices.Build(database, fixture.Clock, liveWorld: true);
        var diagnostics = host.GetRequiredService<ICapsuleerDiagnostics>();
        using var source = host.GetRequiredService<IHumanPresence>().Select(90000001, Source);
        using var destination = host.GetRequiredService<IHumanPresence>().Select(90000002, Destination);
        var worker = host.GetRequiredService<CapsuleerMaintenance>();
        CapsuleerEcology snapshot = CapsuleerEcology.Empty;
        for (int i = 0; i < 2000; i++)
        {
            fixture.Clock.Seconds++;
            worker.Tick();
            snapshot = diagnostics.ReadEcology();
            if (snapshot.Events.Any(e => e.PilotId == founder.PilotId && e.Shipment == manifest.Sequence
                && e.Kind == CapsuleerEventKind.Delivery))
            {
                break;
            }
        }
        var observed = snapshot.Events.Where(e => e.PilotId == founder.PilotId && e.Shipment == manifest.Sequence).ToArray();
        Assert.Contains(observed, e => e.Kind == CapsuleerEventKind.Loaded);
        var gate = Assert.Single(observed, e => e.Kind.HasFlag(CapsuleerEventKind.Gate));
        Assert.Equal(Source, gate.FromSystem);
        Assert.Equal(Destination, gate.SystemId);
        // The seeded traveler can dock at the source first. Only the stop after the jump is the delivery stop.
        var departure = Assert.Single(observed, e => e.Kind.HasFlag(CapsuleerEventKind.Departure));
        Assert.Equal(Source, departure.SystemId);
        Assert.True(departure.ElapsedTicks <= gate.ElapsedTicks);
        var arrival = Assert.Single(observed, e => e.Kind.HasFlag(CapsuleerEventKind.Arrival) && e.SystemId == Destination);
        Assert.DoesNotContain(observed, e => e.Kind.HasFlag(CapsuleerEventKind.Departure) && e.SystemId == Destination);
        var delivery = Assert.Single(observed, e => e.Kind == CapsuleerEventKind.Delivery);
        Assert.Equal(Destination, delivery.SystemId);
        Assert.True(gate.ElapsedTicks <= arrival.ElapsedTicks && arrival.ElapsedTicks <= delivery.ElapsedTicks);
        var next = snapshot.Events.Where(e => e.PilotId == founder.PilotId && e.Shipment == manifest.Sequence + 1);
        Assert.Contains(next, e => e.Kind.HasFlag(CapsuleerEventKind.Departure) && e.SystemId == Destination);
        Assert.DoesNotContain(next, e => e.Kind == CapsuleerEventKind.Delivery);
    }

    [Fact]
    public void MiningEventReportsActualOreInTheHold()
    {
        using CapsuleerHaulerTests.Fixture fixture = new(isolateRoute: true);
        using var host = ServerServices.Build(fixture.Database, fixture.Clock, liveWorld: true);
        using var observer = host.GetRequiredService<IHumanPresence>().Select(90000001, Source);
        var scheduler = host.GetRequiredService<CapsuleerScheduler>();
        var worker = host.GetRequiredService<CapsuleerMaintenance>();
        var inventory = host.GetRequiredService<IPilotInventory>();
        long miner = host.GetRequiredService<ICapsuleerCommunity>().Pilots().Single(p => p.Career == CapsuleerCareer.Mining).PilotId;
        for (int i = 0; i < 2000; i++)
        {
            fixture.Clock.Seconds++;
            worker.Tick();
            var mined = scheduler.ReadEcology().Events.FirstOrDefault(e => e.PilotId == miner && e.MinedQuantity > 0);
            if (mined.MinedQuantity > 0)
            {
                Assert.True(mined.Kind.HasFlag(CapsuleerEventKind.Mining));
                Assert.Equal(1230, mined.OreTypeId);
                long ship = scheduler.Miner(miner)!.Pilot.ShipId;
                Assert.Equal(mined.MinedQuantity, inventory.List(miner, ship).Where(i => i.TypeId == mined.OreTypeId).Sum(i => (long)i.Quantity));
                return;
            }
        }
        Assert.Fail("No settled mining cycle was observed.");
    }

    [Fact]
    public void ARealHaulerCrossesTheGateAndKeepsItsPilotIdentityInTheTimeline()
    {
        using CapsuleerHaulerTests.Fixture fixture = new(isolateRoute: true);
        using var host = ServerServices.Build(fixture.Database, fixture.Clock, liveWorld: true);
        long miner = host.GetRequiredService<ICapsuleerCommunity>().Pilots().Single(p => p.Career == CapsuleerCareer.Mining).PilotId;
        long hauler = fixture.Founder().PilotId;
        fixture.AddStock(miner, 1000);
        host.GetRequiredService<CapsuleerTrade>().ListStock(miner, 60015157);
        var diagnostics = host.GetRequiredService<ICapsuleerDiagnostics>();
        using var observer = host.GetRequiredService<IHumanPresence>().Select(90000001, Source);
        var worker = host.GetRequiredService<CapsuleerMaintenance>();
        CapsuleerEcology? arrival = null;
        for (int second = 0; second < 3000 && arrival is null; second++)
        {
            fixture.Clock.Seconds++;
            worker.Tick();
            var snapshot = diagnostics.ReadEcology();
            if (snapshot.Pilots.Any(p => p.PilotId == hauler && p.SystemId == Destination))
            {
                arrival = snapshot;
            }
        }
        Assert.NotNull(arrival);
        var current = Assert.Single(arrival.Pilots, p => p.PilotId == hauler);
        Assert.Equal(CapsuleerCareer.Hauling, current.Career);
        Assert.NotNull(current.LastActionTicks);
        Assert.InRange(arrival.Events.Length, 1, CapsuleerEcology.EventLimit);
        Assert.Contains(arrival.Events, e => e.PilotId == hauler && e.FromSystem == Source && e.SystemId == Destination
            && (e.Kind & CapsuleerEventKind.Gate) != 0);
        Assert.True(arrival.Events.Zip(arrival.Events.Skip(1), (a, b) => a.ElapsedTicks >= b.ElapsedTicks).All(ok => ok));
        Assert.DoesNotContain(arrival.Events, e => e.PilotId == 90000001);
    }

    [Theory]
    [InlineData(CapsuleerWorkRegions.TransitOnlyReason, CapsuleerRunState.Blocked)]
    [InlineData("Waiting for a safe return route from PvP shopping.", CapsuleerRunState.Blocked)]
    [InlineData("Waiting for a replacement ship.", CapsuleerRunState.Blocked)]
    [InlineData("Waiting for the roaming gang to rally.", CapsuleerRunState.Waiting)]
    [InlineData("Finishing production of a replacement part.", CapsuleerRunState.Waiting)]
    [InlineData("Waiting for regional buy orders to fill.", CapsuleerRunState.Waiting)]
    public void WaitReasonsAreCategorizedAndExceptionsAreRedacted(string detail, CapsuleerRunState expected)
    {
        var ordinary = CapsuleerScheduler.DescribeWait(detail, false);
        Assert.Equal(expected, ordinary.State);
        var failure = CapsuleerScheduler.DescribeWait(detail, true);
        Assert.Equal(CapsuleerRunState.Failed, failure.State);
        Assert.DoesNotContain(detail, failure.Reason);
        Assert.DoesNotContain("sensitive sample", CapsuleerScheduler.DescribeWait("sensitive sample", false).Reason);
    }

    [Fact]
    public void DutyUsesTheCurrentOperationAndThePilotsActualGangRole()
    {
        RoamingGang gang = new(1, 1, 1, 1, 2, [Source, Destination], 1,
            [new(1, 20, PvpRole.Scout), new(2, 21, PvpRole.Tackle)], 10, 20);
        HaulerProgress work = new(HaulerActivity.Flying, 0, 1, 20, 2, 0, new NavigationState().Capture()) { Gang = gang };
        Assert.Equal(CapsuleerDuty.Rally, CapsuleerScheduler.DutyOf(work, 1));
        var active = work with { Gang = gang with { Phase = RoamingGangPhase.Hunting } };
        Assert.Equal(CapsuleerDuty.Scouting, CapsuleerScheduler.DutyOf(active, 1));
        Assert.Equal(CapsuleerDuty.Roaming, CapsuleerScheduler.DutyOf(active, 2));
        Assert.Equal(CapsuleerDuty.Hauling, CapsuleerScheduler.DutyOf(active, 3));
        var freight = active with { Gang = null, Freight = new(1, 2, [new(20, 1230, 1)]) };
        Assert.Equal(CapsuleerDuty.Freight, CapsuleerScheduler.DutyOf(freight, 1));
        RegionalOperation escort = new(new(1, 1, 1), RegionalObjective.Escort, null, 2, Destination, 42, [Source, Destination], 3, 0, 100);
        var guards = active with { Gang = active.Gang! with { Regional = escort } };
        Assert.Equal(CapsuleerDuty.Escort, CapsuleerScheduler.DutyOf(guards, 2));
        var courier = freight with { RegionalEscort = new(escort, 22, gang.Members) };
        Assert.Equal(CapsuleerDuty.Freight, CapsuleerScheduler.DutyOf(courier, 3));
        var patrol = work with { Gang = null, Ratting = new(1, [], 0, 0) { Patrol = new(PatrolKind.GateCamp, Source) } };
        Assert.Equal(CapsuleerDuty.Roaming, CapsuleerScheduler.DutyOf(patrol, 2));
    }

    [Fact]
    public async Task AdministrationAuthorizesThePageAndRendersLiveStatsAndAnItinerary()
    {
        using CapsuleerHaulerTests.Fixture fixture = new();
        using var host = ServerServices.Build(fixture.Database, fixture.Clock, liveWorld: true);
        using var observer = host.GetRequiredService<IHumanPresence>().Select(90000001, Source);
        host.GetRequiredService<ICapsuleerScheduler>().Run(0);
        AdministratorAccounts accounts = new(fixture.Database.Path);
        string credential = Guid.NewGuid().ToString("N");
        accounts.SetPassword("Admin", credential);
        var admin = accounts.Authenticate("Admin", credential);
        Assert.NotNull(admin);

        await using var app = AdministrationHost.Create(host, fixture.Database.Path, port: 0);
        using var scope = app.Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<AdministrationOperations>();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => operations.ReadEcology(new ClaimsPrincipal(new ClaimsIdentity())));
        var (snapshot, performance) = await operations.ReadEcology(admin);
        Assert.Same(host.GetRequiredService<ICapsuleerDiagnostics>().ReadEcology(), snapshot);
        Assert.NotEmpty(snapshot.Pilots);
        using (var metrics = SessionPerformance.Begin("ecology administration polling", _ => { }, force: true)!)
        {
            for (int i = 0; i < 10; i++)
            {
                Assert.Same(snapshot, (await operations.ReadEcology(admin)).Ecology);
            }
            Assert.Equal(0, metrics.Commands);
            Assert.Equal(0, metrics.Connections);
        }
        long id = snapshot.Pilots[0].PilotId;
        var model = snapshot with
        {
            Events = [new(0, id, Source, Destination, CapsuleerDuty.Freight, CapsuleerEventKind.Delivery, 19)],
            SlowActions = [new(id, Source, CapsuleerAction.Arrival, 300, 23, 100, 35, true)],
        };
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var component = await renderer.RenderComponentAsync<EcologyMonitor>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(EcologyMonitor.Snapshot)] = model,
                    [nameof(EcologyMonitor.Performance)] = performance,
                    [nameof(EcologyMonitor.SystemName)] = (Func<int, string>)(i => i == Source ? "出发星系" : "目标星系"),
                }));
            string html = WebUtility.HtmlDecode(component.ToHtmlString());
            Assert.Contains("出发星系 → 目标星系", html);
            Assert.Contains("货物交付", html);
            Assert.Contains("存档重叠", html);
            Assert.Contains("调度中", html);
        });
    }
}
