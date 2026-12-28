using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace ShotMark.Services
{
    /// <summary>
    /// Second half of an update that replaces files (Windows portable copy, Linux). The new version, unpacked in a
    /// temporary folder, is started with <see cref="Argument"/>: it waits for the old one to close, swaps the files
    /// and opens the result. It runs before any window exists and never leaves a half-written program behind.
    ///
    /// The installed version starts the version being installed, so this command line is a contract between
    /// versions: keep accepting it.
    /// </summary>
    internal static class UpdateInstaller
    {
        /// <summary>--apply-update &lt;pid to wait for&gt; &lt;new files&gt; &lt;program folder&gt; &lt;executable name&gt; &lt;ready file&gt;</summary>
        public const string Argument = "--apply-update";

        /// <summary>Tells the reopened app that the update did not go through, so it can say so.</summary>
        public const string FailedArgument = "--update-failed";

        private const string NewSuffix = ".novo", OldSuffix = ".antigo";
        private const int Attempts = 5; // an antivirus may hold a file for a moment

        /// <summary>The name of the program file in the release packages.</summary>
        public static string PackageExe => OperatingSystem.IsWindows() ? "ShotMark.exe" : "ShotMark";

        public static int Run(string[] args)
        {
            if (args.Length < 6 || !int.TryParse(args[1], out int pid)) return 2;
            string source = args[2], target = args[3], exe = args[4], ready = args[5];
            try
            {
                using var old = FindProcess(pid);
                File.WriteAllText(ready, ""); // the old version stays open until it sees this
                // Even when it does not close in time the files can be renamed; the next start then uses the new ones.
                if (old != null && !old.WaitForExit(60_000)) Log.Info("Atualização: a versão anterior ainda está aberta.");
            }
            catch (Exception ex)
            {
                Log.Error("Atualização: esperar a versão anterior fechar", ex);
                if (!File.Exists(ready)) return 1; // the old version never closes: nothing to do here
            }

            bool done = false;
            for (int attempt = 1; !done && attempt <= Attempts; attempt++)
            {
                try
                {
                    Swap(source, target, exe);
                    done = true;
                }
                catch (Exception ex)
                {
                    Log.Error($"Atualização: trocar os arquivos (tentativa {attempt}); a versão anterior foi mantida", ex);
                    if (attempt < Attempts) Thread.Sleep(1000);
                }
            }
            if (done) Log.Info($"Atualização: arquivos trocados em {target}.");

            try
            {
                var psi = new ProcessStartInfo(Path.Combine(target, exe)) { UseShellExecute = false, WorkingDirectory = target };
                if (!done) psi.ArgumentList.Add(FailedArgument);
                Process.Start(psi)?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error("Atualização: reabrir o ShotMark", ex);
                return 1;
            }
            return done ? 0 : 1;
        }

        private static Process? FindProcess(int pid)
        {
            try { return Process.GetProcessById(pid); }
            catch (ArgumentException) { return null; } // already gone
        }

        /// <summary>
        /// Puts every file of <paramref name="source"/> in <paramref name="target"/>, all or nothing. The copies are
        /// written next to the old files first (a full disk stops here, with nothing touched) and then only renamed;
        /// if a rename fails, the old files go back to their places and the error is thrown.
        /// </summary>
        /// <param name="exe">Name of the program file in <paramref name="target"/> (the user may have renamed it).</param>
        internal static void Swap(string source, string target, string exe)
        {
            var files = new List<string>(); // destination paths
            var swapped = new List<string>();
            try
            {
                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                {
                    string name = Path.GetRelativePath(source, file);
                    string dest = Path.Combine(target, name == PackageExe ? exe : name);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    files.Add(dest);
                    Copy(file, dest + NewSuffix);
                    if (name == PackageExe && !OperatingSystem.IsWindows())
                        File.SetUnixFileMode(dest + NewSuffix, File.GetUnixFileMode(dest + NewSuffix) | UnixFileMode.UserExecute);
                }
                if (!files.Contains(Path.Combine(target, exe)))
                    throw new InvalidDataException($"O pacote não contém o {PackageExe}.");

                foreach (var dest in files)
                {
                    Delete(dest + OldSuffix); // left by an earlier update
                    if (File.Exists(dest + OldSuffix)) throw new IOException($"\"{dest + OldSuffix}\" está em uso.");
                    swapped.Add(dest);
                    Replace(dest);
                }
            }
            catch (Exception)
            {
                foreach (var dest in swapped) Restore(dest);
                foreach (var dest in files) Delete(dest + NewSuffix);
                throw;
            }
            foreach (var dest in files) Delete(dest + OldSuffix);
        }

        /// <summary>Copies a file and waits until it is on the disk: the rename must not get there before the contents.</summary>
        private static void Copy(string from, string to)
        {
            Delete(to);
            File.Copy(from, to);
            File.SetAttributes(to, FileAttributes.Normal);
            using var fs = new FileStream(to, FileMode.Open, FileAccess.ReadWrite);
            fs.Flush(flushToDisk: true);
        }

        private static void Replace(string dest)
        {
            if (!File.Exists(dest))
            {
                File.Move(dest + NewSuffix, dest);
                return;
            }
            try
            {
                File.Replace(dest + NewSuffix, dest, dest + OldSuffix, ignoreMetadataErrors: true); // in one step
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // Read-only file, or a file system without that operation (USB stick): two renames do it.
            }
            if (File.Exists(dest)) File.Move(dest, dest + OldSuffix, overwrite: true);
            File.Move(dest + NewSuffix, dest);
        }

        private static void Restore(string dest)
        {
            try
            {
                if (File.Exists(dest + OldSuffix)) File.Move(dest + OldSuffix, dest, overwrite: true);
                else if (!File.Exists(dest + NewSuffix)) File.Delete(dest); // it did not exist before
            }
            catch (Exception ex)
            {
                Log.Error("Atualização: devolver o arquivo anterior " + dest, ex);
            }
        }

        private static void Delete(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use: the next start removes it.
            }
        }

        /// <summary>Removes what a swap could not (the old program file while it was still running).</summary>
        internal static void DeleteLeftovers(string target, string exe)
        {
            Delete(Path.Combine(target, exe + OldSuffix));
            Delete(Path.Combine(target, exe + NewSuffix));
        }
    }
}
