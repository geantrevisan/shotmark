using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ShotMark.Core
{
    /// <summary>A global hotkey: Win32 modifier flags (MOD_*) plus a virtual-key code. Key 0 = disabled.</summary>
    public sealed class HotkeySetting
    {
        public const uint ModAlt = 0x1, ModControl = 0x2, ModShift = 0x4, ModWin = 0x8;

        public HotkeySetting() { }
        public HotkeySetting(uint modifiers, uint key) { Modifiers = modifiers; Key = key; }

        public uint Modifiers { get; set; }
        public uint Key { get; set; }

        [JsonIgnore] public bool IsEmpty => Key == 0;

        public HotkeySetting Clone() => new HotkeySetting(Modifiers, Key);

        public override string ToString()
        {
            if (IsEmpty) return "Nenhum";
            var parts = new List<string>();
            if ((Modifiers & ModControl) != 0) parts.Add("Ctrl");
            if ((Modifiers & ModAlt) != 0) parts.Add("Alt");
            if ((Modifiers & ModShift) != 0) parts.Add("Shift");
            if ((Modifiers & ModWin) != 0) parts.Add("Win");
            parts.Add(KeyMap.DisplayName(Key));
            return string.Join(" + ", parts);
        }
    }

    /// <summary>User preferences, stored in the per-user application data folder (ShotMark/settings.json).</summary>
    public sealed class AppSettings
    {
        // ---- Geral ----
        public bool StartWithWindows { get; set; }
        public bool StartInTray { get; set; }
        public bool OpenEditorAfterCapture { get; set; } = true;
        public bool CopyAfterCapture { get; set; } = true;
        public bool CopyEditsToClipboard { get; set; } = true;
        public bool ShowNotifications { get; set; } = true;

        // ---- Captura ----
        public bool UsePrintScreenKey { get; set; } = true;
        public int DefaultDelaySeconds { get; set; }
        public bool IncludeCursor { get; set; }
        public bool ShowMagnifier { get; set; } = true;
        public bool SmartDetection { get; set; } = true;
        public bool ToolRailExpanded { get; set; } = true;
        public bool ShowActionBar { get; set; } = true;
        public bool IndexText { get; set; } = true;
        public int RecordFps { get; set; } = 20;
        public bool AutoCheckUpdates { get; set; } = true;
        public bool RecordCursor { get; set; } = true;

        // ---- Atalhos ----
        public HotkeySetting RegionHotkey { get; set; } = new HotkeySetting(HotkeySetting.ModControl | HotkeySetting.ModShift, 0x58);      // Ctrl+Shift+X
        // Only the region hotkey is on by default: every combination registered here is taken away from all other
        // programs, and Print Screen already covers the window and the full screen. Settings files written by
        // earlier versions hold every hotkey explicitly, so they keep Ctrl+Shift+W/F/R/D.
        public HotkeySetting WindowHotkey { get; set; } = new HotkeySetting();
        public HotkeySetting FullScreenHotkey { get; set; } = new HotkeySetting();
        public HotkeySetting RepeatHotkey { get; set; } = new HotkeySetting();
        public HotkeySetting DelayedHotkey { get; set; } = new HotkeySetting();

        // ---- Saída ----
        public string LibraryFolder { get; set; } = DefaultLibraryFolder;
        public bool AutoExport { get; set; }
        public string AutoExportFolder { get; set; } = Path.Combine(DefaultLibraryFolder, "Exportadas");
        public string ExportFormat { get; set; } = "png";
        public int JpegQuality { get; set; } = 92;
        public string FileNamePattern { get; set; } = "Captura {data} {hora}";

        // ---- Editor ----
        public string DefaultColor { get; set; } = "#FFE53935";
        public double DefaultThickness { get; set; } = 4;
        public double DefaultFontSize { get; set; } = 24;

        // ---- Estado ----
        public int[]? LastRegion { get; set; }

        /// <summary>Editor window position/size in physical pixels (x, y, width, height), when not maximized.</summary>
        public int[]? EditorBounds { get; set; }
        public bool EditorMaximized { get; set; }

        public DateTime? LastUpdateCheckUtc { get; set; }

        /// <summary>Version the user chose to skip ("Pular esta versão"); it is not offered again.</summary>
        public string? SkippedUpdateVersion { get; set; }

        /// <summary>Version whose "Novidades" the user has already been told about.</summary>
        public string? LastSeenVersion { get; set; }

        /// <summary>True when there was no settings file yet (fresh install, nothing to announce).</summary>
        [JsonIgnore]
        public static bool IsFirstRun { get; private set; }

        [JsonIgnore]
        public static string DefaultLibraryFolder => Path.Combine(PicturesFolder, "ShotMark");

        /// <summary>The user's pictures folder; on Linux it may not exist yet (then ~/Pictures is used).</summary>
        [JsonIgnore]
        public static string PicturesFolder
        {
            get
            {
                string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                if (!string.IsNullOrEmpty(pictures)) return pictures;
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures");
            }
        }

        [JsonIgnore]
        public static AppSettings Current { get; private set; } = Load();

        private static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "ShotMark", "settings.json");

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = true };

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings();
            }
            catch (Exception)
            {
                // Corrupt settings: start with defaults.
                return new AppSettings();
            }
            IsFirstRun = true;
            return new AppSettings();
        }

        public AppSettings Clone() => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, Json), Json) ?? new AppSettings();

        /// <summary>
        /// These settings plus only what changed between <paramref name="before"/> and <paramref name="after"/>.
        /// The settings window works on a copy, and meanwhile the rest of the app goes on saving (last region, tray
        /// switches, version seen): writing the whole copy back would undo that.
        /// </summary>
        public AppSettings WithChanges(AppSettings before, AppSettings after)
        {
            var result = JsonSerializer.SerializeToNode(this, Json)!.AsObject();
            var old = JsonSerializer.SerializeToNode(before, Json)!.AsObject();
            foreach (var (name, value) in JsonSerializer.SerializeToNode(after, Json)!.AsObject())
            {
                if (!JsonNode.DeepEquals(value, old[name])) result[name] = value?.DeepClone();
            }
            return result.Deserialize<AppSettings>(Json) ?? Clone();
        }

        /// <summary>Makes these settings the current ones and writes them to disk.</summary>
        public void SaveAsCurrent()
        {
            Current = this;
            Save();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                SafeFile.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
            }
            catch (Exception)
            {
                // Non-critical.
            }
        }

        /// <summary>Builds a file name from the pattern: {data}, {hora}, {ano}, {mes}, {dia}, {n}.</summary>
        public string BuildFileName(DateTime when, int counter = 1)
        {
            string name = (FileNamePattern ?? "Captura {data} {hora}")
                .Replace("{data}", when.ToString("yyyy-MM-dd"))
                .Replace("{hora}", when.ToString("HH.mm.ss"))
                .Replace("{ano}", when.ToString("yyyy"))
                .Replace("{mes}", when.ToString("MM"))
                .Replace("{dia}", when.ToString("dd"))
                .Replace("{n}", counter.ToString());
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return string.IsNullOrWhiteSpace(name) ? "Captura" : name.Trim();
        }
    }
}
