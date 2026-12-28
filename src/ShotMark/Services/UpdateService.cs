using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ShotMark.Core;

namespace ShotMark.Services
{
    /// <summary>A newer release found on GitHub.</summary>
    public sealed class UpdateInfo
    {
        public UpdateInfo(Version version, string tag, string notes, string pageUrl)
        {
            Version = version;
            Tag = tag;
            Notes = notes;
            PageUrl = pageUrl;
        }

        public Version Version { get; }
        public string Tag { get; }
        public string Notes { get; }
        public string PageUrl { get; }

        /// <summary>
        /// The file to download for this installation (Windows: setup .exe or portable .zip; Linux: .tar.gz;
        /// macOS: .zip with ShotMark.app). Null when the release has none or this copy cannot update itself,
        /// in which case the user is sent to the release page.
        /// </summary>
        public string? AssetName { get; set; }
        public string? AssetUrl { get; set; }
        public long AssetSize { get; set; }
        public bool IsInstaller { get; set; }

        /// <summary>SHA256SUMS.txt published with the release; null while the release is still being uploaded.</summary>
        public string? ChecksumsUrl { get; set; }

        public string VersionText => UpdateService.Format(Version);
    }

    /// <summary>
    /// Checks the GitHub releases of ShotMark and updates the app in place:
    ///  - Windows, installed with the setup program → downloads ShotMark-Setup-x.y.z.exe and runs it silently
    ///    (the installer closes ShotMark when it is about to copy the files and reopens it when it finishes);
    ///  - Windows, portable copy, and Linux → downloads the package (.zip / .tar.gz), and the new version itself swaps
    ///    the files once ShotMark has closed (<see cref="UpdateInstaller"/>);
    ///  - macOS → downloads ShotMark-x.y.z-macos-arm64.zip (or x64) and a script replaces ShotMark.app.
    /// A copy that cannot be replaced (system package, read-only folder, not inside an .app bundle) gets no
    /// download: the update window then opens the release page.
    /// Nothing is installed without a matching line in the SHA256SUMS.txt of the release.
    /// </summary>
    public static class UpdateService
    {
        public const string Repository = "geantrevisan/shotmark";
        public static string ReleasesPage => $"https://github.com/{Repository}/releases";

        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"ShotMark/{Format(CurrentVersion)} (+https://github.com/{Repository})");
            return http;
        }

        public static Version CurrentVersion
        {
            get
            {
                var v = typeof(UpdateService).Assembly.GetName().Version ?? new Version(1, 0, 0);
                return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
            }
        }

        public static string Format(Version v) => $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

        /// <summary>True when ShotMark was installed with the setup program (Inno Setup leaves its uninstaller next to the exe).</summary>
        public static bool IsInstalledCopy => OperatingSystem.IsWindows() && File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

        private static string AppDir => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

        /// <summary>macOS: the ShotMark.app folder this process runs from (…/ShotMark.app/Contents/MacOS/ShotMark), or null.</summary>
        public static string? MacBundlePath
        {
            get
            {
                if (!OperatingSystem.IsMacOS()) return null;
                var macOs = new DirectoryInfo(AppDir);
                var contents = macOs.Parent;
                var bundle = contents?.Parent;
                if (bundle == null || contents == null) return null;
                if (!macOs.Name.Equals("MacOS", StringComparison.Ordinal) || !contents.Name.Equals("Contents", StringComparison.Ordinal)) return null;
                return bundle.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? bundle.FullName : null;
            }
        }

        /// <summary>True when this copy can replace its own files (otherwise updates go through the release page).</summary>
        public static bool CanSelfUpdate
        {
            get
            {
                if (OperatingSystem.IsWindows()) return true; // the setup elevates by itself; a portable copy is checked when installing
                if (OperatingSystem.IsMacOS())
                {
                    string? bundle = MacBundlePath;
                    return bundle != null && CanWrite(bundle) && CanWrite(Path.GetDirectoryName(bundle)!);
                }
                return OperatingSystem.IsLinux() && CanWrite(AppDir);
            }
        }

        /// <summary>The release file for this system and processor (a regular expression on the asset name), or null.</summary>
        private static string? AssetPattern(bool installed)
        {
            string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
            if (OperatingSystem.IsWindows())
                return installed ? @"^ShotMark-Setup-.*\.exe$" : @"^ShotMark-.*-win-x64-portable\.zip$";
            if (!CanSelfUpdate) return null;
            if (OperatingSystem.IsLinux()) return $@"^ShotMark-.*-linux-{arch}\.tar\.gz$";
            if (OperatingSystem.IsMacOS()) return $@"^ShotMark-.*-macos-{arch}\.zip$";
            return null;
        }

        /// <summary>Returns the latest release when it is newer than this version, otherwise null.</summary>
        public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));

            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null; // no release published yet
            response.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            var root = doc.RootElement;
            if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) return null;
            if (root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) return null;

            string tag = root.GetProperty("tag_name").GetString() ?? "";
            if (ParseVersion(tag) is not Version latest || latest <= CurrentVersion) return null;

            var info = new UpdateInfo(
                latest, tag,
                root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
                root.TryGetProperty("html_url", out var page) ? page.GetString() ?? ReleasesPage : ReleasesPage);

            bool installed = IsInstalledCopy;
            string? pattern = AssetPattern(installed);
            if (root.TryGetProperty("assets", out var assets))
            {
                foreach (var a in assets.EnumerateArray())
                {
                    string name = a.GetProperty("name").GetString() ?? "";
                    string url = a.GetProperty("browser_download_url").GetString() ?? "";
                    long size = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                    if (!IsGitHubUrl(url)) continue;

                    if (name.StartsWith("SHA256SUMS", StringComparison.OrdinalIgnoreCase))
                    {
                        info.ChecksumsUrl = url;
                    }
                    else if (pattern != null && Regex.IsMatch(name, pattern, RegexOptions.IgnoreCase))
                    {
                        info.AssetName = name; info.AssetUrl = url; info.AssetSize = size; info.IsInstaller = installed;
                    }
                }
            }
            return info;
        }

        /// <summary>"v1.2.3", "1.2", "v1.2.3-beta" → 1.2.3.</summary>
        public static Version? ParseVersion(string tag)
        {
            var m = Regex.Match(tag ?? "", @"(\d+)\.(\d+)(?:\.(\d+))?");
            if (!m.Success) return null;
            return new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value),
                m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0);
        }

        private static bool IsGitHubUrl(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps &&
            (u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

        /// <summary>How long the connection may stay silent before the download is given up (the self-test shortens it).</summary>
        internal static TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Where updates are downloaded and unpacked, one subfolder per version. Windows and macOS have a temporary
        /// folder per user; on Linux /tmp is shared, and another user could swap the files after they were verified.
        /// </summary>
        private static string UpdateFolder
        {
            get
            {
                if (!OperatingSystem.IsLinux()) return Path.Combine(Path.GetTempPath(), "ShotMark", "update");
                string? cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
                if (string.IsNullOrEmpty(cache) || !Path.IsPathRooted(cache))
                    cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
                return Path.Combine(cache, "ShotMark", "update");
            }
        }

        private static void CreatePrivateFolder(string path)
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
            else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        /// <summary>Downloads the update file and verifies size and SHA-256. Returns the local path.</summary>
        public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double>? progress, CancellationToken ct)
        {
            if (info.AssetUrl == null || info.AssetName == null)
                throw new InvalidOperationException("Esta versão não tem arquivo de atualização para esta instalação.");

            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                return await DownloadAsync(info, info.AssetName, info.AssetUrl, progress, stall, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Not cancelled by the user: the connection went silent (Wi-Fi dropped, computer slept).
                throw new TimeoutException("A conexão foi interrompida. Tente novamente.");
            }
            catch (Exception ex) when (ex is HttpRequestException or HttpIOException or IOException { InnerException: SocketException })
            {
                throw new IOException("Não foi possível baixar do GitHub. Verifique a conexão e tente novamente.", ex);
            }
        }

        private static async Task<string> DownloadAsync(UpdateInfo info, string assetName, string assetUrl,
            IProgress<double>? progress, CancellationTokenSource stall, CancellationToken ct)
        {
            const string notReady = "A nova versão ainda está sendo publicada (falta a verificação do arquivo). " +
                                    "Tente mais tarde ou baixe pela página da versão.";

            // First the checksum: without it there is no point in downloading the rest.
            if (info.ChecksumsUrl == null) throw new InvalidDataException(notReady);
            stall.CancelAfter(StallTimeout);
            string sums = await Http.GetStringAsync(info.ChecksumsUrl, stall.Token).ConfigureAwait(false);
            string expected = FindChecksum(sums, assetName) ?? throw new InvalidDataException(notReady);

            string dir = Path.Combine(UpdateFolder, info.VersionText);
            CreatePrivateFolder(dir);
            string path = Path.Combine(dir, Path.GetFileName(assetName));
            if (File.Exists(path) && await MatchesAsync(path, expected, ct).ConfigureAwait(false))
            {
                progress?.Report(1.0); // downloaded before, but the installation did not go through
                return path;
            }

            string part = path + ".part";
            try
            {
                stall.CancelAfter(StallTimeout);
                using (var response = await Http.GetAsync(assetUrl, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    long total = response.Content.Headers.ContentLength ?? info.AssetSize;
                    await using var src = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                    await using var dst = File.Create(part);
                    var buffer = new byte[81920];
                    long done = 0;
                    int read;
                    while ((read = await src.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
                    {
                        stall.CancelAfter(StallTimeout); // data arrived: start counting again
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        done += read;
                        if (total > 0) progress?.Report((double)done / total);
                    }
                }
                stall.CancelAfter(Timeout.InfiniteTimeSpan);

                if (info.AssetSize > 0 && new FileInfo(part).Length != info.AssetSize)
                    throw new InvalidDataException("O download veio incompleto. Tente novamente.");
                if (!await MatchesAsync(part, expected, ct).ConfigureAwait(false))
                    throw new InvalidDataException("O arquivo baixado não confere com o checksum publicado. A atualização foi cancelada.");
                File.Move(part, path, overwrite: true);
            }
            catch (Exception)
            {
                TryDelete(part);
                throw;
            }
            progress?.Report(1.0);
            return path;
        }

        /// <summary>The SHA-256 of a file in a "hash  name" list, or null when it is not there.</summary>
        internal static string? FindChecksum(string sums, string fileName)
        {
            foreach (var line in sums.Split('\n'))
            {
                var m = Regex.Match(line.Trim('\uFEFF', ' ', '\t', '\r'), @"^([0-9a-fA-F]{64})\s+\*?(.+)$");
                if (m.Success && m.Groups[2].Value.Equals(fileName, StringComparison.OrdinalIgnoreCase)) return m.Groups[1].Value;
            }
            return null;
        }

        private static async Task<bool> MatchesAsync(string path, string sha256, CancellationToken ct)
        {
            await using var fs = File.OpenRead(path);
            return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
        }

        private static Process? _setup;

        /// <summary>The setup program started by <see cref="StartInstallAsync"/> is still working.</summary>
        public static bool SetupRunning => _setup is { HasExited: false };

        /// <summary>
        /// Starts the installation. With the setup program, returns its process: ShotMark stays open, the setup closes
        /// it when it is about to copy the files, and if the setup ends first (administrator password refused, blocked
        /// by an antivirus) nothing was installed. In the other cases returns null, and the caller must exit ShotMark
        /// so that its files can be swapped.
        /// </summary>
        /// <param name="ct">The user gave up while the new version was being prepared: nothing is changed.</param>
        public static async Task<Process?> StartInstallAsync(UpdateInfo info, string downloadedFile, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (info.IsInstaller)
            {
                // Inno Setup reuses the previous folder and install mode (per-user or all users);
                // /SILENT shows only a progress window, and the installer reopens ShotMark at the end.
                // /MERGETASKS: an update does not bring back the desktop icon or the start with Windows.
                _setup = Open(new ProcessStartInfo(downloadedFile,
                    "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /MERGETASKS=\"!startup,!desktopicon\"")
                {
                    UseShellExecute = true,
                }, "O sistema não deixou abrir o instalador (talvez o antivírus); nada foi alterado.");
                return _setup;
            }

            if (OperatingSystem.IsMacOS())
            {
                await Task.Run(() => StartMac(downloadedFile, ct));
                return null;
            }

            if (!CanWrite(AppDir))
                throw new UnauthorizedAccessException($"Sem permissão para gravar em \"{AppDir}\". Baixe a nova versão pela página de releases.");
            await StartSwapAsync(await Task.Run(() => Unpack(downloadedFile)), Path.GetDirectoryName(downloadedFile)!, ct);
            return null;
        }

        /// <summary>Windows portable copy and Linux: unpacks next to the download and returns the folder with the program.</summary>
        private static string Unpack(string downloadedFile)
        {
            string staging = Path.Combine(Path.GetDirectoryName(downloadedFile)!, "files");
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            Directory.CreateDirectory(staging);
            if (OperatingSystem.IsWindows())
            {
                ZipFile.ExtractToDirectory(downloadedFile, staging);
            }
            else
            {
                using var fs = File.OpenRead(downloadedFile);
                using var gz = new GZipStream(fs, CompressionMode.Decompress);
                System.Formats.Tar.TarFile.ExtractToDirectory(gz, staging, overwriteFiles: true);
            }

            // The archive holds the files directly or inside one top-level folder.
            return FindFolderWith(staging, UpdateInstaller.PackageExe)
                   ?? throw new InvalidDataException("O pacote baixado não contém o executável do ShotMark.");
        }

        /// <summary>
        /// Starts the new version so that it swaps the files as soon as this one has closed, and waits until it is
        /// ready for that: a new version that cannot run on this computer must not cost the user the current one.
        /// </summary>
        private static async Task StartSwapAsync(string source, string work, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string ready = Path.Combine(work, "pronto");
            File.Delete(ready);
            string exe = Path.Combine(source, UpdateInstaller.PackageExe);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(exe, File.GetUnixFileMode(exe) | UnixFileMode.UserExecute);

            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work };
            foreach (var a in new[] { UpdateInstaller.Argument, Environment.ProcessId.ToString(), source, AppDir, ExeName, ready })
                psi.ArgumentList.Add(a);
            const string didNotOpen = "A nova versão não abriu neste computador; nada foi alterado.";
            using var helper = Open(psi, didNotOpen);

            for (int i = 0; i < 450; i++) // 45 s: the first start of a new program can be slow (antivirus)
            {
                if (ct.IsCancellationRequested) break;
                if (File.Exists(ready)) return;
                if (helper.HasExited) break;
                await Task.Delay(100);
            }
            try { helper.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { /* it has just ended */ }
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException(didNotOpen);
        }

        /// <summary>Starts a program; <paramref name="problem"/> is for the user (the message of .NET is long and in English).</summary>
        private static Process Open(ProcessStartInfo program, string problem)
        {
            try
            {
                return Process.Start(program) ?? throw new InvalidOperationException(problem);
            }
            catch (Win32Exception ex)
            {
                throw new InvalidOperationException(problem, ex);
            }
        }

        /// <summary>The file name of the running program, which the user may have changed.</summary>
        private static string ExeName
        {
            get
            {
                string? name = Path.GetFileName(Environment.ProcessPath);
                return name != null && File.Exists(Path.Combine(AppDir, name)) ? name : UpdateInstaller.PackageExe;
            }
        }

        /// <summary>
        /// Deletes what earlier updates left behind (each one is about 80 MB). Called some time after the start: the
        /// setup or the helper that opened this copy may still be closing. Whatever is in use stays for the next time.
        /// </summary>
        public static void CleanUp()
        {
            try
            {
                UpdateInstaller.DeleteLeftovers(AppDir, ExeName);
                CleanUp(UpdateFolder, CurrentVersion);
                if (OperatingSystem.IsWindows()) DeleteOldRuntimeFiles();
            }
            catch (Exception ex)
            {
                Log.Error("Limpar atualizações antigas", ex);
            }
        }

        /// <summary>Deletes the subfolders of versions that are not newer than <paramref name="current"/>.</summary>
        internal static void CleanUp(string updateFolder, Version current)
        {
            if (!Directory.Exists(updateFolder)) return;
            foreach (var dir in Directory.GetDirectories(updateFolder))
            {
                if (Version.TryParse(Path.GetFileName(dir), out var version) && version <= current) TryDeleteFolder(dir);
            }
        }

        /// <summary>
        /// The single-file program unpacks its native libraries to %TEMP%\.net\ShotMark\&lt;id&gt;, a new folder for each
        /// version. Deletes the others; one that a running copy uses cannot be renamed and stays whole.
        /// </summary>
        private static void DeleteOldRuntimeFiles()
        {
            string root = Path.Combine(Path.GetTempPath(), ".net", Path.GetFileNameWithoutExtension(ExeName));
            string? mine = (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string ?? "").Split(Path.PathSeparator)
                .Select(d => d.TrimEnd('\\', '/'))
                .FirstOrDefault(d => string.Equals(Path.GetDirectoryName(d), root, StringComparison.OrdinalIgnoreCase));
            if (mine == null) return; // not running from there: leave it alone
            foreach (var dir in Directory.GetDirectories(root))
            {
                if (string.Equals(dir, mine, StringComparison.OrdinalIgnoreCase)) continue;
                string doomed = dir.EndsWith(".apagar", StringComparison.Ordinal) ? dir : dir + ".apagar";
                try
                {
                    if (doomed != dir) Directory.Move(dir, doomed);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue; // in use
                }
                TryDeleteFolder(doomed);
            }
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next download replaces it */ }
        }

        private static void TryDeleteFolder(string path)
        {
            try { Directory.Delete(path, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use: next time */ }
        }

        /// <summary>macOS: unpack the .zip (it holds ShotMark.app); a script swaps the running bundle after we exit and reopens it.</summary>
        private static void StartMac(string downloadedFile, CancellationToken ct)
        {
            string? bundle = MacBundlePath;
            if (bundle == null || !CanWrite(Path.GetDirectoryName(bundle)!) || !CanWrite(bundle))
                throw new UnauthorizedAccessException("Esta cópia do ShotMark não pode se atualizar sozinha. Baixe a nova versão pela página de releases.");

            string work = Path.GetDirectoryName(downloadedFile)!;
            string staging = Path.Combine(work, "files");
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            Directory.CreateDirectory(staging);

            // ditto keeps permissions, symbolic links and code signatures intact (the .NET zip reader does not).
            var unzip = new ProcessStartInfo("/usr/bin/ditto") { UseShellExecute = false, CreateNoWindow = true };
            unzip.ArgumentList.Add("-x");
            unzip.ArgumentList.Add("-k");
            unzip.ArgumentList.Add(downloadedFile);
            unzip.ArgumentList.Add(staging);
            using (var p = Process.Start(unzip) ?? throw new InvalidOperationException("Não foi possível descompactar a atualização."))
            {
                if (!p.WaitForExit(120_000) || p.ExitCode != 0)
                    throw new InvalidDataException("Não foi possível descompactar a atualização.");
            }

            string? newBundle = Directory.Exists(Path.Combine(staging, "ShotMark.app"))
                ? Path.Combine(staging, "ShotMark.app")
                : Directory.EnumerateDirectories(staging, "ShotMark.app", SearchOption.AllDirectories).FirstOrDefault();
            if (newBundle == null || !File.Exists(Path.Combine(newBundle, "Contents", "MacOS", "ShotMark")))
                throw new InvalidDataException("O pacote baixado não contém o ShotMark.app.");

            ct.ThrowIfCancellationRequested();
            string backup = bundle + ".antigo";
            var sb = new StringBuilder();
            sb.Append("#!/bin/sh\n");
            AppendWaitForExit(sb);
            sb.Append($"rm -rf {Sh(backup)}\n");
            // Put the old bundle back if the new one cannot be moved into place, and let the app tell the user.
            sb.Append($"failed='--args {UpdateInstaller.FailedArgument}'\n");
            sb.Append($"if mv {Sh(bundle)} {Sh(backup)}; then\n");
            sb.Append($"  if mv {Sh(newBundle)} {Sh(bundle)}; then rm -rf {Sh(backup)}; failed=; else rm -rf {Sh(bundle)}; mv {Sh(backup)} {Sh(bundle)}; fi\n");
            sb.Append("fi\n");
            sb.Append($"rm -rf {Sh(staging)}\n");
            sb.Append($"open {Sh(bundle)} $failed\n");
            sb.Append("rm -f \"$0\"\n");
            RunScript(Path.Combine(work, "aplicar-atualizacao.sh"), sb.ToString());
        }

        /// <summary>Waits (up to a minute) until this process is gone.</summary>
        private static void AppendWaitForExit(StringBuilder sb)
        {
            sb.Append($"pid={Environment.ProcessId}\n");
            sb.Append("tries=0\n");
            sb.Append("while kill -0 \"$pid\" 2>/dev/null && [ \"$tries\" -lt 60 ]; do\n");
            sb.Append("  tries=$((tries + 1))\n");
            sb.Append("  sleep 1\n");
            sb.Append("done\n");
        }

        private static void RunScript(string path, string content)
        {
            File.WriteAllText(path, content, new UTF8Encoding(false));
            var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add(path);
            Process.Start(psi)?.Dispose();
        }

        /// <summary>Quotes a path for /bin/sh.</summary>
        private static string Sh(string value) => "'" + value.Replace("'", "'\\''") + "'";

        private static string? FindFolderWith(string root, string fileName)
        {
            if (File.Exists(Path.Combine(root, fileName))) return root;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (File.Exists(Path.Combine(dir, fileName))) return dir;
            }
            return null;
        }

        private static bool CanWrite(string dir)
        {
            try
            {
                string probe = Path.Combine(dir, $".shotmark-write-test-{Guid.NewGuid():N}");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
