using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace ShotMark.Platform.Linux
{
    /// <summary>Finding and running the command-line tools the Linux backend leans on.</summary>
    internal static class LinuxTools
    {
        public readonly record struct Result(int ExitCode, byte[] Output, string Error)
        {
            public bool Ok => ExitCode == 0;
        }

        /// <summary>Full path of an executable on PATH, or null.</summary>
        public static string? Which(string name)
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (Exception)
                {
                    // Malformed PATH entry.
                }
            }
            return null;
        }

        /// <summary>
        /// Runs a tool to completion, feeding <paramref name="input"/> to its stdin and collecting stdout.
        /// Exit code -1 means it could not be started or was killed after the timeout.
        /// </summary>
        public static Result Run(string file, IEnumerable<string> args, byte[]? input = null, int timeoutMs = 15000)
        {
            try
            {
                var psi = new ProcessStartInfo(file)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (string arg in args) psi.ArgumentList.Add(arg);
                // Tesseract alone is faster with one thread; two at once (the user's and the indexer's) take many times
                // longer without this, each thread spinning while it waits for the others.
                psi.Environment["OMP_THREAD_LIMIT"] = "1";

                using var process = Process.Start(psi);
                if (process == null) return new Result(-1, Array.Empty<byte>(), "");

                var output = new MemoryStream();
                Task copyOut = process.StandardOutput.BaseStream.CopyToAsync(output);
                Task<string> readErr = process.StandardError.ReadToEndAsync();
                try
                {
                    if (input != null) process.StandardInput.BaseStream.Write(input, 0, input.Length);
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // The tool closed its stdin early; its exit code tells the rest.
                }

                if (!process.WaitForExit(timeoutMs))
                {
                    try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                    return new Result(-1, Array.Empty<byte>(), "o programa demorou demais para responder");
                }
                Task.WaitAll(new[] { copyOut, readErr }, 2000);
                return new Result(process.ExitCode, output.ToArray(), readErr.IsCompletedSuccessfully ? readErr.Result : "");
            }
            catch (Exception ex)
            {
                return new Result(-1, Array.Empty<byte>(), ex.Message);
            }
        }
    }
}
