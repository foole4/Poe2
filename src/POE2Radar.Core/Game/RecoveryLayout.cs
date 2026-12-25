using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace POE2Radar.Core.Game;

public enum RecoveryStatus { PASS, RECOVERED, NEEDS_SAMPLE, FAILED }
public enum AreaField { LocalPlayers, AwakeEntities, TerrainMetadata }

public sealed record FieldRule(AreaField Field, string DataType, int Default, int Min, int Max,
    AreaField? Requires, string Validation)
{
    public string Path => $"AreaInstance.{Field}";
    public bool Accepts(int value) => value >= Min && value <= Max && value % 8 == 0;
}

public sealed record FieldResult(AreaField Field, RecoveryStatus Status, int? Offset, string Detail);

// Only fields supported by this schema are persisted. No absolute addresses, PID or character data.
public sealed record AreaLayout
{
    public int LocalPlayers { get; }
    public int AwakeEntities { get; }
    public int TerrainMetadata { get; }

    [JsonConstructor]
    internal AreaLayout(int localPlayers, int awakeEntities, int terrainMetadata) =>
        (LocalPlayers, AwakeEntities, TerrainMetadata) = (localPlayers, awakeEntities, terrainMetadata);

    public int this[AreaField field] => field switch
    {
        AreaField.LocalPlayers => LocalPlayers,
        AreaField.AwakeEntities => AwakeEntities,
        AreaField.TerrainMetadata => TerrainMetadata,
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };
}

public static class RecoveryCatalog
{
    public static IReadOnlyList<FieldRule> Fields { get; } = Array.AsReadOnly<FieldRule>([
        new(AreaField.LocalPlayers, "StdVector<Entity*>", Poe2.AreaInstance.LocalPlayers,
            Poe2.AreaInstance.LocalPlayers, Poe2.AreaInstance.LocalPlayers, null, "unique character, Player and Render"),
        new(AreaField.AwakeEntities, "StdMap<uint,Entity*>", Poe2.AreaInstance.AwakeEntities,
            0x400, 0x1200, AreaField.LocalPlayers, "player key and address, independent entity IDs and metadata"),
        new(AreaField.TerrainMetadata, "Terrain", Poe2.AreaInstance.TerrainMetadata,
            0x700, 0x1400, AreaField.LocalPlayers, "packed grid, tile table, player on walkable cell")
    ]);

    // A dependency on these data is not evidence that the consuming feature works.
    public static IReadOnlyDictionary<string, string> Pending { get; } = new Dictionary<string, string>
    {
        ["Research probes"] = "diagnostic reads only, no automatic promotion",
        ["Bootstrap / chain"] = "AOB, GameState, InGameState, AreaInstance, InstanceSequence",
        ["Area / league"] = "AreaInfo, ServerData",
        ["Map / camera"] = "UiRoot, UiElement, Camera",
        ["Entities / POI / chests / shrines"] = "AwakeEntities, components, Positioned, MinimapIcon",
        ["Distant / Abyss"] = "AwakeEntities, SleepingEntities",
        ["Vitals / HP bars / auto-flask"] = "Life, Vital, Render, Camera",
        ["Navigation / campaign / rooms"] = "TerrainMetadata, TgtFile, Room, transitions",
        ["Atlas"] = "UiRoot, atlas graph, catalog, nodes",
        ["Expedition"] = "AwakeEntities, Animated, HUD, map info",
        ["Monolith / Runeforge"] = "RuneStation, UiElement, recipe rows",
        ["Pricing / loot / hover"] = "ServerData, WorldItem, RenderItem, UI labels",
        ["Item Inspection / gear"] = "Mods, Sockets, Base",
        ["Stash / vendor / inventory value"] = "UiRoot, ItemPanels, Stack",
        ["Inventory"] = "ServerData, Inventory, InventoryItem, item identity",
        ["Stats"] = "LocalPlayers, Player, Life, visible UI labels",
        ["Exchange"] = "CurrencyExchange, order entries",
        ["Ritual / rewards"] = "UiRoot, item slots, costs",
        ["Battlefield"] = "UiRoot, panel and slots",
        ["Sekhemas"] = "UiRoot, room graph, entities"
    };

    public static List<FieldResult> Sample(Func<FieldRule, int, bool> matches, Func<AreaField, int, RecoveryStatus> verify)
    {
        var results = new List<FieldResult>();
        foreach (var rule in Fields)
        {
            var ready = rule.Requires is not { } dependency || results.Any(r => r.Field == dependency && r.Offset != null);
            var offsets = Enumerable.Range(0, (rule.Max - rule.Min) / 8 + 1)
                .Select(i => rule.Min + i * 8).Where(offset => matches(rule, offset));
            results.Add(Decide(rule, ready ? offsets : null, offset => verify(rule.Field, offset)));
        }
        return results;
    }

