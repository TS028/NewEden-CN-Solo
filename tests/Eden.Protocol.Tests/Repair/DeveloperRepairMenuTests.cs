using Eden.Data.World.Combat;
using Eden.Data.World.Fittings;
using Eden.Data.World.Thermal;
using Eden.Gameplay.Dogma;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Structures;
using Eden.Protocol.PilotSessions;
using Eden.Protocol.Serialization;
using Eden.Protocol.Tests.Ammunition;
using Eden.Protocol.Tests.PilotSessions;
using Eden.World.Catalog;
using Eden.World.Fittings;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;
using Client = Eden.Protocol.Tests.PilotSessions.CourierServiceTests.Client;

namespace Eden.Protocol.Tests.Repair;

public sealed class DeveloperRepairMenuTests
{
    private const long Account = 1000001;

    [Theory]
    [InlineData(PilotRole.Player)]
    [InlineData(PilotRole.QualityAssurance)]
    [InlineData(PilotRole.GameMasterHigh)]
    public void MenuRequiresTheSameRoleAsHeal(PilotRole role)
    {
        using AmmunitionTests.Fixture f = new(liveWorld: true);
        using Client client = new(f.Db, f.Clock, Account, role);
        client.Refresh();
        Assert.IsType<PilotCallResult.Failure>(client.Call("SlashCmd", ["/gm menu"], "slash"));
        Assert.IsType<PilotCallResult.Failure>(client.Call("SlashCmd", ["/heal me"], "slash"));
    }

    [Theory]
    [InlineData(PilotRole.GameMasterLow, 1)]
    [InlineData(PilotRole.WorldMod, 2)]
    public void NativeMenuExecutesOnlyTheSelectedSelfRepairOnce(PilotRole roles, int option)
    {
        using Fixture f = new(roles);
        var dialog = f.Open();
        PilotClientCalls callbacks = new();
        var original = IncomingMachoPacket.Read(PilotServicesTests.Request("slash", "SlashCmd", ["/gm menu"]));
        var outbound = IncomingMachoPacket.Read(callbacks.Begin(original, dialog, Account, 42, f.Client.Context.Pilot.PilotId));
        var rpc = PilotCallRequest.Read(outbound.CallBytes());
        Assert.Equal("SingleChoiceBox", rpc.Method);
        var args = BlueRead.Tuple(rpc.Arguments, 6);
        Assert.Contains($"当前舰船 {f.Client.Context.Pilot.ShipId}", BlueRead.Text(args[1]), StringComparison.Ordinal);
        var choices = Assert.IsType<List<object?>>(args[2]);
        Assert.Equal(2, choices.Count);
        Assert.Contains("修复", BlueRead.Text(choices[0]), StringComparison.Ordinal);
        Assert.Contains("仅充满电容", BlueRead.Text(choices[1]), StringComparison.Ordinal);
        f.Verify(repaired: false, charged: false);

        var raw = outbound.CallSucceeded(new MenuChoice(option));
        var reply = IncomingMachoPacket.Read(BlueMarshal.Decode(BlueMarshal.Encode(raw)));
        Assert.True(callbacks.TryTake(reply, out var pending, out var answer));
        Assert.NotNull(pending);
        Assert.Same(PilotCallResult.None, pending.Dialog.Complete(answer));
        Assert.False(callbacks.TryTake(reply, out _, out _));
        Assert.IsType<PilotCallResult.Failure>(dialog.Complete(new MenuChoice(1).ToBlue()));
        var notice = Assert.Single(f.Client.Context.Notifications, notification => notification.Name == "OnRemoteMessage");
        Assert.Null(notice.BroadcastCharacterId);
        var message = Assert.IsType<object?[]>(BlueMarshal.Decode(BlueMarshal.Encode(notice.Arguments)));
        Assert.Equal("CustomNotify", BlueRead.Text(message[0]));
        var payload = Assert.IsType<Dictionary<string, object?>>(message[1]);
        Assert.Equal(option == 1, BlueRead.Text(payload["notify"]).Contains("修复", StringComparison.Ordinal));
        f.Verify(repaired: option == 1, charged: true);
    }

    [Fact]
    public void CancelledMalformedAndExpiredChoicesCannotRepair()
    {
        using Fixture f = new();
        Assert.IsType<PilotCallResult.Failure>(f.Client.Call("SlashCmd", ["/gm menu 1"], "slash"));
        var cancel = f.Open();
        Assert.Same(PilotCallResult.None, cancel.Complete(new object?[] { false, "radioboxOption1Selected" }));
        Assert.IsType<PilotCallResult.Failure>(cancel.Complete(new MenuChoice(1).ToBlue()));
        Assert.Same(PilotCallResult.None, f.Open().Complete(null));
        Assert.IsType<PilotCallResult.Failure>(f.Open().Complete(new MenuChoice(3).ToBlue()));
        Assert.IsType<PilotCallResult.Failure>(f.Open().Complete(new object?[] { true, "/heal me" }));
        Assert.IsType<PilotCallResult.Failure>(f.Open().Complete(new object?[] { 1L, "radioboxOption1Selected" }));
        var expired = f.Open();
        f.World.Clock.AdvanceElapsed(TimeSpan.FromSeconds(60));
        Assert.IsType<PilotCallResult.Failure>(expired.Complete(new MenuChoice(1).ToBlue()));
        f.Verify(repaired: false, charged: false);
    }

