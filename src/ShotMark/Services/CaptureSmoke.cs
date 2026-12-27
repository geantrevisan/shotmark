using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using ShotMark.Capture;
using ShotMark.Core;
using ShotMark.UI;

namespace ShotMark.Services
{
    /// <summary>Self-test of the capture area: selection arithmetic, action bar keys, save names, countdown.</summary>
    internal static class CaptureSmoke
    {
        public static async Task RunAsync(Bitmap image, Action<bool, string> expect)
        {
            Geometry(expect);
            Names(expect);
            Settings(expect);
            await OverlayKeys(image, expect);
            await CountdownAndCard(image, expect);
        }

        private static void Geometry(Action<bool, string> expect)
        {
            const int W = 1600, H = 900;
            var r = new PixelRect(300, 300, 300, 200);
            PixelRect Handle(PixelRect o, int handle, int dx, int dy, int x, int y) => SelectionMath.DragHandle(o, handle, dx, dy, x, y, W, H);

            expect(Handle(r, 3, 1, 0, 595, 400) == new PixelRect(300, 300, 301, 200), "alça: 1 px do mouse deve ser 1 px da borda");
            expect(Handle(r, 0, -5, 7, 290, 312) == new PixelRect(295, 307, 305, 193), "alça: canto superior esquerdo");
            var full = new PixelRect(0, 0, W, H);
            expect(Handle(full, 3, 0, 40, W - 1, 440) == full, "alça: a última coluna se perdeu");
            expect(Handle(r, 4, 990, 390, W - 1, H - 1) == new PixelRect(300, 300, W - 300, H - 300), "alça: não alcança o canto da tela");
            expect(Handle(r, 7, -294, 0, 0, 400).X == 0, "alça: não alcança a borda esquerda");
            expect(Handle(r, 3, -400, 0, 200, 400) == new PixelRect(200, 300, 100, 200), "alça: passar da borda oposta");
            var corner = Handle(new PixelRect(W - 20, H - 20, 20, 20), 0, 25, 25, W - 1, H - 1);
            expect(corner == new PixelRect(W - 2, H - 2, 2, 2), $"alça: recolhida contra o canto saiu da tela ({corner})");

            expect(SelectionMath.Move(r, -900, 5, W, H) == new PixelRect(0, 305, 300, 200), "mover: limite da tela");
            expect(SelectionMath.Grow(r, 10, -500, W, H) == new PixelRect(300, 300, 310, 2), "redimensionar: tamanho mínimo");
            expect(SelectionMath.Grow(r, 5000, 0, W, H).Right == W, "redimensionar: limite da tela");
            expect(SelectionMath.Square(100, 100, 149, 120, W, H) == new PixelRect(100, 100, 50, 50), "quadrado: lado maior");
            expect(SelectionMath.Square(10, 100, 0, 60, W, H) == new PixelRect(0, 90, 11, 11), "quadrado: limite da tela");

            // The label is always readable: on the monitor and clear of the bar.
            var mon = new Rect(0, 0, W, H);
            var size = new Size(90, 26);
            foreach (var sel in new[] { new Rect(0, 0, W, H), new Rect(1449, 839, 151, 61), new Rect(400, 1, 20, 10), new Rect(0, 400, 1600, 10), new Rect(700, 500, 300, 200) })
            {
                double by = sel.Bottom + 80 < H ? sel.Bottom + 10 : sel.Top > 90 ? sel.Top - 56 : H - 80;
                var bar = new Rect(Math.Min(sel.X, W - 760), by, 750, 46);
                var label = new Rect(SelectionMath.PlaceLabel(sel, mon, size, new[] { bar }), size);
                expect(mon.Contains(label) && !label.Intersects(bar), $"medida da seleção {sel}: escondida em {label}");
            }
        }

