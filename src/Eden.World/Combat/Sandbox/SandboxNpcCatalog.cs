using System.Collections.Frozen;
using System.Collections.Immutable;
using Eden.Data.Catalog;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Dogma;
using Eden.Gameplay.Exploration;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Mining;
using Eden.World.Catalog;
using Eden.World.Combat.Npcs;
using Eden.World.Combat.Weapons;
using Eden.World.Fittings;

namespace Eden.World.Combat.Sandbox;

internal sealed record SandboxNpcDefinition(
    SandboxNpcCatalogEntry Entry,
    CatalogItemDefinition Type,
    IReadOnlyDictionary<DogmaAttributeId, double> Attributes,
    HullDefense Defense,
    int FactionId,
    int CorporationId,
    double Mass,
    float Radius,
    float MaxSpeed,
    float Agility,
    float SignatureRadius,
    bool HasDirectWeapon,
    DamageVector DirectDamage,
    double DirectCycleMs,
    int TurretTypeId,
    bool HasMissileWeapon,
    MissileWarhead? MissileWarhead,
    double MissileCycleMs,
    double MissileRange,
    int ChargeTypeId = 0,
    int ChargeGroupId = 0,
    double Optimal = 0,
    double Falloff = 0
);

internal sealed class SandboxNpcCatalog
{
    private static readonly FrozenSet<int> s_excludedGroups =
    [
        NpcEncounterDefinitions.SentryGroup,
        NpcEncounterDefinitions.OverseerSentryGroup,
        494, // Deadspace Overseer Structure
        319, // Large Collidable Structure
        227, // Asteroid Angel Cartel
        297, // Asteroid Rogue Drone
    ];

    private static readonly CatalogDefinition<SandboxNpcCatalog> s_catalog = new("sandbox-npc-catalog", Load);

    private readonly IReadOnlyList<SandboxNpcCatalogEntry> _entries;
    private readonly FrozenDictionary<int, SandboxNpcDefinition> _byTypeId;

    private SandboxNpcCatalog(IReadOnlyList<SandboxNpcCatalogEntry> entries, FrozenDictionary<int, SandboxNpcDefinition> byTypeId)
    {
        _entries = entries;
        _byTypeId = byTypeId;
        var hulls = byTypeId.Values.Where(d => d.Type.CategoryId == (int)InventoryCategory.Ship).Select(d => d.Entry).ToArray();
        var squads = SandboxFleetFits.Squads
            .Where(s => s.Fleet.All(e => hulls.Any(h => h.TypeId == e.TypeId)))
            .Select(s => s with { Fleet = s.Fleet.Select(e => e with { SquadKey = s.Key }).ToArray() })
            .ToArray();
        Options = new(squads, hulls.OrderBy(h => h.Role).ThenBy(h => h.TypeId).ToArray());
    }

    internal SandboxSquadOptions Options { get; }

    internal static SandboxNpcCatalog Get(CatalogDbContext catalog) => catalog.GlobalDefinition(s_catalog);

    internal IReadOnlyList<SandboxNpcCatalogEntry> Entries => _entries;

    internal SandboxNpcDefinition? Find(int typeId) => _byTypeId.GetValueOrDefault(typeId);

