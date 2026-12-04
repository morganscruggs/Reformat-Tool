using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ReformatTool.Core
{
    /// <summary>Remembers the files picked for manual steps (saved as settings.json next to Backups).</summary>
    public sealed class AppSettings
    {
        public Dictionary<string, List<string>> ManualFiles { get; } =
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        public static AppSettings Load()
        {
            var settings = new AppSettings();
            try
            {
                if (!File.Exists(AppPaths.SettingsFile)) return settings;
                var root = JsonRead.Object(Json.Parse(File.ReadAllText(AppPaths.SettingsFile)), "settings.json");
                if (root.TryGetValue("ManualFiles", out var manual) && manual is IDictionary<string, object> map)
                    foreach (var pair in map)
                        settings.ManualFiles[pair.Key] = JsonRead.Object(new Dictionary<string, object> { { "v", pair.Value } }, "x").StrList("v");
            }
            catch { }
            return settings;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataRoot);
                var manual = new JsonObject();
                foreach (var pair in ManualFiles.Where(p => p.Value.Count > 0)) manual.Add(pair.Key, pair.Value);
                File.WriteAllText(AppPaths.SettingsFile, Json.Write(new JsonObject { { "ManualFiles", manual } }), new UTF8Encoding(false));
            }
            catch { }
        }
    }
}
