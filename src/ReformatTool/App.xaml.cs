using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace ReformatTool
{
    /// <summary>Command-line options (all optional; mainly for testing).</summary>
    public sealed class StartupOptions
    {
        public string Screenshot { get; private set; }   // --screenshot <file.png> : render the window, save it, exit
        public string Tab { get; private set; } = "backup"; // --tab backup|restore
        public string ModulesFolder { get; private set; } // --modules <folder>   : use only the module files in this folder
        public string DataFolder { get; private set; }    // --data <folder>      : save Backups and Logs here

        public static StartupOptions Parse(string[] args)
        {
            var o = new StartupOptions();
            for (int i = 0; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : null;
                switch (args[i].ToLowerInvariant())
                {
                    case "--screenshot": o.Screenshot = Next(); break;
                    case "--tab": o.Tab = (Next() ?? "backup").ToLowerInvariant(); break;
                    case "--modules": o.ModulesFolder = Next(); break;
                    case "--data": o.DataFolder = Next(); break;
                }
            }
            return o;
        }
    }

    public partial class App : Application
    {
        private StartupOptions _options;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            _options = StartupOptions.Parse(e.Args);
            DispatcherUnhandledException += OnUnhandledException;
            if (!string.IsNullOrWhiteSpace(_options.DataFolder)) Core.AppPaths.UseDataRoot(_options.DataFolder);

            var window = new MainWindow(_options);
            MainWindow = window;
            window.Show();
        }

        private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            e.Handled = true;
            if (_options?.Screenshot != null)
            {
                // test mode: never block on a dialog
                try { File.WriteAllText(_options.Screenshot + ".error.txt", e.Exception.ToString()); } catch { }
                Shutdown(1);
                return;
            }
            MessageBox.Show("Something went wrong:\n\n" + e.Exception.Message, "Reformat Tool",
                            MessageBoxButton.OK, MessageBoxImage.Error);
            if (MainWindow == null || !MainWindow.IsLoaded) Shutdown(1);
        }
    }
}
