using Eden.Data.Catalog;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Dogma;

namespace Eden.World.Combat.Sandbox;

// Build 3662168. These are combat envelopes, never inventory items, pilots or fitted modules.
internal static class SandboxFleetFits
{
    internal sealed record Fit(
        string Name,
        string Class,
        SandboxTactic Tactic,
        double Dps,
        double Optimal,
        double Falloff,
        float Speed,
        int Module,
        bool Armor = false,
        double Point = 0,
        double Web = 0,
        double Repair = 0,
        int Charge = 0
    );

    internal static readonly IReadOnlyDictionary<int, Fit> Hulls = new Dictionary<int, Fit>
    {
        [SandboxBattlefieldRules.ReconTypeId] = new("长剑级", "cruiser", SandboxTactic.Kite, 205, 30_000, 10_000, 2380, 12346),
        [11993] = new("塞伯拉斯", "cruiser", SandboxTactic.Kite, 510, 42_000, 8_000, 2210, 2410, Charge: 209),
        [33818] = new("奥苏斯", "cruiser", SandboxTactic.Kite, 470, 36_000, 7_000, 2890, 2404, Charge: 210),
        [11978] = new("弯刀", "cruiser", SandboxTactic.Orbit, 0, 52_000, 0, 2180, 3608, Repair: 1120),
        [11198] = new("短剑", "frigate", SandboxTactic.Brawl, 85, 8_000, 4_000, 4980, 3178, Point: 28_000, Web: 10_000),
        [12015] = new("缪宁", "cruiser", SandboxTactic.Kite, 565, 34_000, 9_000, 2020, 2410, Charge: 209),
        [12011] = new("银鹰", "cruiser", SandboxTactic.Kite, 485, 45_000, 14_000, 1740, 12346),
        [47271] = new("勒沙克", "battleship", SandboxTactic.Brawl, 1150, 18_000, 8_000, 1080, 47922, Armor: true),
        [12003] = new("狂热", "cruiser", SandboxTactic.Brawl, 680, 12_000, 5_000, 1780, 3520, Armor: true),
        [11987] = new("守卫", "cruiser", SandboxTactic.Orbit, 0, 48_000, 0, 1650, 26914, Armor: true, Repair: 1260),
        [11186] = new("咒灭", "frigate", SandboxTactic.Brawl, 90, 7_000, 4_000, 4820, 3041, Armor: true, Point: 24_000, Web: 10_000),
        [49710] = new("奇奇莫拉", "destroyer", SandboxTactic.Kite, 395, 27_000, 5_000, 2890, 47914),
        [34828] = new("寒鸦", "destroyer", SandboxTactic.Kite, 345, 32_000, 6_000, 2550, 2404, Charge: 210),
        [19724] = new("莫洛", "capital", SandboxTactic.Brawl, 3450, 28_000, 22_000, 220, 37302, Armor: true),
        [641] = new("万王宝座", "battleship", SandboxTactic.Brawl, 980, 15_000, 10_000, 1140, 3090, Armor: true),
    };

    internal static readonly SandboxSquad[] Squads =
    [
        new("nano", "纳米风筝收割小队", "收割队", [new(11993, 2), new(33818, 2), new(11198, 1), new(11978, 1)]),
        new("hac", "缪宁 / 银鹰突击巡洋队", "突击队", [new(12015, 3), new(12011, 2), new(11198, 1), new(11978, 2)]),
        new("armor", "重甲守卫巡洋 / 战列队", "重甲队", [new(47271, 2), new(12003, 3), new(11186, 1), new(11987, 2)]),
        new("fast", "奇奇莫拉 / 寒鸦反收割队", "反收割队", [new(49710, 2), new(34828, 2), new(11198, 1), new(11978, 1), new(SandboxBattlefieldRules.ReconTypeId, 1)]),
        new("capital", "0.0 旗舰增援小队", "增援队", [new(19724, 1), new(641, 2), new(11186, 1), new(11987, 2)]),
    ];

    internal static SandboxNpcDefinition? Build(
        CatalogItemDefinition hull,
        int graphic,
        IReadOnlyDictionary<DogmaAttributeId, double> attrs
    )
    {
        var fit = Hulls[hull.Id];
        var raw = ShipHealth.DefenseFrom(attrs);
        float signature = (float)attrs.GetValueOrDefault(DogmaAttributeId.SignatureRadius);
        if (graphic <= 0 || hull.Mass is not > 0 || hull.Radius is not > 0 || signature <= 0
            || raw.Shield <= 0 || raw.Armor <= 0 || raw.Structure <= 0)
        {
            return null;
        }

        // Approximate buffer, damage control and hardeners on top of the actual hull resistances.
        double buffer = fit.Class == "capital" ? 1.4 : fit.Point > 0 ? 1.65 : 2.35;
        var defense = raw with
        {
            Shield = raw.Shield * (fit.Armor ? 1.15 : buffer),
            Armor = raw.Armor * (fit.Armor ? buffer : 1.15),
            Structure = raw.Structure * 1.2,
            ShieldResonance = raw.ShieldResonance.Scale(fit.Armor ? 0.85 : 0.54),
            ArmorResonance = raw.ArmorResonance.Scale(fit.Armor ? 0.54 : 0.85),
            StructureResonance = raw.StructureResonance.Scale(0.60),
        };
        bool support = fit.Repair > 0;
        bool missile = fit.Charge != 0;
        double cycle = missile ? 3200 : fit.Class == "capital" ? 5600 : 2400;
        double volley = fit.Dps * cycle / 1000;
        var role = hull.Id == SandboxBattlefieldRules.ReconTypeId ? SandboxRole.Recon
            : support ? SandboxRole.Logistics : fit.Point > 0 ? SandboxRole.Tackle : SandboxRole.Damage;
        var layer = !support ? SandboxRepair.None : fit.Armor ? SandboxRepair.Armor : SandboxRepair.Shield;
        string label = fit.Class switch
        {
            "frigate" => "截击舰",
            "destroyer" => "驱逐舰",
            "battleship" => "战列舰",
            "capital" => "无畏舰",
            _ when role == SandboxRole.Recon => "侦察舰",
            _ => support ? "后勤巡洋舰" : "巡洋舰",
        };
        var entry = new SandboxNpcCatalogEntry(
            hull.Id, fit.Name, hull.GroupId, label, "clone", "AI 玩家", defense.Shield + defense.Armor + defense.Structure,
            fit.Dps, fit.Optimal + fit.Falloff * 0.5, fit.Speed, missile, graphic, fit.Class, label,
            Role: role, Tactic: fit.Tactic, Repair: layer, RepairAmount: fit.Repair, RepairCycleMs: support ? 4000 : 0,
            RepairRangeMeters: support ? fit.Optimal : 0, TackleRangeMeters: fit.Point, EstimatedFit: true,
            WebRangeMeters: fit.Web
        );
        bool light = fit.Charge == 210;
        return new(
            entry, hull, attrs, defense, 0, 1000127, hull.Mass.Value, (float)hull.Radius.Value, fit.Speed,
            (float)Math.Max(0.01, attrs.GetValueOrDefault(DogmaAttributeId.Agility, 0.5)), signature,
            !support && !missile, new(volley * 0.25, 0, volley * 0.5, volley * 0.25), cycle, fit.Module,
            missile, missile ? new(new(0, 0, volley, 0), light ? 40 : 110, light ? 750 : 530, 0.42) : null,
            cycle, missile ? entry.EffectiveRangeMeters : 0,
            fit.Charge, missile ? light ? 384 : 385 : 0, fit.Optimal, fit.Falloff
        );
    }
}
