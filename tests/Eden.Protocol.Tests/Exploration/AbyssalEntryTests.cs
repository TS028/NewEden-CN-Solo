using Eden.Data.World.Inventory;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Exploration;
using Eden.Gameplay.Fleets;
using Eden.Gameplay.Flight;
using Eden.Protocol.Exploration;
using Eden.Protocol.Flight;
using Eden.Protocol.PilotSessions;
using Eden.Protocol.Serialization;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.Extensions.DependencyInjection;
using Fixture = Eden.Protocol.Tests.Persistence.PassiveFittingTests.Fixture;

namespace Eden.Protocol.Tests.Exploration;

public sealed class AbyssalEntryTests
{
    private const long Account = 1000001;

    [Fact]
    public void CruiserDeploymentPublishesOneDestinationParkOnReadinessWithoutRebinding()
    {
        using Fixture f = new();
        AbyssalTests.Prepare(f);
        long filament = f.Grant(AbyssalRules.TranquilDarkFilament, cargo: true);
        using LiveWorld live = new(new(f.Db.Path), f.Clock, _ => { });
        var abyss = f.Db.Services.GetRequiredService<IAbyssalDeadspace>();
        AbyssalHandler handler = new(abyss, f.Db.Services.GetRequiredService<ISystemObjects>());
        using var context = Select(f, abyss);
        context.Flight.Snapshot();
        context.Flight.Updates.Clear();
        var source = context.Reference("beyonce", PilotBindingLifetime.Location);

        Assert.Same(
            PilotCallResult.None,
            handler.Call(context, "abyssalMgr", "AbyssalEntranceDeployment", [filament, (long)AbyssalMode.Cruiser])
        );

        var run = Assert.IsType<AbyssalRun>(abyss.Read(f.PilotId));
        Assert.Null(context.ResolveReference(source.Id));
        Assert.False(context.Flight.InBallpark);
        Assert.DoesNotContain(context.Flight.Updates, u => u.Command is DestinyCommand.SetState);
        Assert.DoesNotContain(context.Notifications, n => n is EnteringAbyssalDungeon);
        Assert.Same(PilotCallResult.None, handler.Call(context, "abyssalMgr", "ClientIsReady", []));
        AssertArrival(context, run, AbyssalRules.CacheType);
        AssertReadyDoesNotClearPark(context, handler, run);
        f.Clock.Seconds += 4;
        handler.Advance(context);
        Assert.DoesNotContain(context.Flight.Updates, u => u.Command is DestinyCommand.SetState);
    }

