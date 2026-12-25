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
        if (inventory && cached.Time != 0 && now - cached.Time < 500) return cached.Data;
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
            var sheet = ReadSheet(game, name);
            var characterClass = ResolveStatsClass(ReadMetadata(player), sheet);
            var level = TakeSheetLevel(sheet);
            var pos = PlayerGrid(player);
            result = new
            {
                name, characterClass, level, league = LeagueName(area),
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
        if (match.Success)
        {
            fields.TryAdd(match.Groups[1].Value, match.Groups[2].Value);
            return;
        }

        // Read only known values. The UI walk also visits chat, other players and skill trees.
        var parts = label.Split(':', 2, StringSplitOptions.TrimEntries);
        var key = parts[0].ToLowerInvariant() switch
        {
            "class" or "класс" => "Class",
            "ascendancy" or "ascendancy class" or "возвышение" or "восхождение" or "класс восхождения" => "Ascendancy",
            _ => null
        };
        if (key == null)
        {
            if (value == null)
            {
                var header = SheetLevel.Match(label);
                var title = header.Success ? header.Groups["title"].Value.Trim() : label;
                if (header.Success && (title.Length == 0 || StatsClasses.Any(c =>
                    c.Names.Contains(title, StringComparer.OrdinalIgnoreCase) ||
                    c.Ascendancies.Contains(title, StringComparer.OrdinalIgnoreCase))))
                {
                    var level = header.Groups["level"].Value;
                    if (!fields.TryAdd("Level", level) && fields["Level"] != level) fields["Level"] = "";
                }
                foreach (var entry in StatsClasses)
                {
                    var known = entry.Ascendancies.FirstOrDefault(n => n.Equals(title, StringComparison.OrdinalIgnoreCase));
                    if (known == null) continue;
                    if (!fields.TryAdd("Ascendancy", known) && fields["Ascendancy"] != known)
                        fields["Ascendancy"] = "";
                    break;
                }
            }
            return;
        }
        var text = parts.Length == 2 && parts[1].Length > 0 ? parts[1] : value?.Trim();
        if (string.IsNullOrEmpty(text)) return;
        foreach (var entry in StatsClasses)
        {
            var names = key == "Class" ? entry.Names : entry.Ascendancies;
            var known = names.FirstOrDefault(n => n.Equals(text, StringComparison.OrdinalIgnoreCase));
            if (known == null) continue;
            if (!fields.TryAdd(key, known) && fields[key] != known) fields[key] = ""; // conflicting labels
            return;
        }
    }

    // Attribute groups are shared (notably Dex and Int). Never derive an ascendancy from a group.
    private static readonly (string Group, string[] Names, string[] Ascendancies)[] StatsClasses =
    [
        ("DexInt", ["Monk", "Монах"], ["Invoker", "Acolyte of Chayula", "Martial Artist", "Призыватель", "Пробудитель", "Служитель Чаюлы", "Послушник Чаюлы"]),
        ("Str", ["Warrior", "Воин"], ["Titan", "Warbringer", "Smith of Kitava", "Титан", "Вестник войны", "Кузнец Китавы"]),
        ("StrDex", ["Mercenary", "Наёмник", "Наемник"], ["Witchhunter", "Gemling Legionnaire", "Tactician", "Охотник на ведьм", "Легионер-самоцветчик", "Тактик"]),
        ("StrInt", ["Druid", "Друид"], ["Shaman", "Oracle", "Шаман", "Оракул"]),
        ("Dex", ["Ranger", "Охотница"], ["Deadeye", "Pathfinder", "Снайпер", "Следопыт"]),
        ("Dex", ["Huntress", "Амазонка"], ["Amazon", "Ritualist", "Амазонка", "Ритуалист"]),
        ("Int", ["Witch", "Ведьма"], ["Blood Mage", "Infernalist", "Lich", "Маг крови", "Инферналист", "Лич"]),
        ("Int", ["Sorceress", "Чародейка"], ["Stormweaver", "Chronomancer", "Disciple of Varashta", "Ткач бурь", "Хрономант", "Ученица Варашты"])
    ];

    public static string? ResolveStatsClass(string metadata, Dictionary<string, string> sheet)
    {
        sheet.Remove("LabeledTitle", out var labeled);
        sheet.Remove("Class", out var visible);
        sheet.Remove("Ascendancy", out var ascendancy);
        var parts = metadata.Split('/');
        if (parts is not ["Metadata", "Characters", var group, ..]) return null;
        var candidates = StatsClasses.Where(c => c.Group.Equals(group, StringComparison.OrdinalIgnoreCase) ||
            c.Names.Contains(group, StringComparer.OrdinalIgnoreCase)).ToArray();
        var variant = parts.Length > 3 ? parts[3] : null;
        var named = candidates.Where(c => c.Names.Contains(variant, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (named.Length == 1) candidates = named;
        if (!string.IsNullOrEmpty(visible))
            candidates = candidates.Where(c => c.Names.Contains(visible)).ToArray();
        if (visible == "") return null;
        if (labeled != null && ascendancy != null && !labeled.Equals(ascendancy, StringComparison.OrdinalIgnoreCase))
            ascendancy = "";
        if (ascendancy == null && !string.IsNullOrEmpty(labeled) && candidates.Length == 1 &&
            !StatsClasses.Any(c => c.Names.Concat(c.Ascendancies).Contains(labeled, StringComparer.OrdinalIgnoreCase)))
            sheet["Ascendancy"] = labeled;
        if (!string.IsNullOrEmpty(ascendancy))
        {
            var owner = candidates.Where(c => c.Ascendancies.Contains(ascendancy)).ToArray();
            if (owner.Length == 1)
            {
                sheet["Ascendancy"] = ascendancy;
                return visible ?? owner[0].Names[char.IsAscii(ascendancy[0]) ? 0 : 1];
            }
        }
        return candidates.Length == 1 ? visible ?? candidates[0].Names[0] : null;
    }

    private static readonly Regex SheetLevel = new(
        @"^(?:(?<title>.+?)[\s,:·-]+)?(?:Level|Уровень)\s*:?\s*(?<level>[1-9]\d?|100)(?:[\s,:·-]+(?<title>.+))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TitleWords = new(
        @"^\p{L}+[\p{L}’\x27-]*(?: [\p{L}’\x27-]+){0,4}$", RegexOptions.CultureInvariant);

    // Accept new localized names only from a labeled row in the player's own level panel.
    public static void CollectStatsLabel(Dictionary<string, string> panel, string label, string? value)
    {
        var parts = label.Split(':', 2, StringSplitOptions.TrimEntries);
        if (parts[0].ToLowerInvariant() is not ("ascendancy" or "ascendancy class" or "восхождение" or "возвышение" or "класс восхождения")) return;
        var text = parts.Length == 2 && parts[1].Length > 0 ? parts[1] : value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 48 || !TitleWords.IsMatch(text) ||
            text.ToLowerInvariant() is "unknown" or "none" or "нет" or "неизвестно" or "не определено") return;
        if (!panel.TryAdd("LabeledTitle", text) && !panel["LabeledTitle"].Equals(text, StringComparison.OrdinalIgnoreCase))
            panel["LabeledTitle"] = "";
    }

    public static int? TakeSheetLevel(Dictionary<string, string> fields) =>
        fields.Remove("Level", out var raw) && int.TryParse(raw, out var n) && n is >= 1 and <= 100 ? n : null;

    public static void MergeStatsPanel(Dictionary<string, string> fields, Dictionary<string, string> panel)
    {
        var named = panel.ContainsKey("PlayerName");
        var hasStats = panel.Count(kv => kv.Key is not ("Class" or "Ascendancy" or "Level" or "PlayerName" or "LabeledTitle")) >= 2;
        if (!named && !hasStats) return;
        if (panel.TryGetValue("Level", out var level) && !fields.TryAdd("Level", level) && fields["Level"] != level)
            fields["Level"] = "";
        if (named && panel.TryGetValue("Level", out var rank) && rank.Length > 0 &&
            panel.TryGetValue("LabeledTitle", out var labeled))
        {
            if (!fields.TryAdd("LabeledTitle", labeled) && fields["LabeledTitle"] != labeled)
                fields["LabeledTitle"] = "";
        }
        if (panel.TryGetValue("Ascendancy", out var title))
        {
            if (title.Length == 0) fields["Ascendancy"] = "";
            else CollectSheetField(fields, "Ascendancy", title);
        }
    }

    private Dictionary<string, string> ReadSheet(nint game, string name)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var root = Ptr(game + Poe2.InGameState.UiRoot);
        if (root == 0) return fields;
        var panels = new List<Dictionary<string, string>>();
        var queue = new Queue<(nint Element, Dictionary<string, string>? Panel)>();
        var seen = new HashSet<nint> { root };
        queue.Enqueue((root, null));
        var timer = Stopwatch.StartNew();
        while (queue.TryDequeue(out var current) && timer.ElapsedMilliseconds < 150 && seen.Count < 5000)
        {
            var parent = current.Element;
            if (!ChildSpan(parent, out var first, out var count) || count > 512) continue;
            string? previous = null;
            for (int i = 0; i < count; i++)
            {
                var child = Ptr(first + i * 8);
                if (child == 0 || !seen.Add(child) || Ptr(child + Poe2.UiElement.Self) != child || !IsVisible(child)) { previous = null; continue; }
                var panel = current.Panel;
                if (panel == null)
                {
                    panel = new(StringComparer.OrdinalIgnoreCase);
                    panels.Add(panel);
                }
                queue.Enqueue((child, panel));
                var text = ReadStdWString(child + Poe2.UiElement.Text).Trim();
                if (text.Length is 0 or > 80) { previous = null; continue; }
                if (text.Equals(name, StringComparison.OrdinalIgnoreCase)) panel["PlayerName"] = "matched";
                if (previous != null && parent != root)
                {
                    CollectSheetField(fields, previous, text);
                    CollectSheetField(panel, previous, text);
                    CollectStatsLabel(panel, previous, text);
                    if (previous.TrimEnd(':').ToLowerInvariant() is "level" or "уровень")
                        CollectSheetField(panel, previous + " " + text, null);
                }
                // Bare titles need nearby sheet attributes. Explicit key/value labels stand on their own.
                CollectSheetField(fields, text, "");
                CollectSheetField(panel, text, null);
                CollectStatsLabel(panel, text, null);
                previous = text;
            }
        }
        foreach (var panel in panels) MergeStatsPanel(fields, panel);
        return fields;
    }
}