    private static SandboxNpcCatalog Load(CatalogDbContext catalog, int unused)
    {
        Dictionary<int, string> groups = catalog
            .Set<ItemGroup>()
            .Where(g => g.CategoryId == (int)InventoryCategory.Entity)
            .ToDictionary(g => g.Id, g => g.Name);

        var items = catalog
            .Definitions.Items.Values.Where(item =>
                item.CategoryId == (int)InventoryCategory.Ship && SandboxFleetFits.Hulls.ContainsKey(item.Id)
                || item.CategoryId == (int)InventoryCategory.Entity
                    && !s_excludedGroups.Contains(item.GroupId)
                    && !IsExcludedGroupName(groups.GetValueOrDefault(item.GroupId, ""))
            )
            .ToArray();
        var clientTypes = catalog.ReadMany(CatalogData.Client.Types, items.Select(item => (long)item.Id));
        var clientDogma = catalog.ReadMany(CatalogData.Client.Typedogma, items.Select(item => (long)item.Id));
        var attributeSets = catalog.Definitions.AttributeSets(items.Select(item => item.Id));

        double? defaultSignature = catalog.Read(CatalogData.Client.Dogmaattributes, (long)DogmaAttributeId.SignatureRadius)?.DefaultValue;
        double? defaultDamageMultiplier = catalog
            .Read(CatalogData.Client.Dogmaattributes, (long)DogmaAttributeId.DamageMultiplier)
            ?.DefaultValue;
        Dictionary<int, (IReadOnlyDictionary<DogmaAttributeId, double> ChargeAttrs, MissileDrive BaseDrive)?> missileCache = [];

        List<(SandboxNpcDefinition Definition, bool Published)> candidates = [];
        List<SandboxNpcDefinition> pilots = [];
        foreach (var item in items)
        {
            if (!clientTypes.TryGetValue(item.Id, out var type))
            {
                continue;
            }
            string groupName = groups.GetValueOrDefault(item.GroupId, "");

            var raw = attributeSets.GetValueOrDefault(item.Id, ImmutableDictionary<DogmaAttributeId, double>.Empty);
            if (item.CategoryId == (int)InventoryCategory.Ship)
            {
                if (SandboxFleetFits.Build(item, (int)(type.GraphicID ?? 0), raw) is { } pilot)
                {
                    pilots.Add(pilot);
                }
                continue;
            }

            bool diamond = IsDiamond(groupName, item.Name);
            bool estimated = false;
            var dogma = clientDogma.GetValueOrDefault(item.Id);
            var repair = diamond ? RemoteRepair(item, raw, dogma) : SandboxRepair.None;
            IReadOnlyDictionary<DogmaAttributeId, double> attrs;
            HullDefense defense;
            try
            {
                attrs = NormalizeNpcAttributes(item, raw, dogma, defaultSignature, defaultDamageMultiplier);
                if (diamond && (attrs.GetValueOrDefault(DogmaAttributeId.StructureHitPoints) <= 0
                    || attrs.GetValueOrDefault(DogmaAttributeId.MaxVelocity) <= 0))
                {
                    attrs = DiamondHull(item, attrs);
                    estimated = !ReferenceEquals(attrs, raw);
                }
                defense = ShipHealth.DefenseFrom(attrs);
            }
            catch
            {
                continue;
            }

            double totalHp = defense.Shield + defense.Armor + defense.Structure;
            if (!double.IsFinite(totalHp) || totalHp <= 0)
            {
                continue;
            }

            double maxSpeed = attrs.GetValueOrDefault(DogmaAttributeId.MaxVelocity);
            if (!double.IsFinite(maxSpeed) || maxSpeed <= 0)
            {
                continue;
            }

            // Direct weapon check.
            double directCycleMs = attrs.GetValueOrDefault(DogmaAttributeId.WeaponCycleTime);
            double damageMultiplier = attrs.GetValueOrDefault(DogmaAttributeId.DamageMultiplier);
            if (damageMultiplier <= 0)
            {
                damageMultiplier = 1;
            }
            DamageVector baseDirect = new(
                Math.Max(0, attrs.GetValueOrDefault(DogmaAttributeId.EmDamage)),
                Math.Max(0, attrs.GetValueOrDefault(DogmaAttributeId.ExplosiveDamage)),
                Math.Max(0, attrs.GetValueOrDefault(DogmaAttributeId.KineticDamage)),
                Math.Max(0, attrs.GetValueOrDefault(DogmaAttributeId.ThermalDamage))
            );
            DamageVector directDamage = baseDirect.Scale(damageMultiplier);
            bool hasDirect = directCycleMs > 0 && double.IsFinite(directCycleMs) && directDamage.Total > 0;

            // Missile weapon check.
            bool hasMissile = false;
            MissileWarhead? warhead = null;
            double missileCycleMs = attrs.GetValueOrDefault(DogmaAttributeId.EntityMissileCycle);
            double missileRange = 0;
            int missileTypeId = (int)attrs.GetValueOrDefault(DogmaAttributeId.EntityMissileType);
            if (missileTypeId > 0 && missileCycleMs > 0 && double.IsFinite(missileCycleMs))
            {
                try
                {
                    if (!missileCache.TryGetValue(missileTypeId, out var cachedMissile))
                    {
                        try
                        {
                            var chargeAttrs = PilotFittingStore.ReadAttributes(catalog, missileTypeId);
                            var baseDrive = MissileChargeCatalog.Drive(catalog, missileTypeId, chargeAttrs);
                            cachedMissile = (chargeAttrs, baseDrive);
                        }
                        catch
                        {
                            cachedMissile = null;
                        }
                        missileCache[missileTypeId] = cachedMissile;
                    }
                    if (cachedMissile is { } missileData)
                    {
                        var drive = NpcMissileRules.Drive(missileData.BaseDrive, attrs);
                        var builtWarhead = NpcMissileRules.Warhead(missileData.ChargeAttrs, attrs);
                        if (builtWarhead.Damage.Total > 0 && drive.NominalRange > 0)
                        {
                            hasMissile = true;
                            warhead = builtWarhead;
                            missileRange = drive.NominalRange;
                        }
                    }
                }
                catch
                {
                    hasMissile = false;
                }
            }

            bool support = repair != SandboxRepair.None;
            double web = diamond ? attrs.GetValueOrDefault(DogmaAttributeId.BehaviorWebRange) : 0;
            double point = diamond ? Math.Max(attrs.GetValueOrDefault(DogmaAttributeId.BehaviorDisruptRange),
                attrs.GetValueOrDefault(DogmaAttributeId.BehaviorScrambleRange)) : 0;
            if (!hasDirect && !hasMissile && !support)
            {
                if (!diamond || !IsCombatDiamond(item, groupName))
                {
                    continue;
                }
                // Behavior-tree drones, launchers and empty capital records have no usable legacy turret.
                double dps = item.GroupId switch
                {
                    1878 => 6600,
                    1880 => 3300,
                    1814 => 690,
                    1909 => 440,
                    1813 => 230,
                    _ => 70,
                };
                directCycleMs = item.GroupId is 1878 or 1880 ? 6500 : 3000;
                directDamage = new DamageVector(0.5, 0, 0, 0.5).Scale(dps * directCycleMs / 1000);
                hasDirect = true;
                estimated = true;
            }
            bool shield = repair == SandboxRepair.Shield;
            bool fax = item.GroupId == 1879;
            double RepairValue(DogmaAttributeId shieldId, DogmaAttributeId armorId, double fallback)
            {
                if (!support)
                {
                    return 0;
                }
                double value = attrs.GetValueOrDefault(shield ? shieldId : armorId);
                if (value > 0 && double.IsFinite(value))
                {
                    return value;
                }
                estimated = true;
                return fallback;
            }
            double amount = RepairValue(DogmaAttributeId.ShieldBonus, DogmaAttributeId.ArmorRepairAmount, fax ? 4800 : 400);
            double duration = RepairValue(DogmaAttributeId.BehaviorShieldRepairDuration, DogmaAttributeId.BehaviorArmorRepairDuration, 5000);
            double remoteRange = RepairValue(DogmaAttributeId.BehaviorShieldRepairRange, DogmaAttributeId.BehaviorArmorRepairRange,
                fax ? 65_000 : 25_000);

            double directDps = hasDirect ? directDamage.Total / (directCycleMs / 1000.0) : 0;
            double missileDps = hasMissile && warhead is not null ? warhead.Damage.Total / (missileCycleMs / 1000.0) : 0;
            double optimal = attrs.GetValueOrDefault(DogmaAttributeId.MaxRange);
            double falloff = attrs.GetValueOrDefault(DogmaAttributeId.AccuracyFalloff);
            double attackRange = attrs.GetValueOrDefault(DogmaAttributeId.EntityAttackRange);
            double directRange = Math.Max(optimal + falloff * 0.5, attackRange);
            if (hasDirect && directRange <= 0)
            {
                directRange = item.GroupId is 1878 or 1880 ? 95_000 : 20_000;
            }
            double effectiveRange = Math.Clamp(Math.Max(directRange, missileRange), 2_500, 180_000);

            int factionId = (int)(type.FactionID ?? 0);
            int graphicId = (int)(type.GraphicID ?? 0);
            bool published = (type.Published ?? 0) == 1;
            var (factionKey, factionLabel) = ClassifyFaction(factionId, groupName, item.Name);
            int corpId = DefaultCorporation(factionKey);
            double mass = item.Mass is > 0 ? item.Mass.Value : Math.Max(100_000, attrs.GetValueOrDefault(DogmaAttributeId.Mass));
            float radius = item.Radius is > 0 ? (float)item.Radius.Value : 40f;
            var (shipClassKey, shipClassLabel) = ClassifyShipClass(groupName, item.Name, radius, totalHp);
            float agility = (float)attrs.GetValueOrDefault(DogmaAttributeId.Agility);
            if (!float.IsFinite(agility) || agility <= 0)
            {
                agility = NpcEncounterDefinitions.DefaultAgility;
            }
            float signature = (float)attrs.GetValueOrDefault(DogmaAttributeId.SignatureRadius);
            if (!float.IsFinite(signature) || signature <= 0)
            {
                signature = Math.Max(40f, radius);
            }
            int turretTypeId = hasDirect ? Math.Max(0, (int)attrs.GetValueOrDefault(DogmaAttributeId.EntityTurretType)) : 0;

            if (hasDirect && turretTypeId == 0 && diamond)
            {
                turretTypeId = item.GroupId is 1878 or 1880 ? 37302 : 3520;
            }

            SandboxNpcCatalogEntry entry = new(
                item.Id,
                item.Name,
                item.GroupId,
                groupName,
                factionKey,
                factionLabel,
                Math.Round(totalHp),
                Math.Round(directDps + missileDps, 1),
                Math.Round(effectiveRange),
                Math.Round(maxSpeed, 1),
                hasMissile,
                graphicId,
                shipClassKey,
                shipClassLabel,
                IsCurated: false,
                VariantCount: 1,
                Role: support ? SandboxRole.Logistics : point > 0 || web > 0 ? SandboxRole.Tackle : SandboxRole.Damage,
                Repair: repair,
                RepairAmount: amount,
                RepairCycleMs: duration,
                RepairRangeMeters: remoteRange,
                TackleRangeMeters: point,
                EstimatedFit: estimated,
                WebRangeMeters: web
            );
            candidates.Add(
                (
                    new(
                        entry,
                        item,
                        attrs,
                        defense,
                        factionId,
                        corpId,
                        mass,
                        radius,
                        (float)maxSpeed,
                        agility,
                        signature,
                        hasDirect,
                        directDamage,
                        directCycleMs,
                        turretTypeId,
                        hasMissile,
                        warhead,
                        missileCycleMs,
                        missileRange,
                        missileTypeId,
                        hasMissile ? catalog.Definitions.Items.GetValueOrDefault(missileTypeId)?.GroupId ?? 0 : 0
                    ),
                    published
                )
            );
        }

        var curatedDefinitions = MarkCuratedDefinitions(candidates);
        var ordered = curatedDefinitions
            .OrderBy(d => d.Entry.FactionKey)
            .ThenBy(d => d.Entry.TotalHp)
            .ThenBy(d => d.Entry.TypeId)
            .ToArray();
        return new(ordered.Select(d => d.Entry).ToArray(), ordered.Concat(pilots).ToFrozenDictionary(d => d.Entry.TypeId));
    }

