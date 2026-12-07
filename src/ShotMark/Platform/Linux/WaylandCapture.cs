using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using ShotMark.Core;
using ShotMark.Services;
using Tmds.DBus.Protocol;

namespace ShotMark.Platform.Linux
{
    /// <summary>
    /// Wayland does not let a program read the screen directly. A whole-desktop picture is obtained
    /// from whichever of these works on the running compositor, and the caller crops it:
    /// grim (wlroots compositors: silent and fast), the desktop portal's Screenshot call (GNOME, KDE
    /// and most others; may ask the user for permission the first time), gnome-screenshot, spectacle.
    /// The one that worked is tried first from then on.
    /// </summary>
    internal sealed class WaylandCapture
    {
        private const string PortalName = "org.freedesktop.portal.Desktop";
        private const string PortalPath = "/org/freedesktop/portal/desktop";

        private readonly object _gate = new object();
        private string? _preferred;
        private bool? _portalPresent;

        public readonly record struct Frame(byte[] Bgra, int Width, int Height);

        private IEnumerable<string> Methods()
        {
            string? preferred = _preferred;
            if (preferred != null) yield return preferred;
            foreach (string method in new[] { "grim", "portal", "gnome-screenshot", "spectacle" })
                if (method != preferred) yield return method;
        }

        /// <summary>Null when no method produced a picture.</summary>
        public Frame? CaptureDesktop(bool includeCursor)
        {
            lock (_gate)
            {
                foreach (string method in Methods())
                {
                    try
                    {
                        byte[]? png = method switch
                        {
                            "grim" => Grim(includeCursor),
                            "portal" => Portal(),
                            "gnome-screenshot" => ToFile("gnome-screenshot", f => includeCursor ? new[] { "-p", "-f", f } : new[] { "-f", f }),
                            _ => ToFile("spectacle", f => includeCursor ? new[] { "-b", "-n", "-p", "-o", f } : new[] { "-b", "-n", "-o", f }),
                        };
                        if (png == null || png.Length == 0) continue;

                        using var stream = new MemoryStream(png);
                        using Bitmap bitmap = ImageUtil.Decode(stream);
                        var frame = new Frame(ImageUtil.ToBgra(bitmap), bitmap.PixelSize.Width, bitmap.PixelSize.Height);
                        if (_preferred != method)
                        {
                            _preferred = method;
                            Log.Info("Captura no Wayland via " + method + ".");
                        }
                        return frame;
                    }
                    catch (Exception ex)
                    {
                        Log.Error("Captura no Wayland (" + method + ")", ex);
                    }
                }
                _preferred = null;
                return null;
            }
        }

        /// <summary>True when at least one capture method exists on this system (it may still be refused by the user).</summary>
        public bool AnyMethodPresent()
        {
            return LinuxTools.Which("grim") != null || PortalPresent() || LinuxTools.Which("gnome-screenshot") != null
                   || LinuxTools.Which("spectacle") != null;
        }

        private static byte[]? Grim(bool includeCursor)
        {
            string? grim = LinuxTools.Which("grim");
            if (grim == null) return null;
            var result = LinuxTools.Run(grim, includeCursor ? new[] { "-c", "-t", "png", "-" } : new[] { "-t", "png", "-" }, timeoutMs: 8000);
            return result.Ok ? result.Output : null;
        }

        private static byte[]? ToFile(string tool, Func<string, string[]> args)
        {
            string? exe = LinuxTools.Which(tool);
            if (exe == null) return null;
            string file = Path.Combine(Path.GetTempPath(), "shotmark-" + Guid.NewGuid().ToString("N") + ".png");
            try
            {
                var result = LinuxTools.Run(exe, args(file), timeoutMs: 15000);
                return result.Ok && File.Exists(file) ? File.ReadAllBytes(file) : null;
            }
            finally
            {
                try { File.Delete(file); } catch (Exception) { }
            }
        }

        // ---- org.freedesktop.portal.Screenshot ----

