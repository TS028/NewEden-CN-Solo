using Eden.Gameplay.Capsuleers;
using Eden.Gameplay.Ships;
using Eden.World.Capsuleers;
using Eden.World.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Eden.Protocol.Tests.Capsuleers;

public sealed class RegionalDistressTests
{
    private const int Home = 30000141;
    private const int Away = 30000142;
    private const int HomeStation = 60015157;
    private const int AwayStation = 60003760;
    private const int HomeGate = 50009991;
    private const int AwayGate = 50009992;
    private static readonly RegionalRoute Route = new(2, AwayStation, Away, [Home, Away], AwayGate, 0);

    private static RegionalReport Call(int group = 1) =>
        new(group, 2, 123, 456, Away, AwayGate, RegionalReportKind.Attack, 0, RegionalConflictRules.ReportTicks)
        {
            Distress = new(333, 444, 456),
        };

    private static RegionalConflictRegion Region() =>
        new(1, 0) { Groups = [new(1, "Home", Home, HomeStation), new(2, "Away", Away, AwayStation)] };

    [Fact]
    public void RepeatedAttacksDoNotLaunchMoreDefendersOrExtendTheSameSighting()
    {
        var call = Call();
        var region = RegionalConflictRules.Report(Region(), call);
        var order = Assert.IsType<RegionalOperation>(RegionalConflictRules.Plan(region, 1, [Route], [], 0, 3));
        Assert.Equal(RegionalObjective.Defend, order.Objective);
        Assert.Equal(call.Distress, order.Distress);
        Assert.Equal(call.ExpiresAt, order.ExpiresAt);
        var launched = RegionalConflictRules.Launch(region, order, 11, 1);
        long later = RegionalConflictRules.LaunchInterval;
        var repeat = call with { SeenAt = later, ExpiresAt = later + RegionalConflictRules.ReportTicks };
        Assert.Same(launched, RegionalConflictRules.Report(launched, repeat));
        Assert.True(RegionalConflictRules.CurrentRequest(launched, order, later));
        Assert.False(RegionalConflictRules.CurrentRequest(launched, order, call.ExpiresAt));
        Assert.Null(RegionalConflictRules.Plan(launched, 1, [Route], [], later, 3));
        var finished = RegionalConflictRules.Finish(launched, order.Key, true);
        Assert.Null(RegionalConflictRules.Plan(finished, 1, [Route], [], later, 3));

        var moved = RegionalConflictRules.Report(launched, repeat with { SystemId = Home, GridId = HomeGate });
        Assert.False(RegionalConflictRules.CurrentRequest(moved, order, later));
        Assert.False(RegionalConflictRules.AwaitingHelp(moved, Assert.Single(moved.Reports), later));
        Assert.False(RegionalConflictRules.CurrentRequest(launched with { RecentLosses = [444] }, order, later));
        Assert.False(RegionalConflictRules.CurrentRequest(launched with { RecentLosses = [456] }, order, later));
    }

    [Fact]
    public void NoDispatchOutsideTheRangeOrLifetimeOrWithDisabledDefense()
    {
        var call = Call() with { SeenAt = TimeSpan.TicksPerSecond };
        var region = RegionalConflictRules.Report(Region(), call);
        RegionalOperation? Plan(long now, CapsuleerRegionalPolicy? policy = null) =>
            RegionalConflictRules.Plan(region, 1, [Route], [], now, 1, policy: policy, distressOnly: true);
        Assert.Null(Plan(0));
        Assert.Null(Plan(call.ExpiresAt));
        Assert.Null(Plan(call.SeenAt, new() { Defense = false }));
        Assert.Null(Plan(call.SeenAt, new() { DefenseMaximumJumps = 0 }));
        Assert.NotNull(Plan(call.SeenAt));
    }

    [Fact]
    public void EscortMeetsTheCourierAtThePairedGateEvenWhenAnotherGateHasALowerId()
    {
        using var fixture = new CapsuleerHaulerTests.Fixture(legacyFounders: false);
        var catalog = fixture.Database.Catalog;
        Assert.Contains(catalog.GatesInSystem(Away), gate => gate.Id < AwayGate && gate.DestinationSystemId != Home);
        Assert.Equal((long)AwayGate, RegionalConflictStore.EscortArrivalGate(catalog, [Home, Away]));
        Assert.Equal(50001249L, RegionalConflictStore.EscortArrivalGate(catalog, [30000144, Away]));
        Assert.Equal(0L, RegionalConflictStore.EscortArrivalGate(catalog, [Home, 30000144]));
        Assert.Equal(0L, RegionalConflictStore.EscortArrivalGate(catalog, [Home]));
    }

