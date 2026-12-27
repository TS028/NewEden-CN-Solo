using Eden.Data.World.Exploration;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Docking;
using Eden.Gameplay.Exploration;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Information;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Loot;
using Eden.Protocol.Flight;
using Eden.Protocol.PilotSessions;
using Eden.Protocol.Serialization;
using Eden.Server;
using Eden.World.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Fixture = Eden.Protocol.Tests.Persistence.PassiveFittingTests.Fixture;

namespace Eden.Protocol.Tests.Exploration;

public sealed class AbyssalInteractionTests
{
    private const long Account = 1000001;

    [Fact]
    public void ConduitRangeIncludesBothRadiiAndStillRequiresAClearedRoom()
    {
        const double hull = 202;
        const double gate = 5_000;
        var edge = new SpacePosition(hull + gate + 2_500, 0, 0);
        var outside = edge + new SpacePosition(1, 0, 0);
        AbyssalRules.RequireConduit(edge, SpacePosition.Zero, false, hull, gate);
        Assert.Throws<InvalidDataException>(() => AbyssalRules.RequireConduit(outside, SpacePosition.Zero, false, hull, gate));
        Assert.Throws<InvalidDataException>(() => AbyssalRules.RequireConduit(edge, SpacePosition.Zero, true, hull, gate));
    }