    // A missing observation is distinct from a completed search with no valid result.
    public static FieldResult Decide(FieldRule rule, IEnumerable<int>? matches, Func<int, RecoveryStatus> verify)
    {
        FieldResult Stop(RecoveryStatus status, string reason) => new(rule.Field, status, null, reason);
        if (matches == null) return Stop(RecoveryStatus.NEEDS_SAMPLE, "missing prerequisite or sample");
        var candidates = matches.Distinct().Take(2).ToArray();
        if (candidates.Length != 1) return Stop(RecoveryStatus.FAILED, candidates.Length == 0 ? "no match" : "ambiguous");
        int offset = candidates[0];
        if (!rule.Accepts(offset)) return Stop(RecoveryStatus.FAILED, "outside registry bounds");
        var status = verify(offset);
        if (status != RecoveryStatus.PASS)
            return Stop(status == RecoveryStatus.NEEDS_SAMPLE ? status : RecoveryStatus.FAILED, rule.Validation);
        return new(rule.Field, offset == rule.Default ? RecoveryStatus.PASS : RecoveryStatus.RECOVERED, offset, rule.Validation);
    }

    public static AreaLayout? Confirm(IReadOnlyList<FieldResult> first, IReadOnlyList<FieldResult> second)
    {
        if (first.Count != Fields.Count || second.Count != Fields.Count) return null;
        var values = new Dictionary<AreaField, int>();
        foreach (var rule in Fields)
        {
            var a = first.FirstOrDefault(r => r.Field == rule.Field);
            var b = second.FirstOrDefault(r => r.Field == rule.Field);
            if (a?.Offset is not int value || b?.Offset != value || !rule.Accepts(value) ||
                a.Status != (value == rule.Default ? RecoveryStatus.PASS : RecoveryStatus.RECOVERED) ||
                b.Status != a.Status) return null;
            values.Add(rule.Field, value);
        }
        return new(values[AreaField.LocalPlayers], values[AreaField.AwakeEntities], values[AreaField.TerrainMetadata]);
    }
}

public static class LayoutProfiles
{
    private sealed record Profile(int Schema, string Client, AreaLayout Layout, string Checksum);

    // Accidental corruption only. Trust still comes from live validation.
    private static string Checksum(string hash, AreaLayout layout) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Schema = 1, Client = hash, Layout = layout })));

    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
    };

    public static string ClientHash(string exe)
    {
        using var stream = File.OpenRead(exe);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string PathFor(string folder, string hash)
    {
        if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigitUpper)) throw new ArgumentException("Invalid SHA-256.");
        return Path.Combine(folder, hash + ".json");
    }

    private static Profile? Read(string file, string hash)
    {
        try
        {
            using var input = File.OpenRead(file);
            if (input.Length is 0 or > 4096) return null;
            var p = JsonSerializer.Deserialize<Profile>(input, Options);
            return p is { Schema: 1, Layout: not null } && p.Client == hash && p.Checksum == Checksum(hash, p.Layout) &&
                RecoveryCatalog.Fields.All(f => f.Accepts(p.Layout[f.Field])) ? p : null;
        }
        catch (JsonException) { return null; }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    // Never use file content as scan input. Even a well-formed backup must agree with fresh evidence.
    public static AreaLayout? Load(string folder, string hash, AreaLayout confirmed, bool backup = false)
    {
        var profile = Read(PathFor(folder, hash) + (backup ? ".bak" : ""), hash);
        return profile?.Layout == confirmed ? profile?.Layout : null;
    }

    public static void Save(string folder, string hash, AreaLayout confirmed, bool rollback = false)
    {
        var path = PathFor(folder, hash);
        if (RecoveryCatalog.Fields.Any(f => !f.Accepts(confirmed[f.Field])))
            throw new InvalidDataException("Invalid layout.");
        Directory.CreateDirectory(folder);
        var current = Read(path, hash);
        if (rollback && Load(folder, hash, confirmed, backup: true) == null)
            throw new InvalidDataException("Backup missing, incompatible or not confirmed.");
        if (current?.Layout == confirmed) return;
        if (!rollback && current == null && File.Exists(path))
            throw new InvalidDataException("Invalid profile. Inspect it or explicitly verify a backup.");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, new Profile(1, hash, confirmed, Checksum(hash, confirmed)), Options);
                output.Flush(true);
            }
            if (Read(temp, hash)?.Layout != confirmed) throw new InvalidDataException("Profile readback failed.");
            if (File.Exists(path)) File.Replace(temp, path, rollback ? null : path + ".bak");
            else File.Move(temp, path);
        }
        finally { File.Delete(temp); }
    }
}