    [Fact]
    public void StationlessDistressSendsTheWingThroughTheGateAndBackToItsActualHome()
    {
        const int transit = 30009980;
        const int transitGate = 50009981;
        using var fixture = new RoamingGangTests.Fixture(regional: true, roamPercent: 0, additionalCatalogData: path =>
        {
            using var data = new CatalogDbContext(path, writable: true);
            data.Database.ExecuteSqlRaw(
                """
                INSERT INTO SolarSystem(Id,ConstellationId,Name) VALUES (30009980,20000020,'Transit');
                INSERT INTO Celestial(Id,SolarSystemId,TypeId,GroupId,Radius,X,Y,Z) VALUES
                    (50009980,30000141,16,10,3532,-700000000000,100000000000,1100000000000),
                    (50009981,30009980,16,10,3532,700000000000,100000000000,1100000000000);
                INSERT INTO Stargate(Id,SolarSystemId,DestinationId) VALUES
                    (50009980,30000141,50009981),(50009981,30009980,50009980);
                """
            );
            TestCatalog.SetSystemSecurity(data, transit, -0.2);
        });
        Assert.Empty(fixture.Database.Catalog.StationsInSystem(transit));
        var call = Call(fixture.Database.Catalog.Systems[Home].ConstellationId) with
        {
            SystemId = transit,
            GridId = transitGate,
            OtherGroupId = null,
            ExpiresAt = TimeSpan.FromMinutes(6).Ticks,
        };
        using var catalog = new CatalogDbContext(fixture.Database.CatalogPath);
        using (var action = fixture.Live.Economy.Begin())
        {
            RegionalConflictStore.Report(action, catalog, HomeStation, call);
            action.Commit();
        }
        var wing = fixture.Form();
        var order = Assert.IsType<RegionalOperation>(wing.Regional);
        Assert.Equal(RegionalObjective.Defend, order.Objective);
        Assert.Equal(call.Distress, order.Distress);
        Assert.Equal(new[] { Home, transit }, order.Systems);
        Assert.Equal(HomeStation, order.DestinationStationId);
        Assert.Equal((long)transitGate, order.TargetGridId);
        bool arrived = false;
        for (int turn = 0; turn < 1200; turn++)
        {
            fixture.Tick();
            var leader = fixture.Scheduler.Hauler(wing.LeaderId)!;
            arrived |= leader.Pilot.SystemId == transit && RegionalConflictStore.Operation(fixture.Database, order.Key)?.ReachedObjective == true;
            if (leader.Work.Gang?.Phase == RoamingGangPhase.Complete)
            {
                break;
            }
        }
        Assert.True(arrived);
        Assert.Equal(RoamingGangPhase.Complete, fixture.Scheduler.Hauler(wing.LeaderId)!.Work.Gang?.Phase);
        Assert.All(wing.Members, member => Assert.Equal(HomeStation, fixture.Scheduler.Hauler(member.PilotId)!.Pilot.StationId));
        Assert.Equal(0, fixture.Scheduler.Read().Failures);
    }

    [Fact]
    public void EscortPriorityUsesFreshRouteRiskThenRealMiningCargo()
    {
        RegionalEscortCandidate normal = new(10, 100, AwayStation, [Home, Away], AwayGate);
        var ore = normal with { PilotId = 12, ShipId = 120, MiningCargo = true };
        var exposed = normal with { PilotId = 14, ShipId = 140, Systems = [Home, 30000144] };
        var region = RegionalConflictRules.Report(Region(), Call() with { SystemId = 30000144 });
        RegionalOperation? Plan(long now) => RegionalConflictRules.Plan(region, 1, [], [normal, ore, exposed], now, 1);
        Assert.Equal(exposed.PilotId, Plan(0)!.TargetPilotId);
        Assert.Equal(ore.PilotId, Plan(RegionalConflictRules.ReportTicks)!.TargetPilotId);
    }

