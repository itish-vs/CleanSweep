# CleanSweep 1.2.0

Windows x64 WPF utility, .NET 10. Cleans contents of selected temporary/cache folders, retaining selected root folders. Same nine default locations and default enabled states as original `localsetting.json`; Prefetch remains unchecked. Custom folders, selection persistence, confirmation, cancellation and cleanup report retained. No telemetry, background services or scheduled cleanup. Folder cleanup retains its original non-elevated behaviour. Version 1.2.0 adds separate, opt-in icon repair and memory operations.

## System maintenance (new in 1.2.0)

* **Rebuild icon cache:** runs only from a non-elevated main app, confirms first, verifies the desktop shell is Windows Explorer in the current session and owned by the current user, stops that process only, deletes the legacy `IconCache.db` and top-level `iconcache*.db` files under the current user's Explorer cache, then attempts to restore the shell even on failure. Thumbnail files, folders and unrelated files are not targeted. Directory/file handle checks from the cleanup engine reject linked paths. Windows may restart Explorer early or keep files locked; partial failures are reported. Desktop/taskbar and Explorer windows can disappear; finish file transfers first. If the shell fails to return, press Ctrl+Shift+Esc, select Run new task and enter `explorer.exe`. Do not repeatedly rebuild healthy caches.
* **Clear RAM (admin):** requests a system-wide working set trim through the Windows native memory-list command. This reduces residency, not allocation/commit or actual memory leaks. Apps remain running, but may reload pages and stutter.
* **Empty standby list (admin):** separately requests standby cache purge. Standby pages are already counted as available RAM, so the available-memory figure may barely change. Do not use routine purges, especially during gaming. Cache reloading may increase disk I/O.
* **Live RAM:** usable physical total, used (total minus available), available (includes standby), standby size if supported, usage bar, plus signed before/after available, standby and free/zeroed changes after a successful operation. Deltas measure observed system change across the operation (including UAC approval and concurrent workloads); they are not causal or guaranteed savings. GiB and MiB use binary units. Standby/free counts use the native memory-list query and are omitted when unavailable.
* **Privileges:** only the two memory commands request UAC. The same executable starts a short-lived helper with a fixed argument, enables `SeProfileSingleProcessPrivilege`, checks the NTSTATUS and exits without opening the main UI or loading settings. No third-party tools, downloaded executables, arbitrary elevated commands or persistent services. The NT memory-list interface is undocumented and may change; unsupported operations report failure. Run only from a trusted executable and location.
* **Responsiveness:** maintenance runs off the WPF dispatcher, only one maintenance/folder-cleanup operation at a time per window. Existing cleanup remains limited to two file workers. Memory readings use a lightweight background snapshot every three seconds with overlap prevention, paused during maintenance; no per-process polling, forced GC, or continuous optimisation. No benchmark claims are made.

<img width="926" height="843" alt="image" src="https://github.com/user-attachments/assets/63faa0e5-b19d-4b98-8eaf-87d687049890" />


