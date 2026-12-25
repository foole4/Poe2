using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace POE2Radar.Core.Game;

public sealed partial class Poe2Live
{
    public sealed record BackpackItem(int X, int Y, int Width, int Height, string Name, string Rarity,
        int Stack, bool Identified, int? Level, int? Sockets, string Metadata);

    // One instance belongs to the serial API thread. Avoid repeating reads for multiple LAN clients.
    private readonly (long Time, object? Data)[] _dashboardCache = new (long, object?)[2];

    public object? ReadDashboard(bool inventory)
    {
        ref var cached = ref _dashboardCache[inventory ? 0 : 1];
        var now = Environment.TickCount64;
        if (cached.Time != 0 && now - cached.Time < 500) return cached.Data;
        if (!TryResolve(out var game, out var area, out var player)) return null;
        var name = PlayerName(player);
        object result;
        if (inventory)
        {
            var items = ReadBackpack(area, out var complete);
            result = new { name, items, complete };
        }
        else
        {
            var meta = ReadMetadata(player).Split('/');
            var characterClass = meta is ["Metadata", "Characters", var id, ..] ? id : null;
            var sheet = ReadSheet(game);
            var pos = PlayerGrid(player);
            result = new
            {
                name, characterClass, level = PlayerLevel(player), league = LeagueName(area),
                vitals = PlayerVitals(player), area = AreaName(area), code = AreaCode(area),
                areaLevel = AreaLevel(area), x = pos?.X, y = pos?.Y, sheet
            };
        }
        if (!TryResolve(out _, out var currentArea, out var currentPlayer) || currentArea != area || currentPlayer != player)
            return null;
        cached = (now, result);
        return result;
    }

    private bool DashboardVector(nint address, int stride, int limit, out StdVector v)
    {
        if (!_reader.TryReadStruct(address, out v) || v.First < 0x10000 || v.Last <= v.First || v.Last > v.End)
            return false;
        var bytes = v.Last - v.First;
        return bytes <= stride * limit && bytes % stride == 0;
    }

    private List<BackpackItem>? ReadBackpack(nint area, out bool complete)
    {
        complete = false;
        var server = Ptr(area + Poe2.AreaInstance.ServerDataPtr);
        if (server == 0 || !DashboardVector(server + Poe2.ServerData.PlayerServerDataVec, 8, 64, out var players)) return null;
        var data = Ptr(players.First);
        const int stride = Poe2.ServerData.InvArrayStride;
        if (data == 0 || !DashboardVector(data + Poe2.ServerData.PlayerInventoriesVec, stride, 512, out var bags)) return null;
        for (var row = bags.First; row < bags.Last; row += stride)
        {
            if (!_reader.TryReadStruct<int>(row + Poe2.ServerData.InvArrayId, out var id) || id != 1) continue;
            var bag = Ptr(row + Poe2.ServerData.InvArrayPtr);
            if (bag == 0 || !_reader.TryReadStruct<int>(bag + Poe2.Inventory.TotalBoxesX, out var w) || w != 12 ||
                !_reader.TryReadStruct<int>(bag + Poe2.Inventory.TotalBoxesY, out var h) || h != 5 ||
                !DashboardVector(bag + Poe2.Inventory.ItemListVec, 8, 60, out var slots) || slots.Last - slots.First != 480)
                return null;
            Span<nint> entries = stackalloc nint[60];
            if (_reader.TryReadBytes(slots.First, MemoryMarshal.AsBytes(entries)) != entries.Length * 8) return null;
            var items = new List<BackpackItem>();
            var seen = new HashSet<nint>();
            ulong occupied = 0;
            complete = true;
            foreach (var entry in entries)
            {
                if (entry == 0) continue;
                var item = Ptr(entry + Poe2.InventoryItem.Item);
                if (item == 0) { complete = false; continue; }
                if (!seen.Add(item)) continue;
                if (!_reader.TryReadStruct<int>(entry + Poe2.InventoryItem.SlotStartX, out var x) ||
                    !_reader.TryReadStruct<int>(entry + Poe2.InventoryItem.SlotStartY, out var y) ||
                    !_reader.TryReadStruct<int>(entry + Poe2.InventoryItem.SlotEndX, out var right) ||
                    !_reader.TryReadStruct<int>(entry + Poe2.InventoryItem.SlotEndY, out var bottom) ||
                    !ValidBackpackRect(x, y, right, bottom)) { complete = false; continue; }
                var metadata = ReadMetadata(item);
                if (!metadata.StartsWith("Metadata/Items/", StringComparison.Ordinal)) { complete = false; continue; }
                // A 60-bit occupancy map rejects conflicting reads while an item moves.
                ulong cells = 0;
                for (var j = y; j < bottom; j++)
                    for (var i = x; i < right; i++) cells |= 1UL << (12 * j + i);
                if ((occupied & cells) != 0) { complete = false; continue; }
                occupied |= cells;
                var (rarity, art, identified, title) = ReadIdentityFromItem(item);
                var stack = ResolveComponent(item, "Stack");
                var qty = stack != 0 && _reader.TryReadStruct<int>(stack + Poe2.StackComponent.Count, out var n) && n > 0 ? n : 1;
                var details = InspectItem(item, identified);
                items.Add(new(x, y, right - x, bottom - y, string.IsNullOrWhiteSpace(title) ? art ?? metadata.Split('/')[^1] : title,
                    rarity == Rarity.NonMonster ? "Unknown" : rarity.ToString(), qty, identified,
                    details?.ItemLevel, details?.SocketCount, metadata));
            }
            return items;
        }
        return null;
    }