    [Fact]
    public void DelayedChoiceRejectsBoardingMovementControlAndReselection()
    {
        using Fixture f = new();
        var context = f.Client.Context;
        var pilot = context.Pilot;
        var answer = new MenuChoice(1).ToBlue();
        var boarding = f.Open();
        context.Flight.Relocate(pilot with { ShipId = pilot.ShipId + 1 }, []);
        Assert.IsType<PilotCallResult.Failure>(boarding.Complete(answer));
        context.Flight.Relocate(pilot, []);
        var moving = f.Open();
        context.Flight.Relocate(pilot with { Position = SpacePosition.Zero }, []);
        Assert.IsType<PilotCallResult.Failure>(moving.Complete(answer));
        context.Flight.Relocate(pilot, []);
        var control = f.Open();
        context.TakeStructureControl(new TestLease(pilot.PilotId, context.SessionId));
        Assert.IsType<PilotCallResult.Failure>(control.Complete(answer));
        context.ReleaseStructureControl();
        var reselected = f.Open();
        context.ChangeShip(pilot);
        Assert.IsType<PilotCallResult.Failure>(reselected.Complete(answer));
        f.Verify(repaired: false, charged: false);
    }

    private sealed record MenuChoice(int Option) : BlueModel
    {
        public override object ToBlue() => new object?[] { true, $"radioboxOption{Option}Selected" };
    }

    private sealed class TestLease(long pilotId, long sessionId) : IStructureControlLease
    {
        public StructureControlToken Token { get; } = new(123, pilotId, sessionId, Guid.Empty);

        public void Dispose() { }
    }

    private sealed class Fixture : IDisposable
    {
        public AmmunitionTests.Fixture World { get; } = new(liveWorld: true);
        public Client Client { get; }
        private LiveWorld Live => LiveWorld.Find(World.Db.Path)!;

        public Fixture(PilotRole roles = PilotRole.Developer)
        {
            using (CatalogDbContext catalog = new(new WorldDatabase(World.Db.Path).CatalogPath, writable: true))
            {
                catalog.Database.ExecuteSqlRaw("INSERT INTO TypeAttribute VALUES (561,9,40)");
            }
            var pilot = World.Pilot;
            using (var edit = Live.Economy.Begin(new(pilots: [pilot.PilotId], ships: [pilot.ShipId])))
            {
                var health =
                    edit.Set<ShipHealthState>().Find(pilot.ShipId) ?? edit.Add(new ShipHealthState { ShipId = pilot.ShipId }).Entity;
                health.ArmorDamage = 30;
                health.StructureDamage = 20;
                health.ShieldCharge = 10;
                health.UpdatedAt = World.Clock.Now;
                ShipResources.SetCapacitor(edit, pilot.ShipId, 10, World.Clock.Now);
                edit.Add(new SavedModuleCondition { ModuleId = World.Gun, Damage = 15 });
                edit.Commit();
            }
            Client = new(World.Db, World.Clock, Account, roles);
            Client.Refresh();
        }

        public PilotClientDialog Open() => Assert.IsType<PilotCallResult.ClientCall>(Client.Call("SlashCmd", ["/gm menu"], "slash")).Dialog;

        public void Verify(bool repaired, bool charged)
        {
            var pilot = World.Pilot;
            using var probe = Live.Economy.Begin(new(pilots: [pilot.PilotId], ships: [pilot.ShipId]));
            var health = probe.Set<ShipHealthState>().Find(pilot.ShipId)!;
            var attributes = probe.Attributes(pilot.PilotId);
            Assert.Equal(repaired ? 0 : 30, health.ArmorDamage);
            Assert.Equal(repaired ? 0 : 20, health.StructureDamage);
            Assert.Equal(repaired ? 0 : 15, probe.Set<SavedModuleCondition>().Find(World.Gun)?.Damage ?? 0);
            Assert.Equal(repaired ? attributes[DogmaAttributeId.ShieldCapacity] : 10, health.ShieldCharge);
            Assert.Equal(charged ? attributes[DogmaAttributeId.CapacitorCapacity] : 10, probe.Set<ShipEnergy>().Find(pilot.ShipId)!.Charge);
        }

        public void Dispose()
        {
            Client.Dispose();
            World.Dispose();
        }
    }
}
