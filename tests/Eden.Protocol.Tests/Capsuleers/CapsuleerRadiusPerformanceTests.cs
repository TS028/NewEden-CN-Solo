using System.Diagnostics;
using Eden.Data.World.Capsuleers;
using Eden.Gameplay.Capsuleers;
using Eden.Gameplay.Flight;
using Eden.Infrastructure.Diagnostics;
using Eden.Server;
using Eden.World.Capsuleers;
using Eden.World.Configuration;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Eden.Protocol.Tests.Capsuleers;

public sealed class CapsuleerRadiusPerformanceTests(ITestOutputHelper output)
{
    private const int Home = 30000141;
    private const int Neighbor = 30000142;
    private const int Disconnected = 30000144;
    private const int HomeStation = 60015157;
    private const int Destination = 60003760;
    private const long FirstPilot = 91000000;
    private const long FirstShip = 3000000000000;

    [Theory]
    [InlineData(500)]
    [InlineData(800)]
    [InlineData(1000)]
    public void DistantScheduledPilotsStayColdUntilAnObserverMovesOneJumpAway(int population)
    {
        using CapsuleerHaulerTests.Fixture fixture = new(isolateRoute: true);
        WorldConfigurationStore configuration = new(fixture.Database, fixture.Clock);
        var state = configuration.Read();
        var draft = state.Active.Draft;
        var policy = draft.Settings.Capsuleers with { GateVisitors = 0, SimulationRadiusJumps = 1, RunWithoutPlayers = false };
        configuration.Save(state.Generation, draft with { Settings = draft.Settings with { Capsuleers = policy } }, "fixture");
        WorldConfigurationStore.Activate(fixture.Database);
        AddDockedPilots(fixture, population);

        using var host = ServerServices.Build(fixture.Database, fixture.Clock, liveWorld: true);
        var live = host.GetRequiredService<LiveWorld>();
        var scheduler = host.GetRequiredService<CapsuleerScheduler>();
        using var observer = host.GetRequiredService<IHumanPresence>().Select(90000001, Disconnected);
        scheduler.Run(0);
        Assert.False(live.CapsuleerWithinRange(Home));
        Assert.Equal(population, live.Economy.CapsuleerStartCandidates().Count());
        Assert.Empty(live.CapsuleerJobs);
        Assert.Equal(0, scheduler.RetainedRoleWorkers);
        long loaded = scheduler.PopulationRowsLoaded;
        long completed = scheduler.Read().CompletedActions;
        const int turns = 60;
        using (var metrics = SessionPerformance.Begin("distant jobs after warmup", output.WriteLine, force: true)!)
        {
            long start = Stopwatch.GetTimestamp();
            int advanced = 0;
            for (int i = 0; i < turns; i++)
            {
                fixture.Clock.Seconds++;
                advanced += scheduler.Run(i).Turn.Completed;
            }
            var elapsed = Stopwatch.GetElapsedTime(start);
            output.WriteLine(
                $"Distant {population} pilots, {turns} turns in {elapsed.TotalMilliseconds:F2} ms, " +
                $"actions {advanced}, loaded {scheduler.PopulationRowsLoaded - loaded}, " +
                $"SQL {metrics.Commands}, connections {metrics.Connections}"
            );
            Assert.Equal(0, advanced);
            Assert.Equal(0, metrics.Commands);
            Assert.Equal(0, metrics.Connections);
            Assert.Equal(0, metrics.FittingCalculations);
        }
        Assert.Equal(loaded, scheduler.PopulationRowsLoaded);
        Assert.Equal(completed, scheduler.Read().CompletedActions);
        Assert.Equal(0, scheduler.RetainedRoleWorkers);
        Assert.Empty(live.CapsuleerJobs);
        Assert.Equal(0, scheduler.Read().WaitingBackgroundStarts);

        // Admission is timed separately. This sample is not a fleet combat or rendering benchmark.
        long entry = Stopwatch.GetTimestamp();
        observer.Transfer(Neighbor);
        double transfer = Stopwatch.GetElapsedTime(entry).TotalMilliseconds;
        double firstTime;
        using (var metrics = SessionPerformance.Begin("nearby first admission", output.WriteLine, force: true)!)
        {
            long startFirst = Stopwatch.GetTimestamp();
            scheduler.Run(turns, maximumActions: 4);
            firstTime = Stopwatch.GetElapsedTime(startFirst).TotalMilliseconds;
            output.WriteLine(
                $"First admission: {scheduler.RetainedRoleWorkers} workers, {metrics.Commands} SQL, " +
                $"{metrics.Connections} connections, {metrics.FittingCalculations} fitting calculations."
            );
            Assert.Equal(0, scheduler.RetainedRoleWorkers);
            Assert.Equal(0, metrics.Commands);
            Assert.Equal(0, metrics.Connections);
            Assert.Equal(0, metrics.FittingCalculations);
        }
        var first = scheduler.Read();
        Assert.True(live.CapsuleerWithinRange(Home));
        Assert.False(live.CapsuleerObserved(Home));
        Assert.InRange(first.ScheduledAgents, 1, 4);
        Assert.Equal(population, first.ScheduledAgents + first.WaitingBackgroundStarts);
        fixture.Clock.Milliseconds += (long)CapsuleerJobQueue.WakeInterval.TotalMilliseconds;
        long startSecond = Stopwatch.GetTimestamp();
        scheduler.Run(turns + 1, maximumActions: 4);
        double secondTime = Stopwatch.GetElapsedTime(startSecond).TotalMilliseconds;
        var second = scheduler.Read();
        Assert.True(second.ScheduledAgents > first.ScheduledAgents);
        Assert.True(second.WaitingBackgroundStarts < first.WaitingBackgroundStarts);
        Assert.Equal(0, second.Failures);
        output.WriteLine(
            $"One jump away, transfer {transfer:F2} ms, first {firstTime:F2} ms, second {secondTime:F2} ms, " +
            $"admitted {first.ScheduledAgents} then {second.ScheduledAgents}, waiting {second.WaitingBackgroundStarts}."
        );
    }