    private static List<SandboxNpcDefinition> MarkCuratedDefinitions(
        List<(SandboxNpcDefinition Definition, bool Published)> candidates
    )
    {
        bool catalogHasGraphics = candidates.Any(c => c.Definition.Entry.GraphicId > 0);
        HashSet<int> curatedIds = [];
        Dictionary<int, int> variantCounts = [];

        var eligible = candidates
            .Where(c =>
                !IsJunkForCurated(
                    c.Definition.Entry.GroupName,
                    c.Definition.Entry.Name,
                    c.Definition.Entry.GraphicId,
                    c.Definition.Entry.TotalHp,
                    c.Definition.Entry.Role == SandboxRole.Logistics ? 1 : c.Definition.Entry.EstimatedDps,
                    catalogHasGraphics
                )
            )
            .ToArray();

        foreach (
            var group in eligible.GroupBy(c => (
                c.Definition.Entry.FactionKey,
                c.Definition.Entry.ShipClassKey,
                c.Definition.Entry.Role,
                c.Definition.Entry.Repair,
                ModelKey: c.Definition.Entry.GraphicId > 0 ? c.Definition.Entry.GraphicId : -c.Definition.Entry.TypeId
            ))
        )
        {
            var members = group.ToArray();
            int count = members.Length;
            foreach (var m in members)
            {
                variantCounts[m.Definition.Entry.TypeId] = count;
            }

            var bestPublished = members.Any(m => m.Published) ? members.Where(m => m.Published).ToArray() : members;
            var bestClean = bestPublished.Any(m => !HasMissionOrEventMarker(m.Definition.Entry.Name))
                ? bestPublished.Where(m => !HasMissionOrEventMarker(m.Definition.Entry.Name)).ToArray()
                : bestPublished;

            var byHp = bestClean
                .OrderBy(m => m.Definition.Entry.TotalHp)
                .ThenBy(m => m.Definition.Entry.Name.Length)
                .ThenBy(m => m.Definition.Entry.TypeId)
                .ToArray();
            double quantile = group.Key.ShipClassKey is "boss" or "capital" ? 0.80 : 0.65;
            int targetIdx = (int)Math.Round((byHp.Length - 1) * quantile);
            double targetHp = byHp[targetIdx].Definition.Entry.TotalHp;

            var representative = byHp
                .Where(m => targetHp <= 0 || Math.Abs(m.Definition.Entry.TotalHp - targetHp) / targetHp <= 0.05)
                .OrderBy(m => m.Definition.Entry.Name.Length)
                .ThenBy(m => m.Definition.Entry.TypeId)
                .First();
            curatedIds.Add(representative.Definition.Entry.TypeId);
        }

        List<SandboxNpcDefinition> result = new(candidates.Count);
        foreach (var (def, _) in candidates)
        {
            bool curated = curatedIds.Contains(def.Entry.TypeId);
            int variants = variantCounts.GetValueOrDefault(def.Entry.TypeId, 1);
            result.Add(def with { Entry = def.Entry with { IsCurated = curated, VariantCount = variants } });
        }
        return result;
    }