    [Fact]
    public void OpeningAndLootingUseThePulledAbyssalWreckBeforeACheckpoint()
    {
        using Fixture fixture = new();
        AbyssalTests.Prepare(fixture);
        long key = fixture.Grant(AbyssalRules.TranquilDarkFilament, cargo: true);
        using LiveWorld live = new(new(fixture.Db.Path), fixture.Clock, _ => { });
        var abyss = fixture.Db.Services.GetRequiredService<IAbyssalDeadspace>();
        var wrecks = fixture.Db.Services.GetRequiredService<IWrecks>();
        var entered = abyss.Deploy(fixture.PilotId, fixture.ShipId, key, AbyssalMode.Cruiser);
        var pilot = entered.Pilot;
        AbyssalTests.KillRoom(fixture, live, entered.Run.Id, preservePylons: true);
        using var system = live.UseSystem(pilot.SystemId);
        var wreck = Assert.Single(wrecks.List(pilot.SystemId, fixture.Clock.Now));
        Assert.Throws<InvalidDataException>(() => wrecks.Read(pilot.PilotId, wreck.Id, fixture.Clock.Now));

        double radii = pilot.Flight.ShipRadius + wreck.Radius;
        InformationModule tractor = new(1, 24348, DogmaEffect.TractorBeam, 30_000, 0, 60_000, 0, 2_000, 0);
        live.Tractors.Start(
            new(pilot.PilotId, pilot.ShipId, wreck.Id, tractor, fixture.Clock.Now, fixture.Clock.Now + 30 * TimeSpan.TicksPerSecond),
            pilot.Position!,
            wreck.Position,
            radii,
            null,
            pilot.SystemId
        );
        fixture.Clock.Seconds += 30;
        var pulled = Assert.Single(wrecks.List(pilot.SystemId, fixture.Clock.Now));
        Assert.Equal(InformationRules.TractorStopDistance + radii, pulled.Position.DistanceTo(pilot.Position!), 3);
        var contents = wrecks.Read(pilot.PilotId, wreck.Id, fixture.Clock.Now);
        var items = contents.Items.Select(item => item.Id).ToArray();
        Assert.NotEmpty(items);
        Assert.NotEmpty(wrecks.Take(pilot.PilotId, pilot.ShipId, wreck.Id, items, null, fixture.Clock.Now));
        Assert.Empty(wrecks.Read(pilot.PilotId, wreck.Id, fixture.Clock.Now).Items);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PilotCanLootAllThreeRoomsAndReturnWithOrWithoutReconnect(bool reconnect)
    {
        using Fixture fixture = new();
        AbyssalTests.Prepare(fixture);
        long key = fixture.Grant(AbyssalRules.TranquilDarkFilament, cargo: true);
        using var host = ServerServices.Build(new(fixture.Db.Path), fixture.Clock, liveWorld: true);
        var live = host.GetRequiredService<LiveWorld>();
        var abyss = host.GetRequiredService<IAbyssalDeadspace>();
        var wrecks = host.GetRequiredService<IWrecks>();
        var origin = fixture.Db.Store.FindPilot(Account)!;
        if (reconnect)
        {
            abyss.Deploy(fixture.PilotId, fixture.ShipId, key, AbyssalMode.Cruiser);
        }
        using var scope = host.CreateScope();
        var services = scope.ServiceProvider;
        var pilot = Assert.Single(services.GetRequiredService<IPilotLookup>().ListPilots(Account));
        using PilotCallContext context = new(
            Account,
            pilot.Account,
            [pilot],
            services.GetRequiredService<FlightSessionFactory>().Create,
            Account + 1,
            SignedSettings.Empty
        );
        var router = services.GetRequiredService<PilotCallRouter>();
        context.Select(pilot);
        var flight = context.Flight;
        if (!reconnect)
        {
            using var source = flight.UseSystem();
            flight.Snapshot();
            flight.Updates.Clear();
            Assert.Null(Success("abyssalMgr", "AbyssalEntranceDeployment", key, (long)AbyssalMode.Cruiser));
            Assert.False(flight.InBallpark);
            Assert.DoesNotContain(flight.Updates, item => item.Command is DestinyCommand.SetState);
        }
        using var system = flight.UseSystem();
        Assert.Null(Success("abyssalMgr", "ClientIsReady"));
        Assert.Single(flight.Updates, item => item.Command is DestinyCommand.SetState);
        var first = Assert.IsType<AbyssalRun>(abyss.Read(pilot.PilotId));
        using (var setup = live.Economy.Begin(new(pilots: [fixture.PilotId], systems: [first.SystemId])))
        {
            // Keep the generated first room and its field types. Exercise the other two layouts on the next gates.
            var saved = setup.Set<SavedAbyssalRun>().Find(first.Id)!;
            AbyssalRoomLayout Layout(int seed, int room) =>
                AbyssalRoomLayout.Read(saved.ContentVersion, first.Tier, first.Weather, room, seed);
            saved.Seed = Enumerable
                .Range(0, 4096)
                .First(seed =>
                    seed % 6 == saved.Seed % 6
                    && Layout(seed, 0) == first.Layout
                    && Layout(seed, 1).Variant == first.Layout.Variant % 3 + 1
                    && Layout(seed, 2).Variant == (first.Layout.Variant + 1) % 3 + 1
                );
            setup.Commit();
        }
        var flightReference = context.Reference("beyonce", PilotBindingLifetime.Location);
        for (int room = 0; room < AbyssalRules.RoomCount; room++)
        {
            var run = Assert.IsType<AbyssalRun>(abyss.Read(pilot.PilotId));
            Assert.Equal(room, run.Room);
            Assert.Equal((first.Layout.Variant - 1 + room) % 3 + 1, run.Layout.Variant);
            Assert.Contains(flight.VisibleNpcs, npc => npc.Role == NpcRole.Pirate);
            var cache = Assert.Single(flight.VisibleNpcs, npc => npc.TypeId == AbyssalRules.CacheType);
            Assert.True(IsMassive(cache));
            AbyssalTests.KillRoom(fixture, live, run.Id, preservePylons: true);
            flight.RefreshNpcs();
            flight.RefreshWrecks();
            flight.RefreshAbyssal(abyss.Objects(run.SystemId));
            Assert.Equal(2, flight.VisibleNpcs.Count);
            Assert.All(flight.VisibleNpcs, pylon => Assert.False(IsMassive(pylon)));
            var wreck = Assert.Single(flight.VisibleWrecks);
            Assert.IsType<PilotCallResult.Failure>(Call("invbroker", "GetInventoryFromId", wreck.Id, false));
            FlyTo(wreck.Id, wreck.Position, wreck.Radius);
            var binding = Assert.IsType<BlueObjectReference>(Success("invbroker", "GetInventoryFromId", wreck.Id, false));
            string inventory = context.ResolveReference(binding.Id)!;
            Assert.NotEmpty(Assert.IsType<List<object?>>(Success(inventory, "List")));
            var contents = wrecks.Read(pilot.PilotId, wreck.Id, fixture.Clock.Now);
            var ids = contents.Items.Select(item => (object?)item.Id).ToList();
            object?[] transfer = [ids, wreck.Id];
            Assert.Null(router.CallWire(context, "@ship", "MultiAdd", transfer, _ => { }, new() { ["flag"] = (long)InventoryFlag.Cargo }));
            Assert.Empty(Assert.IsType<List<object?>>(Success(inventory, "List")));
            var gate = Assert.Single(abyss.Objects(run.SystemId), item => item.Id == run.ConduitId);
            Assert.True(gate.Abyssal!.Open);
            bool last = room == AbyssalRules.RoomCount - 1;
            string method = last ? "AbyssalEndGateActivation" : "AbyssalGateActivation";
            Assert.IsType<PilotCallResult.Failure>(Call("abyssalMgr", method, gate.Id));
            FlyTo(gate.Id, gate.Position, gate.Radius);
            flight.Updates.Clear();
            Assert.Null(Success("abyssalMgr", method, gate.Id));
            Assert.True(flight.InBallpark);
            Assert.IsType<PilotCallResult.Failure>(Call("abyssalMgr", method, gate.Id));
            if (!last)
            {
                Assert.Equal("beyonce", context.ResolveReference(flightReference.Id));
                Assert.DoesNotContain(flight.Updates, item => item.Command is DestinyCommand.SetState);
                Assert.Empty(flight.VisibleWrecks);
            }
        }
        Assert.Null(abyss.Read(pilot.PilotId));
        Assert.Null(context.ResolveReference(flightReference.Id));
        Assert.Equal(origin.SystemId, context.Pilot.SystemId);
        Assert.Equal(origin.Position, context.Pilot.Position);
        var returned = Assert.Single(flight.Updates, item => item.Command is DestinyCommand.SetState);
        Assert.Equal(pilot.ShipId, Assert.IsType<DestinyCommand.SetState>(returned.Command).Snapshot.Ego);

        PilotCallResult Call(string service, string method, params object?[] args) => router.Call(context, service, method, args, _ => { });

        object? Success(string service, string method, params object?[] args)
        {
            var result = Call(service, method, args);
            Assert.True(result is PilotCallResult.Success, (result as PilotCallResult.Failure)?.Message);
            return ((PilotCallResult.Success)result).Reply.ToBlue();
        }

        static bool IsMassive(NpcContact npc)
        {
            var packet = Ballpark.AddNpcs([npc], 0);
            Assert.Contains(npc.Id, packet.Damage.Keys);
            using BinaryReader reader = new(new MemoryStream(packet.State));
            reader.BaseStream.Position = sizeof(byte) + sizeof(int);
            Assert.Equal(npc.Id, reader.ReadInt64());
            Assert.Equal((byte)NavigationMode.Rigid, reader.ReadByte());
            Assert.Equal(npc.Radius, reader.ReadSingle());
            reader.BaseStream.Position += 3 * sizeof(double);
            return ((DestinyBallFlags)reader.ReadByte()).HasFlag(DestinyBallFlags.Massive);
        }

        void FlyTo(long id, SpacePosition position, double radius)
        {
            Assert.Same(PilotCallResult.None, flight.Execute(new FlightCommand.Follow(id, 0, false)));
            double SurfaceRange() => context.Pilot.Position!.DistanceTo(position) - context.Pilot.Flight.ShipRadius - radius;
            for (int i = 0; i < 600 && SurfaceRange() > 500; i++)
            {
                fixture.Clock.Seconds++;
                flight.Checkpoint();
            }
            Assert.True(
                SurfaceRange() is >= 0 and <= 500,
                $"Layout {abyss.Read(pilot.PilotId)?.Layout.Variant}, surface distance to {id} after approach: {SurfaceRange():F1} m"
            );
        }
    }
}
