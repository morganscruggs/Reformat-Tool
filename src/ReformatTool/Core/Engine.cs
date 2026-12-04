using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ReformatTool.Core
{
    public enum ModuleStatus { Done, Partial, Empty, Failed }

    public sealed class ModuleResult
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public ModuleStatus Status { get; set; }
    }

    public sealed class BackupResult
    {
        public string Path { get; set; }
        public long Size { get; set; }
        public List<ModuleResult> Modules { get; set; }
    }

    public sealed class RestoreResult
    {
        public List<ModuleResult> Modules { get; set; }
        public string SafetyBackup { get; set; }
        public List<string> NextSteps { get; set; } = new List<string>();
    }

    public sealed class ManifestModule
    {
        public string Id { get; set; }
        public string Name { get; set; }
    }

    public sealed class BackupManifest
    {
        public DateTimeOffset? Created { get; set; }
        public string ComputerName { get; set; }
        public string Windows { get; set; }
        public string ToolVersion { get; set; }
        public List<ManifestModule> Modules { get; set; } = new List<ManifestModule>();
        public Dictionary<string, long> ModuleSizes { get; set; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class BackupOptions
    {
        /// <summary>Files the user picked for each module's manual step, by module Id.</summary>
        public IDictionary<string, List<string>> ManualFiles { get; set; } = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        public bool RunActions { get; set; } = true;

        public List<string> ManualFor(string id) =>
            ManualFiles != null && ManualFiles.TryGetValue(id, out var files) ? files : new List<string>();
    }

    /// <summary>What one module's backup will contain (worked out before writing, for sizes and progress).</summary>
    internal sealed class ModulePlan
    {
        public ModuleDefinition Module;
        public List<FolderPlan> Folders = new List<FolderPlan>();
        public List<string> ManualFiles = new List<string>();
        public long Bytes;

        public static ModulePlan Build(ModuleDefinition module, IEnumerable<string> manualFiles, Reporter log = null)
        {
            var plan = new ModulePlan { Module = module };
            foreach (var spec in module.Folders)
            {
                var folder = new FolderPlan { Spec = spec, Root = PathResolver.FindExistingFolder(spec.Paths) };
                if (folder.Root != null)
                {
                    folder.Entries = FileWalker.Walk(folder.Root, spec,
                        (path, ex) => log?.Log($"  Couldn't read {path}: {ex.Message}", LogLevel.Warn)).ToList();
                    folder.Bytes = folder.Entries.Where(e => !e.IsDirectory).Sum(e => e.Length);
                }
                plan.Folders.Add(folder);
                plan.Bytes += folder.Bytes;
            }
            if (module.Manual != null)
            {
                foreach (var file in manualFiles ?? Enumerable.Empty<string>())
                {
                    plan.ManualFiles.Add(file);
                    try { plan.Bytes += new FileInfo(file).Length; } catch { }
                }
            }
            return plan;
        }
    }

    internal sealed class FolderPlan
    {
        public FolderSpec Spec;
        public string Root;                       // null = not on this PC
        public List<WalkEntry> Entries = new List<WalkEntry>();
        public long Bytes;
    }

    /// <summary>Turns bytes copied into progress-bar updates (a few per second at most).</summary>
    internal sealed class ByteProgress
    {
        private readonly Reporter _log;
        private readonly long _total;
        private readonly double _from, _to;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private long _done;
        private long _lastReport = -1000;

        public ByteProgress(Reporter log, long total, double from, double to)
        {
            _log = log; _total = total; _from = from; _to = to;
        }

        public string Status { get; set; } = "";

        public void Add(long bytes)
        {
            _done += bytes;
            if (_clock.ElapsedMilliseconds - _lastReport >= 200) Report();
        }

        public void Report()
        {
            _lastReport = _clock.ElapsedMilliseconds;
            double fraction = _total > 0 ? Math.Min(1.0, (double)_done / _total) : 0;
            var text = _total > 0 ? $"{Status} ({Format.Size(_done)} of {Format.Size(_total)})" : Status;
            _log.Progress(_from + (_to - _from) * fraction, text);
        }
    }

    /// <summary>
    /// Backs up and restores modules. A backup zip looks like this:
    ///
    ///   manifest.json                     what's inside, when and where it was made
    ///   backup-log.txt                    the log of the backup run
    ///   &lt;Id&gt;/Files/&lt;Name&gt;/...           each folder in the module
    ///   &lt;Id&gt;/Registry/NN-Key.reg          exported registry keys
    ///   &lt;Id&gt;/Registry/values.json         individual registry values
    ///   &lt;Id&gt;/Manual/...                   files the user picked (exports from apps)
    ///   &lt;Id&gt;/Generated/...                files made by actions (key details, app lists)
    /// </summary>
    public sealed class ReformatEngine
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        /// <summary>Already-compressed formats: storing them as-is is much faster and barely bigger.</summary>
        private static readonly HashSet<string> PreCompressed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".rar", ".7z", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".cab", ".msi", ".jar", ".apk", ".nupkg",
            ".jpg", ".jpeg", ".png", ".gif", ".webp", ".heic", ".avif", ".mp3", ".m4a", ".aac", ".ogg", ".opus",
            ".flac", ".mp4", ".m4v", ".mkv", ".mov", ".avi", ".webm", ".wmv", ".pck", ".ress", ".pak", ".vpk",
            ".docx", ".xlsx", ".pptx", ".woff", ".woff2",
        };

        private readonly Reporter _log;

        public ReformatEngine(Reporter log) { _log = log; }

        public static string Version
        {
            get
            {
                var v = typeof(ReformatEngine).Assembly.GetName().Version;
                return $"{v.Major}.{v.Minor}.{v.Build}";
            }
        }

        /// <summary>True when at least one thing the module would back up exists on this PC.</summary>
        public static bool IsPresent(ModuleDefinition module)
        {
            if (module.Folders.Any(f => PathResolver.FindExistingFolder(f.Paths) != null)) return true;
            if (module.RegistryKeys.Any(SafeKeyExists)) return true;
            if (module.RegistryValues.Any(v => SafeKeyExists(v.Key))) return true;
            if (module.DetectPaths.Count > 0 && PathResolver.AnyExists(module.DetectPaths)) return true;
            return module.Actions.Any(ModuleActions.HasBackup);
        }

        /// <summary>How many bytes of files a backup of this module would include.</summary>
        public static long EstimateSize(ModuleDefinition module, IEnumerable<string> manualFiles) =>
            ModulePlan.Build(module, manualFiles).Bytes;

        private static bool SafeKeyExists(string path)
        {
            try { return RegistryTools.KeyExists(path); } catch { return false; }
        }

        private static ModuleStatus StatusFrom(int ok, int bad)
        {
            if (ok == 0 && bad == 0) return ModuleStatus.Empty;
            if (ok == 0) return ModuleStatus.Failed;
            return bad > 0 ? ModuleStatus.Partial : ModuleStatus.Done;
        }

        private static string NormalizeEntry(string name) => name.Replace('\\', '/');

        private static string TopFolder(string entryName)
        {
            var name = NormalizeEntry(entryName);
            int slash = name.IndexOf('/');
            return slash < 0 ? "" : name.Substring(0, slash);
        }

        private void LogFailures(List<string> failures)
        {
            if (failures.Count == 0) return;
            _log.Log($"  {failures.Count} file(s) couldn't be read or written (probably in use) and were skipped:", LogLevel.Warn);
            foreach (var f in failures.Take(5)) _log.Log("    " + f, LogLevel.Warn);
            if (failures.Count > 5) _log.Log($"    ...and {failures.Count - 5} more", LogLevel.Warn);
        }

        // =====================================================================
        //  Backup
        // =====================================================================

        public BackupResult Backup(IList<ModuleDefinition> modules, string destination, BackupOptions options = null,
                                   double progressFrom = 0, double progressTo = 100, bool allowEmpty = false)
        {
            options = options ?? new BackupOptions();
            _log.SetRange(progressFrom, progressTo);
            destination = System.IO.Path.GetFullPath(destination);
            var partial = destination + ".partial";
            var staging = FileTools.NewTempFolder();
            var results = new List<ModuleResult>();
            bool finished = false;
            try
            {
                _log.Progress(0, "Working out what to back up...");
                var plans = modules.Select(m => ModulePlan.Build(m, options.ManualFor(m.Id), _log)).ToList();
                var progress = new ByteProgress(_log, plans.Sum(p => p.Bytes), 2, 95);

                Directory.CreateDirectory(staging);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination));
                if (File.Exists(partial)) File.Delete(partial);

                using (var zip = ZipFile.Open(partial, ZipArchiveMode.Create))
                {
                    foreach (var plan in plans)
                    {
                        var module = plan.Module;
                        progress.Status = $"Backing up {module.Name}...";
                        progress.Report();
                        _log.Log(module.Name, LogLevel.Step);
                        var status = BackupModule(plan, zip, staging, options, progress);
                        switch (status)
                        {
                            case ModuleStatus.Done: _log.Log("  Backed up", LogLevel.Success); break;
                            case ModuleStatus.Partial: _log.Log("  Backed up, but some items had problems (see above)", LogLevel.Warn); break;
                            case ModuleStatus.Empty: _log.Log("  Nothing found to back up", LogLevel.Warn); break;
                            case ModuleStatus.Failed: _log.Log("  Backup failed", LogLevel.Error); break;
                        }
                        results.Add(new ModuleResult { Id = module.Id, Name = module.Name, Status = status });
                    }

                    var saved = results.Where(r => r.Status == ModuleStatus.Done || r.Status == ModuleStatus.Partial).ToList();
                    if (saved.Count == 0)
                    {
                        if (allowEmpty) { _log.Log("Nothing to back up.", LogLevel.Warn); return null; }
                        throw new InvalidOperationException("Nothing was backed up, so no zip was created.");
                    }

                    _log.Progress(96, "Finishing the zip...");
                    var manifest = new JsonObject
                    {
                        { "Tool", "Reformat Tool" },
                        { "ToolVersion", Version },
                        { "Created", DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture) },
                        { "ComputerName", Environment.MachineName },
                        { "UserName", Environment.UserName },
                        { "Windows", SystemInfo.OsDescription() },
                        { "Modules", saved.Select(r => new JsonObject { { "Id", r.Id }, { "Name", r.Name }, { "Status", r.Status.ToString() } }).ToList() },
                    };
                    AddText(zip, "manifest.json", Json.Write(manifest));
                    AddText(zip, "backup-log.txt", string.Join(Environment.NewLine, _log.Lines));
                }

                if (File.Exists(destination)) File.Delete(destination);
                File.Move(partial, destination);
                finished = true;

                var size = new FileInfo(destination).Length;
                _log.Progress(100, "Backup complete");
                _log.Log($"Backup saved: {destination} ({Format.Size(size)})", LogLevel.Success);
                return new BackupResult { Path = destination, Size = size, Modules = results };
            }
            finally
            {
                FileTools.DeleteFolder(staging);
                if (!finished) { try { if (File.Exists(partial)) File.Delete(partial); } catch { } }
                _log.SetRange(0, 100);
            }
        }

        private ModuleStatus BackupModule(ModulePlan plan, ZipArchive zip, string stagingRoot, BackupOptions options, ByteProgress progress)
        {
            var module = plan.Module;
            var moduleStage = System.IO.Path.Combine(stagingRoot, module.Id);
            int ok = 0, bad = 0;

            // Folders: streamed straight from disk into the zip
            foreach (var folder in plan.Folders)
            {
                if (folder.Root == null)
                {
                    _log.Log($"  Not on this PC, skipped: {folder.Spec.Name} ({string.Join(" or ", folder.Spec.Paths)})", LogLevel.Warn);
                    continue;
                }
                int files = 0;
                var failures = new List<string>();
                foreach (var entry in folder.Entries)
                {
                    var name = $"{module.Id}/Files/{folder.Spec.Name}/{entry.RelativePath.Replace('\\', '/')}";
                    if (entry.IsDirectory) { zip.CreateEntry(name + "/"); continue; }
                    try { AddFile(zip, entry.FullPath, name, entry.LastWriteTime, progress); files++; }
                    catch (Exception ex) { failures.Add($"{entry.RelativePath} ({ex.Message})"); }
                }
                _log.Log($"  {folder.Spec.Name}: {files:N0} files, {Format.Size(folder.Bytes)}");
                LogFailures(failures);
                if (files > 0 || failures.Count == 0) ok++;
                if (failures.Count > 0) bad++;
            }

            // Registry keys and values
            var registryStage = System.IO.Path.Combine(moduleStage, "Registry");
            int index = 0;
            foreach (var keyPath in module.RegistryKeys)
            {
                index++;
                if (!SafeKeyExists(keyPath))
                {
                    _log.Log($"  Registry key not on this PC, skipped: {keyPath}", LogLevel.Warn);
                    continue;
                }
                Directory.CreateDirectory(registryStage);
                var leaf = Regex.Replace(keyPath.TrimEnd('\\').Split('\\').Last(), @"[^A-Za-z0-9_.-]", "_");
                var fileName = $"{index:D2}-{leaf}.reg";
                var file = System.IO.Path.Combine(registryStage, fileName);
                try
                {
                    RegistryTools.Export(keyPath, file);
                    AddFile(zip, file, $"{module.Id}/Registry/{fileName}", DateTime.Now, null);
                    _log.Log($"  Registry: {keyPath}");
                    ok++;
                }
                catch (Exception ex)
                {
                    _log.Log($"  {ex.Message}", LogLevel.Error);
                    bad++;
                }
            }

            var records = new List<object>();
            foreach (var spec in module.RegistryValues)
            {
                foreach (var name in spec.Names)
                {
                    try
                    {
                        var record = RegistryTools.ReadValue(spec.Key, name);
                        if (record != null) records.Add(record);
                    }
                    catch (Exception ex) { _log.Log($"  Couldn't read {name}: {ex.Message}", LogLevel.Warn); }
                }
            }
            if (records.Count > 0)
            {
                AddText(zip, $"{module.Id}/Registry/values.json", Json.Write(records));
                _log.Log($"  {records.Count} individual settings");
                ok++;
            }

            // Files the user exported by hand
            if (module.Manual != null)
            {
                if (plan.ManualFiles.Count == 0) _log.Log("  No exported file was picked, so the manual part was skipped", LogLevel.Warn);
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in plan.ManualFiles)
                {
                    if (!File.Exists(file)) { _log.Log($"  Picked file is missing: {file}", LogLevel.Error); bad++; continue; }
                    var name = UniqueName(System.IO.Path.GetFileName(file), used);
                    try
                    {
                        AddFile(zip, file, $"{module.Id}/Manual/{name}", File.GetLastWriteTime(file), progress);
                        _log.Log($"  Included {name}");
                        ok++;
                    }
                    catch (Exception ex) { _log.Log($"  Couldn't read {file}: {ex.Message}", LogLevel.Error); bad++; }
                }
            }

            // Actions that generate files (key details, app lists, ...)
            if (options.RunActions)
            {
                var generated = System.IO.Path.Combine(moduleStage, "Generated");
                foreach (var action in module.Actions.Where(ModuleActions.HasBackup))
                {
                    Directory.CreateDirectory(generated);
                    try
                    {
                        ModuleActions.RunBackup(action, new ActionContext { Module = module, Log = _log, Folder = generated });
                        ok++;
                    }
                    catch (Exception ex)
                    {
                        _log.Log($"  {action} failed: {ex.Message}", LogLevel.Error);
                        bad++;
                    }
                }
                if (Directory.Exists(generated))
                    foreach (var file in Directory.GetFiles(generated))
                        AddFile(zip, file, $"{module.Id}/Generated/{System.IO.Path.GetFileName(file)}", DateTime.Now, null);
            }

            return StatusFrom(ok, bad);
        }

        private static string UniqueName(string name, HashSet<string> used)
        {
            var candidate = name;
            for (int i = 2; !used.Add(candidate); i++)
                candidate = System.IO.Path.GetFileNameWithoutExtension(name) + $" ({i})" + System.IO.Path.GetExtension(name);
            return candidate;
        }

        private static CompressionLevel LevelFor(string path, long length)
        {
            if (PreCompressed.Contains(System.IO.Path.GetExtension(path))) return CompressionLevel.NoCompression;
            return length > 64L * 1024 * 1024 ? CompressionLevel.Fastest : CompressionLevel.Optimal;
        }

        private static DateTime ClampZipTime(DateTime time)
        {
            if (time.Year < 1981) return new DateTime(1981, 1, 1);
            if (time.Year > 2106) return new DateTime(2106, 1, 1);
            return time;
        }

        private static void AddFile(ZipArchive zip, string source, string entryName, DateTime lastWrite, ByteProgress progress)
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan))
            {
                var entry = zip.CreateEntry(entryName, LevelFor(source, input.Length));
                entry.LastWriteTime = ClampZipTime(lastWrite);
                using (var output = entry.Open())
                {
                    var buffer = new byte[1 << 20];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        output.Write(buffer, 0, read);
                        progress?.Add(read);
                    }
                }
            }
        }

        private static void AddText(ZipArchive zip, string entryName, string text)
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using (var writer = new StreamWriter(entry.Open(), Utf8NoBom)) writer.Write(text);
        }

        // =====================================================================
        //  Restore
        // =====================================================================

        public static BackupManifest ReadManifest(string backupFile)
        {
            ZipArchive zip;
            try { zip = ZipFile.OpenRead(backupFile); }
            catch (Exception ex) { throw new InvalidDataException("Couldn't open that file as a zip: " + ex.Message); }

            using (zip)
            {
                var entry = zip.GetEntry("manifest.json")
                            ?? throw new InvalidDataException("This zip isn't a Reformat Tool backup (it has no manifest.json).");
                string text;
                using (var reader = new StreamReader(entry.Open())) text = reader.ReadToEnd();

                var d = JsonRead.Object(Json.Parse(text), "manifest.json");
                var manifest = new BackupManifest
                {
                    ComputerName = d.Str("ComputerName"),
                    Windows = d.Str("Windows"),
                    ToolVersion = d.Str("ToolVersion"),
                };
                if (DateTimeOffset.TryParse(d.Str("Created"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var created))
                    manifest.Created = created;
                foreach (var item in d.List("Modules"))
                {
                    var m = JsonRead.Object(item, "A manifest module");
                    manifest.Modules.Add(new ManifestModule { Id = m.Str("Id"), Name = m.Str("Name") });
                }
                foreach (var group in zip.Entries.GroupBy(e => TopFolder(e.FullName), StringComparer.OrdinalIgnoreCase))
                    manifest.ModuleSizes[group.Key] = group.Sum(e => e.Length);
                return manifest;
            }
        }

        public RestoreResult Restore(IList<ModuleDefinition> modules, string backupFile, string safetyBackupPath,
                                     ICollection<string> restartIds, string logFile)
        {
            var results = new List<ModuleResult>();
            var nextSteps = new List<string>();
            BackupResult safety = null;
            var temp = FileTools.NewTempFolder();
            try
            {
                double start = 0;
                var protect = modules.Where(m => m.OverwritesSettings).ToList();
                if (!string.IsNullOrEmpty(safetyBackupPath) && protect.Count > 0)
                {
                    _log.Log("Safety backup of your current settings", LogLevel.Step);
                    try { safety = Backup(protect, safetyBackupPath, new BackupOptions { RunActions = false }, 0, 30, allowEmpty: true); }
                    catch (Exception ex) { throw new InvalidOperationException("The safety backup failed, so nothing was restored. " + ex.Message, ex); }
                    start = 30;
                }
                _log.SetRange(start, 100);

                using (var zip = ZipFile.OpenRead(backupFile))
                {
                    var byModule = zip.Entries
                        .GroupBy(e => TopFolder(e.FullName), StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
                    long total = modules.Sum(m => byModule.TryGetValue(m.Id, out var list) ? list.Sum(e => e.Length) : 0);
                    var progress = new ByteProgress(_log, total, 2, 92);

                    foreach (var module in modules)
                    {
                        progress.Status = $"Restoring {module.Name}...";
                        progress.Report();
                        _log.Log(module.Name, LogLevel.Step);
                        var entries = byModule.TryGetValue(module.Id, out var found) ? found : new List<ZipArchiveEntry>();
                        var status = RestoreModule(module, entries, temp, progress, nextSteps);
                        switch (status)
                        {
                            case ModuleStatus.Done: _log.Log("  Restored", LogLevel.Success); break;
                            case ModuleStatus.Partial: _log.Log("  Restored, but some items had problems (see above)", LogLevel.Warn); break;
                            case ModuleStatus.Failed: _log.Log("  Restore failed", LogLevel.Error); break;
                        }
                        results.Add(new ModuleResult { Id = module.Id, Name = module.Name, Status = status });
                    }
                }

                var toStart = modules.Where(m => restartIds != null && restartIds.Contains(m.Id) && m.Restart.Count > 0).ToList();
                if (toStart.Count > 0)
                {
                    _log.Progress(95, "Starting apps again...");
                    _log.Log("Starting apps again", LogLevel.Step);
                    foreach (var module in toStart) ProcessTools.StartApp(module, _log);
                }

                if (nextSteps.Count > 0)
                {
                    _log.Log("Next steps", LogLevel.Step);
                    foreach (var step in nextSteps) _log.Log("  - " + step);
                }
                _log.Progress(100, "Restore complete");
                _log.Log("Restore finished.", LogLevel.Success);
                return new RestoreResult { Modules = results, SafetyBackup = safety?.Path, NextSteps = nextSteps };
            }
            finally
            {
                FileTools.DeleteFolder(temp);
                _log.SetRange(0, 100);
                if (!string.IsNullOrEmpty(logFile))
                {
                    try
                    {
                        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(logFile));
                        File.WriteAllLines(logFile, _log.Lines, Utf8NoBom);
                    }
                    catch { }
                }
            }
        }

        private ModuleStatus RestoreModule(ModuleDefinition module, List<ZipArchiveEntry> entries, string tempRoot,
                                           ByteProgress progress, List<string> nextSteps)
        {
            if (entries.Count == 0)
            {
                _log.Log("  Not in this backup, skipped", LogLevel.Warn);
                return ModuleStatus.Empty;
            }
            int ok = 0, bad = 0;
            var prefix = module.Id + "/";
            var restoredFolder = System.IO.Path.Combine(AppPaths.RestoredFolder, Format.SafeFileName(module.Name));
            var moduleTemp = System.IO.Path.Combine(tempRoot, module.Id);
            var items = entries.Select(e => new { Entry = e, Rest = NormalizeEntry(e.FullName).Substring(prefix.Length) }).ToList();

            // 1. Folders: straight to where they belong (or to the restored folder)
            foreach (var group in items.Where(x => x.Rest.StartsWith("Files/", StringComparison.Ordinal))
                                       .GroupBy(x => x.Rest.Substring(6).Split('/')[0], StringComparer.OrdinalIgnoreCase))
            {
                var folderName = group.Key;
                var spec = module.Folders.FirstOrDefault(f => string.Equals(f.Name, folderName, StringComparison.OrdinalIgnoreCase));
                string target = null;
                if (!module.RestoreToFolder && spec != null)
                {
                    target = PathResolver.ForRestore(spec.Paths);
                    if (target == null)
                    {
                        target = System.IO.Path.Combine(restoredFolder, folderName);
                        _log.Log($"  Couldn't work out where {folderName} goes on this PC (is it installed?), so it went to {target}", LogLevel.Warn);
                        nextSteps.Add($"{module.Name}: copy {target} to the right place once the app or game is installed.");
                    }
                }
                target = target ?? System.IO.Path.Combine(restoredFolder, folderName);

                var root = System.IO.Path.GetFullPath(target).TrimEnd('\\') + "\\";
                int files = 0;
                var failures = new List<string>();
                foreach (var x in group)
                {
                    var relative = x.Rest.Substring(6 + folderName.Length).TrimStart('/');
                    if (relative.Length == 0) continue;
                    var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, relative.Replace('/', '\\')));
                    if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;   // never write outside the target
                    try
                    {
                        if (relative.EndsWith("/")) { Directory.CreateDirectory(path); continue; }
                        ExtractEntry(x.Entry, path, progress);
                        files++;
                    }
                    catch (Exception ex) { failures.Add($"{relative} ({ex.Message})"); }
                }
                _log.Log($"  {folderName}: {files:N0} files restored to {target}");
                LogFailures(failures);
                if (files > 0 || failures.Count == 0) ok++;
                if (failures.Count > 0) bad++;
            }
            if (module.RestoreToFolder && ok > 0 && string.IsNullOrEmpty(module.RestoreNote))
                nextSteps.Add($"{module.Name}: your files are in {restoredFolder}");

            // 2. Everything else (registry exports, picked files, generated files) to a temp folder
            var tempRootFull = System.IO.Path.GetFullPath(moduleTemp).TrimEnd('\\') + "\\";
            foreach (var x in items)
            {
                if (x.Rest.Length == 0 || x.Rest.EndsWith("/") || x.Rest.StartsWith("Files/", StringComparison.Ordinal)) continue;
                var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(tempRootFull, x.Rest.Replace('/', '\\')));
                if (!path.StartsWith(tempRootFull, StringComparison.OrdinalIgnoreCase)) continue;
                ExtractEntry(x.Entry, path, progress);
            }

            // 3. Registry
            var registryFolder = System.IO.Path.Combine(moduleTemp, "Registry");
            if (Directory.Exists(registryFolder))
            {
                foreach (var regFile in Directory.GetFiles(registryFolder, "*.reg").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        RegistryTools.Import(regFile);
                        _log.Log("  Registry imported: " + Regex.Replace(System.IO.Path.GetFileNameWithoutExtension(regFile), @"^\d+-", ""));
                        ok++;
                    }
                    catch (Exception ex)
                    {
                        _log.Log($"  {ex.Message}", LogLevel.Error);
                        bad++;
                    }
                }

                var valuesFile = System.IO.Path.Combine(registryFolder, "values.json");
                if (File.Exists(valuesFile))
                {
                    var records = (Json.Parse(File.ReadAllText(valuesFile)) as System.Collections.IEnumerable)?.Cast<object>().ToList()
                                  ?? new List<object>();
                    int applied = 0;
                    foreach (var item in records)
                    {
                        Dictionary<string, object> record = null;
                        try
                        {
                            record = JsonRead.Object(item, "A registry value");
                            RegistryTools.WriteValue(record);
                            applied++;
                        }
                        catch (Exception ex)
                        {
                            var name = record?.Str("Name") ?? "?";
                            _log.Log($"  Windows blocked \"{name}\" ({ex.Message}). Change that one in Settings yourself.", LogLevel.Warn);
                        }
                    }
                    _log.Log($"  {applied} of {records.Count} individual settings restored");
                    if (applied > 0) ok++;
                }
            }

            // 4. Files the user exported by hand go back to them, with what to do next
            var manualFolder = System.IO.Path.Combine(moduleTemp, "Manual");
            if (Directory.Exists(manualFolder))
            {
                Directory.CreateDirectory(restoredFolder);
                var names = new List<string>();
                foreach (var file in Directory.GetFiles(manualFolder))
                {
                    File.Copy(file, System.IO.Path.Combine(restoredFolder, System.IO.Path.GetFileName(file)), true);
                    names.Add(System.IO.Path.GetFileName(file));
                }
                _log.Log($"  {names.Count} exported file(s) put in {restoredFolder}");
                nextSteps.Add($"{module.Name}: {module.Manual?.RestoreInstructions ?? "Import these files by hand."} File(s): {restoredFolder}");
                ok++;
            }

            // 5. Actions: first the ones that restore generated data, then follow-ups (e.g. restart Explorer)
            var generated = System.IO.Path.Combine(moduleTemp, "Generated");
            var context = new ActionContext { Module = module, Log = _log, Folder = generated, RestoredFolder = restoredFolder, NextSteps = nextSteps };
            if (Directory.Exists(generated))
            {
                foreach (var action in module.Actions.Where(a => ModuleActions.HasBackup(a) && ModuleActions.HasRestore(a)))
                {
                    try { ModuleActions.RunRestore(action, context); ok++; }
                    catch (Exception ex) { _log.Log($"  {action} failed: {ex.Message}", LogLevel.Error); bad++; }
                }
            }
            if (ok > 0)
            {
                foreach (var action in module.Actions.Where(a => !ModuleActions.HasBackup(a)))
                {
                    try { ModuleActions.RunRestore(action, context); }
                    catch (Exception ex) { _log.Log($"  {action} failed: {ex.Message}", LogLevel.Warn); }
                }
                if (!string.IsNullOrEmpty(module.RestoreNote))
                    nextSteps.Add($"{module.Name}: {module.RestoreNote.Replace("{RestoredFolder}", restoredFolder)}");
            }

            return StatusFrom(ok, bad);
        }

        private static void ExtractEntry(ZipArchiveEntry entry, string path, ByteProgress progress)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            if (File.Exists(path))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
                    File.SetAttributes(path, FileAttributes.Normal);
            }
            using (var input = entry.Open())
            using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                var buffer = new byte[1 << 20];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    output.Write(buffer, 0, read);
                    progress?.Add(read);
                }
            }
            try { File.SetLastWriteTime(path, entry.LastWriteTime.LocalDateTime); } catch { }
            if (string.Equals(System.IO.Path.GetFileName(path), "desktop.ini", StringComparison.OrdinalIgnoreCase))
                File.SetAttributes(path, FileAttributes.Hidden | FileAttributes.System);
        }
    }
}
