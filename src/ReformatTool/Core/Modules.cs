using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

namespace ReformatTool.Core
{
    public sealed class FolderSpec
    {
        public string Name { get; set; }                                     // sub-folder name inside the backup
        public List<string> Paths { get; set; } = new List<string>();        // candidates; the first that exists is used
        public string Path => Paths.FirstOrDefault();
        public List<string> ExcludeDirs { get; set; } = new List<string>();
        public List<string> ExcludeFiles { get; set; } = new List<string>();
        public List<string> Files { get; set; } = new List<string>();        // only these file names (wildcards OK)
        public bool Recurse { get; set; } = true;                            // include sub-folders
    }

    public sealed class RegistryValueSpec
    {
        public string Key { get; set; }
        public List<string> Names { get; set; } = new List<string>();
    }

    /// <summary>A step the user does by hand (e.g. export from an app); the exported files go in the backup.</summary>
    public sealed class ManualSpec
    {
        public string Instructions { get; set; }
        public string Filter { get; set; } = "All files (*.*)|*.*";
        public string StartFolder { get; set; }
        public string RestoreInstructions { get; set; }
    }

    /// <summary>The sections the checkboxes are grouped into, in display order.</summary>
    public static class ModuleCategories
    {
        public const string Windows = "Windows";
        public const string Applications = "Applications";
        public const string Games = "Games";

        /// <summary>Always shown, in this order; any other category gets its own section after these.</summary>
        public static readonly string[] Standard = { Windows, Applications, Games };

        public static string Normalize(string category)
        {
            if (string.IsNullOrWhiteSpace(category)) return Applications;
            var trimmed = category.Trim();
            return Standard.FirstOrDefault(s => string.Equals(s, trimmed, StringComparison.OrdinalIgnoreCase)) ?? trimmed;
        }
    }

    /// <summary>One checkbox: everything needed to back up and restore one thing.</summary>
    public sealed class ModuleDefinition
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Category { get; set; } = ModuleCategories.Applications;
        public string Description { get; set; } = "";
        public string RestoreWarning { get; set; }
        public string RestoreNote { get; set; }
        public List<string> Processes { get; set; } = new List<string>();
        public bool CloseDuringBackup { get; set; }
        public List<string> Restart { get; set; } = new List<string>();
        public string RestartArgs { get; set; }
        public List<FolderSpec> Folders { get; set; } = new List<FolderSpec>();
        public List<string> RegistryKeys { get; set; } = new List<string>();
        public List<RegistryValueSpec> RegistryValues { get; set; } = new List<RegistryValueSpec>();
        public List<string> Actions { get; set; } = new List<string>();
        public bool RestoreToFolder { get; set; }
        public List<string> DetectPaths { get; set; } = new List<string>();
        public ManualSpec Manual { get; set; }
        public string Source { get; set; }        // "built-in" or the path of the external file

        /// <summary>Parts that are backed up without the user doing anything.</summary>
        public bool HasAutomaticParts =>
            Folders.Count > 0 || RegistryKeys.Count > 0 || RegistryValues.Count > 0 || Actions.Any(ModuleActions.HasBackup);