    private static bool IsJunkForCurated(
        string groupName,
        string name,
        int graphicId,
        double totalHp,
        double dps,
        bool catalogHasGraphics
    )
    {
        if (catalogHasGraphics && graphicId <= 0)
        {
            return true;
        }
        if (totalHp < 100 || dps < 1.0)
        {
            return true;
        }
        string combined = $"{groupName} {name}";
        return Has(
            combined,
            "Serenity Only",
            "Spring Festival",
            "Test",
            "Dummy",
            "Simulation",
            " Sim",
            "Tutorial",
            "Placeholder",
            "DEPRECATED",
            "Unused",
            "Winter Nexus",
            "Crimson Harvest",
            "Guardian's Gala",
            "Surveillance Drone",
            "Mining Drone",
            "Hauler",
            "Transport",
            "Industrial"
        );
    }

    private static bool HasMissionOrEventMarker(string name) =>
        name.Contains('(')
        || name.Contains('[')
        || name.Contains('#')
        || Has(name, "Mission", "Storyline", "Epic", "Event", "Lv");

    private static (string Key, string Label) ClassifyShipClass(string groupName, string name, float radius, double totalHp)
    {
        string combined = $"{groupName} {name}";
        if (
            HasWord(
                combined,
                "Titan",
                "Supercarrier",
                "Mothership",
                "Dreadnought",
                "Carrier",
                "Force Auxiliary",
                "FAX",
                "Lancer",
                "Capital",
                "World Ark",
                "Xordazh",
                "Zirnitra",
                "Komodo",
                "Molok",
                "Vanquisher",
                "Vendetta",
                "Revenant",
                "Vehement",
                "Chemosh",
                "Caiman",
                "Dagon",
                "Loggerhead"
            )
            || totalHp >= 600_000
            || radius >= 700
        )
        {
            return ("capital", "旗舰 / 超旗");
        }
        if (
            HasWord(
                combined,
                "Officer",
                "Commander",
                "Overseer",
                "Boss",
                "True Sansha",
                "Dark Blood",
                "Dread Guristas",
                "Shadow Serpentis",
                "Domination",
                "Drifter Battleship",
                "Apollo",
                "Artemis"
            )
        )
        {
            return ("boss", "官员 / 首领");
        }
        if (
            HasWord(
                combined,
                "Battleship",
                "Leshak",
                "Machariel",
                "Nightmare",
                "Rattlesnake",
                "Bhaalgorn",
                "Vindicator",
                "Apocalypse",
                "Abaddon",
                "Armageddon",
                "Raven",
                "Scorpion",
                "Rokh",
                "Megathron",
                "Dominix",
                "Hyperion",
                "Tempest",
                "Typhoon",
                "Maelstrom",
                "Praxis",
                "Marshal"
            )
        )
        {
            return ("battleship", "战列舰");
        }
        if (
            HasWord(
                combined,
                "Battlecruiser",
                "Drekavac",
                "Harbinger",
                "Prophecy",
                "Drake",
                "Ferox",
                "Brutix",
                "Myrmidon",
                "Hurricane",
                "Cyclone",
                "Gnosis",
                "Tornado",
                "Oracle",
                "Naga",
                "Talos"
            )
        )
        {
            return ("battlecruiser", "战列巡洋舰");
        }
        if (
            HasWord(
                combined,
                "Cruiser",
                "Vedmak",
                "Rodiva",
                "Zarmazd",
                "Omen",
                "Maller",
                "Arbitrator",
                "Caracal",
                "Moa",
                "Blackbird",
                "Osprey",
                "Thorax",
                "Vexor",
                "Celestis",
                "Exequror",
                "Rupture",
                "Stabber",
                "Bellicose",
                "Scythe",
                "Gila",
                "Phantasm",
                "Cynabal",
                "Ashimmu",
                "Vigilant",
                "Orthrus",
                "Stratios"
            )
        )
        {
            return ("cruiser", "巡洋舰");
        }
        if (
            HasWord(
                combined,
                "Destroyer",
                "Kikimora",
                "Draugur",
                "Coercer",
                "Dragoon",
                "Cormorant",
                "Corax",
                "Catalyst",
                "Algos",
                "Thrasher",
                "Talwar",
                "Sunesis"
            )
        )
        {
            return ("destroyer", "驱逐舰");
        }
        if (
            HasWord(
                combined,
                "Frigate",
                "Interceptor",
                "Assault",
                "Bomber",
                "Damavik",
                "Nergal",
                "Punisher",
                "Executioner",
                "Tormentor",
                "Inquisitor",
                "Merlin",
                "Kestrel",
                "Condor",
                "Bantam",
                "Incursus",
                "Tristan",
                "Atron",
                "Navitas",
                "Rifter",
                "Slasher",
                "Breacher",
                "Burst",
                "Worm",
                "Dramiel",
                "Daredevil",
                "Succubus",
                "Cruor",
                "Garmur",
                "Astero"
            )
        )
        {
            return ("frigate", "护卫舰");
        }
        if (totalHp >= 25_000 || radius >= 280)
        {
            return ("battleship", "战列舰");
        }
        if (totalHp >= 10_000 || radius >= 150)
        {
            return ("battlecruiser", "战列巡洋舰");
        }
        if (totalHp >= 3_000 || radius >= 85)
        {
            return ("cruiser", "巡洋舰");
        }
        if (totalHp >= 1_200 || radius >= 50)
        {
            return ("destroyer", "驱逐舰");
        }
        if (totalHp >= 150)
        {
            return ("frigate", "护卫舰");
        }
        return ("other_ship", "其他 / 特种");
    }