References: [GlobalMemoryStatusEx](https://learn.microsoft.com/windows/win32/api/sysinfoapi/nf-sysinfoapi-globalmemorystatusex), [Windows working sets](https://learn.microsoft.com/windows/win32/memory/working-set), [NT memory list layout](https://ntdoc.m417z.com/system_memory_list_information).

[![Architecture diagram of itish-vs/cleansweep](https://gitdiagram.com/itish-vs/cleansweep/diagram.png)](https://gitdiagram.com/itish-vs/cleansweep?utm_source=readme&utm_medium=picture)

## Build on Windows

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Open PowerShell in the extracted project directory.

Double-click `Build-CleanSweep.cmd` for the standard unsigned build (requires .NET 10 SDK and PowerShell policy allowing local scripts). It calls the existing build script and preserves existing published settings. Alternatively run:

Publish unsigned (one command):

```powershell
dotnet publish .\CleanSweep.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\publish\win-x64
```

Recommended build with a free local development Authenticode signature:

```powershell
.\Build-Windows.ps1 -SignLocal
```

The build script stages the output, checks that it contains the two expected files, optionally signs the final EXE and publishes it to `publish\win-x64`. It preserves an existing output `localsetting.json` so rebuilding does not reset the user's configuration. Use a new output directory or move existing old build artifacts out of the publish directory if upgrading an older build. If script execution is blocked by your policy, review both scripts and follow your organisation's PowerShell execution policy. The raw `dotnet publish` command does not invoke signing or preserve an existing output configuration in all cases.

Expected clean output:

```
publish\win-x64\CleanSweep.exe
publish\win-x64\localsetting.json
```

The EXE includes .NET runtime and embedded icon. No separate runtime installation needed. Keep `localsetting.json` beside the EXE in a writable directory. JSON remains externally editable, and the original default values are unchanged. Paths are expanded to absolute paths on first launch if settings can be saved. Missing/malformed settings disable cleanup rather than replacing or silently ignoring the configuration. Restore the supplied JSON or repair the existing file, then restart. Back up custom settings before changes. Do not run multiple instances that edit the same settings file simultaneously; last writer wins.

## Signing

`-SignLocal` creates or reuses a SHA-256/RSA 3072 local code-signing certificate in the Windows current-user personal certificate store. Private key is non-exportable. No trust-store modifications, elevation, SmartScreen exclusions, Defender changes or certificate secrets are included. The output displays the actual Authenticode status; self-signed certificates normally remain untrusted on other PCs. The signature may also report an untrusted status on the build PC until its trust is explicitly established by the owner. Signing is performed after single-file publishing. Do not edit/rebundle the EXE after signing.

Inspect signature and hash:

```powershell
Get-AuthenticodeSignature .\publish\win-x64\CleanSweep.exe | Format-List
Get-FileHash .\publish\win-x64\CleanSweep.exe -Algorithm SHA256
```

For an existing trusted code-signing certificate with an accessible private key:

```powershell
.\Build-Windows.ps1 -CertificateThumbprint 'YOUR_CERTIFICATE_THUMBPRINT' -TimestampServer 'YOUR_CA_TIMESTAMP_URL'
```

Use your real certificate thumbprint and your certificate authority's supported timestamp endpoint; timestamping is optional for local testing. Hardware token/provider policies may require the issuer's own SignTool workflow. Azure Artifact Signing is a separate production signing service requiring account and identity validation. Even publicly trusted signatures do not guarantee that SmartScreen prompts never occur. See Microsoft's [code signing options](https://learn.microsoft.com/windows/apps/package-and-deploy/code-signing-options) and [SmartScreen reputation guidance](https://learn.microsoft.com/windows/apps/package-and-deploy/smartscreen-reputation). No public certificate was supplied and no binary was signed in this package.

## Safety and performance changes

* Root protection now checks ancestor junctions, canonical paths, protected-tree parents and the application installation folder. Alias paths that cannot safely be verified may be skipped or blocked. Use ordinary absolute real paths. Directory guards open ancestors without delete sharing during scan and each deletion batch; item handles recheck type and reparse attributes before deleting the opened object. Windows sharing/permission checks remain enforced. File and directory reparse points are skipped; no recursive deletion call is used in production.
* Read-only items use extended Windows deletion disposition without clearing shared hard-link attributes. Older/unsupported file systems may fail to delete such items; failures are reported. The intended targets are the same, except newly blocked unsafe or unverifiable paths. No cleanup engine can guarantee protection against every hostile concurrent filesystem change (e.g. an ordinary new file at a scanned name before deletion, remapped drive or unusual filesystem behavior). Review selected folders and close unnecessary apps before cleaning.
* Scan uses directory enumeration metadata instead of a separate attributes call for each entry. Plan retains filenames and shared parent paths. It remains O(number of items) in memory to preserve scan-before-delete and exact planned counts. Massive scans can still consume memory.
* Up to two file workers process batches of at most 128 files sharing a parent; directory removal runs child-first, sequentially, without grouping/sorting. Work is off the WPF dispatcher. Latest-only UI updates are coalesced at 150 ms. Folder list virtualizes and recycles rows. More workers are not necessarily faster for disk-bound deletion; stronger safety checks add filesystem calls, so actual CPU, memory and elapsed-time changes require Windows benchmarking.
* Settings writes use unique temporary files and atomic replacement; malformed configuration handled without silently overwriting it. Longer cleanup reports are scrollable and selectable. Dark Fluent WPF theme, slate/teal palette, Segoe UI and multi-resolution icon.

## Windows smoke tests

Run in the extracted source directory on Windows, preferably on a local NTFS drive:

```powershell
dotnet run --project .\Tests\CleanSweep.SmokeTests.csproj -c Release
```

Creates a uniquely named disposable temp fixture. Checks drive-root and ancestor-junction rejection, nested selection deduplication, ordinary/read-only/locked files, directory/link preservation and cancellation. Requires permission to create a directory junction in the fixture. Additional tests cover exact icon cache selection, locked-file retry, unrelated file preservation, live RAM snapshot invariants and signed delta arithmetic. No real cache folders are cleaned and no memory purge or Explorer restart is performed by tests. Manually verify startup, theme/contrast, add/remove folder, selection persistence, cancellation during deletion, report, and both signed/unsigned publish paths. Test with disposable data before using on actual cache folders.

## Validation status

Source reviewed and XML/JSON/icon structure checked in Linux. No .NET SDK, Windows WPF runtime or Windows certificate store was available; Windows compile, runtime, tests, signature and measured performance are not verified. This revision is based on the supplied 1.1.0 source archive. The public GitHub repository was viewable, but a Git checkout was unavailable; no commit was pushed or remote source merged. No external package dependency was added. Manually verify all three maintenance buttons, UAC acceptance and cancellation, partial icon-cache failures, the shell restart, RAM values compared with Task Manager, and responsiveness during a large cleanup on Windows.
