namespace POE2Radar.Core.Game;

public sealed partial class Poe2Live
{
    // Research owns discovery. These bounded, single-candidate reads never modify live offset caches.
    public bool MatchesField(FieldRule rule, nint area, nint player, int offset)
    {
        if (!rule.Accepts(offset)) return false;
        return rule.Field switch
        {
            AreaField.LocalPlayers => offset == Poe2.AreaInstance.LocalPlayers && ResolveLocalPlayer(area) == player,
            AreaField.TerrainMetadata => MatchesTerrain(area + offset),
            AreaField.AwakeEntities => _reader.TryReadStruct<uint>(player + Poe2.Entity.Id, out var id)
                && id is > 0 and < Poe2.EntityList.VisualIdThreshold && MapContainsPlayer(area + offset, id, player),
            _ => false
        };
    }

    public RecoveryStatus VerifyField(AreaField field, nint area, nint player, int offset)
    {
        switch (field)
        {
            case AreaField.LocalPlayers:
                if (!_reader.TryReadStruct<StdVector>(area + offset, out var v) || v.Last - v.First != 8 ||
                    Ptr(v.First) != player || string.IsNullOrWhiteSpace(PlayerName(player)) || PlayerLevel(player) is < 1 or > 100)
                    return RecoveryStatus.FAILED;
                return PlayerGrid(player) is { } grid && float.IsFinite(grid.X) && float.IsFinite(grid.Y) &&
                    grid.X >= 0 && grid.Y >= 0 ? RecoveryStatus.PASS : RecoveryStatus.FAILED;
            case AreaField.AwakeEntities:
                return CheckOtherEntities(area + offset, player);
            case AreaField.TerrainMetadata:
                return CheckPlayerTile(area + offset, player);
            default:
                return RecoveryStatus.FAILED;
        }
    }

    private RecoveryStatus CheckPlayerTile(nint terrain, nint player)
    {
        if (!TryTileTable(terrain, out var table) || PlayerGrid(player) is not { } pos ||
            !float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || pos.X < 0 || pos.Y < 0 ||
            pos.X >= table.Width * Poe2.Terrain.TileGridCells || pos.Y >= table.Height * Poe2.Terrain.TileGridCells)
            return RecoveryStatus.FAILED;
        int x = (int)pos.X, y = (int)pos.Y;
        int stride = (table.Width * Poe2.Terrain.TileGridCells + 1) / 2;
        var start = Ptr(terrain + Poe2.Terrain.GridWalkableData);
        if (start == 0 || !_reader.TryReadStruct<byte>(start + y * stride + x / 2, out var cell))
            return RecoveryStatus.FAILED;
        if (((cell >> (4 * (x % 2))) & 15) == 0) return RecoveryStatus.NEEDS_SAMPLE;
        int index = (y / Poe2.Terrain.TileGridCells) * table.Width + x / Poe2.Terrain.TileGridCells;
        var file = Ptr(table.First + index * Poe2.TileStructureSize + Poe2.TileStructure.TgtFilePtr);
        if (file == 0) return RecoveryStatus.NEEDS_SAMPLE;
        var path = ReadStdWString(file + Poe2.TgtFileStruct.TgtPath);
        return path.StartsWith("Metadata/Terrain/", StringComparison.OrdinalIgnoreCase) &&
            path.EndsWith(".tdt", StringComparison.OrdinalIgnoreCase) && TryTileTable(terrain, out var after) && after == table
            ? RecoveryStatus.PASS : RecoveryStatus.FAILED;
    }

    // Independent breadth-first walk, not the binary lookup used in MapContainsPlayer.
    private RecoveryStatus CheckOtherEntities(nint map, nint player)
    {
        var head = Ptr(map);
        var queue = new Queue<nint>();
        queue.Enqueue(Ptr(head + Poe2.StdMapNode.Parent));
        var visited = new HashSet<nint>();
        var others = new HashSet<uint>();
        while (queue.TryDequeue(out var node) && visited.Count < 128)
        {
            if (node == head) continue;
            if (node == 0 || !visited.Add(node) ||
                !_reader.TryReadStruct<uint>(node + Poe2.StdMapNode.KeyId, out var key)) return RecoveryStatus.FAILED;
            queue.Enqueue(Ptr(node + Poe2.StdMapNode.Left));
            queue.Enqueue(Ptr(node + Poe2.StdMapNode.Right));
            var entity = Ptr(node + Poe2.StdMapNode.ValueEntityPtr);
            if (key >= Poe2.EntityList.VisualIdThreshold || entity == player) continue;
            if (entity == 0 || !_reader.TryReadStruct<uint>(entity + Poe2.Entity.Id, out var actual) ||
                actual != key || !ReadMetadata(entity).StartsWith("Metadata/", StringComparison.Ordinal))
                return RecoveryStatus.FAILED;
            if (others.Add(key) && others.Count >= 2) return RecoveryStatus.PASS;
        }
        return RecoveryStatus.NEEDS_SAMPLE;
    }
}