    private static IReadOnlyDictionary<DogmaAttributeId, double> NormalizeNpcAttributes(
        CatalogItemDefinition item,
        ImmutableDictionary<DogmaAttributeId, double> source,
        ClientTypedogma? dogma,
        double? defaultSignature,
        double? defaultDamageMultiplier
    )
    {
        bool missile = false;
        bool turret = false;
        if (dogma?.DogmaEffects is { } effects)
        {
            foreach (var effect in effects)
            {
                if (effect.EffectID is not long id)
                {
                    continue;
                }
                switch ((DogmaEffect)checked((int)id))
                {
                    case DogmaEffect.MissileLaunchingForEntity:
                        missile = true;
                        break;
                    case DogmaEffect.LaserFired:
                    case DogmaEffect.EntityDisintegratorAttack:
                    case DogmaEffect.EntityChainLightning:
                        turret = true;
                        break;
                }
            }
        }

        bool abyssal = item.GroupId is AbyssalEncounters.AbyssalShipGroup or AbyssalEncounters.AbyssalDroneGroup;
        bool hiveTurret = turret && NpcIntegratedWeaponCatalog.IsDrifterHiveHost(item.Id);
        bool modernTurret = abyssal || hiveTurret;
        bool addSignature = !source.ContainsKey(DogmaAttributeId.SignatureRadius) && defaultSignature is not null;
        bool nativeRange = modernTurret && turret && !source.ContainsKey(DogmaAttributeId.EntityAttackRange);
        bool nativeReaction = modernTurret && !source.ContainsKey(DogmaAttributeId.EntityAttackDelayMinimum);
        bool nativeMultiplier =
            hiveTurret && !source.ContainsKey(DogmaAttributeId.DamageMultiplier) && defaultDamageMultiplier is not null;
        bool removeMissiles = !missile && source.GetValueOrDefault(DogmaAttributeId.EntityMissileType) > 0;
        bool removeTurret = !turret && source.GetValueOrDefault(DogmaAttributeId.WeaponCycleTime) > 0;
        bool mining = NpcMiningRules.Types.Contains(item.Id);

        ImmutableDictionary<DogmaAttributeId, double> attributes = source;
        if (addSignature || nativeRange || nativeReaction || nativeMultiplier || removeMissiles || removeTurret)
        {
            var builder = source.ToBuilder();
            if (addSignature)
            {
                builder[DogmaAttributeId.SignatureRadius] = defaultSignature!.Value;
            }
            if (removeMissiles)
            {
                builder.Remove(DogmaAttributeId.EntityMissileType);
            }
            if (removeTurret)
            {
                builder.Remove(DogmaAttributeId.WeaponCycleTime);
            }
            if (nativeRange)
            {
                double optimal = builder.GetValueOrDefault(DogmaAttributeId.MaxRange);
                double falloff = builder.GetValueOrDefault(DogmaAttributeId.AccuracyFalloff);
                builder[DogmaAttributeId.EntityAttackRange] = optimal + falloff;
            }
            if (nativeReaction)
            {
                builder[DogmaAttributeId.EntityAttackDelayMinimum] = 0;
            }
            if (nativeMultiplier)
            {
                builder[DogmaAttributeId.DamageMultiplier] = defaultDamageMultiplier!.Value;
            }
            attributes = builder.ToImmutable();
        }
        return mining ? NpcMiningRules.CombatAttributes(attributes) : attributes;
    }

