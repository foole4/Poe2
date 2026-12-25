using POE2Radar.Core.Game;
using static POE2Radar.Core.Game.RecoveryStatus;
using static POE2Radar.Core.Game.AreaField;

internal static class RecoveryChecks
{
    public static void Run()
    {
        int count = 0;
        void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException("Recovery: " + message);
            count++;
        }

        var fields = RecoveryCatalog.Fields;
        Check(fields.Select(f => f.Field).Order().SequenceEqual(Enum.GetValues<AreaField>()) &&
            fields.All(f => f.Accepts(f.Default) && f.DataType.Length > 0 && f.Validation.Length > 0),
            "complete field registry");
        var terrain = fields.Single(f => f.Field == TerrainMetadata);
        List<FieldResult> Scan(int shift = 0) => RecoveryCatalog.Sample(
            (f, off) => off == f.Default + (f.Min == f.Max ? 0 : shift), (_, _) => PASS);
        var original = RecoveryCatalog.Confirm(Scan(), Scan());
        var recovered = RecoveryCatalog.Confirm(Scan(8), Scan(8));
        Check(original != null && Scan().All(r => r.Status == PASS), "unchanged layout");
        Check(recovered != null && recovered.LocalPlayers == Poe2.AreaInstance.LocalPlayers &&
            recovered.TerrainMetadata == terrain.Default + 8 &&
            recovered.AwakeEntities == Poe2.AreaInstance.AwakeEntities + 8 &&
            Scan(8).Count(r => r.Status == RECOVERED) == 2, "unique relocated fields");
        Check(RecoveryCatalog.Decide(terrain, [], _ => PASS).Status == FAILED, "no match");
        Check(RecoveryCatalog.Decide(terrain, [terrain.Default, terrain.Default + 8],
            _ => throw new Exception("never select a tie")).Status == FAILED, "ambiguous including original");
        Check(RecoveryCatalog.Decide(terrain, [terrain.Default], _ => FAILED).Offset == null, "independent veto");
        Check(RecoveryCatalog.Decide(terrain, [terrain.Default], _ => NEEDS_SAMPLE).Status == NEEDS_SAMPLE,
            "insufficient evidence");
        Check(RecoveryCatalog.Decide(terrain, [terrain.Default + 1], _ => PASS).Status == FAILED, "alignment");
        Check(RecoveryCatalog.Confirm(Scan(), Scan(8)) == null, "different samples");
        Check(RecoveryCatalog.Confirm(Scan(), Scan().Skip(1).ToList()) == null, "incomplete sample");
        var blocked = RecoveryCatalog.Sample((f, _) => f.Field == LocalPlayers ? false : throw new Exception("dependency bypass"),
            (_, _) => PASS);
        Check(blocked[0].Status == FAILED && blocked.Skip(1).All(r => r.Status == NEEDS_SAMPLE && r.Offset == null),
            "dependencies fail closed");

        var folder = Directory.CreateTempSubdirectory("radar-profiles-").FullName;
        try
        {
            var client = Path.Combine(folder, "client");
            File.WriteAllText(client, "build 1");
            string hash = LayoutProfiles.ClientHash(client);
            var file = Path.Combine(folder, hash + ".json");
            Check(LayoutProfiles.Load(folder, hash, original) == null, "no prior profile");
            LayoutProfiles.Save(folder, hash, original);
            Check(LayoutProfiles.Load(folder, hash, original) == original, "roundtrip");
            Check(LayoutProfiles.Load(folder, hash, recovered) == null, "fresh evidence mandatory");
            File.WriteAllText(client, "build 2");
            string changed = LayoutProfiles.ClientHash(client);
            File.Copy(file, Path.Combine(folder, changed + ".json"));
            Check(LayoutProfiles.Load(folder, changed, original) == null, "changed client even with renamed profile");
            LayoutProfiles.Save(folder, hash, recovered);
            LayoutProfiles.Save(folder, hash, recovered);
            Check(LayoutProfiles.Load(folder, hash, original, backup: true) == original, "idempotent backup");
            ExpectRefusal(() => LayoutProfiles.Save(folder, hash, recovered, rollback: true));
            Check(LayoutProfiles.Load(folder, hash, recovered) == recovered, "refused rollback left current intact");
            var valid = File.ReadAllText(file);
            File.WriteAllText(file, valid.Replace(recovered.AwakeEntities.ToString(), original.AwakeEntities.ToString())
                .Replace(recovered.TerrainMetadata.ToString(), original.TerrainMetadata.ToString()));
            Check(LayoutProfiles.Load(folder, hash, original) == null, "corrupt but in-range offsets");
            foreach (string bad in new[] { "{", "null", "{}", valid.Replace("\"Schema\":1", "\"Schema\":2"),
                         valid.Replace("\"Schema\":1", "\"Schema\":1,\"Schema\":1"), valid[..^1] + ",\"Other\":0}" })
            {
                File.WriteAllText(file, bad);
                Check(LayoutProfiles.Load(folder, hash, recovered) == null, "invalid profile");
            }
            ExpectRefusal(() => LayoutProfiles.Save(folder, hash, recovered));
            LayoutProfiles.Save(folder, hash, original, rollback: true);
            Check(LayoutProfiles.Load(folder, hash, original) == original, "restore explicitly revalidated backup");
            File.WriteAllText(file + ".bak", "{");
            ExpectRefusal(() => LayoutProfiles.Save(folder, hash, original, rollback: true));
            Check(LayoutProfiles.Load(folder, hash, original) == original, "bad backup cannot replace current");
        }
        finally { Directory.Delete(folder, recursive: true); }

        Console.WriteLine($"Recovery: {count} checks passed.");
        void ExpectRefusal(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { count++; return; }
            throw new Exception("Unsafe profile operation accepted");
        }
    }
}
