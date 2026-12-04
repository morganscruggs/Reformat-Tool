using System;
using System.Collections.Generic;

namespace ReformatTool.Core
{
    public enum LogLevel { Info, Step, Success, Warn, Error }

    public sealed class EngineEvent
    {
        public bool IsProgress { get; set; }
        public string Text { get; set; }
        public LogLevel Level { get; set; }
        public double Percent { get; set; }
    }

    /// <summary>
    /// Collects log lines (they go into the backup zip / restore log) and forwards
    /// log + progress events to the window. Safe to use from a background thread.
    /// </summary>
    public sealed class Reporter
    {
        private readonly IProgress<EngineEvent> _sink;
        private readonly List<string> _lines = new List<string>();
        private readonly object _lock = new object();
        private double _base;
        private double _span = 100;

        public Reporter(IProgress<EngineEvent> sink) { _sink = sink; }

        public string[] Lines { get { lock (_lock) return _lines.ToArray(); } }

        public void Log(string message, LogLevel level = LogLevel.Info)
        {
            var line = DateTime.Now.ToString("HH:mm:ss") + "  " + message;
            lock (_lock) _lines.Add(line);
            _sink?.Report(new EngineEvent { Text = line, Level = level });
        }

        /// <summary>Maps 0-100 progress of the current step into a slice of the overall bar.</summary>
        public void SetRange(double from, double to)
        {
            _base = from;
            _span = to - from;
        }

        public void Progress(double percent, string status)
        {
            var clamped = Math.Max(0, Math.Min(100, percent));
            _sink?.Report(new EngineEvent { IsProgress = true, Percent = _base + _span * clamped / 100, Text = status });
        }
    }
}
