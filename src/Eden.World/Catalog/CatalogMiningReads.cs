using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using Eden.Data.Catalog;
using Eden.Gameplay.Mining;
using Microsoft.EntityFrameworkCore;

namespace Eden.World.Catalog;

public sealed partial class CatalogProvider
{
    // Keep one small projection per catalog generation. Individual belt layouts stay
    // in the existing packed source until a miner actually visits the belt.
    private sealed record OreIndex(int[] Types, FrozenDictionary<int, int[]> SystemsByGroup);

    private static readonly CatalogDefinition<OreIndex> s_oreIndex = new(
        "mining/belt-ore-index",
        (catalog, _) => catalog.Definitions.BuildOreIndex()
    );

    internal int[] PreparedOreTypes() => GlobalDefinition(s_oreIndex).Types.ToArray();

    internal int[] PreparedOreSystems(int groupId) =>
        GlobalDefinition(s_oreIndex).SystemsByGroup.GetValueOrDefault(groupId)?.ToArray() ?? [];

    private OreIndex BuildOreIndex()
    {
        var runtime = Runtime ?? throw new InvalidOperationException("Mining projection requires a prepared catalog.");
        var source = CatalogData.Client.Asteroidcountbytypeidbeltid.Name;
        var items = Items;
        HashSet<int> types = [];
        Dictionary<int, HashSet<int>> systems = [];
        foreach (var (key, payload) in runtime.Sources.Records(source))
        {
            if (
                !int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int id)
                || runtime.Bodies.GetValueOrDefault(id) is not { GroupId: AsteroidDefinitions.BeltGroup } belt
            )
            {
                continue;
            }
            using var counts = payload.Read<JsonDocument>(source, key);
            foreach (var entry in counts.RootElement.EnumerateObject())
            {
                long count = entry.Value.ValueKind == JsonValueKind.String
                    ? long.Parse(entry.Value.GetString()!, CultureInfo.InvariantCulture)
                    : entry.Value.GetInt64();
                if (count <= 0 || !int.TryParse(entry.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int type))
                {
                    continue;
                }
                types.Add(type);
                if (!items.TryGetValue(type, out var item))
                {
                    continue;
                }
                if (!systems.TryGetValue(item.GroupId, out var group))
                {
                    systems.Add(item.GroupId, group = []);
                }
                group.Add(belt.SolarSystemId);
            }
        }
        return new(types.ToArray(), systems.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.ToArray()));
    }
}

public sealed partial class CatalogDbContext
{
    internal IReadOnlyList<CatalogCelestialDefinition> BeltAnchors(int systemId) =>
        writable
            ? CatalogProvider
                .CelestialRows(
                    Set<Celestial>()
                        .Where(body => body.SolarSystemId == systemId && body.GroupId == AsteroidDefinitions.BeltGroup)
                        .OrderBy(body => body.Id)
                )
                .ToArray()
            : Definitions.BeltAnchors(systemId);

    internal HashSet<int> MiningSystems() =>
        !writable && Definitions.RuntimePrepared ? Definitions.BeltSystems.ToHashSet() : ReadMiningSystems();

    private HashSet<int> ReadMiningSystems() =>
        Set<Celestial>()
            .Where(body => body.GroupId == AsteroidDefinitions.BeltGroup)
            .Select(body => body.SolarSystemId)
            .Distinct()
            .ToHashSet();

    // Read just the distinct populated type IDs. Belt layouts remain in the catalog.
    internal int[] PopulatedBeltOreTypes() =>
        !writable && Definitions.RuntimePrepared
            ? Definitions.PreparedOreTypes()
            : ReadPopulatedBeltOreTypes();

    private int[] ReadPopulatedBeltOreTypes() =>
        Database
            .SqlQuery<int>(
                $"""
                SELECT DISTINCT CAST(deposit.key AS INTEGER) AS Value
                FROM SourceRecord AS counts
                JOIN Celestial AS belt ON belt.Id=CAST(counts.Key AS INTEGER) AND belt.GroupId={AsteroidDefinitions.BeltGroup}
                JOIN json_each(counts.Data) AS deposit ON deposit.value>0
                WHERE counts.Dataset={CatalogData.Client.Asteroidcountbytypeidbeltid.Name}
                """
            )
            .ToArray();

    internal int[] BeltSystemsWithOreGroup(int oreGroup) =>
        !writable && Definitions.RuntimePrepared
            ? Definitions.PreparedOreSystems(oreGroup)
            : ReadBeltSystemsWithOreGroup(oreGroup);

    private int[] ReadBeltSystemsWithOreGroup(int oreGroup) =>
        Database
            .SqlQuery<int>(
                $"""
                SELECT DISTINCT belt.SolarSystemId AS Value
                FROM SourceRecord AS counts
                JOIN Celestial AS belt ON belt.Id=CAST(counts.Key AS INTEGER) AND belt.GroupId={AsteroidDefinitions.BeltGroup}
                JOIN json_each(counts.Data) AS deposit ON deposit.type='integer' AND deposit.value>0
                JOIN ItemType AS ore ON ore.Id=CAST(deposit.key AS INTEGER) AND ore.GroupId={oreGroup}
                WHERE counts.Dataset={CatalogData.Client.Asteroidcountbytypeidbeltid.Name}
                  AND deposit.key NOT GLOB '*[^0-9]*'
                """
            )
            .ToArray();
}
