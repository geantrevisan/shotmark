using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia;
using ShotMark.Services;
using Tmds.DBus.Protocol;

namespace ShotMark.Platform.Linux
{
    /// <summary>
    /// Finds the UI element under the cursor through AT-SPI2, the accessibility protocol GTK, Qt,
    /// Firefox, LibreOffice and others speak over their own D-Bus ("the accessibility bus").
    /// Returns the chain from the deepest element up to (but excluding) the window, like the
    /// UI Automation walk of the Windows version. Everything is best effort and bounded in time.
    /// </summary>
    internal sealed class AtSpi
    {
        private const int MaxDepth = 24;
        private const int CallTimeoutMs = 400;
        private const int BudgetMs = 150;
        private const uint ScreenCoords = 0;
        private const string Root = "/org/a11y/atspi/accessible/root";
        private const string NullPath = "/org/a11y/atspi/null";
        private const string Accessible = "org.a11y.atspi.Accessible";
        private const string Component = "org.a11y.atspi.Component";

        private readonly record struct Node(string Bus, string Path)
        {
            public bool IsNull => string.IsNullOrEmpty(Bus) || string.IsNullOrEmpty(Path) || Path == NullPath;
        }

        private readonly object _gate = new object();
        private readonly Dictionary<int, string?> _appByPid = new Dictionary<int, string?>();
        private Connection? _bus;
        private long _retryAt;
        private long _appsStamp;
        private Task<List<SnapRegion>>? _running;

        public List<SnapRegion> Chain(int pid, IntPtr window, int screenX, int screenY, PixelRect virtualScreen, PixelRect windowRect)
        {
            var empty = new List<SnapRegion>();
            if (pid <= 0) return empty;
            try
            {
                Task<List<SnapRegion>> task;
                lock (_gate)
                {
                    if (Environment.TickCount64 < _retryAt) return empty;
                    // A slow or hung application must cost one wait, not one per mouse move.
                    if (_running != null && !_running.IsCompleted) return empty;
                    task = Task.Run(() => ChainAsync(pid, window, screenX, screenY, virtualScreen, windowRect));
                    _running = task;
                }
                return task.Wait(BudgetMs) ? task.Result : empty;
            }
            catch (Exception)
            {
                return empty; // no accessibility bus, the application left, a malformed reply...
            }
        }

        private async Task<List<SnapRegion>> ChainAsync(int pid, IntPtr window, int x, int y, PixelRect virtualScreen, PixelRect windowRect)
        {
            var result = new List<SnapRegion>();
            Connection? bus = await EnsureBusAsync().ConfigureAwait(false);
            if (bus == null) return result;

            string? app = await FindApplicationAsync(bus, pid).ConfigureAwait(false);
            if (app == null) return result;

            var winAbs = new PixelRect(windowRect.X + virtualScreen.X, windowRect.Y + virtualScreen.Y, windowRect.Width, windowRect.Height);
            Node frame = await FindFrameAsync(bus, app, x, y, winAbs).ConfigureAwait(false);
            if (frame.IsNull) return result;

            // Top-down path from the frame to the deepest element under the point.
            var path = new List<Node>();
            var seen = new HashSet<Node> { frame };
            Node current = frame;
            for (int depth = 0; depth < MaxDepth; depth++)
            {
                Node child = await AtPointAsync(bus, current, x, y).ConfigureAwait(false);
                if (child.IsNull || !seen.Add(child)) break;

                if (path.Count == 0)
                {
                    // Some toolkits answer with the deepest element at once: recover what lies in between.
                    var between = new List<Node>();
                    Node parent = await ParentAsync(bus, child).ConfigureAwait(false);
                    while (!parent.IsNull && parent != frame && between.Count < MaxDepth && seen.Add(parent))
                    {
                        between.Add(parent);
                        parent = await ParentAsync(bus, parent).ConfigureAwait(false);
                    }
                    between.Reverse();
                    path.AddRange(between);
                }
                path.Add(child);
                current = child;
            }
            if (path.Count == 0) return result;

            var extents = new Task<PixelRect>[path.Count];
            var roles = new Task<string>[path.Count];
            for (int i = 0; i < path.Count; i++)
            {
                extents[i] = ExtentsAsync(bus, path[i]);
                roles[i] = RoleAsync(bus, path[i]);
            }

            for (int i = 0; i < path.Count; i++)
            {
                PixelRect rect;
                string kind;
                try
                {
                    rect = await extents[i].ConfigureAwait(false);
                    kind = await roles[i].ConfigureAwait(false);
                }
                catch (Exception)
                {
                    continue;
                }
                if (rect.Width < 4 || rect.Height < 4 || !rect.Contains(new PixelPoint(x, y))) continue;
                if (rect.Width > winAbs.Width + 4 || rect.Height > winAbs.Height + 4) continue; // not inside this window
                rect = rect.Intersect(winAbs);
                if (rect.Width < 4 || rect.Height < 4) continue;

                var rel = new PixelRect(rect.X - virtualScreen.X, rect.Y - virtualScreen.Y, rect.Width, rect.Height);
                bool sameAsWindow = Math.Abs(rel.X - windowRect.X) <= 2 && Math.Abs(rel.Y - windowRect.Y) <= 2
                                    && Math.Abs(rel.Width - windowRect.Width) <= 4 && Math.Abs(rel.Height - windowRect.Height) <= 4;
                bool sameAsPrevious = result.Count > 0 && result[^1].Rect == rel;
                if (!sameAsWindow && !sameAsPrevious) result.Add(new SnapRegion(rel, window, kind));
            }

            result.Reverse(); // deepest (smallest) first
            return result;
        }

