using Eden.Data.World.Capsuleers;
using Eden.Gameplay.Capsuleers;
using Eden.Gameplay.Configuration;
using Eden.Gameplay.Inventory;
using Eden.Infrastructure.Diagnostics;
using Eden.Server;
using Eden.Server.Maintenance;
using Eden.World.Capsuleers;
using Eden.World.Configuration;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Capsuleers;

public sealed class CapsuleerRangeTests
{
    private const int Center = 30000141;
    private const int West = 30000142;
    private const int East = 31000001;
    private const long Observer = 90000001;

    private static void Configure(CapsuleerHaulerTests.Fixture fixture, int radius, bool provision)
    {
        CapsuleerProvisioningTests.AddSystem(fixture.Database, East);
        WorldConfigurationStore settings = new(fixture.Database, fixture.Clock);
        var state = settings.Read();
        var draft = state.Active.Draft;
        CapsuleerPopulationPolicy policy = new(Miners: false, TrafficMultiplier: 2, GateVisitors: 0)
        {
            SimulationRadiusJumps = radius,
            GeneratedCombatPercent = 0,
            RunWithoutPlayers = true,
            PrepareUnvisitedSystems = true,
        };
        settings.Save(state.Generation, draft with { Settings = draft.Settings with { Capsuleers = policy } }, "test");
        WorldInitialization.Initialize(fixture.Database, fixture.Clock);
        if (provision)
        {
            Assert.Equal(0, WorldInitialization.PrepareCapsuleers(fixture.Database, fixture.Clock).PendingCommunities);
        }
    }

    [Fact]
    public void RangeUsesRealJumpsAndUnionsObserversWithoutDuplicatingWorkers()
    {
        using CapsuleerHaulerTests.Fixture fixture = new(legacyFounders: false, isolateRoute: true);
        Configure(fixture, 1, provision: true);
        var catalog = fixture.Database.Catalog;
        HumanActivitySnapshot one = new(0, 1, [West]);
        Assert.True(CapsuleerRange.Create(catalog, one, 0).Systems.SetEquals([West]));
        Assert.True(CapsuleerRange.Create(catalog, one, 1).Systems.SetEquals([West, Center]));
        Assert.True(CapsuleerRange.Create(catalog, one, 2).Systems.SetEquals([West, Center, East]));
        Assert.True(CapsuleerRange.Create(catalog, one, -1).Contains(East));

        using var host = ServerServices.Build(fixture.Database, fixture.Clock, liveWorld: true);
        var scheduler = host.GetRequiredService<CapsuleerScheduler>();
        var presence = host.GetRequiredService<IHumanPresence>();
        var live = host.GetRequiredService<LiveWorld>();
        host.GetRequiredService<CapsuleerActivitySource>().StartConfiguredSimulation();
        Assert.False(presence.Read().Active);
        using var west = presence.Select(Observer, West);
        Assert.False(live.CapsuleerWithinRange(East));
        Assert.True(live.CapsuleerWithinRange(Center));
        Assert.False(live.CapsuleerObserved(Center));
        using (presence.Select(Observer + 1, East))
        {
            scheduler.Run(0);
            var snapshot = scheduler.ReadEcology();
            Assert.True(live.CapsuleerObserved(East));
            Assert.True(live.CapsuleerObserved(West));
            Assert.Equal(1, snapshot.NearbySystems);
            Assert.Equal(snapshot.Pilots.Length, snapshot.Pilots.Select(p => p.PilotId).Distinct().Count());
            Assert.Contains(snapshot.Pilots, p => p.SystemId == East && p.ObservedSystem);
        }
        Assert.False(live.CapsuleerWithinRange(East));
        west.Transfer(Center);
        Assert.True(live.CapsuleerWithinRange(East));
        Assert.False(live.CapsuleerObserved(East));
        west.Transfer(East);
        Assert.False(live.CapsuleerWithinRange(West));
        west.Dispose();
        Assert.False(presence.Read().Active);
        Assert.False(scheduler.ReadEcology().Active);
        Assert.Empty(scheduler.ReadEcology().Pilots);
        Assert.Equal(0, scheduler.Read().ScheduledAgents);
        Assert.Equal(0, scheduler.Read().WaitingBackgroundStarts);
        Assert.Equal(0, scheduler.RetainedRoleWorkers);
    }

