using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using ReformatTool.Core;

namespace ReformatTool
{
    /// <summary>A titled group of cards: Windows, Applications, Games (+ any custom category).</summary>
    public sealed class ModuleSection
    {
        public string Name { get; set; }
        public string Header => Name.ToUpperInvariant();
        public ObservableCollection<ModuleItem> Items { get; } = new ObservableCollection<ModuleItem>();
        public bool IsEmpty => Items.Count == 0;

        /// <summary>The standard sections (always shown, even when empty), then any others in order of appearance.</summary>
        public static List<ModuleSection> Group(IEnumerable<KeyValuePair<string, ModuleItem>> items)
        {
            var sections = ModuleCategories.Standard.Select(name => new ModuleSection { Name = name }).ToList();
            foreach (var pair in items)
            {
                var section = sections.FirstOrDefault(s => string.Equals(s.Name, pair.Key, StringComparison.OrdinalIgnoreCase));
                if (section == null)
                {
                    section = new ModuleSection { Name = pair.Key };
                    sections.Add(section);
                }
                section.Items.Add(pair.Value);
            }
            return sections;
        }
    }

    /// <summary>One card in the Back up / Restore lists.</summary>
    public sealed class ModuleItem : INotifyPropertyChanged
    {
        private bool _isChecked;
        private bool _isEnabled = true;
        private string _sizeText;
        private long? _sizeBytes;
        private List<string> _manualFiles = new List<string>();

        public string Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string Status { get; set; }
        public string StatusKind { get; set; }   // "Good", "Muted" or "Warn" (pill colour)
        public ModuleDefinition Module { get; set; }

        /// <summary>Shown on the card, e.g. "353 MB" or "Calculating...".</summary>
        public string SizeText
        {
            get => _sizeText;
            set { if (_sizeText != value) { _sizeText = value; Changed(); } }
        }

        /// <summary>Null while the size is still being worked out.</summary>
        public long? SizeBytes
        {
            get => _sizeBytes;
            set { if (_sizeBytes != value) { _sizeBytes = value; Changed(); } }
        }

        // Manual step (e.g. "export your controls from the game, then pick the file")
        public bool HasManual { get; set; }
        public string ManualInstructions { get; set; }

        public List<string> ManualFiles
        {
            get => _manualFiles;
            set
            {
                _manualFiles = value ?? new List<string>();
                Changed();
                Changed(nameof(ManualFilesText));
                Changed(nameof(ManualFilesTooltip));
                Changed(nameof(HasManualFiles));
            }
        }

        public bool HasManualFiles => _manualFiles.Count > 0;
        public string ManualFilesText => _manualFiles.Count == 0
            ? "No file picked yet"
            : string.Join(", ", _manualFiles.Select(System.IO.Path.GetFileName));
        public string ManualFilesTooltip => _manualFiles.Count == 0 ? null : string.Join(Environment.NewLine, _manualFiles);

        public bool IsChecked
        {
            get => _isChecked;
            set { if (_isChecked != value) { _isChecked = value; Changed(); } }
        }

        public bool IsEnabled
        {
            get => _isEnabled;
            set { if (_isEnabled != value) { _isEnabled = value; Changed(); } }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void Changed([CallerMemberName] string name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
