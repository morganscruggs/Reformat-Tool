using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ReformatTool.Core
{
    /// <summary>
    /// Turns a module path into a real path on this PC. Besides %ENVIRONMENT% variables it understands:
    ///   {Desktop} {Documents} {Pictures} {Music} {Videos} {UserProfile}  - your folders (even if moved, e.g. to OneDrive)
    ///   {SteamApp:Folder Name}                                           - a Steam game's folder, in whichever Steam library it's in
    /// </summary>
    public static class PathResolver
    {
        private static readonly Dictionary<string, Func<string>> KnownFolders =
            new Dictionary<string, Func<string>>(StringComparer.OrdinalIgnoreCase)
            {
                { "Desktop", () => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) },
                { "Documents", () => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) },
                { "Pictures", () => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) },
                { "Music", () => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic) },
                { "Videos", () => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) },
                { "UserProfile", () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) },
            };

        /// <summary>The expanded path, or null when a {token} can't be resolved on this PC (e.g. the game isn't installed).</summary>
        public static string Expand(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            bool failed = false;
            var replaced = Regex.Replace(path, @"\{([A-Za-z]+)(?::([^{}]+))?\}", m =>
            {
                string value = null;
                var name = m.Groups[1].Value;
                if (!m.Groups[2].Success && KnownFolders.TryGetValue(name, out var folder)) value = folder();
                else if (m.Groups[2].Success && string.Equals(name, "SteamApp", StringComparison.OrdinalIgnoreCase)) value = Steam.FindApp(m.Groups[2].Value);
                if (string.IsNullOrEmpty(value)) { failed = true; return m.Value; }
                return value.TrimEnd('\\');
            });
            return failed ? null : Format.Expand(replaced);
        }

        /// <summary>The first candidate folder that exists on this PC.</summary>
        public static string FindExistingFolder(IEnumerable<string> candidates) =>
            candidates.Select(Expand).FirstOrDefault(p => p != null && Directory.Exists(p));

        /// <summary>Where to restore to: the first candidate that exists, otherwise the first one that can be worked out.</summary>
        public static string ForRestore(IEnumerable<string> candidates)
        {
            var list = candidates.ToList();
            return FindExistingFolder(list) ?? list.Select(Expand).FirstOrDefault(p => p != null);
        }

        public static bool AnyExists(IEnumerable<string> candidates) =>
            candidates.Select(Expand).Any(p => p != null && (Directory.Exists(p) || File.Exists(p)));
    }

    /// <summary>Finds Steam games via Steam's library list (games can be on any drive).</summary>
    internal static class Steam
    {
        private static readonly object Lock = new object();
        private static List<string> _libraries;

        public static string FindApp(string folderName)
        {
            foreach (var library in Libraries())
            {
                var path = Path.Combine(library, "steamapps", "common", folderName);
                if (Directory.Exists(path)) return path;
            }
            return null;
        }

        private static List<string> Libraries()
        {
            lock (Lock)
            {
                if (_libraries != null) return _libraries;
                var list = new List<string>();
                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                    {
                        var steam = (key?.GetValue("SteamPath") as string)?.Replace('/', '\\');
                        if (!string.IsNullOrEmpty(steam))
                        {
                            list.Add(steam);
                            var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                            if (File.Exists(vdf))
                                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                                    list.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
                        }
                    }
                }
                catch { }
                _libraries = list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                return _libraries;
            }
        }
    }

    public sealed class WalkEntry
    {
        public string FullPath { get; set; }
        public string RelativePath { get; set; }
        public bool IsDirectory { get; set; }
        public long Length { get; set; }
        public DateTime LastWriteTime { get; set; }
    }

    /// <summary>
    /// Lists what a backup of one folder includes. Rules: an ExcludeDirs name ("logs") skips that folder
    /// name anywhere, one with a backslash ("a\b") skips that path under the root; * and ? wildcards work;
    /// Files limits it to matching file names; junctions are skipped. Empty folders are listed too.
    /// </summary>
    public static class FileWalker
    {
        public static Regex Wildcard(string pattern) =>
            new Regex("^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase);

        public static IEnumerable<WalkEntry> Walk(string root, FolderSpec spec, Action<string, Exception> onError = null)
        {
            var dirNames = spec.ExcludeDirs.Where(x => !x.Contains("\\")).Select(Wildcard).ToList();
            var dirPaths = new HashSet<string>(spec.ExcludeDirs.Where(x => x.Contains("\\")).Select(x => x.Trim('\\')), StringComparer.OrdinalIgnoreCase);
            var excludeFiles = spec.ExcludeFiles.Select(Wildcard).ToList();
            var onlyFiles = spec.Files.Select(Wildcard).ToList();

            var stack = new Stack<KeyValuePair<DirectoryInfo, string>>();
            stack.Push(new KeyValuePair<DirectoryInfo, string>(new DirectoryInfo(root), ""));
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                FileSystemInfo[] children;
                try { children = current.Key.GetFileSystemInfos(); }
                catch (Exception ex) { onError?.Invoke(current.Key.FullName, ex); continue; }

                bool hasContent = false;
                foreach (var child in children)
                {
                    var relative = current.Value.Length == 0 ? child.Name : current.Value + "\\" + child.Name;
                    if (child is DirectoryInfo dir)
                    {
                        if (!spec.Recurse) continue;
                        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (dirNames.Any(r => r.IsMatch(dir.Name)) || dirPaths.Contains(relative)) continue;
                        hasContent = true;
                        stack.Push(new KeyValuePair<DirectoryInfo, string>(dir, relative));
                    }
                    else if (child is FileInfo file)
                    {
                        if (onlyFiles.Count > 0 && !onlyFiles.Any(r => r.IsMatch(file.Name))) continue;
                        if (excludeFiles.Any(r => r.IsMatch(file.Name))) continue;
                        hasContent = true;
                        yield return new WalkEntry { FullPath = file.FullName, RelativePath = relative, Length = file.Length, LastWriteTime = file.LastWriteTime };
                    }
                }
                if (!hasContent && current.Value.Length > 0 && onlyFiles.Count == 0)
                    yield return new WalkEntry { FullPath = current.Key.FullName, RelativePath = current.Value, IsDirectory = true };
            }
        }
    }
}