    private static bool IsExcludedGroupName(string groupName) =>
        groupName.Contains("Sentry", StringComparison.OrdinalIgnoreCase)
        || groupName.Contains("Structure", StringComparison.OrdinalIgnoreCase)
        || groupName.Contains("Billboard", StringComparison.OrdinalIgnoreCase)
        || groupName.Contains("Tower", StringComparison.OrdinalIgnoreCase)
        || groupName.Contains("Container", StringComparison.OrdinalIgnoreCase)
        || groupName.Contains("Beacon", StringComparison.OrdinalIgnoreCase);

    private static bool IsDiamond(string group, string name) => group.Contains('♦') || name.Contains('♦');

    private static bool IsCombatDiamond(CatalogItemDefinition item, string group) =>
        item.GroupId is 1803 or 1813 or 1814 or 1878 or 1879 or 1880 or 1909
        || HasWord(group, "Battlecruiser", "Battleship", "Frigate", "Destroyer", "Cruiser", "Dreadnought", "Titan");

    private static SandboxRepair RemoteRepair(
        CatalogItemDefinition item,
        IReadOnlyDictionary<DogmaAttributeId, double> attrs,
        ClientTypedogma? dogma
    )
    {
        if (attrs.GetValueOrDefault(DogmaAttributeId.BehaviorShieldRepairRange) > 0
            || attrs.GetValueOrDefault(DogmaAttributeId.BehaviorShieldRepairDuration) > 0
            || dogma?.DogmaEffects?.Any(e => e.EffectID == (int)DogmaEffect.BehaviorShieldRepair) == true)
        {
            return SandboxRepair.Shield;
        }
        if (item.GroupId == 1879 || attrs.GetValueOrDefault(DogmaAttributeId.BehaviorArmorRepairRange) > 0
            || attrs.GetValueOrDefault(DogmaAttributeId.BehaviorArmorRepairDuration) > 0
            || dogma?.DogmaEffects?.Any(e => e.EffectID == (int)DogmaEffect.BehaviorArmorRepair) == true)
        {
            return SandboxRepair.Armor;
        }
        if (HasWord(item.Name, "Osprey", "Scythe", "Bantam", "Burst"))
        {
            return SandboxRepair.Shield;
        }
        return HasWord(item.Name, "Inquisitor", "Augoror", "Exequror", "Navitas", "Dagon") ? SandboxRepair.Armor : SandboxRepair.None;
    }

