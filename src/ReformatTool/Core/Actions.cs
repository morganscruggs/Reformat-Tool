using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace ReformatTool.Core
{
    public sealed class ActionContext
    {
        public ModuleDefinition Module { get; set; }
        public Reporter Log { get; set; }
        /// <summary>Backup: write generated files here. Restore: the generated files from the backup.</summary>
        public string Folder { get; set; }
        /// <summary>Restore: Desktop\Reformat Tool - Restored\&lt;item&gt; for files the user deals with by hand.</summary>
        public string RestoredFolder { get; set; }
        public List<string> NextSteps { get; set; }

        public string CopyToRestoredFolder(string fileName)
        {
            var source = Path.Combine(Folder, fileName);
            if (!File.Exists(source)) return null;
            Directory.CreateDirectory(RestoredFolder);
            var target = Path.Combine(RestoredFolder, fileName);
            File.Copy(source, target, true);
            return target;
        }
    }

    /// <summary>Named steps a module can use ("Actions"): code for things a plain file/registry copy can't do.</summary>
    public static class ModuleActions
    {
        private sealed class ActionDef
        {
            public Action<ActionContext> Backup;
            public Action<ActionContext> Restore;
        }

        private static readonly Dictionary<string, ActionDef> All = new Dictionary<string, ActionDef>(StringComparer.OrdinalIgnoreCase)
        {
            { "RestartExplorer", new ActionDef { Restore = RestartExplorer } },
            { "WindowsProductKey", new ActionDef { Backup = WindowsKey.Backup, Restore = WindowsKey.Restore } },
            { "InstalledApps", new ActionDef { Backup = InstalledApps.Backup, Restore = InstalledApps.Restore } },
            { "SignalKey", new ActionDef { Backup = SignalKey.Backup, Restore = SignalKey.Restore } },
        };

        public static IEnumerable<string> Names => All.Keys;
        public static bool IsKnown(string name) => name != null && All.ContainsKey(name);
        public static bool HasBackup(string name) => IsKnown(name) && All[name].Backup != null;
        public static bool HasRestore(string name) => IsKnown(name) && All[name].Restore != null;
        public static void RunBackup(string name, ActionContext context) => All[name].Backup?.Invoke(context);
        public static void RunRestore(string name, ActionContext context) => All[name].Restore?.Invoke(context);

        /// <summary>
        /// Explorer only reads taskbar settings when it starts. Killing it (instead of closing it
        /// nicely) also stops it from writing its old settings back over the restored ones.
        /// </summary>
        private static void RestartExplorer(ActionContext context)
        {
            context.Log.Log("  Restarting Windows Explorer to apply the changes...");
            foreach (var p in Process.GetProcessesByName("explorer"))
            {
                try { p.Kill(); } catch { }
            }
            var deadline = DateTime.Now.AddSeconds(4);
            while (Process.GetProcessesByName("explorer").Length == 0 && DateTime.Now < deadline) Thread.Sleep(250);
            if (Process.GetProcessesByName("explorer").Length == 0)
                Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))?.Dispose();
        }
    }

    // =========================================================================
    //  Windows product key: decoded from the registry + firmware key + activation details
    // =========================================================================
    internal static class WindowsKey
    {
        private const string FileName = "Windows key.txt";
        private const string WindowsAppId = "55c92734-d682-4d71-983e-d6ec3f16059f";

        public static void Backup(ActionContext context)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Windows product key, saved {DateTime.Now:f} from {Environment.MachineName}");
            sb.AppendLine();

            string productId = null, editionId = null, installedKey = null;
            using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                productId = key?.GetValue("ProductId") as string;
                editionId = key?.GetValue("EditionID") as string;
                if (key?.GetValue("DigitalProductId") is byte[] digital) installedKey = Decode(digital);
            }

            string firmwareKey = null;
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT OA3xOriginalProductKey FROM SoftwareLicensingService"))
                    foreach (ManagementObject o in searcher.Get()) firmwareKey = o["OA3xOriginalProductKey"] as string;
            }
            catch { }

            string channel = null, status = null, partial = null, licenseName = null;
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    $"SELECT Name, Description, LicenseStatus, PartialProductKey, ProductKeyChannel FROM SoftwareLicensingProduct WHERE ApplicationID='{WindowsAppId}' AND PartialProductKey IS NOT NULL"))
                {
                    foreach (ManagementObject o in searcher.Get())
                    {
                        licenseName = o["Name"] as string;
                        partial = o["PartialProductKey"] as string;
                        try { channel = o["ProductKeyChannel"] as string; } catch { channel = o["Description"] as string; }
                        status = DescribeStatus(Convert.ToInt32(o["LicenseStatus"], CultureInfo.InvariantCulture));
                    }
                }
            }
            catch { }

            void Line(string label, string value) => sb.AppendLine((label + ":").PadRight(20) + (string.IsNullOrEmpty(value) ? "(not found)" : value));
            Line("Windows", SystemInfo.OsDescription());
            Line("Edition ID", editionId);
            Line("License", licenseName);
            Line("Product ID", productId);
            Line("Installed key", installedKey);
            Line("Key in firmware", string.IsNullOrEmpty(firmwareKey) ? "none (this PC has no key built in)" : firmwareKey);
            Line("License channel", channel);
            Line("Activation", status);
            Line("Windows' own record", string.IsNullOrEmpty(partial) ? null : "key ends in " + partial);
            sb.AppendLine();
            sb.AppendLine("Good to know:");
            sb.AppendLine("- If this PC was activated with a digital license (linked to your Microsoft account or this");
            sb.AppendLine("  PC's hardware), reinstalling the same edition activates by itself; you may not need a key.");
            sb.AppendLine("- If the installed key doesn't end in the same 5 characters as Windows' own record, it's a");
            sb.AppendLine("  generic placeholder key and won't activate a new install.");

            File.WriteAllText(Path.Combine(context.Folder, FileName), sb.ToString(), new UTF8Encoding(true));
            context.Log.Log($"  Saved the Windows key details ({status ?? "activation unknown"})");
        }

        public static void Restore(ActionContext context)
        {
            var path = context.CopyToRestoredFolder(FileName);
            if (path != null) context.NextSteps.Add($"Your Windows key and activation details are in: {path}");
        }

        /// <summary>Decodes the product key stored in DigitalProductId (Windows 8 and later).</summary>
        private static string Decode(byte[] digitalProductId)
        {
            const int offset = 52;
            const string digits = "BCDFGHJKMPQRTVWXY2346789";
            var data = (byte[])digitalProductId.Clone();
            if (data.Length < offset + 15) return null;
            int isWin8 = (data[66] / 6) & 1;
            data[66] = (byte)((data[66] & 0xF7) | ((isWin8 & 2) * 4));
            var key = new StringBuilder();
            int last = 0;
            for (int i = 24; i >= 0; i--)
            {
                int current = 0;
                for (int j = 14; j >= 0; j--)
                {
                    current = current * 256 + data[j + offset];
                    data[j + offset] = (byte)(current / 24);
                    current %= 24;
                }
                key.Insert(0, digits[current]);
                last = current;
            }
            var raw = key.ToString();
            raw = raw.Substring(1, last) + "N" + raw.Substring(last + 1);
            for (int i = 5; i < raw.Length; i += 6) raw = raw.Insert(i, "-");
            return raw;
        }

        private static string DescribeStatus(int status)
        {
            switch (status)
            {
                case 0: return "Not activated";
                case 1: return "Activated";
                case 2: return "Grace period (out of box)";
                case 3: return "Grace period (hardware changed)";
                case 4: return "Grace period (not genuine)";
                case 5: return "Notification mode (not activated)";
                case 6: return "Extended grace period";
                default: return "Unknown (" + status + ")";
            }
        }
    }

    // =========================================================================
    //  Installed apps: a winget export (reinstall in one go) + a list of every program
    // =========================================================================
    internal static class InstalledApps
    {
        private const string WingetFile = "installed-apps.json";
        private const string ListFile = "installed-programs.txt";

        public static void Backup(ActionContext context)
        {
            // 1. Full list from the uninstall registry (includes apps winget doesn't know)
            var programs = new Dictionary<string, (string Version, string Publisher)>(StringComparer.OrdinalIgnoreCase);
            void Scan(RegistryHive hive, RegistryView view, string path)
            {
                try
                {
                    using (var root = RegistryKey.OpenBaseKey(hive, view))
                    using (var key = root.OpenSubKey(path))
                    {
                        if (key == null) return;
                        foreach (var name in key.GetSubKeyNames())
                        {
                            using (var app = key.OpenSubKey(name))
                            {
                                var display = app?.GetValue("DisplayName") as string;
                                if (string.IsNullOrWhiteSpace(display)) continue;
                                if (Convert.ToInt32(app.GetValue("SystemComponent", 0), CultureInfo.InvariantCulture) == 1) continue;
                                if (app.GetValue("ParentKeyName") != null) continue;
                                var release = app.GetValue("ReleaseType") as string;
                                if (release != null && (release.Contains("Update") || release.Contains("Hotfix"))) continue;
                                programs[display.Trim()] = ((app.GetValue("DisplayVersion") as string) ?? "", (app.GetValue("Publisher") as string) ?? "");
                            }
                        }
                    }
                }
                catch { }
            }
            const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
            Scan(RegistryHive.LocalMachine, RegistryView.Registry64, uninstall);
            Scan(RegistryHive.LocalMachine, RegistryView.Registry32, uninstall);
            Scan(RegistryHive.CurrentUser, RegistryView.Registry64, uninstall);

            var sb = new StringBuilder();
            sb.AppendLine($"Installed programs on {Environment.MachineName}, {DateTime.Now:f} ({programs.Count} programs)");
            sb.AppendLine();
            int width = Math.Min(60, programs.Keys.Select(k => k.Length).DefaultIfEmpty(10).Max());
            sb.AppendLine("Name".PadRight(width) + "  " + "Version".PadRight(18) + "  Publisher");
            sb.AppendLine(new string('-', width + 40));
            foreach (var p in programs.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                var name = p.Key.Length > width ? p.Key.Substring(0, width - 1) + "~" : p.Key;
                sb.AppendLine(name.PadRight(width) + "  " + p.Value.Version.PadRight(18) + "  " + p.Value.Publisher);
            }
            File.WriteAllText(Path.Combine(context.Folder, ListFile), sb.ToString(), new UTF8Encoding(true));
            context.Log.Log($"  Listed {programs.Count} installed programs");

            // 2. winget export (the apps winget can reinstall)
            try
            {
                var target = Path.Combine(context.Folder, WingetFile);
                var result = NativeTools.RunWithTimeout("winget.exe", 180000, "export", "-o", target, "--accept-source-agreements");
                if (!File.Exists(target)) throw new IOException(result.Output.Split('\n').LastOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "no file was written");
                var count = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(target), "\"PackageIdentifier\"").Count;
                context.Log.Log($"  Saved {count} apps that winget can reinstall");
            }
            catch (Exception ex)
            {
                context.Log.Log($"  winget export didn't work ({ex.Message}); the full program list was still saved", LogLevel.Warn);
            }
        }

        public static void Restore(ActionContext context)
        {
            var list = context.CopyToRestoredFolder(ListFile);
            var winget = context.CopyToRestoredFolder(WingetFile);
            if (winget != null)
                context.NextSteps.Add($"To reinstall your apps, open PowerShell and run:  winget import -i \"{winget}\" --accept-package-agreements --accept-source-agreements");
            if (list != null)
                context.NextSteps.Add($"Every program you had installed (including ones winget can't install) is listed in: {list}");
        }
    }

    // =========================================================================
    //  Signal: its database key is protected by this Windows install (DPAPI), so a plain
    //  folder copy can't be opened after a reformat. Save the key itself, then hand it
    //  back to Signal on restore (Signal re-protects it for the new install when it starts).
    // =========================================================================
    internal static class SignalKey
    {
        private const string FileName = "signal-key.json";
        private static string SignalFolder => Format.Expand(@"%APPDATA%\Signal");

        public static void Backup(ActionContext context)
        {
            var config = JsonRead.Object(Json.Parse(File.ReadAllText(Path.Combine(SignalFolder, "config.json"))), "Signal's config.json");
            string key = config.Str("key");
            if (string.IsNullOrEmpty(key))
            {
                var encryptedHex = config.Str("encryptedKey") ?? throw new InvalidDataException("Signal's config.json has no database key.");
                var localState = JsonRead.Object(Json.Parse(File.ReadAllText(Path.Combine(SignalFolder, "Local State"))), "Signal's Local State");
                var osCrypt = JsonRead.Object(localState["os_crypt"], "os_crypt");
                var wrapped = Convert.FromBase64String(osCrypt.Str("encrypted_key"));
                if (wrapped.Length < 6 || Encoding.ASCII.GetString(wrapped, 0, 5) != "DPAPI")
                    throw new InvalidDataException("Signal's key protection isn't in the expected format.");
                var aesKey = ProtectedData.Unprotect(wrapped.Skip(5).ToArray(), null, DataProtectionScope.CurrentUser);

                var encrypted = HexToBytes(encryptedHex);
                if (encrypted.Length < 3 + 12 + 16 || Encoding.ASCII.GetString(encrypted, 0, 3) != "v10")
                    throw new InvalidDataException("Signal's database key isn't in the expected format.");
                var nonce = encrypted.Skip(3).Take(12).ToArray();
                var cipher = encrypted.Skip(15).Take(encrypted.Length - 15 - 16).ToArray();
                var tag = encrypted.Skip(encrypted.Length - 16).ToArray();
                key = Encoding.UTF8.GetString(AesGcm.Decrypt(aesKey, nonce, cipher, tag));
            }
            File.WriteAllText(Path.Combine(context.Folder, FileName), Json.Write(new JsonObject { { "key", key } }), new UTF8Encoding(false));
            context.Log.Log("  Saved Signal's database key, so your chats can be opened after a reformat");
        }

        public static void Restore(ActionContext context)
        {
            var keyFile = Path.Combine(context.Folder, FileName);
            if (!File.Exists(keyFile)) throw new FileNotFoundException("The backup has no Signal key, so the chats may not open.");
            var key = JsonRead.Object(Json.Parse(File.ReadAllText(keyFile)), FileName).Str("key");

            var configPath = Path.Combine(SignalFolder, "config.json");
            var config = File.Exists(configPath)
                ? JsonRead.Object(Json.Parse(File.ReadAllText(configPath)), "config.json")
                : new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            config.Remove("encryptedKey");
            config.Remove("safeStorageBackend");
            config["key"] = key;
            Directory.CreateDirectory(SignalFolder);
            File.WriteAllText(configPath, Json.Write(config), new UTF8Encoding(false));

            // The old install's protection key can't be opened here; let Signal make a new one.
            var localStatePath = Path.Combine(SignalFolder, "Local State");
            if (File.Exists(localStatePath))
            {
                var localState = JsonRead.Object(Json.Parse(File.ReadAllText(localStatePath)), "Local State");
                if (localState.Remove("os_crypt")) File.WriteAllText(localStatePath, Json.Write(localState), new UTF8Encoding(false));
            }
            context.Log.Log("  Gave Signal its database key; Signal protects it again for this PC when it starts");
        }

        private static byte[] HexToBytes(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return bytes;
        }
    }

    /// <summary>AES-256-GCM decryption via Windows CNG (.NET Framework has no AesGcm class).</summary>
    internal static class AesGcm
    {
        public static byte[] Decrypt(byte[] key, byte[] nonce, byte[] cipher, byte[] tag)
        {
            IntPtr alg = IntPtr.Zero, hKey = IntPtr.Zero;
            var nonceHandle = GCHandle.Alloc(nonce, GCHandleType.Pinned);
            var tagHandle = GCHandle.Alloc(tag, GCHandleType.Pinned);
            try
            {
                Check(BCryptOpenAlgorithmProvider(out alg, "AES", null, 0));
                var mode = Encoding.Unicode.GetBytes("ChainingModeGCM\0");
                Check(BCryptSetProperty(alg, "ChainingMode", mode, mode.Length, 0));
                Check(BCryptGenerateSymmetricKey(alg, out hKey, IntPtr.Zero, 0, key, key.Length, 0));

                var info = new AuthInfo
                {
                    cbSize = Marshal.SizeOf(typeof(AuthInfo)),
                    dwInfoVersion = 1,
                    pbNonce = nonceHandle.AddrOfPinnedObject(),
                    cbNonce = nonce.Length,
                    pbTag = tagHandle.AddrOfPinnedObject(),
                    cbTag = tag.Length,
                };
                var plain = new byte[cipher.Length];
                Check(BCryptDecrypt(hKey, cipher, cipher.Length, ref info, null, 0, plain, plain.Length, out int written, 0));
                Array.Resize(ref plain, written);
                return plain;
            }
            finally
            {
                if (hKey != IntPtr.Zero) BCryptDestroyKey(hKey);
                if (alg != IntPtr.Zero) BCryptCloseAlgorithmProvider(alg, 0);
                nonceHandle.Free();
                tagHandle.Free();
            }
        }

        private static void Check(uint status)
        {
            if (status != 0) throw new CryptographicException($"Decryption failed (0x{status:X8}).");
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AuthInfo
        {
            public int cbSize;
            public int dwInfoVersion;
            public IntPtr pbNonce;
            public int cbNonce;
            public IntPtr pbAuthData;
            public int cbAuthData;
            public IntPtr pbTag;
            public int cbTag;
            public IntPtr pbMacContext;
            public int cbMacContext;
            public int cbAAD;
            public long cbData;
            public int dwFlags;
        }

        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
        private static extern uint BCryptOpenAlgorithmProvider(out IntPtr phAlgorithm, string pszAlgId, string pszImplementation, uint dwFlags);
        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
        private static extern uint BCryptSetProperty(IntPtr hObject, string pszProperty, byte[] pbInput, int cbInput, int dwFlags);
        [DllImport("bcrypt.dll")]
        private static extern uint BCryptGenerateSymmetricKey(IntPtr hAlgorithm, out IntPtr phKey, IntPtr pbKeyObject, int cbKeyObject, byte[] pbSecret, int cbSecret, uint dwFlags);
        [DllImport("bcrypt.dll")]
        private static extern uint BCryptDecrypt(IntPtr hKey, byte[] pbInput, int cbInput, ref AuthInfo pPaddingInfo, byte[] pbIV, int cbIV, byte[] pbOutput, int cbOutput, out int pcbResult, int dwFlags);
        [DllImport("bcrypt.dll")]
        private static extern uint BCryptDestroyKey(IntPtr hKey);
        [DllImport("bcrypt.dll")]
        private static extern uint BCryptCloseAlgorithmProvider(IntPtr hAlgorithm, uint dwFlags);
    }
}