        /// <summary>Parts that a restore writes back over current settings (what a safety backup protects).</summary>
        public bool OverwritesSettings =>
            !RestoreToFolder && (Folders.Count > 0 || RegistryKeys.Count > 0 || RegistryValues.Count > 0);
    }

    /// <summary>
    /// Loads the built-in module files (embedded in the exe) plus any extra *.json files in a
    /// "modules" folder next to the exe. An external file with the same Id replaces a built-in one.
    /// </summary>
    public static class ModuleLoader
    {
        private static readonly HashSet<string> KnownKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Id", "Name", "Category", "Description", "RestoreWarning", "RestoreNote", "Processes", "CloseDuringBackup",
            "Restart", "RestartArgs", "Folders", "RegistryKeys", "RegistryValues", "Actions", "AfterRestore",
            "RestoreToFolder", "DetectPaths", "Manual"
        };

        private const string BuiltIn = "built-in";

        public static List<ModuleDefinition> Load(Reporter log, string onlyFromFolder = null)
        {
            if (string.IsNullOrWhiteSpace(onlyFromFolder)) onlyFromFolder = null;
            var files = new List<(string FileName, string Source, string Text)>();

            if (onlyFromFolder == null)
            {
                var assembly = Assembly.GetExecutingAssembly();
                foreach (var resource in assembly.GetManifestResourceNames()
                             .Where(n => n.StartsWith("Modules/", StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
                {
                    using (var stream = assembly.GetManifestResourceStream(resource))
                    using (var reader = new StreamReader(stream))
                        files.Add((resource.Substring("Modules/".Length), BuiltIn, reader.ReadToEnd()));
                }
            }

            var folder = onlyFromFolder ?? AppPaths.ExternalModulesFolder;
            if (Directory.Exists(folder))
            {
                foreach (var path in Directory.GetFiles(folder, "*.json"))
                {
                    try { files.Add((System.IO.Path.GetFileName(path), path, File.ReadAllText(path))); }
                    catch (Exception ex) { log.Log($"Couldn't read {path}: {ex.Message}", LogLevel.Warn); }
                }
            }

            var byId = new Dictionary<string, (string FileName, ModuleDefinition Module)>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                try
                {
                    var module = Parse(file.Text, file.FileName, log);
                    module.Source = file.Source;
                    if (byId.TryGetValue(module.Id, out var existing))
                    {
                        if (existing.Module.Source == BuiltIn && file.Source != BuiltIn)
                            log.Log($"{file.FileName} replaces the built-in \"{existing.Module.Name}\".");
                        else
                            throw new FormatException($"Id '{module.Id}' is already used by {existing.FileName}.");
                    }
                    byId[module.Id] = (file.FileName, module);
                }
                catch (Exception ex)
                {
                    log.Log($"Skipped module {file.FileName}: {ex.Message}", LogLevel.Warn);
                }
            }

            return byId.Values
                .OrderBy(v => v.FileName, StringComparer.OrdinalIgnoreCase)
                .Select(v => v.Module)
                .ToList();
        }

        private static bool Bool(Dictionary<string, object> d, string key, bool fallback = false)
        {
            if (!d.TryGetValue(key, out var v) || v == null) return fallback;
            if (v is bool b) return b;
            return bool.TryParse(Convert.ToString(v), out var parsed) ? parsed : fallback;
        }

        private static ModuleDefinition Parse(string text, string fileName, Reporter log)
        {
            object parsed;
            try { parsed = Json.Parse(text); }
            catch (Exception ex) { throw new FormatException("it isn't valid JSON (" + ex.Message + ")"); }

            var d = JsonRead.Object(parsed, "The file");
            foreach (var key in d.Keys.Where(k => !KnownKeys.Contains(k)))
                log.Log($"{fileName}: unknown setting \"{key}\" was ignored.", LogLevel.Warn);

            var module = new ModuleDefinition
            {
                Id = d.Str("Id"),
                Name = d.Str("Name"),
                Category = ModuleCategories.Normalize(d.Str("Category")),
                Description = d.Str("Description") ?? "",
                RestoreWarning = d.Str("RestoreWarning"),
                RestoreNote = d.Str("RestoreNote"),
                Processes = d.StrList("Processes"),
                CloseDuringBackup = Bool(d, "CloseDuringBackup"),
                Restart = d.StrList("Restart").Select(NormalizeFilePath).ToList(),
                RestartArgs = d.Str("RestartArgs"),
                RegistryKeys = d.StrList("RegistryKeys"),
                Actions = d.StrList("Actions").Concat(d.StrList("AfterRestore")).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                RestoreToFolder = Bool(d, "RestoreToFolder"),
                DetectPaths = d.StrList("DetectPaths").Select(NormalizeFilePath).ToList(),
            };

            if (string.IsNullOrWhiteSpace(module.Id)) throw new FormatException("\"Id\" is missing.");
            if (!Regex.IsMatch(module.Id, @"^[A-Za-z0-9_.-]+$")) throw new FormatException($"Id '{module.Id}' may only use letters, numbers, '.', '_' and '-'.");
            if (string.IsNullOrWhiteSpace(module.Name)) throw new FormatException("\"Name\" is missing.");

            foreach (var item in d.List("Folders"))
            {
                var f = JsonRead.Object(item, "Each entry in \"Folders\"");
                var only = f.StrList("Files");
                var folder = new FolderSpec
                {
                    Name = f.Str("Name"),
                    Paths = f.StrList("Path").Select(NormalizeFilePath).ToList(),
                    ExcludeDirs = f.StrList("ExcludeDirs").Select(x => x.Replace('/', '\\')).ToList(),
                    ExcludeFiles = f.StrList("ExcludeFiles"),
                    Files = only,
                    Recurse = Bool(f, "Recurse", only.Count == 0),
                };
                if (string.IsNullOrWhiteSpace(folder.Name) || !Regex.IsMatch(folder.Name, @"^[A-Za-z0-9 _.-]+$"))
                    throw new FormatException("every folder needs a \"Name\" made of letters, numbers, spaces, '.', '_' or '-'.");
                if (folder.Paths.Count == 0) throw new FormatException($"folder \"{folder.Name}\" has no \"Path\".");
                if (module.Folders.Any(x => string.Equals(x.Name, folder.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new FormatException($"two folders are both named \"{folder.Name}\".");
                module.Folders.Add(folder);
            }

            foreach (var item in d.List("RegistryValues"))
            {
                var r = JsonRead.Object(item, "Each entry in \"RegistryValues\"");
                var spec = new RegistryValueSpec { Key = r.Str("Key"), Names = r.StrList("Names") };
                if (string.IsNullOrWhiteSpace(spec.Key)) throw new FormatException("a \"RegistryValues\" entry has no \"Key\".");
                module.RegistryValues.Add(spec);
            }

            if (d.TryGetValue("Manual", out var manualValue) && manualValue != null)
            {
                var m = JsonRead.Object(manualValue, "\"Manual\"");
                module.Manual = new ManualSpec
                {
                    Instructions = m.Str("Instructions") ?? "Pick the file(s) to include.",
                    Filter = m.Str("Filter") ?? "All files (*.*)|*.*",
                    StartFolder = NormalizeFilePath(m.Str("StartFolder")),
                    RestoreInstructions = m.Str("RestoreInstructions"),
                };
            }

            foreach (var key in module.RegistryKeys.Concat(module.RegistryValues.Select(v => v.Key)))
                RegistryTools.Resolve(key); // throws on an unsupported hive

            foreach (var action in module.Actions)
                if (!ModuleActions.IsKnown(action))
                    throw new FormatException($"unknown action \"{action}\". Available: {string.Join(", ", ModuleActions.Names)}.");

            if (!module.HasAutomaticParts && module.Manual == null)
                throw new FormatException("it has nothing to back up (no Folders, RegistryKeys, RegistryValues, Actions or Manual).");

            return module;
        }

        private static string NormalizeFilePath(string path) => path?.Replace('/', '\\');
    }
}