        private static void Names(Action<bool, string> expect)
        {
            var types = SaveDialog.ImageTypes;
            string Fix(string name, int type) => SaveDialog.WithKnownExtension(name, types, types[type]);
            expect(Fix("Captura 2026-12-27 18.32.11", 0) == "Captura 2026-12-27 18.32.11.png", "nome sugerido sem extensão");
            expect(Fix("Captura 2026-12-27 18.32.11", 1) == "Captura 2026-12-27 18.32.11.jpg", "formato escolhido ignorado");
            expect(Fix("foto.PNG", 1) == "foto.PNG" && Fix("foto.jpeg", 0) == "foto.jpeg", "extensão digitada pelo usuário");
        }

        private static void Settings(Action<bool, string> expect)
        {
            var old = JsonSerializer.Deserialize<AppSettings>("{\"DefaultDelaySeconds\":0,\"RegionHotkey\":{\"Modifiers\":6,\"Key\":88}}")!;
            expect(old.OcrHotkey != null && old.OcrHotkey.IsEmpty, "configurações antigas: o atalho de texto deve começar vazio");
            old.OcrHotkey = new HotkeySetting(HotkeySetting.ModWin, 0x54);
            expect(old.Clone().OcrHotkey.Key == 0x54, "o atalho de texto não foi salvo");
        }

        private static async Task OverlayKeys(Bitmap image, Action<bool, string> expect)
        {
            var area = new PixelRect(0, 0, image.PixelSize.Width, image.PixelSize.Height);

            async Task<CaptureOverlay> Run(params (Key Key, KeyModifiers Mods)[] keys)
            {
                var overlay = new CaptureOverlay(image, area, new(), actionBar: true);
                var closed = overlay.ShowAsync();
                await Task.Delay(120);
                foreach (var (key, mods) in keys)
                    ((Control)overlay.Content!).RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = mods });
                if (await Task.WhenAny(closed, Task.Delay(3000)) != closed) overlay.Dismiss();
                return overlay;
            }

            var none = KeyModifiers.None;
            // Everything selected: moving is not possible, shrinking and then moving is.
            var o = await Run((Key.A, KeyModifiers.Control), (Key.Right, none), (Key.Left, KeyModifiers.Shift), (Key.Up, KeyModifiers.Shift | KeyModifiers.Control),
                (Key.Down, KeyModifiers.Control), (Key.Right, none), (Key.Up, none), (Key.T, none));
            expect(o.Action == CaptureAction.CopyText && o.Result == new PixelRect(1, 9, area.Width - 1, area.Height - 10),
                $"setas e tecla T na barra: {o.Action} {o.Result}");
            foreach (var (key, action) in new[]
            {
                (Key.C, CaptureAction.Copy), (Key.S, CaptureAction.Save), (Key.F, CaptureAction.Pin), (Key.E, CaptureAction.Edit),
                (Key.V, CaptureAction.RecordMp4), (Key.G, CaptureAction.RecordGif), (Key.R, CaptureAction.Scroll),
            })
            {
                o = await Run((Key.A, KeyModifiers.Control), (key, none));
                expect(o.Result == area && o.Action == action, $"tecla {key} na barra: {o.Action} {o.Result}");
            }
            o = await Run((Key.A, KeyModifiers.Control), (Key.Escape, none));
            expect(o.Result == null, "Esc na barra não cancelou");
        }

        private static async Task CountdownAndCard(Bitmap image, Action<bool, string> expect)
        {
            using var cancel = new CancellationTokenSource(150);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            expect(!await Countdown.RunAsync(5, "Teste", cancel.Token) && clock.ElapsedMilliseconds < 2500, "a contagem regressiva não foi cancelada");

            Toast.ShowCapture(new CaptureCard(image, "Captura copiada", "Teste", () => { }, () => { }, () => { }, () => { }, () => ""));
            await Task.Delay(150);
            expect(Toast.Hide(), "o cartão da captura não abriu");

            string file = TempImages.WritePng(image, "teste: do/cartão");
            using (var fs = File.OpenRead(file))
                expect(ImageUtil.Decode(fs).PixelSize == image.PixelSize, "arquivo para arrastar");
            File.Delete(file);
        }
    }
}