    [Fact]
    public async Task DistantPilotsDoNotThinkOrCatchUpAcrossTransfersAndRestart()
    {
        using CapsuleerHaulerTests.Fixture fixture = new(legacyFounders: false, isolateRoute: true);
        Configure(fixture, 1, provision: true);
        long pilot;
        using (WorldDbContext saved = new(fixture.Database.Path))
        {
            pilot = saved.Set<SavedCapsuleerAgent>().Where(a => a.CommunitySystemId == East).Select(a => a.PilotId).First();
        }
        CapsuleerJob frozen;
        using (var host = ServerServices.Build(fixture.Database, fixture.Clock, liveWorld: true))
        {
            var scheduler = host.GetRequiredService<CapsuleerScheduler>();
            using var observer = host.GetRequiredService<IHumanPresence>().Select(Observer, West);
            var original = scheduler.Jobs().Single(j => j.PilotId == pilot);
            for (int tick = 0; tick < 12; tick++)
            {
                fixture.Clock.Seconds++;
                scheduler.Run(tick);
            }
            var snapshot = scheduler.ReadEcology();
            Assert.Contains(snapshot.Pilots, p => p.SystemId == Center && !p.ObservedSystem && p.LastActionTicks.HasValue);
            Assert.DoesNotContain(snapshot.Pilots, p => p.SystemId == East);
            Assert.True(snapshot.DormantPilots > 0);
            Assert.Equal(original, scheduler.Jobs().Single(j => j.PilotId == pilot));
            observer.Transfer(Center);
            for (int tick = 0; tick < 15; tick++)
            {
                fixture.Clock.Seconds++;
                scheduler.Run(tick);
            }
            frozen = scheduler.Jobs().Single(j => j.PilotId == pilot);
            Assert.True(frozen.Revision > original.Revision);
            observer.Transfer(West);
            fixture.Clock.Seconds += 120;
            scheduler.Run(100);
            Assert.Equal(frozen, scheduler.Jobs().Single(j => j.PilotId == pilot));
            Assert.DoesNotContain(scheduler.ReadEcology().Pilots, p => p.PilotId == pilot);
            await host.GetRequiredService<LiveWorld>().FlushAsync();
        }
        using var reopened = ServerServices.Build(fixture.Database, fixture.Clock, liveWorld: true);
        var restored = reopened.GetRequiredService<CapsuleerScheduler>();
        using var visitor = reopened.GetRequiredService<IHumanPresence>().Select(Observer, West);
        for (int i = 0; i < 6; i++)
        {
            fixture.Clock.Seconds++;
            restored.Run(i);
        }
        Assert.Equal(frozen, restored.Jobs().Single(j => j.PilotId == pilot));
        visitor.Transfer(East);
        restored.Run(10);
        var resumed = restored.Jobs().Single(j => j.PilotId == pilot);
        Assert.Equal(frozen.Revision + 1, resumed.Revision);
        Assert.True(resumed.DueTicks > frozen.DueTicks + TimeSpan.FromSeconds(100).Ticks);
        Assert.Equal(0, restored.Read().Failures);
    }

    [Fact]
    public void PreparationStaysInRangeAndIdlePollingDoesNotBuildWork()
    {
        using CapsuleerHaulerTests.Fixture fixture = new(legacyFounders: false, isolateRoute: true);
        Configure(fixture, 0, provision: false);
        Assert.True(WorldInitialization.PrepareCapsuleers(fixture.Database, fixture.Clock, maximumCommunities: 0).PendingCommunities > 0);
        using var host = ServerServices.Build(fixture.Database, fixture.Clock, liveWorld: true);
        var preparation = host.GetRequiredService<ICapsuleerBackgroundPreparation>();
        var live = host.GetRequiredService<LiveWorld>();
        using var observer = host.GetRequiredService<IHumanPresence>().Select(Observer, Center);
        for (int i = 0; i < 48; i++)
        {
            var step = preparation.PrepareNext();
            Assert.Null(step.Failure);
            if (step.Complete)
            {
                break;
            }
        }
        var systems = live.Economy.Inspect(w => w.Set<SavedCapsuleerAgent>().Select(a => a.CommunitySystemId).Distinct().ToArray());
        Assert.Equal(Center, Assert.Single(systems));
        var scheduler = host.GetRequiredService<CapsuleerScheduler>();
        observer.Dispose();
        scheduler.Run(0);
        using var metrics = SessionPerformance.Begin("unattended range checks", _ => { }, force: true)!;
        for (int i = 0; i < 100; i++)
        {
            Assert.Null(scheduler.NextWake().Delay);
            Assert.Equal(0, scheduler.Run(i).Turn.Completed);
        }
        Assert.Equal(0, metrics.Commands);
        Assert.Equal(0, metrics.Connections);
        Assert.Equal(0, metrics.FittingCalculations);
    }

