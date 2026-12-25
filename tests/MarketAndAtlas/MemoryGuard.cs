using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using POE2Radar.Core;
using POE2Radar.Core.Game;

// A review boundary for legacy reads, not a claim that their offsets are verified.
// Fingerprint syntax, not line numbers or call counts. Do not regenerate this list in CI.
internal static class MemoryGuard
{
    private static readonly HashSet<string> Readers = typeof(MemoryReader).GetMethods()
        .Where(m => m.DeclaringType == typeof(MemoryReader) && !m.IsSpecialName)
        .Select(m => m.Name).Concat(["Ptr", "SafePtr", "ReadStdWString", "ReadMetadata", "ResolveComponent",
            "ReadProcessMemory", "NtReadVirtualMemory", "TryRead", "Poe2", "MemoryReader"]).ToHashSet();

    private static string Fingerprint(string source, bool offsets)
    {
        var root = CSharpSyntaxTree.ParseText(source.ReplaceLineEndings("\n")).GetRoot();
        var scopes = new HashSet<SyntaxNode>();
        foreach (var token in root.DescendantTokens())
        {
            if (!Readers.Contains(token.ValueText)) continue;
            var member = token.Parent.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().FirstOrDefault();
            scopes.Add(member ?? root);
        }
        if (!offsets && scopes.Count == 0) return "";
        // Include constants shared by readers. A changed displacement outside the call matters too.
        var nodes = offsets ? [root] : scopes.Concat(root.DescendantNodes().OfType<FieldDeclarationSyntax>()
            .Where(f => f.Modifiers.Any(SyntaxKind.ConstKeyword))).Distinct().OrderBy(n => n.SpanStart).ToArray();
        var text = string.Join(" ", nodes.SelectMany(n => n.DescendantTokens()).Select(t => t.Text));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    public static void Run()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "POE2Radar.slnx"))) root = root.Parent;
        if (root == null) throw new InvalidOperationException("Run memory guard from the source checkout.");
        var folder = Path.Combine(root.FullName, "src");
        var actual = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(folder, file).Replace('\\', '/');
            if (name.Split('/').Any(s => s is "bin" or "obj")) continue;
            var hash = Fingerprint(File.ReadAllText(file), name.EndsWith("/Poe2Offsets.cs", StringComparison.Ordinal));
            if (hash != "") actual.Add(name, hash);
        }
        var manifest = Path.Combine(root.FullName, "tests", "MarketAndAtlas", "MemoryReads.tsv");
        var fields = RecoveryCatalog.Fields.ToDictionary(f => f.Field.ToString());
        var bound = new HashSet<string>();
        foreach (var line in File.ReadLines(manifest))
        {
            var parts = line.Split('\t');
            if (parts.Length != 3) throw new InvalidOperationException("Malformed memory manifest row.");
            if (!actual.Remove(parts[0], out var hash) || hash != parts[1])
                throw new InvalidOperationException($"Changed memory access: {parts[0]} ({hash}). Review dependencies and validation before updating MemoryReads.tsv.");
            foreach (var key in parts[2].Split(','))
                if (fields.ContainsKey(key)) bound.Add(key);
                else if (!RecoveryCatalog.Pending.ContainsKey(key))
                    throw new InvalidOperationException($"Unregistered dependency {key} in {parts[0]}.");
        }
        if (!bound.SetEquals(fields.Keys)) throw new InvalidOperationException("Registry contains unbound fields.");
        if (actual.Count != 0) throw new InvalidOperationException($"Unregistered memory reads: {string.Join(", ", actual.Keys)}");
        const string probe = "class Probe { void Read() { r.TryReadStruct<int>(p + 12, out var n); } }";
        if (Fingerprint(probe, false) == "" || Fingerprint(probe, false) == Fingerprint(probe.Replace("12", "16"), false))
            throw new InvalidOperationException("Raw read guard failed its mutation check.");
        Console.WriteLine("Memory access manifest verified.");
    }
}
