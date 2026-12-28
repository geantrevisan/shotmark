using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ShotMark.Services;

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
        /// <summary>Win+Shift+S opens ShotMark instead of the Snipping Tool (Windows only).</summary>
        public bool UseWinShiftS { get; set; } = true;
        public int DefaultDelaySeconds { get; set; }
        public bool IncludeCursor { get; set; }
        public bool ShowMagnifier { get; set; } = true;
        public bool SmartDetection { get; set; } = true;
        public bool ToolRailExpanded { get; set; } = true;
        /// <summary>Show the tool names even when the window is too short for them (the rail then scrolls).</summary>
        public bool ToolRailAlwaysExpanded { get; set; }
        /// <summary>Strip of recent captures hidden; null = decided by the height of the window.</summary>
        public bool? LibraryCollapsed { get; set; }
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

        /// <summary>Copies the text of an area of the screen (OCR). None until the user picks one.</summary>
        public HotkeySetting OcrHotkey { get; set; } = new HotkeySetting();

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

        /// <summary>Version whose update notice was already shown (the dot on "Novidades" stays until they are opened).</summary>
        public string? AnnouncedVersion { get; set; }

        /// <summary>The user has been told how to create a shortcut in the system settings (Wayland).</summary>
        public bool SystemShortcutHintShown { get; set; }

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

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = true }; // before Current, which uses it

        [JsonIgnore]
        public static AppSettings Current { get; private set; } = Load();

        private static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "ShotMark", "settings.json");

        /// <summary>What went wrong while reading the settings, in words for the user (null = nothing).</summary>
        [JsonIgnore]
        public static string? LoadProblem { get; private set; }

        /// <summary>
        /// Set while the file exists but could not be read (locked by antivirus, sync…): the defaults the app started
        /// with, to tell what the user changed since. Saving first tries to read the file again.
        /// </summary>
        private static AppSettings? _startedWithoutFile;

        public static AppSettings Load()
        {
            string path = FilePath;
            string? json = null;
            try
            {
                if (!File.Exists(path))
                {
                    IsFirstRun = true;
                    return new AppSettings();
                }
                SafeFile.Retry(() => json = ReadFile(path), 100, 200, 300, 400);
            }
            catch (Exception ex)
            {
                Log.Error("Ler as configurações", ex);
                LoadProblem = "Não foi possível ler as suas configurações agora (outro programa está usando o arquivo). " +
                              "O ShotMark abriu com as configurações padrão; feche e abra de novo para recuperar as suas.";
                _startedWithoutFile = new AppSettings();
                return new AppSettings();
            }

            var settings = Parse(json!, out var problems);
            if (problems.Count > 0)
            {
                Log.Info("Configurações com problemas: " + string.Join("; ", problems));
                string? backup = BackUp(path);
                LoadProblem = "O arquivo de configurações tinha partes inválidas. As opções legíveis foram mantidas e as outras voltaram ao padrão." +
                              (backup != null ? $" Uma cópia do original ficou na mesma pasta: {Path.GetFileName(backup)}." : "");
            }
            return settings;
        }

        private static string ReadFile(string path)
        {
            using var reader = new StreamReader(SafeFile.OpenShared(path));
            return reader.ReadToEnd();
        }

        private static string? BackUp(string path)
        {
            try
            {
                string backup = path + ".bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Copy(path, backup, overwrite: true);
                return backup;
            }
            catch (Exception ex)
            {
                Log.Error("Guardar cópia das configurações", ex);
                return null;
            }
        }

        /// <summary>
        /// Reads the settings one by one, so that a value of the wrong type (edited by hand, written by a newer
        /// version) or a file cut short only costs what cannot be read, not everything.
        /// </summary>
        internal static AppSettings Parse(string json, out List<string> problems)
        {
            problems = new List<string>();
            var settings = new AppSettings();
            bool knowsWinShiftS = false;
            try
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException("o conteúdo não é um objeto");
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    string name = reader.GetString() ?? "";
                    knowsWinShiftS |= name == nameof(UseWinShiftS);
                    reader.Read();
                    using var value = JsonDocument.ParseValue(ref reader); // always moves past the value
                    var property = typeof(AppSettings).GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                    if (property == null || !property.CanWrite) continue; // from another version
                    try
                    {
                        object? parsed = value.RootElement.Deserialize(property.PropertyType, Json);
                        if (parsed == null && !IsNullable(property)) problems.Add(name + " está vazio");
                        else property.SetValue(settings, parsed);
                    }
                    catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
                    {
                        problems.Add(name + " inválido");
                    }
                }
            }
            catch (JsonException ex)
            {
                problems.Add(ex.Message);
            }
            // Written before the option existed, by someone who had already given Win+Shift+S to an action: that choice stays.
            if (!knowsWinShiftS && settings.UsesHotkey(HotkeySetting.ModWin | HotkeySetting.ModShift, 0x53)) settings.UseWinShiftS = false;
            return settings;
        }

        private bool UsesHotkey(uint modifiers, uint key)
        {
            foreach (var h in new[] { RegionHotkey, WindowHotkey, FullScreenHotkey, RepeatHotkey, DelayedHotkey, OcrHotkey })
                if (h != null && h.Modifiers == modifiers && h.Key == key) return true;
            return false;
        }

        private static bool IsNullable(PropertyInfo property) =>
            Nullable.GetUnderlyingType(property.PropertyType) != null ||
            new NullabilityInfoContext().Create(property).WriteState == NullabilityState.Nullable;

        /// <summary>
        /// Takes over the values of <paramref name="file"/>, except where these settings are no longer what the app
        /// started with (<paramref name="initial"/>): those were changed by the user in this session.
        /// </summary>
        internal void MergeFrom(AppSettings file, AppSettings initial)
        {
            foreach (var property in typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!property.CanWrite) continue;
                string Text(AppSettings s) => JsonSerializer.Serialize(property.GetValue(s), property.PropertyType, Json);
                if (Text(this) == Text(initial)) property.SetValue(this, property.GetValue(file));
            }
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
                string path = FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (_startedWithoutFile is AppSettings initial)
                {
                    // The defaults must not replace a good file that was only locked when the app started.
                    if (File.Exists(path)) MergeFrom(Parse(ReadFile(path), out _), initial);
                    _startedWithoutFile = null;
                    LoadProblem = null;
                }
                SafeFile.WriteAllText(path, JsonSerializer.Serialize(this, Json));
            }
            catch (Exception ex)
            {
                Log.Error("Salvar as configurações", ex); // still in use for this session; the next change tries again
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
