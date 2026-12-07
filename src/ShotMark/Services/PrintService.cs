using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using ShotMark.Core;
using ShotMark.UI;

namespace ShotMark.Services
{
    public enum PrintOutcome
    {
        /// <summary>Handed to the system's print dialog or sent to the printer.</summary>
        Sent,
        /// <summary>Opened in a viewer; the user prints from there.</summary>
        OpenedInViewer,
        Cancelled,
        Failed,
    }

    /// <summary>
    /// Printing without a toolkit print API: Windows opens its own "print pictures" dialog for a PNG;
    /// Linux and macOS send a one-page PDF to the default printer with <c>lp</c> (CUPS).
    /// </summary>
    public static class PrintService
    {
        public static async Task<PrintOutcome> PrintAsync(Window owner, Bitmap image, string? documentName = null)
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "ShotMark");
                Directory.CreateDirectory(dir);
                string name = string.Concat((documentName ?? "").Split(Path.GetInvalidFileNameChars())).Trim();
                if (name.Length == 0) name = "Captura";

                if (OperatingSystem.IsWindows())
                {
                    string png = Path.Combine(dir, name + ".png");
                    ImageUtil.SaveImage(image, png);
                    // The shell's "print" verb of image files opens the Windows print-pictures dialog.
                    Process.Start(new ProcessStartInfo(png) { UseShellExecute = true, Verb = "print" })?.Dispose();
                    return PrintOutcome.Sent;
                }

                string pdf = Path.Combine(dir, name + ".pdf");
                await Task.Run(() => PdfWriter.WriteImage(image, pdf));

                if (!await CommandExistsAsync("lp"))
                {
                    Shell.OpenPath(pdf);
                    await MessageBox.ShowAsync(owner,
                        "Não foi encontrado um sistema de impressão (comando lp).\n\nA imagem foi aberta como PDF: imprima pelo visualizador.",
                        "Imprimir", MessageBoxButtons.Ok, MessageBoxIcon.Information);
                    return PrintOutcome.OpenedInViewer;
                }

                string? printer = await DefaultPrinterAsync();
                string question = printer != null
                    ? $"Imprimir na impressora \"{printer}\"?"
                    : "Imprimir na impressora padrão?";
                if (await MessageBox.ShowAsync(owner, question, "Imprimir", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != MessageBoxResult.Yes)
                    return PrintOutcome.Cancelled;

                var (code, _, error) = await RunAsync("lp", "-o", "fit-to-page", "-t", name, pdf);
                if (code == 0) return PrintOutcome.Sent;

                Shell.OpenPath(pdf);
                await MessageBox.ShowAsync(owner,
                    "Não foi possível enviar para a impressora." + (string.IsNullOrWhiteSpace(error) ? "" : "\n\n" + error.Trim()) +
                    "\n\nA imagem foi aberta como PDF: imprima pelo visualizador.",
                    "Imprimir", MessageBoxButtons.Ok, MessageBoxIcon.Warning);
                return PrintOutcome.OpenedInViewer;
            }
            catch (Exception ex)
            {
                Log.Error("Imprimir", ex);
                await MessageBox.ShowAsync(owner, $"Falha ao imprimir.\n\n{ex.Message}", "Imprimir", MessageBoxButtons.Ok, MessageBoxIcon.Warning);
                return PrintOutcome.Failed;
            }
        }

        /// <summary>Name of the default CUPS printer, when one is set.</summary>
        private static async Task<string?> DefaultPrinterAsync()
        {
            try
            {
                var (code, output, _) = await RunAsync("lpstat", "-d");
                if (code != 0) return null;
                // "system default destination: NAME" (the text before the colon is localised).
                int colon = output.LastIndexOf(':');
                if (colon < 0) return null;
                string name = output.Substring(colon + 1).Trim();
                return name.Length == 0 || name.Contains('\n') ? null : name;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static async Task<bool> CommandExistsAsync(string command)
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    if (File.Exists(Path.Combine(dir, command))) return true;
                }
                catch (Exception)
                {
                    // Malformed PATH entry.
                }
            }
            await Task.CompletedTask;
            return false;
        }

        private static async Task<(int Code, string Output, string Error)> RunAsync(string program, params string[] args)
        {
            var psi = new ProcessStartInfo(program)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Não foi possível iniciar {program}.");
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            var exit = p.WaitForExitAsync();
            if (await Task.WhenAny(exit, Task.Delay(15000)) != exit)
            {
                try { p.Kill(); } catch (Exception) { }
                return (-1, "", "Tempo esgotado.");
            }
            return (p.ExitCode, await stdout, await stderr);
        }
    }
}