    [Fact]
    public void SilentEntryReceivesOneSceneWithoutReplayingTheRoomOrFilament()
    {
        using Fixture f = new();
        AbyssalTests.Prepare(f);
        long filament = f.Grant(AbyssalRules.TranquilDarkFilament, 2, cargo: true);
        using LiveWorld live = new(new(f.Db.Path), f.Clock, _ => { });
        var abyss = f.Db.Services.GetRequiredService<IAbyssalDeadspace>();
        AbyssalHandler handler = new(abyss, f.Db.Services.GetRequiredService<ISystemObjects>());
        using var context = Select(f, abyss);
        context.Flight.Snapshot();
        Assert.Same(
            PilotCallResult.None,
            handler.Call(context, "abyssalMgr", "AbyssalEntranceDeployment", [filament, (long)AbyssalMode.Cruiser])
        );
        var run = Assert.IsType<AbyssalRun>(abyss.Read(f.PilotId));
        Assert.False(context.Flight.InBallpark);
        var binding = context.Reference("invbroker", PilotBindingLifetime.Location);
        context.Notifications.Clear();
        f.Clock.Seconds += 2;
        handler.Advance(context);
        Assert.DoesNotContain(context.Flight.Updates, u => u.Command is DestinyCommand.SetState);
        context.Flight.Updates.Clear();
        f.Clock.Seconds++;
        handler.Advance(context);
        AssertArrival(context, run, AbyssalRules.CacheType);
        Assert.Single(context.Notifications.OfType<EnteringAbyssalDungeon>());
        Assert.Equal(run.ExpiresAt, Assert.Single(context.Notifications.OfType<AbyssalDeadline>()).EndsAt);
        Assert.Equal("invbroker", context.ResolveReference(binding.Id));
        Assert.Equal(run.ExpiresAt, abyss.Read(f.PilotId)!.ExpiresAt);
        Assert.Equal(1, live.Economy.Inspect(w => w.Set<OwnedItem>().Find(filament)!.Quantity));
        AssertReadyDoesNotClearPark(context, handler, run);
        f.Clock.Seconds += 10;
        handler.Advance(context);
        Assert.DoesNotContain(context.Flight.Updates, u => u.Command is DestinyCommand.SetState);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EntryFallbackCannotReplaceABoundParkOrFollowAnotherRelocation(bool bind)
    {
        using Fixture f = new();
        AbyssalTests.Prepare(f);
        long filament = f.Grant(AbyssalRules.TranquilDarkFilament, cargo: true);
        using LiveWorld live = new(new(f.Db.Path), f.Clock, _ => { });
        var abyss = f.Db.Services.GetRequiredService<IAbyssalDeadspace>();
        AbyssalHandler handler = new(abyss, f.Db.Services.GetRequiredService<ISystemObjects>());
        using var context = Select(f, abyss);
        var flight = context.Flight;
        flight.Snapshot();
        Assert.Same(
            PilotCallResult.None,
            handler.Call(context, "abyssalMgr", "AbyssalEntranceDeployment", [filament, (long)AbyssalMode.Cruiser])
        );
        if (bind)
        {
            flight.Snapshot();
            AssertArrival(context, Assert.IsType<AbyssalRun>(abyss.Read(f.PilotId)), AbyssalRules.CacheType);
        }
        else
        {
            flight.RelocateAbyssal(context.Pilot, abyss.Objects(context.Pilot.SystemId));
        }
        flight.Updates.Clear();
        context.Notifications.Clear();
        f.Clock.Seconds += 4;
        handler.Advance(context);
        Assert.DoesNotContain(flight.Updates, u => u.Command is DestinyCommand.SetState);
        Assert.Equal(bind ? 1 : 0, context.Notifications.OfType<EnteringAbyssalDungeon>().Count());
    }

    [Fact]
    public void ReadyRestoresMissingParkForReconnectedParticipantOnlyOnce()
    {
        using Fixture f = new();
        AbyssalTests.Prepare(f);
        long filament = f.Grant(AbyssalRules.TranquilDarkFilament, cargo: true);
        using LiveWorld live = new(new(f.Db.Path), f.Clock, _ => { });
        var abyss = f.Db.Services.GetRequiredService<IAbyssalDeadspace>();
        var run = abyss.Deploy(f.PilotId, f.ShipId, filament, AbyssalMode.Cruiser).Run;
        AbyssalHandler handler = new(abyss, f.Db.Services.GetRequiredService<ISystemObjects>());
        using var context = Select(f, abyss);
        Assert.False(context.Flight.InBallpark);

        Assert.Same(PilotCallResult.None, handler.Call(context, "abyssalMgr", "ClientIsReady", []));

        AssertArrival(context, run, AbyssalRules.CacheType);
        AssertReadyDoesNotClearPark(context, handler, run);
        f.Clock.Seconds += 4;
        handler.Advance(context);
        Assert.DoesNotContain(context.Flight.Updates, u => u.Command is DestinyCommand.SetState);
    }

    [Fact]
    public void CooperativeTraceKeepsOriginParkAndBindingsUntilActualEntry()
    {
        using Fixture f = new();
        AbyssalTests.Prepare(f);
        const int frigate = 587;
        using (WorldDbContext world = new(f.Db.Path))
        {
            world.Ships.Find(f.ShipId)!.TypeId = frigate;
            world.SaveChanges();
        }
        var pilot = f.Db.Store.FindPilot(Account)!;
        var fleets = f.Db.Services.GetRequiredService<ICooperativeFleets>();
        fleets.Update(Guid.NewGuid(), new(f.PilotId, pilot.CorpId, f.ShipId, frigate, pilot.SystemId, pilot.Position));
        fleets.Create(f.PilotId);
        long filament = f.Grant(AbyssalRules.TranquilDarkFilament, AbyssalContent.Capacity(AbyssalMode.Frigates), cargo: true);
        using LiveWorld live = new(new(f.Db.Path), f.Clock, _ => { });
        var abyss = f.Db.Services.GetRequiredService<IAbyssalDeadspace>();
        AbyssalHandler handler = new(abyss, f.Db.Services.GetRequiredService<ISystemObjects>());
        using var context = Select(f, abyss);
        context.Flight.Snapshot();
        context.Flight.Updates.Clear();
        var flight = context.Reference("beyonce", PilotBindingLifetime.Location);
        var inventory = context.Reference("invbroker", PilotBindingLifetime.Location);

        Assert.Same(
            PilotCallResult.None,
            handler.Call(context, "abyssalMgr", "AbyssalEntranceDeployment", [filament, (long)AbyssalMode.Frigates])
        );

        Assert.Null(abyss.Read(f.PilotId));
        Assert.Equal(pilot.SystemId, context.Pilot.SystemId);
        Assert.Equal(pilot.Position, context.Pilot.Position);
        Assert.True(context.Flight.InBallpark);
        Assert.Equal("beyonce", context.ResolveReference(flight.Id));
        Assert.Equal("invbroker", context.ResolveReference(inventory.Id));
        Assert.DoesNotContain(context.Flight.Updates, u => u.Command is DestinyCommand.SetState);
        var trace = Assert.Single(abyss.Objects(pilot.SystemId));
        Assert.Contains(
            context.Flight.Updates,
            u => u.Command is DestinyCommand.AddBalls add && add.Addition.Slims.OfType<StaticSlimItem>().Any(s => s.Body.Id == trace.Id)
        );
        context.Flight.Updates.Clear();

        Assert.Same(PilotCallResult.None, handler.Call(context, "abyssalMgr", "AbyssalEntranceGateActivation", [trace.Id]));

        Assert.Null(context.ResolveReference(flight.Id));
        Assert.Null(context.ResolveReference(inventory.Id));
        Assert.False(context.Flight.InBallpark);
        Assert.Same(PilotCallResult.None, handler.Call(context, "abyssalMgr", "ClientIsReady", []));
        AssertArrival(context, Assert.IsType<AbyssalRun>(abyss.Read(f.PilotId)), AbyssalRules.CooperativeCacheType);
    }

    private static PilotCallContext Select(Fixture f, IAbyssalDeadspace abyss)
    {
        var pilot = f.Db.Store.FindPilot(Account)!;
        var encounters = f.Db.Services.GetRequiredService<INpcEncounters>();
        PilotCallContext context = new(
            Account,
            pilot.Account,
            [pilot],
            selected => new FlightSession(f.Db.Store, selected, f.Clock, new(), abyss.Objects(selected.SystemId), encounters: encounters),
            1,
            SignedSettings.Empty
        );
        context.Select(pilot);
        return context;
    }

    private static void AssertArrival(PilotCallContext context, AbyssalRun run, int cacheType)
    {
        var flight = context.Flight;
        Assert.True(flight.InBallpark);
        Assert.True(flight.CanUseSelfModules);
        Assert.True(flight.HasAbyssalRoomScene);
        Assert.Equal(run.SystemId, context.Pilot.SystemId);
        var update = Assert.Single(flight.Updates, item => item.Command is DestinyCommand.SetState);
        Assert.Same(flight.Updates[0], update);
        var snapshot = Assert.IsType<DestinyCommand.SetState>(update.Command).Snapshot;
        Assert.Equal(run.SystemId, Assert.IsType<SolarSystemSlim>(snapshot.SolarSystem).SystemId);
        Assert.Equal(context.Pilot.ShipId, snapshot.Ego);
        Assert.Single(snapshot.Slims.OfType<ShipSlimItem>(), item => item.Ship.Pilot.ShipId == snapshot.Ego);
        Assert.Contains(snapshot.Slims.OfType<NpcSlimItem>(), item => item.Npc.Role == NpcRole.Pirate);
        Assert.Single(snapshot.Slims.OfType<NpcSlimItem>(), item => item.Npc.TypeId == cacheType);
        var gate = Assert.Single(snapshot.Slims.OfType<StaticSlimItem>(), item => item.Body.Id == run.ConduitId);
        Assert.True(gate.Body.Abyssal is { Open: false, Trace: false, Environment: false });
        Assert.IsType<BlueInstance>(BlueMarshal.Decode(BlueMarshal.Encode(snapshot)));
    }

    private static void AssertReadyDoesNotClearPark(PilotCallContext context, AbyssalHandler handler, AbyssalRun run)
    {
        context.Flight.Updates.Clear();
        context.Notifications.Clear();
        Assert.Same(PilotCallResult.None, handler.Call(context, "abyssalMgr", "ClientIsReady", []));
        Assert.DoesNotContain(context.Flight.Updates, u => u.Command is DestinyCommand.SetState);
        Assert.Equal(run.ExpiresAt, Assert.Single(context.Notifications.OfType<AbyssalDeadline>()).EndsAt);
    }
}