    private static IReadOnlyDictionary<DogmaAttributeId, double> DiamondHull(
        CatalogItemDefinition item,
        IReadOnlyDictionary<DogmaAttributeId, double> source
    )
    {
        // Only the incomplete combat hulls in build 3662168. Never alter shared catalog data.
        (double capacity, double speed, double signature) = item.Id switch
        {
            45471 or 45472 => (550_000, 80, 22_000),
            45473 => (170_000, 110, 10_000),
            43650 => (12_000, 190, 420),
            43649 => (2300, 650, 130),
            >= 43644 and <= 43648 => (540, 1150, 40),
            _ => (0, 0, 0),
        };
        if (capacity == 0)
        {
            return source;
        }
        return new Dictionary<DogmaAttributeId, double>(source)
        {
            [DogmaAttributeId.MaxVelocity] = speed,
            [DogmaAttributeId.SignatureRadius] = signature,
            [DogmaAttributeId.ShieldCapacity] = capacity * 0.8,
            [DogmaAttributeId.ArmorHitPoints] = capacity * 1.4,
            [DogmaAttributeId.StructureHitPoints] = capacity,
            [DogmaAttributeId.ShieldRechargeTime] = 1_800_000,
        };
    }

    private static bool HasWord(string value, params string[] words)
    {
        foreach (string word in words)
        {
            int i = 0;
            while ((i = value.IndexOf(word, i, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                int end = i + word.Length;
                if ((i == 0 || !char.IsLetterOrDigit(value[i - 1])) && (end == value.Length || !char.IsLetterOrDigit(value[end])))
                {
                    return true;
                }
                i = end;
            }
        }
        return false;
    }

    private static (string Key, string Label) ClassifyFaction(int factionId, string groupName, string name)
    {
        string combined = $"{groupName} {name}";
        if (IsDiamond(groupName, name))
        {
            return ("diamond", "菱形怪 ♦");
        }
        if (factionId == 500027 || Has(combined, "EDENCOM"))
        {
            return ("edencom", "EDENCOM");
        }
        if (factionId == 500006 || HasWord(combined, "CONCORD", "DED"))
        {
            return ("concord", "统合部 CONCORD");
        }
        if (factionId == 500025 || Has(combined, "Rogue Drone", "Rogue Swarm"))
        {
            return ("rogue_drone", "游荡无人机");
        }
        if (factionId == 500018 || Has(combined, "Mordu"))
        {
            return ("mordu", "莫德团");
        }
        if (factionId == 500026 || Has(combined, "Triglavian", "Damavik", "Kikimora", "Vedmak", "Drekavac", "Leshak", "Rodiva", "Zarmazd", "Raznaborg", "Perun", "Veles", "Svarog"))
        {
            return ("triglavian", "三神裔");
        }
        if (factionId is 500001 or 500002 or 500003 or 500004 || Has(combined, "Amarr Navy", "Caldari Navy", "Federation Navy", "Republic Fleet", "Imperial Navy", "State", "Empire", "Concord", "Militia"))
        {
            return ("empire_navy", "帝国海军");
        }
        if (factionId is 500021 or 500024 || Has(combined, "Sleeper", "Drifter", "Emergent", "Awakened", "Secured", "Autothysian", "Apollo", "Artemis"))
        {
            return ("sleeper_drifter", "冬眠者 / 漂泊者");
        }
        if (factionId == 500019 || Has(combined, "Sansha", "Centii", "Centum", "Centatis", "Centus", "True Sansha"))
        {
            return ("sansha", "萨沙");
        }
        if (factionId == 500012 || Has(combined, "Blood", "Corpii", "Corpum", "Corpatis", "Corpus", "Dark Blood"))
        {
            return ("blood_raider", "血袭者");
        }
        if (factionId == 500010 || Has(combined, "Guristas", "Pithi", "Pithum", "Pithatis", "Pith", "Dread Guristas"))
        {
            return ("guristas", "古斯塔斯");
        }
        if (factionId == 500020 || Has(combined, "Serpentis", "Coreli", "Corelum", "Corelatis", "Core", "Shadow Serpentis"))
        {
            return ("serpentis", "天蛇");
        }
        if (factionId == 500011 || Has(combined, "Angel", "Gistii", "Gistum", "Gistatis", "Gist", "Domination"))
        {
            return ("angel", "天使");
        }
        return ("other", "其他 NPC");
    }

    private static int DefaultCorporation(string factionKey) =>
        factionKey switch
        {
            "triglavian" => 1000298,
            "empire_navy" => 1000035,
            "guristas" => NpcEncounterDefinitions.GuristasCorporation,
            _ => 1000127,
        };

    private static bool Has(string haystack, params string[] needles) =>
        needles.Any(needle => haystack.Contains(needle, StringComparison.OrdinalIgnoreCase));
}
