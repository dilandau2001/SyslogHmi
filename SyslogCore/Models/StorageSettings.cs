using System;
using System.Text.Json.Serialization;

namespace SyslogHmi.Models
{
    [JsonConverter(typeof(JsonStringEnumConverter<ArchiveCompression>))]
    public enum ArchiveCompression
    {
        None,
        Fast,
        Best
    }

    /// <summary>How long the traces stay, and what happens to the old ones. 0 is always "no limit".</summary>
    public sealed class StorageSettings
    {
        private const int MaxDays = 36_500;
        private const int SmallestMb = 100;

        /// <summary>Whole days the traces are kept in the database.</summary>
        public int KeepDays { get; set; }

        /// <summary>Largest size of the database. Above it, the oldest traces leave.</summary>
        public int MaxSizeMb { get; set; }

        /// <summary>Days between two cleanings. The size is checked all the time.</summary>
        public int CleanEveryDays { get; set; } = 1;

        /// <summary>Hour of the cleaning, in local time.</summary>
        public int CleanHour { get; set; } = 3;

        /// <summary>Save the traces to a file before they leave the database.</summary>
        public bool Archive { get; set; } = true;

        public ArchiveCompression Compression { get; set; } = ArchiveCompression.Best;

        /// <summary>Folder of the archives; empty: "Archive" inside the data folder.</summary>
        public string ArchiveFolder { get; set; } = string.Empty;

        /// <summary>Days an archive is kept after it is written.</summary>
        public int KeepArchivesDays { get; set; }

        /// <summary>Largest size of all the archives. Above it, the oldest ones are deleted.</summary>
        public int MaxArchivesMb { get; set; }

        /// <summary>Something removes the old traces.</summary>
        [JsonIgnore]
        public bool HasLimit => KeepDays > 0 || MaxSizeMb > 0;

        [JsonIgnore]
        public bool HasArchiveLimit => KeepArchivesDays > 0 || MaxArchivesMb > 0;

        /// <summary>A copy with the values that are out of range corrected.</summary>
        public StorageSettings Sanitized() => new()
        {
            KeepDays = Math.Clamp(KeepDays, 0, MaxDays),
            MaxSizeMb = Size(MaxSizeMb),
            CleanEveryDays = Math.Clamp(CleanEveryDays, 1, 365),
            CleanHour = Math.Clamp(CleanHour, 0, 23),
            Archive = Archive,
            Compression = Enum.IsDefined(Compression) ? Compression : ArchiveCompression.Best,
            ArchiveFolder = ArchiveFolder?.Trim() ?? string.Empty,
            KeepArchivesDays = Math.Clamp(KeepArchivesDays, 0, MaxDays),
            MaxArchivesMb = Size(MaxArchivesMb)
        };

        private static int Size(int megabytes) => megabytes <= 0 ? 0 : Math.Max(SmallestMb, megabytes);

        /// <summary>What these values do to the traces, for the question before saving them.</summary>
        public string Describe(string folder)
        {
            if (!HasLimit && !HasArchiveLimit) return "Everything is kept for ever.";
            var text = KeepDays > 0 ? $"- The traces older than {KeepDays} days will leave the database, now and from now on.\n" : "";
            if (MaxSizeMb > 0) text += $"- When the database passes {MaxSizeMb:N0} MB, its oldest traces will leave.\n";
            if (HasLimit) text += Archive ? $"- Before that, they will be saved to {folder}.\n" : "- They will be DELETED without a copy.\n";
            if (KeepArchivesDays > 0) text += $"- The files with old traces will be DELETED after {KeepArchivesDays} days.\n";
            if (MaxArchivesMb > 0) text += $"- When those files pass {MaxArchivesMb:N0} MB, the oldest ones will be DELETED.\n";
            return text.TrimEnd();
        }

        public override string ToString() =>
            $"keep {KeepDays} days, {MaxSizeMb} MB; clean every {CleanEveryDays} days at {CleanHour}:00; archive {(Archive ? Compression.ToString() : "no")}, keep {KeepArchivesDays} days, {MaxArchivesMb} MB";
    }
}