    private static void AddDockedPilots(CapsuleerHaulerTests.Fixture fixture, int population)
    {
        using WorldDbContext world = new(fixture.Database.Path);
        int count = population - world.Set<SavedCapsuleerAgent>().Count();
        using var transaction = world.Database.BeginTransaction();
        world.Database.ExecuteSql(
            $"""
            WITH RECURSIVE roster(n) AS (SELECT 0 UNION ALL SELECT n+1 FROM roster WHERE n+1<{count})
            INSERT INTO WorldInventoryOwner(Id) SELECT {FirstPilot}+n FROM roster;
            INSERT INTO WorldShip(Id,OwnerId,TypeId,StationId,Name)
            SELECT {FirstShip}+Id-{FirstPilot},Id,{HaulingRules.BadgerType},{HomeStation},'Radius ' || Id
            FROM WorldInventoryOwner WHERE Id>={FirstPilot} AND Id<{FirstPilot}+{count};
            INSERT INTO WorldPilot(Id,AccountId,Name,CorporationId,ActiveShipId)
            SELECT OwnerId,{CapsuleerCommunityStore.MinerAccountId},Name,1000044,Id FROM WorldShip
            WHERE Id>={FirstShip} AND Id<{FirstShip}+{count};
            INSERT INTO WorldCapsuleerHauler(Id,PilotId,SourceStationId,DestinationStationId,FounderShipId,StartingCents,RouteSystems)
            SELECT -1-Id+{FirstPilot},Id,{HomeStation},{Destination},ActiveShipId,{HaulingRules.StartingCents},json_array({Home},{Neighbor})
            FROM WorldPilot WHERE Id>={FirstPilot} AND Id<{FirstPilot}+{count};
            INSERT INTO WorldCapsuleerAgent(PilotId,CommunitySystemId,Career,FounderShipId,FounderModuleId,StartingCents,Slot)
            SELECT PilotId,{Home},{CapsuleerCareer.Hauling},FounderShipId,0,StartingCents,1+PilotId-{FirstPilot}
            FROM WorldCapsuleerHauler WHERE PilotId>={FirstPilot} AND PilotId<{FirstPilot}+{count};
            INSERT INTO WorldCapsuleerJob(PilotId,Revision,Sequence,DueTicks,Action)
            SELECT PilotId,0,0,{TimeSpan.TicksPerSecond},{CapsuleerAction.Trade}
            FROM WorldCapsuleerAgent WHERE PilotId>={FirstPilot} AND PilotId<{FirstPilot}+{count};
            """
        );
        var navigation = new NavigationState().Capture();
        var work = new HaulerProgress(
            HaulerActivity.Docked, 0, 1, FirstShip, Destination, 0, navigation, DueTicks: TimeSpan.TicksPerSecond
        );
        HaulerCheckpoint.Apply(
            world,
            Enumerable.Range(0, count).Select(i => new HaulerCheckpoint(FirstPilot + i, work with { ShipId = FirstShip + i })).ToArray()
        );
        Assert.Equal(population, world.Set<SavedCapsuleerJob>().Count());
        transaction.Commit();
    }
}
