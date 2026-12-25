using POE2Radar.Core;
using POE2Radar.Core.Game;
using static POE2Radar.Core.Game.RecoveryStatus;

namespace POE2Radar.Research;

internal static class ProfileRecovery
{
    private sealed record Zone(nint Slot, nint State, nint Area, nint Player, ulong Sequence);

    public static int Run(ProcessHandle process, MemoryReader reader, bool rollback)
    {
        Console.WriteLine("Area layout diagnostics only. Overlay launch disabled.");
        foreach (var (module, dependencies) in RecoveryCatalog.Pending)
            Console.WriteLine($"NEEDS_SAMPLE {module}: unsupported by profile v1 ({dependencies})");
        try
        {
            var hash = LayoutProfiles.ClientHash(process.ModulePath);
            Console.WriteLine($"Client SHA256 {hash}");
            var slots = AobScanner.FindGameStateSlots(process, reader);
            if (slots.Count == 0) return Stop(FAILED, "No GameState signature.");
            Zone? Resolve()
            {
                Zone? found = null;
                foreach (var slot in slots)
                {
                    var live = new Poe2Live(reader, slot);
                    if (!live.TryResolve(out var state, out var area, out var player)) continue;
                    if (found != null) throw new InvalidDataException("Ambiguous GameState slots.");
                    if (!reader.TryReadStruct<ulong>(area + Poe2.AreaInstance.InstanceSequence, out var seq))
                        throw new InvalidDataException("Unreadable instance sequence.");
                    found = new(slot, state, area, player, seq);
                }
                return found;
            }

            if (Resolve() is not { } zone) return Stop(NEEDS_SAMPLE, "Enter a stable zone; if loaded, run --recover.");
            List<FieldResult> Observe()
            {
                var live = new Poe2Live(reader, zone.Slot);
                return RecoveryCatalog.Sample(
                    (rule, offset) => live.MatchesField(rule, zone.Area, zone.Player, offset),
                    (field, offset) => live.VerifyField(field, zone.Area, zone.Player, offset));
            }

            var first = Observe();
            Thread.Sleep(250);
            if (Resolve() != zone) return Stop(NEEDS_SAMPLE, "Zone changed between observations.");
            var second = Observe();
            if (Resolve() != zone) return Stop(NEEDS_SAMPLE, "Zone changed during verification.");
            foreach (var (a, b) in first.Zip(second))
            {
                var status = a.Status == FAILED || b.Status == FAILED ? FAILED :
                    a.Offset == null || b.Offset == null ? NEEDS_SAMPLE : a.Offset == b.Offset ? a.Status : FAILED;
                Console.WriteLine($"{status} AreaInstance.{a.Field}: {Describe(a)} / {Describe(b)}");
            }
            var confirmed = RecoveryCatalog.Confirm(first, second);
            if (confirmed == null)
            {
                var missing = first.Concat(second).Any(r => r.Status == NEEDS_SAMPLE);
                var failed = first.Concat(second).Any(r => r.Status == FAILED) ||
                    first.Zip(second).Any(pair => pair.First.Offset.HasValue && pair.Second.Offset.HasValue &&
                        pair.First.Offset != pair.Second.Offset);
                return Stop(missing && !failed ? NEEDS_SAMPLE : FAILED, "No complete stable layout; profile unchanged.");
            }

            var folder = Path.Combine("publish", "1.0-candidate", "profiles");
            if (LayoutProfiles.ClientHash(process.ModulePath) != hash || Resolve() != zone)
                return Stop(FAILED, "Client or zone changed before commit.");
            var stored = LayoutProfiles.Load(folder, hash, confirmed, backup: rollback);
            if (rollback && stored == null) return Stop(FAILED, "No verified backup for this build and sample.");
            // Use a matching profile or a freshly confirmed layout, without legacy fallback.
            var loaded = stored ?? confirmed;
            var probe = new Poe2Live(reader, zone.Slot);
            foreach (var rule in RecoveryCatalog.Fields)
            {
                var offset = loaded[rule.Field];
                if (!probe.MatchesField(rule, zone.Area, zone.Player, offset))
                    return Stop(FAILED, $"Profile no longer matches {rule.Path}.");
                var status = probe.VerifyField(rule.Field, zone.Area, zone.Player, offset);
                if (status != PASS) return Stop(status, $"Unable to revalidate {rule.Path}.");
            }
            if (Resolve() != zone) return Stop(NEEDS_SAMPLE, "Zone changed before publication.");
            LayoutProfiles.Save(folder, hash, loaded, rollback);
            if (LayoutProfiles.Load(folder, hash, confirmed) == null) return Stop(FAILED, "Profile readback failed.");
            Console.WriteLine($"Verified area profile {(rollback ? "restored" : "saved")} in {folder}. No launch.");
            return 0;
        }
        catch (Exception ex) { return Stop(FAILED, ex.Message); }
    }

    private static string Describe(FieldResult r) => r.Offset is int value ? $"+0x{value:X}" : r.Detail;
    private static int Stop(RecoveryStatus status, string reason)
    {
        Console.WriteLine($"{status} {reason}");
        return status == NEEDS_SAMPLE ? 2 : 1;
    }
}
