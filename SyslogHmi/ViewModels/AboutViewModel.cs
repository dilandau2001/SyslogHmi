using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using SyslogHmi.Services;

namespace SyslogHmi.ViewModels
{
    /// <summary>A link of the About window.</summary>
    public record AboutLink(string Text, string Url, string Hint, ICommand Open);

    /// <summary>What the About window shows: version, where the data is, license and links.</summary>
    public class AboutViewModel : ViewModelBase
    {
        public const string Repository = "https://github.com/dilandau2001/SyslogHmi";

        private readonly Action<string> _copy;

        /// <param name="open">Opens a link; by default in the browser.</param>
        /// <param name="copy">Puts a text in the clipboard.</param>
        public AboutViewModel(Action<string> open = null, Action<string> copy = null)
        {
            open ??= url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            _copy = copy ?? Clipboard.SetText;
            AboutLink Link(string text, string path, string hint) =>
                new(text, Repository + path, hint, new RelayCommand(_ =>
                {
                    try { open(Repository + path); }
                    catch (Exception ex) { Status = $"Could not open {Repository + path}: {ex.Message}"; }
                }));

            Links =
            [
                Link("Source code", "", "The project on GitHub"),
                Link("Wiki", "/wiki", "Guides and recipes, step by step"),
                Link("Releases", "/releases", "Download other versions"),
                Link("Changelog", "/blob/master/CHANGELOG.md", "What changed in each version"),
                Link("Report a problem", "/issues/new", "Opens a new issue on GitHub. Copy the details first and paste them there")
            ];
            CopyCommand = new RelayCommand(_ => Copy());
        }

        public string Version { get; } = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? string.Empty;
        public string Runtime { get; } = RuntimeInformation.FrameworkDescription;
        public string Windows { get; } = $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}";
        public string DataFolder { get; } = Shorten(AppPaths.DataDirectory);
        public IReadOnlyList<AboutLink> Links { get; }
        public ICommand CopyCommand { get; }

        public string Status
        {
            get;
            private set { field = value; OnPropertyChanged(); }
        } = string.Empty;

        /// <summary>A folder of the user written as %APPDATA%\..., which also works in Explorer.</summary>
        public static string Shorten(string path)
        {
            foreach (var name in new[] { "APPDATA", "LOCALAPPDATA", "USERPROFILE" })
            {
                var folder = Environment.GetEnvironmentVariable(name)?.TrimEnd('\\');
                if (!string.IsNullOrEmpty(folder) && (path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)))
                    return $"%{name}%{path[folder.Length..]}";
            }

            return path;
        }

        /// <summary>The details to paste in a report of a problem.</summary>
        public string Details => $"DilanSyslogHmi {Version}\n{Runtime}\n{Windows}";

        private void Copy()
        {
            try
            {
                _copy(Details);
                Status = "Copied";
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                Status = "The clipboard is busy: try again";
            }
        }
    }
}