        // ---- bus and application lookup ----

        private async Task<Connection?> EnsureBusAsync()
        {
            Connection? bus = _bus;
            if (bus != null) return bus;
            try
            {
                string? sessionAddress = Address.Session;
                if (string.IsNullOrEmpty(sessionAddress)) throw new InvalidOperationException("no session bus");

                string address;
                using (var session = new Connection(sessionAddress))
                {
                    await session.ConnectAsync().ConfigureAwait(false);
                    address = await WithTimeout(session.CallMethodAsync(
                        Call(session, "org.a11y.Bus", "/org/a11y/bus", "org.a11y.Bus", "GetAddress"),
                        static (Message m, object? _) => m.GetBodyReader().ReadString()), 2000).ConfigureAwait(false);

                    // Qt applications only publish their widgets once the desktop says accessibility is in use.
                    try
                    {
                        await WithTimeout(session.CallMethodAsync(SetEnabled(session)), 1000).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // Read-only on some desktops; GTK applications do not need it.
                    }
                }
                if (string.IsNullOrEmpty(address)) throw new InvalidOperationException("no accessibility bus");

                bus = new Connection(address);
                await bus.ConnectAsync().ConfigureAwait(false);
                lock (_gate)
                {
                    _bus = bus;
                    _appByPid.Clear();
                }
                _ = bus.DisconnectedAsync().ContinueWith(_ =>
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_bus, bus)) _bus = null;
                    }
                }, TaskScheduler.Default);
                return bus;
            }
            catch (Exception ex)
            {
                // No session bus or no at-spi2-core: element detection stays off; look again in a while.
                lock (_gate)
                {
                    if (_retryAt == 0) Log.Info("Detecção de elementos indisponível (barramento de acessibilidade AT-SPI): " + ex.Message);
                    _retryAt = Environment.TickCount64 + 30000;
                }
                return null;
            }
        }

        /// <summary>The bus name of the application that owns a process, from the registry's list of applications.</summary>
        private async Task<string?> FindApplicationAsync(Connection bus, int pid)
        {
            lock (_gate)
            {
                if (_appByPid.TryGetValue(pid, out string? known) && (known != null || Environment.TickCount64 - _appsStamp < 2000))
                    return known;
            }

            List<Node> apps = await ChildrenAsync(bus, new Node("org.a11y.atspi.Registry", Root)).ConfigureAwait(false);
            var pids = new Task<uint>[apps.Count];
            for (int i = 0; i < apps.Count; i++)
            {
                pids[i] = WithTimeout(bus.CallMethodAsync(
                    CallString(bus, "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetConnectionUnixProcessID", apps[i].Bus),
                    static (Message m, object? _) => m.GetBodyReader().ReadUInt32()), CallTimeoutMs);
            }

            string? found = null;
            var map = new Dictionary<int, string?>();
            for (int i = 0; i < apps.Count; i++)
            {
                try
                {
                    int appPid = (int)await pids[i].ConfigureAwait(false);
                    map[appPid] = apps[i].Bus;
                    if (appPid == pid) found = apps[i].Bus;
                }
                catch (Exception)
                {
                    // The application went away meanwhile.
                }
            }
            lock (_gate)
            {
                _appByPid.Clear();
                foreach (var pair in map) _appByPid[pair.Key] = pair.Value;
                _appByPid[pid] = found; // remembered as "not accessible" for a moment when null
                _appsStamp = Environment.TickCount64;
            }
            return found;
        }

        /// <summary>Among the application's top-level accessibles, the one that contains the point and best matches the window.</summary>
        private async Task<Node> FindFrameAsync(Connection bus, string app, int x, int y, PixelRect winAbs)
        {
            List<Node> frames = await ChildrenAsync(bus, new Node(app, Root)).ConfigureAwait(false);
            if (frames.Count > 64) frames.RemoveRange(64, frames.Count - 64);
            var extents = new Task<PixelRect>[frames.Count];
            for (int i = 0; i < frames.Count; i++) extents[i] = ExtentsAsync(bus, frames[i]);

            Node best = default;
            long bestScore = long.MaxValue;
            for (int i = 0; i < frames.Count; i++)
            {
                PixelRect r;
                try
                {
                    r = await extents[i].ConfigureAwait(false);
                }
                catch (Exception)
                {
                    continue;
                }
                if (r.Width <= 0 || r.Height <= 0 || !r.Contains(new PixelPoint(x, y))) continue;
                long score = Math.Abs(r.X - winAbs.X) + Math.Abs(r.Y - winAbs.Y) + Math.Abs(r.Right - winAbs.Right) + Math.Abs(r.Bottom - winAbs.Bottom);
                if (score < bestScore)
                {
                    bestScore = score;
                    best = frames[i];
                }
            }
            return best;
        }

        // ---- calls ----

        private static async Task<T> WithTimeout<T>(Task<T> task, int ms)
        {
            if (await Task.WhenAny(task, Task.Delay(ms)).ConfigureAwait(false) != task) throw new TimeoutException();
            return await task.ConfigureAwait(false);
        }

        private static async Task WithTimeout(Task task, int ms)
        {
            if (await Task.WhenAny(task, Task.Delay(ms)).ConfigureAwait(false) != task) throw new TimeoutException();
            await task.ConfigureAwait(false);
        }

        private static MessageBuffer Call(Connection bus, string destination, string path, string iface, string member)
        {
            using var writer = bus.GetMessageWriter();
            writer.WriteMethodCallHeader(destination, path, iface, member);
            return writer.CreateMessage();
        }

        private static MessageBuffer CallString(Connection bus, string destination, string path, string iface, string member, string arg)
        {
            using var writer = bus.GetMessageWriter();
            writer.WriteMethodCallHeader(destination, path, iface, member, "s");
            writer.WriteString(arg);
            return writer.CreateMessage();
        }

        private static MessageBuffer SetEnabled(Connection session)
        {
            using var writer = session.GetMessageWriter();
            writer.WriteMethodCallHeader("org.a11y.Bus", "/org/a11y/bus", "org.freedesktop.DBus.Properties", "Set", "ssv");
            writer.WriteString("org.a11y.Status");
            writer.WriteString("IsEnabled");
            writer.WriteVariantBool(true);
            return writer.CreateMessage();
        }

        private static Node ReadNode(ref Reader reader)
        {
            reader.AlignStruct();
            string bus = reader.ReadString();
            string path = reader.ReadObjectPathAsString();
            return new Node(bus, path);
        }

        private static Task<List<Node>> ChildrenAsync(Connection bus, Node node)
        {
            return WithTimeout(bus.CallMethodAsync(Call(bus, node.Bus, node.Path, Accessible, "GetChildren"),
                static (Message m, object? _) =>
                {
                    var reader = m.GetBodyReader();
                    var list = new List<Node>();
                    ArrayEnd end = reader.ReadArrayStart(DBusType.Struct);
                    while (reader.HasNext(end)) list.Add(ReadNode(ref reader));
                    return list;
                }), CallTimeoutMs);
        }

        private static Task<Node> AtPointAsync(Connection bus, Node node, int x, int y)
        {
            MessageBuffer message;
            using (var writer = bus.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(node.Bus, node.Path, Component, "GetAccessibleAtPoint", "iiu");
                writer.WriteInt32(x);
                writer.WriteInt32(y);
                writer.WriteUInt32(ScreenCoords);
                message = writer.CreateMessage();
            }
            return WithTimeout(bus.CallMethodAsync(message, static (Message m, object? _) =>
            {
                var reader = m.GetBodyReader();
                return ReadNode(ref reader);
            }), CallTimeoutMs);
        }

        private static MessageBuffer GetParentMessage(Connection bus, Node node)
        {
            using var writer = bus.GetMessageWriter();
            writer.WriteMethodCallHeader(node.Bus, node.Path, "org.freedesktop.DBus.Properties", "Get", "ss");
            writer.WriteString(Accessible);
            writer.WriteString("Parent");
            return writer.CreateMessage();
        }

        private static async Task<Node> ParentAsync(Connection bus, Node node)
        {
            try
            {
                return await WithTimeout(bus.CallMethodAsync(GetParentMessage(bus, node), static (Message m, object? _) =>
                {
                    var reader = m.GetBodyReader();
                    reader.ReadSignature("(so)");
                    return ReadNode(ref reader);
                }), CallTimeoutMs).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return default;
            }
        }

        private static Task<PixelRect> ExtentsAsync(Connection bus, Node node)
        {
            MessageBuffer message;
            using (var writer = bus.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(node.Bus, node.Path, Component, "GetExtents", "u");
                writer.WriteUInt32(ScreenCoords);
                message = writer.CreateMessage();
            }
            return WithTimeout(bus.CallMethodAsync(message, static (Message m, object? _) =>
            {
                var reader = m.GetBodyReader();
                reader.AlignStruct();
                int x = reader.ReadInt32(), y = reader.ReadInt32(), w = reader.ReadInt32(), h = reader.ReadInt32();
                return new PixelRect(x, y, w, h);
            }), CallTimeoutMs);
        }

        /// <summary>The element's role in the user's language, capitalized ("Botão", "Push button"...).</summary>
        private static async Task<string> RoleAsync(Connection bus, Node node)
        {
            try
            {
                string role = await WithTimeout(bus.CallMethodAsync(Call(bus, node.Bus, node.Path, Accessible, "GetLocalizedRoleName"),
                    static (Message m, object? _) => m.GetBodyReader().ReadString()), CallTimeoutMs).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(role))
                    return char.ToUpper(role[0], CultureInfo.CurrentCulture) + role.Substring(1);
            }
            catch (Exception)
            {
            }
            return "Elemento";
        }
    }
}