    [Fact]
    public void RaidersUseFreshMiningSightingsAndAvoidOverwhelmingOpposition()
    {
        var region = RegionalConflictRules.Compete(Region(), 1, 2);
        var mine = new RegionalReport(1, 2, 91, 92, Away, 999, RegionalReportKind.Mining, 0, RegionalConflictRules.ReportTicks);
        region = RegionalConflictRules.Report(region, mine);
        var raid = Assert.IsType<RegionalOperation>(RegionalConflictRules.Plan(region, 1, [Route], [], 0, 1, force: 2));
        Assert.Equal(RegionalObjective.Raid, raid.Objective);
        Assert.Equal(mine.PilotId, raid.TargetPilotId);
        Assert.Equal(mine.GridId, raid.TargetGridId);
        Assert.Equal(mine.ExpiresAt, raid.ExpiresAt);
        var defender = mine with { PilotId = 93, ShipId = 94, Kind = RegionalReportKind.CombatShip, ObservedStrength = 10 };
        var guarded = RegionalConflictRules.Report(region, defender);
        Assert.NotEqual(mine.PilotId, RegionalConflictRules.Plan(guarded, 1, [Route], [], 0, 1, force: 2)?.TargetPilotId);
        Assert.NotEqual(mine.PilotId, RegionalConflictRules.Plan(region, 1, [Route], [], mine.ExpiresAt, 1)?.TargetPilotId);
    }

    [Fact]
    public void CommittedRequestSendsOneFittedWingThroughTheGateAndOnlyIdentifiesTheReportedHull()
    {
        using var fixture = new RoamingGangTests.Fixture(regional: true);
        int group = fixture.Database.Catalog.Systems[Home].ConstellationId;
        int rival = fixture.Database.Catalog.Systems[Away].ConstellationId;
        var call = Call(group) with { OtherGroupId = rival, ExpiresAt = TimeSpan.FromMinutes(10).Ticks };
        using var catalog = new CatalogDbContext(fixture.Database.CatalogPath);
        List<(long Pilot, int System, long At)> events = [];
        void Drain() => fixture.Live.DrainDistress((pilot, system, at) => events.Add((pilot, system, at)));
        using (var aborted = fixture.Live.Economy.Begin())
        {
            RegionalConflictStore.Report(aborted, catalog, HomeStation, call);
        }
        Drain();
        Assert.Empty(events);
        using (var transaction = fixture.Live.Economy.Begin())
        {
            RegionalConflictStore.Report(transaction, catalog, HomeStation, call);
            RegionalConflictStore.Report(transaction, catalog, HomeStation, call);
            Drain();
            Assert.Empty(events);
            transaction.Commit();
        }
        Drain();
        Assert.Equal((333L, Away, 0L), Assert.Single(events));
        var wing = fixture.Form();
        var order = Assert.IsType<RegionalOperation>(wing.Regional);
        Assert.Equal(RegionalObjective.Defend, order.Objective);
        Assert.Equal(call.Distress, order.Distress);
        Assert.Equal(new[] { Home, Away }, order.Systems);
        Assert.False(RegionalConflictStore.Operation(fixture.Database, order.Key)!.ReachedObjective);
        PilotSighting contact = new(123, 456, 1, HullClass.Frigate, 0, null, new(0, 0, 0), new(0, 0, 0), 1, RegionalGroupId: rival);
        Assert.True(RegionalConflictStore.CanTarget(fixture.Database, order, contact, order.IssuedAt));
        Assert.False(RegionalConflictStore.CanTarget(fixture.Database, order, contact with { ShipId = 457 }, order.IssuedAt));
        Assert.False(RegionalConflictStore.CanTarget(fixture.Database, order, contact, order.ExpiresAt));
        for (int turn = 0; turn < 500 && RegionalConflictStore.Operation(fixture.Database, order.Key)?.ReachedObjective != true; turn++)
        {
            fixture.Tick();
        }
        Assert.True(RegionalConflictStore.Operation(fixture.Database, order.Key)!.ReachedObjective);
        Assert.Equal(0, fixture.Scheduler.Read().Failures);
    }
}