        private bool PortalPresent()
        {
            if (_portalPresent is bool known) return known;
            bool present = false;
            try
            {
                Task<bool> probe = Task.Run(async () =>
                {
                    string? address = Address.Session;
                    if (string.IsNullOrEmpty(address)) return false;
                    using var bus = new Connection(address);
                    await bus.ConnectAsync().ConfigureAwait(false);
                    foreach (string name in await bus.ListServicesAsync().ConfigureAwait(false))
                        if (name == PortalName) return true;
                    foreach (string name in await bus.ListActivatableServicesAsync().ConfigureAwait(false))
                        if (name == PortalName) return true;
                    return false;
                });
                present = probe.Wait(2000) && probe.Result;
            }
            catch (Exception)
            {
                // No session bus.
            }
            _portalPresent = present;
            return present;
        }

        private byte[]? Portal()
        {
            if (!PortalPresent()) return null;
            // The first call can show a permission dialog: give the user time to answer it.
            Task<string?> task = Task.Run(PortalScreenshotAsync);
            if (!task.Wait(60000)) return null;
            string? uri = task.Result;
            if (uri == null || !Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) || !parsed.IsFile) return null;

            string file = parsed.LocalPath;
            try
            {
                return File.ReadAllBytes(file);
            }
            finally
            {
                // The portal saves a copy in the user's pictures folder; ours is a working copy only.
                try { File.Delete(file); } catch (Exception) { }
            }
        }

        private static async Task<string?> PortalScreenshotAsync()
        {
            using var bus = new Connection(Address.Session!);
            await bus.ConnectAsync().ConfigureAwait(false);

            // The reply comes as a signal on a request object whose path is derived from our bus name and a token.
            string token = "shotmark" + Guid.NewGuid().ToString("N");
            string sender = (bus.UniqueName ?? "").TrimStart(':').Replace('.', '_');
            string requestPath = PortalPath + "/request/" + sender + "/" + token;

            var done = new TaskCompletionSource<(uint Code, string? Uri)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var rule = new MatchRule
            {
                Type = MessageType.Signal,
                Path = requestPath,
                Interface = "org.freedesktop.portal.Request",
                Member = "Response",
            };
            using IDisposable subscription = await bus.AddMatchAsync(rule,
                static (Message m, object? _) =>
                {
                    var reader = m.GetBodyReader();
                    uint code = reader.ReadUInt32();
                    string? uri = null;
                    ArrayEnd end = reader.ReadArrayStart(DBusType.Struct);
                    while (reader.HasNext(end))
                    {
                        reader.AlignStruct();
                        string key = reader.ReadString();
                        VariantValue value = reader.ReadVariantValue();
                        if (key == "uri" && value.Type == VariantValueType.String) uri = value.GetString();
                    }
                    return (code, uri);
                },
                (Exception? ex, (uint, string?) reply, object? _, object? _) =>
                {
                    if (ex != null) done.TrySetException(ex);
                    else done.TrySetResult(reply);
                },
                ObserverFlags.None).ConfigureAwait(false);

            await bus.CallMethodAsync(ScreenshotCall(bus, token)).ConfigureAwait(false);

            var (code, uri) = await done.Task.ConfigureAwait(false);
            return code == 0 ? uri : null; // 1 = cancelled by the user, 2 = failed
        }

        private static MessageBuffer ScreenshotCall(Connection bus, string token)
        {
            using var writer = bus.GetMessageWriter();
            writer.WriteMethodCallHeader(PortalName, PortalPath, "org.freedesktop.portal.Screenshot", "Screenshot", "sa{sv}");
            writer.WriteString(""); // no parent window
            ArrayStart options = writer.WriteArrayStart(DBusType.Struct);
            writer.WriteStructureStart();
            writer.WriteString("handle_token");
            writer.WriteVariantString(token);
            writer.WriteStructureStart();
            writer.WriteString("interactive");
            writer.WriteVariantBool(false);
            writer.WriteArrayEnd(options);
            return writer.CreateMessage();
        }
    }
}