    public static bool ValidBackpackRect(int x, int y, int right, int bottom) =>
        x >= 0 && y >= 0 && right > x && right <= 12 && bottom > y && bottom <= 5;

    // Only export recognized sheet fields. Never send arbitrary UI strings (chat, account, etc.).
    private static readonly Regex SheetField = new(
        @"^(Strength|Dexterity|Intelligence|Armour|Evasion Rating|Energy Shield|Fire Resistance|Cold Resistance|Lightning Resistance|Chaos Resistance|Movement Speed|Accuracy Rating|Block Chance|Chance to Block|Chance to Evade|Estimated Physical Damage Reduction|Life Regeneration per Second|Mana Regeneration per Second|Critical Hit Chance|Attack Speed|Cast Speed|Maximum Life|Maximum Mana|Spirit|Сила|Ловкость|Интеллект|Броня|Рейтинг уклонения|Энергетический щит|Сопротивление огню|Сопротивление холоду|Сопротивление молнии|Сопротивление хаосу|Скорость передвижения|Меткость|Шанс блока|Шанс уклониться|Скорость атаки|Скорость сотворения чар|Шанс критического удара|Максимум здоровья|Максимум маны|Дух)[:\s]+([+−-]?\d[\d ,.]*%?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static void CollectSheetField(Dictionary<string, string> fields, string label, string? value)
    {
        var match = SheetField.Match(label);
        if (!match.Success && value != null) match = SheetField.Match(label + " " + value);
        if (match.Success) fields.TryAdd(match.Groups[1].Value, match.Groups[2].Value);
        if (label is "Titan" or "Warbringer" or "Smith of Kitava" or "Deadeye" or "Pathfinder" or
            "Invoker" or "Acolyte of Chayula" or "Blood Mage" or "Infernalist" or "Lich" or
            "Stormweaver" or "Chronomancer" or "Witchhunter" or "Gemling Legionnaire" or
            "Tactician" or "Amazon" or "Ritualist" or "Shaman" or "Oracle" or "Disciple of Varashta" or
            "Титан" or "Вестник войны" or "Кузнец Китавы" or "Снайпер" or "Следопыт" or "Призыватель" or
            "Служитель Чаюлы" or "Маг крови" or "Инферналист" or "Лич" or "Ткач бурь" or "Хрономант" or
            "Охотник на ведьм" or "Легионер-самоцветчик" or "Тактик" or "Амазонка" or "Ритуалист" or "Шаман" or "Оракул")
            fields.TryAdd("Ascendancy", label);
    }

    private Dictionary<string, string> ReadSheet(nint game)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var root = Ptr(game + Poe2.InGameState.UiRoot);
        if (root == 0) return fields;
        var queue = new Queue<nint>();
        var seen = new HashSet<nint> { root };
        queue.Enqueue(root);
        var timer = Stopwatch.StartNew();
        while (queue.TryDequeue(out var parent) && timer.ElapsedMilliseconds < 150 && seen.Count < 5000)
        {
            if (!ChildSpan(parent, out var first, out var count) || count > 512) continue;
            string? previous = null;
            for (int i = 0; i < count; i++)
            {
                var child = Ptr(first + i * 8);
                if (child == 0 || !seen.Add(child) || Ptr(child + Poe2.UiElement.Self) != child || !IsVisible(child)) continue;
                queue.Enqueue(child);
                var text = ReadStdWString(child + Poe2.UiElement.Text).Trim();
                if (text.Length is 0 or > 80) continue;
                if (previous != null) CollectSheetField(fields, previous, text);
                CollectSheetField(fields, text, null);
                previous = text;
            }
        }
        return fields;
    }
}
