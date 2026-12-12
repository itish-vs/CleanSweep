using CleanSweep.Services;
using System.Diagnostics;

if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows-only smoke tests.");
var service = new CleanupService();
string sandbox = Path.Combine(Path.GetTempPath(), "CleanSweep-test-" + Guid.NewGuid().ToString("N"));
string root = Path.Combine(sandbox, "clean");
string nested = Path.Combine(root, "nested");
string outside = Path.Combine(sandbox, "outside");
string locked = Path.Combine(root, "locked.txt");
string link = Path.Combine(root, "junction");
Directory.CreateDirectory(nested);
Directory.CreateDirectory(outside);
try
{
    File.WriteAllText(Path.Combine(nested, "file.txt"), "delete me");
    File.WriteAllText(Path.Combine(root, "readonly.txt"), "delete me");
    File.SetAttributes(Path.Combine(root, "readonly.txt"), FileAttributes.ReadOnly);
    File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep me");
    File.WriteAllText(locked, "locked");
    using (var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{outside}\"") { UseShellExecute = false, CreateNoWindow = true })!)
    {
        proc.WaitForExit();
        Require(proc.ExitCode == 0, "Could not create test junction.");
    }
    bool blocked = false;
    try { service.ValidateAndNormalizeRoots([Path.GetPathRoot(root)!]); }
    catch (InvalidOperationException) { blocked = true; }
    Require(blocked, "Drive root should be blocked.");
    string outsideChild = Path.Combine(outside, "child");
    Directory.CreateDirectory(outsideChild);
    blocked = false;
    try { service.ValidateAndNormalizeRoots([Path.Combine(link, "child")]); }
    catch (Exception ex) when (ex is IOException or InvalidOperationException) { blocked = true; }
    Require(blocked, "Ancestor junction should be blocked.");
    var roots = service.ValidateAndNormalizeRoots([root, nested]);
    Require(roots.Count == 1, "Nested selected root should be deduplicated.");
    var plan = service.Scan(roots, null, CancellationToken.None);
    Require(plan.Files.Count == 3 && plan.SkippedReparsePoints == 1, "Scan counts incorrect.");
    using (var stream = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        var result = await service.DeleteAsync(plan, null, CancellationToken.None);
        Require(result.DeletedFiles == 2 && result.DeletedDirectories == 1 && result.FailedItems == 1, "Cleanup result incorrect.");
    }
    Require(Directory.Exists(root) && File.Exists(locked) && Directory.Exists(link), "Root, locked file or junction was removed.");
    Require(File.Exists(Path.Combine(outside, "keep.txt")), "Outside target was modified.");
    using var cts = new CancellationTokenSource(); cts.Cancel();
    bool cancelled = false;
    try { service.Scan(roots, null, cts.Token); }
    catch (OperationCanceledException) { cancelled = true; }
    Require(cancelled, "Scan cancellation was ignored.");
    Console.WriteLine("PASS: protected roots, junctions, nested roots, ordinary/read-only/locked files, cancellation.");
    // Fixed icon cache selection: disposable paths only; no Explorer restart.
    string fakeLocal = Path.Combine(sandbox, "fake-local");
    string fakeExplorer = Path.Combine(fakeLocal, "Microsoft", "Windows", "Explorer");
    Directory.CreateDirectory(fakeExplorer);
    File.WriteAllText(Path.Combine(fakeLocal, "IconCache.db"), "cache");
    File.WriteAllText(Path.Combine(fakeExplorer, "iconcache_32.db"), "cache");
    File.WriteAllText(Path.Combine(fakeExplorer, "iconcache_256.db"), "cache");
    File.WriteAllText(Path.Combine(fakeExplorer, "thumbcache_32.db"), "keep");
    File.WriteAllText(Path.Combine(fakeExplorer, "iconcache_notes.txt"), "keep");
    File.WriteAllText(Path.Combine(fakeExplorer, "iconcache_locked.db"), "locked");
    using (var cacheLock = File.Open(Path.Combine(fakeExplorer, "iconcache_locked.db"), FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        var cacheResult = CleanupService.DeleteIconCacheFiles(fakeLocal);
        Require(cacheResult.Deleted == 3 && cacheResult.Failed == 1, "Icon cache selection or locked-file handling incorrect.");
        Require(File.Exists(Path.Combine(fakeExplorer, "thumbcache_32.db")) &&
            File.Exists(Path.Combine(fakeExplorer, "iconcache_notes.txt")) &&
            File.Exists(Path.Combine(fakeExplorer, "iconcache_locked.db")), "Unrelated/locked files were modified.");
    }
    Require(CleanupService.DeleteIconCacheFiles(fakeLocal).Deleted == 1, "Icon cache retry failed.");
    var snapshot = MemoryService.Read(includeLists: true);
    Require(snapshot.Total > 0 && snapshot.Available <= snapshot.Total && snapshot.Used + snapshot.Available == snapshot.Total,
        "Physical RAM snapshot invalid.");
    Require(MemorySnapshot.Delta(100, 75) == -25 && MemorySnapshot.Delta(75, 100) == 25,
        "Memory delta sign incorrect.");
    Console.WriteLine("PASS: icon cache allowlist, locked file retry, physical RAM snapshot and signed delta (no native memory purge).");
}
finally
{
    if (Directory.Exists(link)) Directory.Delete(link, false);
    // Only disposable fixture paths are removed, never real cleanup targets.
    string readOnly = Path.Combine(root, "readonly.txt");
    if (File.Exists(readOnly)) File.SetAttributes(readOnly, FileAttributes.Normal);
    Directory.Delete(sandbox, true);
}
static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