    [Fact]
    public void LeavingRangeFreezesAPaidMiningCycleAndReturningCollectsItOnce()
    {
        using CapsuleerHaulerTests.Fixture fixture = new(isolateRoute: true);
        using var host = ServerServices.Build(fixture.Database, fixture.Clock, liveWorld: true);
        using var observer = host.GetRequiredService<IHumanPresence>().Select(Observer, Center);
        var scheduler = host.GetRequiredService<CapsuleerScheduler>();
        var maintenance = host.GetRequiredService<CapsuleerMaintenance>();
        var inventory = host.GetRequiredService<IPilotInventory>();
        var live = host.GetRequiredService<LiveWorld>();
        long miner = host.GetRequiredService<ICapsuleerCommunity>().Pilots().Single(p => p.Career == CapsuleerCareer.Mining).PilotId;
        for (int i = 0; i < 1000 && scheduler.Miner(miner)!.Work.Activity != MinerActivity.Mining; i++)
        {
            fixture.Clock.Seconds++;
            maintenance.Tick();
        }
        var paid = scheduler.Miner(miner)!;
        Assert.Equal(MinerActivity.Mining, paid.Work.Activity);
        var pending = scheduler.Jobs().Single(j => j.PilotId == miner);
        var before = scheduler.PaidCollections;
        observer.Transfer(30000144);
        Assert.False(live.CapsuleerWithinRange(Center));
        fixture.Clock.Seconds += 3600;
        maintenance.Tick();
        Assert.Equal(pending, scheduler.Jobs().Single(j => j.PilotId == miner));
        Assert.Equal(before, scheduler.PaidCollections);
        Assert.DoesNotContain(inventory.List(miner, paid.Pilot.ShipId), item => item.TypeId == 1230);
        observer.Transfer(West);
        for (int second = 0; second < 180 && scheduler.PaidCollections == before; second++)
        {
            fixture.Clock.Seconds++;
            maintenance.Tick();
        }
        Assert.Equal(before + 1, scheduler.PaidCollections);
        Assert.Single(inventory.List(miner, paid.Pilot.ShipId), item => item.TypeId == 1230);
        observer.Transfer(Center);
        maintenance.Tick();
        Assert.Equal(before + 1, scheduler.PaidCollections);
        Assert.Equal(0, scheduler.Read().Failures);
    }

    [Fact]
    public void FirstNearbyAdmissionMovesOnlyTheDeadlineUntilRealWorkIsDue()
    {
        using CapsuleerHaulerTests.Fixture fixture = new(isolateRoute: true);
        using var host = ServerServices.Build(fixture.Database, fixture.Clock, liveWorld: true);
        var scheduler = host.GetRequiredService<CapsuleerScheduler>();
        var presence = host.GetRequiredService<IHumanPresence>();
        using var observer = presence.Select(Observer, 30000144);
        var before = scheduler.Jobs().ToDictionary(j => j.PilotId);
        Assert.Equal(2, before.Count);
        fixture.Clock.Seconds += 60;
        observer.Transfer(West);
        long entry = presence.Read().ElapsedTicks;
        scheduler.Run(60);
        Assert.Equal(0, scheduler.RetainedRoleWorkers);
        Assert.All(scheduler.Jobs(), job =>
        {
            var saved = before[job.PilotId];
            Assert.Equal(saved.Next(entry + TimeSpan.TicksPerSecond, saved.Action), job);
        });
        scheduler.Run(60);
        Assert.Equal(0, scheduler.RetainedRoleWorkers);
        observer.Transfer(Center);
        for (int step = 1; step <= 4; step++)
        {
            fixture.Clock.Seconds++;
            scheduler.Run(60 + step);
        }
        Assert.All(scheduler.Jobs(), job => Assert.True(job.Revision > before[job.PilotId].Revision + 1));
        Assert.Equal(0, scheduler.Read().Failures);
    }

    [Fact]
    public void GlobalSimulationIsAnExplicitOptIn()
    {
        using CapsuleerHaulerTests.Fixture fixture = new(legacyFounders: false, isolateRoute: true);
        Configure(fixture, -1, provision: true);
        using var host = ServerServices.Build(fixture.Database, fixture.Clock, liveWorld: true);
        var activity = host.GetRequiredService<CapsuleerActivitySource>();
        activity.StartConfiguredSimulation();
        Assert.True(activity.Read().RunsWithoutPlayers);
        var scheduler = host.GetRequiredService<CapsuleerScheduler>();
        scheduler.Run(0);
        Assert.True(host.GetRequiredService<LiveWorld>().CapsuleerWithinRange(East));
        Assert.True(scheduler.Read().ScheduledAgents > 0);
        Assert.Equal(1, new CapsuleerPopulationPolicy().SimulationRadiusJumps);
        Assert.Throws<InvalidDataException>(() => CapsuleerPopulationRules.Validate(new() { SimulationRadiusJumps = -2 }));
        Assert.Throws<InvalidDataException>(() => CapsuleerPopulationRules.Validate(new() { SimulationRadiusJumps = 4 }));
    }
}
