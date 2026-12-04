using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace ReformatTool.Core
{
    /// <summary>Where backups, logs and settings are saved.</summary>
    public static class AppPaths
    {
        private static string _dataRoot;

        public static string ExeFolder => AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        public static string ExternalModulesFolder => Path.Combine(ExeFolder, "modules");
        public static string BackupsFolder => Path.Combine(DataRoot, "Backups");
        public static string LogsFolder => Path.Combine(DataRoot, "Logs");
        public static string SettingsFile => Path.Combine(DataRoot, "settings.json");

        /// <summary>Files a restore hands back to you (exports, lists, folders restored for picking through).</summary>
        public static string RestoredFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Reformat Tool - Restored");

        /// <summary>--data: put Backups and Logs in this folder instead.</summary>
        public static void UseDataRoot(string folder) => _dataRoot = Path.GetFullPath(folder).TrimEnd('\\');

        /// <summary>
        /// Next to the exe, unless that isn't writable (e.g. Program Files) or is a temp folder
        /// (e.g. the exe was opened straight from inside a zip) - then Documents\Reformat Tool.
        /// </summary>
        public static string DataRoot
        {
            get
            {
                if (_dataRoot != null) return _dataRoot;
                var exe = ExeFolder;
                var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\');
                bool inTemp = exe.StartsWith(temp, StringComparison.OrdinalIgnoreCase);
                _dataRoot = !inTemp && IsWritable(exe)
                    ? exe
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Reformat Tool");
                return _dataRoot;
            }
        }

        private static bool IsWritable(string folder)
        {
            try
            {
                var probe = Path.Combine(folder, ".write-test-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }
    }

    public static class Format
    {
        public static string Size(double bytes)
        {
            if (bytes >= 1L << 30) return (bytes / (1L << 30)).ToString("N1") + " GB";
            if (bytes >= 1 << 20) return (bytes / (1 << 20)).ToString("N0") + " MB";
            if (bytes >= 1 << 10) return (bytes / (1 << 10)).ToString("N0") + " KB";
            return ((long)bytes) + " bytes";
        }

        public static string Expand(string path)
        {
            var expanded = Environment.ExpandEnvironmentVariables(path ?? "");
            return Regex.IsMatch(expanded, @"^[A-Za-z]:\\$") ? expanded : expanded.TrimEnd('\\');
        }

        public static string SafeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        }
    }

    /// <summary>Runs command-line tools (reg, winget) hidden.</summary>
    public static class NativeTools
    {
        public static string SystemTool(string exe) => Path.Combine(Environment.SystemDirectory, exe);

        /// <summary>Quotes one argument the way the Windows C runtime parses it.</summary>
        public static string QuoteArg(string arg)
        {
            if (arg.Length == 0) return "\"\"";
            if (arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
            var sb = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"') { sb.Append('\\', backslashes * 2 + 1).Append('"'); }
                else { sb.Append('\\', backslashes).Append(c); }
                backslashes = 0;
            }
            sb.Append('\\', backslashes * 2).Append('"');
            return sb.ToString();
        }

        public static (int ExitCode, string Output) Run(string fileName, params string[] args) =>
            RunWithTimeout(fileName, -1, args);

        public static (int ExitCode, string Output) RunWithTimeout(string fileName, int timeoutMs, params string[] args)
        {
            var psi = new ProcessStartInfo(fileName, string.Join(" ", args.Select(QuoteArg)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            using (var process = Process.Start(psi))
            {
                process.StandardInput.Close();   // never wait for input
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(timeoutMs))
                {
                    try { process.Kill(); } catch { }
                    throw new TimeoutException($"{Path.GetFileName(fileName)} took too long and was stopped.");
                }
                process.WaitForExit();
                return (process.ExitCode, (stdout.Result + stderr.Result).Trim());
            }
        }
    }

    public static class FileTools
    {
        public static string NewTempFolder() =>
            Path.Combine(Path.GetTempPath(), "RT-" + Guid.NewGuid().ToString("N").Substring(0, 8));

        public static void DeleteFolder(string folder)
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
            try { Directory.Delete(folder, true); return; } catch { }
            try
            {
                foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories))
                    file.Attributes = FileAttributes.Normal;
                Directory.Delete(folder, true);
                return;
            }
            catch { }
            try { NativeTools.Run(NativeTools.SystemTool("cmd.exe"), "/c", "rd", "/s", "/q", @"\\?\" + folder); } catch { }
        }
    }

    public static class RegistryTools
    {
        public static (RegistryHive Hive, string SubKey, string Normalized) Resolve(string path)
        {
            var normalized = Regex.Replace((path ?? "").Trim(), @"^(\w+):", "$1");
            int slash = normalized.IndexOf('\\');
            var hiveName = (slash < 0 ? normalized : normalized.Substring(0, slash)).ToUpperInvariant();
            var subKey = slash < 0 ? "" : normalized.Substring(slash + 1);
            switch (hiveName)
            {
                case "HKCU":
                case "HKEY_CURRENT_USER":
                    return (RegistryHive.CurrentUser, subKey, @"HKCU\" + subKey);
                case "HKLM":
                case "HKEY_LOCAL_MACHINE":
                    return (RegistryHive.LocalMachine, subKey, @"HKLM\" + subKey);
                default:
                    throw new FormatException($"unsupported registry location \"{path}\" (use HKCU\\... or HKLM\\...).");
            }
        }

        private static RegistryKey OpenBase(RegistryHive hive) => RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);

        public static bool KeyExists(string path)
        {
            var r = Resolve(path);
            using (var root = OpenBase(r.Hive))
            using (var key = root.OpenSubKey(r.SubKey))
                return key != null;
        }

        public static void Export(string path, string file)
        {
            var r = Resolve(path);
            var result = NativeTools.Run(NativeTools.SystemTool("reg.exe"), "export", r.Normalized, file, "/y");
            if (result.ExitCode != 0) throw new IOException($"Couldn't export {path}. {result.Output}");
        }

        public static void Import(string file)
        {
            var result = NativeTools.Run(NativeTools.SystemTool("reg.exe"), "import", file);
            if (result.ExitCode != 0) throw new IOException($"Couldn't import {Path.GetFileName(file)}. {result.Output}");
        }

        /// <summary>Reads one value as a JSON-friendly record, or null if it doesn't exist.</summary>
        public static JsonObject ReadValue(string keyPath, string name)
        {
            var r = Resolve(keyPath);
            using (var root = OpenBase(r.Hive))
            using (var key = root.OpenSubKey(r.SubKey))
            {
                if (key == null || !key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase)) return null;
                var kind = key.GetValueKind(name);
                var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (value is byte[] bytes) value = Convert.ToBase64String(bytes);
                return new JsonObject { { "Key", keyPath }, { "Name", name }, { "Kind", kind.ToString() }, { "Value", value } };
            }
        }

        public static void WriteValue(Dictionary<string, object> record)
        {
            var keyPath = record.Str("Key");
            var name = record.Str("Name") ?? "";
            var kind = (RegistryValueKind)Enum.Parse(typeof(RegistryValueKind), record.Str("Kind"), true);
            record.TryGetValue("Value", out var raw);

            object value;
            switch (kind)
            {
                case RegistryValueKind.Binary:
                case RegistryValueKind.None:
                    value = Convert.FromBase64String(Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "");
                    break;
                case RegistryValueKind.DWord:
                    value = unchecked((int)Convert.ToInt64(raw, CultureInfo.InvariantCulture));
                    break;
                case RegistryValueKind.QWord:
                    value = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
                    break;
                case RegistryValueKind.MultiString:
                    value = raw is System.Collections.IEnumerable list && !(raw is string)
                        ? list.Cast<object>().Select(x => Convert.ToString(x, CultureInfo.InvariantCulture) ?? "").ToArray()
                        : new[] { Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "" };
                    break;
                default:
                    value = Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "";
                    break;
            }

            var r = Resolve(keyPath);
            using (var root = OpenBase(r.Hive))
            using (var key = root.CreateSubKey(r.SubKey))
                key.SetValue(name, value, kind);
        }
    }

    public static class ProcessTools
    {
        /// <summary>Running processes whose names match any of the patterns (wildcards allowed).</summary>
        public static List<Process> Find(IEnumerable<string> patterns)
        {
            var regexes = patterns.Where(p => !string.IsNullOrWhiteSpace(p)).Select(FileWalker.Wildcard).ToList();
            if (regexes.Count == 0) return new List<Process>();
            return Process.GetProcesses().Where(p =>
            {
                try { return regexes.Any(r => r.IsMatch(p.ProcessName)); }
                catch { return false; }
            }).ToList();
        }

        /// <summary>Kills matching processes; returns the ones still running (e.g. elevated ones).</summary>
        public static List<Process> StopAll(IEnumerable<string> patterns)
        {
            var list = patterns.ToList();
            var running = Find(list);
            if (running.Count == 0) return running;
            foreach (var p in running)
            {
                try { p.Kill(); }
                catch (Win32Exception) { }
                catch (InvalidOperationException) { }
            }
            var deadline = DateTime.Now.AddSeconds(6);
            List<Process> left;
            do
            {
                Thread.Sleep(300);
                left = Find(list);
            } while (left.Count > 0 && DateTime.Now < deadline);
            return left;
        }

        public static bool StartApp(ModuleDefinition module, Reporter log)
        {
            foreach (var candidate in module.Restart)
            {
                var exe = PathResolver.Expand(candidate);
                if (exe == null || !File.Exists(exe)) continue;
                try
                {
                    Process.Start(new ProcessStartInfo(exe, module.RestartArgs ?? "")
                    {
                        UseShellExecute = true,
                        WorkingDirectory = Path.GetDirectoryName(exe),
                    })?.Dispose();
                    log.Log($"  Started {module.Name} again");
                    return true;
                }
                catch (Exception ex)
                {
                    log.Log($"  Couldn't start {module.Name}: {ex.Message}", LogLevel.Warn);
                    return false;
                }
            }
            log.Log($"  Couldn't find {module.Name} to start it again. Start it yourself.", LogLevel.Warn);
            return false;
        }
    }

    public static class SystemInfo
    {
        public static string OsDescription()
        {
            try
            {
                using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    var product = (key?.GetValue("ProductName") as string) ?? "Windows";
                    var display = key?.GetValue("DisplayVersion") as string;
                    var build = key?.GetValue("CurrentBuild") as string ?? "";
                    var ubr = key?.GetValue("UBR");
                    // Windows 11 still reports "Windows 10" in ProductName
                    if (int.TryParse(build, out var b) && b >= 22000) product = product.Replace("Windows 10", "Windows 11");
                    var text = product + (string.IsNullOrEmpty(display) ? "" : " " + display);
                    return $"{text} (build {build}{(ubr != null ? "." + ubr : "")})";
                }
            }
            catch { return Environment.OSVersion.VersionString; }
        }
    }
}
