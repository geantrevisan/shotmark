using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ShotMark.Capture;
using ShotMark.Core;
using ShotMark.Editor;
using ShotMark.Platform;
using ShotMark.UI;

namespace ShotMark.Services
{
    /// <summary>
    /// Self-test of the core layer, started with <c>ShotMark --smoke &lt;folder&gt; [sample.smk]</c>
    /// (works under <c>xvfb-run -a</c>). It builds a document with one annotation of every type, renders
    /// and exports it in every format, checks that projects round-trip, and writes pictures of the themed
    /// controls for visual inspection. Prints "SMOKE OK" or the list of failures; the exit code is 0 or 1.
    /// </summary>
    public static class SmokeTest
    {
        public static async Task<int> RunAsync(string outDir, string? samplePath = null)
        {
            var failures = new List<string>();
            void Fail(string what) => failures.Add(what);
            void Expect(bool condition, string what)
            {
                if (!condition) Fail(what);
            }
            void Step(string name, Action action)
            {
                try { action(); }
                catch (Exception ex) { Fail($"{name}: {ex.GetType().Name}: {ex.Message}"); }
            }
            async Task StepAsync(string name, Func<Task> action)
            {
                try { await action(); }
                catch (Exception ex) { Fail($"{name}: {ex.GetType().Name}: {ex.Message}"); }
            }

            try
            {
                outDir = Directory.CreateDirectory(outDir).FullName; // files found later are compared by their full path
            }
            catch (Exception ex)
            {
                Console.WriteLine($"SMOKE FAIL\n - não foi possível criar {outDir}: {ex.Message}");
                return 1;
            }
            string Out(string name) => Path.Combine(outDir, name);

            // ---- raw pixels and image operations ----------------------------------------
            const int W = 760, H = 520;
            Bitmap baseImage = null!;
            Step("imagem base", () =>
            {
                var pixels = MakeTestPixels(W, H);
                baseImage = ImageUtil.FromBgra(pixels, W, H);
                Expect(baseImage.PixelSize == new PixelSize(W, H), "FromBgra: tamanho errado");
                Expect(ImageUtil.ToBgra(baseImage).AsSpan().SequenceEqual(pixels), "FromBgra/ToBgra: os pixels opacos mudaram");

                // Straight alpha must survive untouched.
                var translucent = new byte[] { 10, 20, 30, 128, 200, 100, 50, 1, 0, 0, 0, 0, 255, 255, 255, 255 };
                var back = ImageUtil.ToBgra(ImageUtil.FromBgra(translucent, 2, 2));
                Expect(back.AsSpan().SequenceEqual(translucent), "FromBgra/ToBgra: os pixels translúcidos mudaram: " + string.Join(",", back));

                var area = ImageUtil.ToBgra(baseImage, new PixelRect(700, 500, 200, 200));
                Expect(area.Length == 60 * 20 * 4, "ToBgra(área): não limitou à imagem");
                Expect(area[0] == pixels[(500 * W + 700) * 4], "ToBgra(área): pixel errado");

                Expect(ImageUtil.Clamp(new PixelRect(-10, -10, 50, 50), baseImage) == new PixelRect(0, 0, 40, 40), "Clamp: canto");
                Expect(ImageUtil.Clamp(new PixelRect(900, 10, 50, 50), baseImage).Width == 0, "Clamp: fora da imagem");
            });

            Step("operações de imagem", () =>
            {
                var src = ImageUtil.ToBgra(baseImage);
                uint At(byte[] p, int w, int x, int y) => BitConverter.ToUInt32(p, (y * w + x) * 4);

                var crop = ImageUtil.Crop(baseImage, new PixelRect(100, 50, 200, 120));
                Expect(crop.PixelSize == new PixelSize(200, 120), "Crop: tamanho");
                Expect(At(ImageUtil.ToBgra(crop), 200, 3, 7) == At(src, W, 103, 57), "Crop: pixel");

                var right = ImageUtil.Rotate(baseImage, 90);
                Expect(right.PixelSize == new PixelSize(H, W), "Rotate 90: tamanho");
                Expect(At(ImageUtil.ToBgra(right), H, H - 1 - 20, 10) == At(src, W, 10, 20), "Rotate 90: pixel");
                var left = ImageUtil.Rotate(baseImage, -90);
                Expect(At(ImageUtil.ToBgra(left), H, 20, W - 1 - 10) == At(src, W, 10, 20), "Rotate -90: pixel");
                Expect(ImageUtil.ToBgra(ImageUtil.Rotate(right, -90)).AsSpan().SequenceEqual(src), "Rotate: ida e volta");

                var fh = ImageUtil.Flip(baseImage, true);
                Expect(At(ImageUtil.ToBgra(fh), W, W - 1 - 10, 20) == At(src, W, 10, 20), "Flip horizontal: pixel");
                var fv = ImageUtil.Flip(baseImage, false);
                Expect(At(ImageUtil.ToBgra(fv), W, 10, H - 1 - 20) == At(src, W, 10, 20), "Flip vertical: pixel");

                var small = ImageUtil.Resize(baseImage, 380, 260);
                Expect(small.PixelSize == new PixelSize(380, 260), "Resize: tamanho");
                Expect(ImageUtil.ToBgra(small).Length == 380 * 260 * 4, "Resize: leitura dos pixels");
                small.Save(Out("resize.png"));

                var thumb = ImageUtil.Thumbnail(baseImage, 160);
                Expect(Math.Max(thumb.PixelSize.Width, thumb.PixelSize.Height) == 160, "Thumbnail: tamanho");
                Expect(ReferenceEquals(ImageUtil.Thumbnail(baseImage, 4000), baseImage), "Thumbnail: imagem pequena deveria voltar igual");

                var bordered = ImageUtil.AddBorder(baseImage, 12, Color.FromRgb(0xE5, 0x39, 0x35));
                Expect(bordered.PixelSize == new PixelSize(W + 24, H + 24), "AddBorder: tamanho");
                var bp = ImageUtil.ToBgra(bordered);
                Expect(At(bp, W + 24, 3, 3) == 0xFFE53935, "AddBorder: cor da borda");
                Expect(At(bp, W + 24, 12 + 10, 12 + 20) == At(src, W, 10, 20), "AddBorder: imagem deslocada");

                var shadow = ImageUtil.AddShadow(baseImage, 40);
                Expect(shadow.PixelSize == new PixelSize(W + 80, H + 80), "AddShadow: tamanho");
                var sp = ImageUtil.ToBgra(shadow);
                Expect(sp[3] == 0, "AddShadow: o canto deveria ser transparente");
                Expect(At(sp, W + 80, 40 + 10, 40 + 20) == At(src, W, 10, 20), "AddShadow: imagem alterada");
                int below = sp[((H + 40 + 8) * (W + 80) + (W + 80) / 2) * 4 + 3];
                Expect(below > 20 && below < 130, $"AddShadow: sombra abaixo da imagem (alfa {below})");
                ImageUtil.SaveImage(shadow, Out("shadow.png"));

                var normalized = ImageUtil.Normalize(shadow, dropAlpha: true);
                Expect(ImageUtil.ToBgra(normalized)[3] == 255, "Normalize(dropAlpha): alfa");

                var blocks = ImageUtil.Downsample(baseImage, new PixelRect(0, 0, 100, 100), 10, 10);
                Expect(blocks.PixelSize == new PixelSize(10, 10), "Downsample: tamanho");
            });

            // ---- document with every annotation type ------------------------------------
            var doc = new CaptureDocument(baseImage);
            Step("anotações", () => doc.Annotations.AddRange(MakeAnnotations()));

            Bitmap flat = baseImage;
            Step("flatten", () =>
            {
                flat = ImageUtil.Flatten(doc.Image, doc.Annotations);
                Expect(flat.PixelSize == new PixelSize(W, H), "Flatten: tamanho");
                ImageUtil.SaveImage(flat, Out("flatten.png"));
                var before = ImageUtil.ToBgra(baseImage);
                var after = ImageUtil.ToBgra(flat);
                Expect(after.Length == before.Length, "Flatten: leitura dos pixels");
                Expect(!after.AsSpan().SequenceEqual(before), "Flatten: nada foi desenhado");

                // A hidden layer must not be drawn; a faded one must be.
                var hidden = new RectangleAnnotation { X1 = 0, Y1 = 0, X2 = 50, Y2 = 50, Filled = true, Visible = false };
                var onlyHidden = ImageUtil.ToBgra(ImageUtil.Flatten(baseImage, new Annotation[] { hidden }));
                Expect(onlyHidden.AsSpan().SequenceEqual(before), "Flatten: camada oculta foi desenhada");
                hidden.Visible = true;
                hidden.Opacity = 0.5;
                hidden.ColorHex = "#FF00FF00";
                var faded = ImageUtil.ToBgra(ImageUtil.Flatten(baseImage, new Annotation[] { hidden }));
                int g = faded[(20 * W + 20) * 4 + 1], g0 = before[(20 * W + 20) * 4 + 1];
                Expect(Math.Abs(g - (g0 + 255) / 2) <= 3, $"Flatten: opacidade de 50 % (verde {g}, base {g0})");
            });

            Step("leitura rápida dos pixels", () =>
            {
                // Reading the pixels of a rendered image must not fall back to the slow PNG route.
                var sw = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < 20; i++) ImageUtil.ToBgra(flat);
                double ms = sw.Elapsed.TotalMilliseconds / 20;
                Console.WriteLine($"ToBgra de {W}×{H} renderizado: {ms:0.00} ms");
                Expect(ms < 8, $"ToBgra de imagem renderizada está lento ({ms:0.0} ms)");
            });

            Step("exportação", () =>
            {
                var flatPixels = ImageUtil.ToBgra(flat);
                foreach (var name in new[] { "test.jpg", "test.bmp", "test.tif", "test.gif", "test.png" })
                {
                    ImageUtil.SaveImage(flat, Out(name));
                    var loaded = ImageUtil.LoadFile(Out(name));
                    Expect(loaded.PixelSize == flat.PixelSize, $"{name}: tamanho ao reabrir");
                    var p = ImageUtil.ToBgra(loaded);
                    if (name.EndsWith(".jpg") || name.EndsWith(".gif"))
                    {
                        // Lossy formats: the picture must still be close to the original.
                        long diff = 0;
                        for (int i = 0; i < p.Length; i++) diff += Math.Abs(p[i] - flatPixels[i]);
                        double mean = (double)diff / p.Length;
                        Expect(mean < (name.EndsWith(".gif") ? 6.0 : 4.0), $"{name}: diferença média {mean:0.00} por canal");
                    }
                    else
                    {
                        Expect(p.AsSpan().SequenceEqual(flatPixels), $"{name}: os pixels mudaram ao reabrir");
                    }
                }

                // Transparency: PNG and TIFF keep it, the others get a white background.
                var shadow = ImageUtil.AddShadow(ImageUtil.Crop(baseImage, new PixelRect(0, 0, 120, 80)), 20);
                var sp = ImageUtil.ToBgra(shadow);
                ImageUtil.SaveImage(shadow, Out("alpha.tif"));
                Expect(ImageUtil.ToBgra(ImageUtil.LoadFile(Out("alpha.tif"))).AsSpan().SequenceEqual(sp), "alpha.tif: transparência alterada");
                ImageUtil.SaveImage(shadow, Out("alpha.png"));
                Expect(ImageUtil.ToBgra(ImageUtil.LoadFile(Out("alpha.png"))).AsSpan().SequenceEqual(sp), "alpha.png: transparência alterada");
                ImageUtil.SaveImage(shadow, Out("alpha.bmp"));
                var bmp = ImageUtil.ToBgra(ImageUtil.LoadFile(Out("alpha.bmp")));
                Expect(bmp[0] == 255 && bmp[1] == 255 && bmp[2] == 255 && bmp[3] == 255, "alpha.bmp: o fundo deveria ser branco");

                PdfWriter.WriteImage(flat, Out("test.pdf"), 92);
                var pdf = File.ReadAllBytes(Out("test.pdf"));
                string head = System.Text.Encoding.ASCII.GetString(pdf, 0, 8), tail = System.Text.Encoding.ASCII.GetString(pdf, pdf.Length - 6, 6);
                Expect(head.StartsWith("%PDF-1.4") && tail.Contains("%%EOF"), "test.pdf: estrutura");
                Expect(pdf.Length > 5000, "test.pdf: pequeno demais");
            });

            Step("GIF animado", () =>
            {
                var gif = new GifWriter();
                gif.AddFrame(flat, 400);
                gif.AddFrame(ImageUtil.ToBgra(baseImage), W, H, 400);
                gif.AddFrame(ImageUtil.Flip(flat, true), 100);
                gif.SetLastDelay(800);
                Expect(gif.FrameCount == 3, "GifWriter: contagem de quadros");
                gif.Save(Out("anim.gif"));
                using var codec = SkiaSharp.SKCodec.Create(Out("anim.gif"));
                Expect(codec != null && codec.FrameCount == 3, "anim.gif: deveria ter 3 quadros");
                Expect(codec != null && codec.Info.Width == W && codec.Info.Height == H, "anim.gif: tamanho");
                Expect(codec != null && codec.FrameInfo[2].Duration == 800 && codec.FrameInfo[0].Duration == 400, "anim.gif: duração dos quadros");
                Expect(codec != null && codec.RepetitionCount == -1, "anim.gif: deveria repetir para sempre");
            });

            // ---- project files -----------------------------------------------------------
            Step("projeto .smk", () =>
            {
                string path = Out("test.smk");
                DocumentStore.Save(doc, path);
                Expect(doc.FilePath == path, "Save: FilePath");
                var loaded = DocumentStore.Load(path);
                Expect(loaded.Id == doc.Id, "Load: Id");
                Expect(loaded.Annotations.Count == doc.Annotations.Count, $"Load: {loaded.Annotations.Count} anotações em vez de {doc.Annotations.Count}");
                Expect(loaded.Annotations.Select(a => a.GetType()).SequenceEqual(doc.Annotations.Select(a => a.GetType())), "Load: tipos das anotações");
                Expect(AnnotationSerializer.Serialize(loaded.Annotations) == AnnotationSerializer.Serialize(doc.Annotations), "Load: o conteúdo das anotações mudou");
                Expect(ImageUtil.ToBgra(loaded.Image).AsSpan().SequenceEqual(ImageUtil.ToBgra(doc.Image)), "Load: a imagem mudou");
                var types = loaded.Annotations.Select(a => a.GetType()).Distinct().Count();
                Expect(types == 13, $"Load: {types} tipos de anotação em vez de 13");

                var preview = DocumentStore.LoadPreview(path, 160);
                Expect(preview != null && preview.PixelSize.Width == 160, "LoadPreview: largura");

                // Loading must work off the UI thread (the app opens projects in the background).
                var background = Task.Run(() => DocumentStore.Load(path)).GetAwaiter().GetResult();
                Expect(background.Annotations.Count == doc.Annotations.Count, "Load em segundo plano");

                var again = ImageUtil.Flatten(loaded.Image, loaded.Annotations);
                Expect(ImageUtil.ToBgra(again).AsSpan().SequenceEqual(ImageUtil.ToBgra(flat)), "Load: o desenho do projeto reaberto é diferente");

                var clone = AnnotationSerializer.Clone(doc.Annotations);
                Expect(clone.Count == doc.Annotations.Count && !ReferenceEquals(clone[0], doc.Annotations[0]), "Clone");
            });

            await StepAsync("salvar em segundo plano", async () =>
            {
                // Each save keeps the state of its own moment, and the last one asked for stays on disk.
                string path = Out("background.smk");
                var edited = new CaptureDocument(baseImage);
                var saves = new List<Task>();
                for (int i = 1; i <= 5; i++)
                {
                    edited.Annotations.Add(new RectangleAnnotation { X1 = i, Y1 = i, X2 = 100, Y2 = 80 });
                    saves.Add(DocumentStore.SaveAsync(edited, path));
                }
                Expect(edited.FilePath == path, "SaveAsync: FilePath deveria valer na hora");
                edited.Annotations.Clear(); // edits made after asking must not reach the file
                Expect(DocumentStore.Load(path).Annotations.Count == 5, "SaveAsync: Load não esperou a última gravação");
                await Task.WhenAll(saves);
                Expect(!DocumentStore.IsPending(path), "SaveAsync: continua pendente depois de gravar");
                Expect(!File.Exists(path + ".tmp"), "SaveAsync: sobrou arquivo temporário");

                // A failed save is reported, and does not stop the next ones.
                bool failed = false;
                try { await DocumentStore.SaveAsync(new CaptureDocument(baseImage), Path.Combine(path, "dentro-de-um-arquivo.smk")); }
                catch (Exception) { failed = true; }
                Expect(failed, "SaveAsync: a falha não foi informada");
                await DocumentStore.SaveAsync(edited, path);
                Expect(DocumentStore.Load(path).Annotations.Count == 0, "SaveAsync: parou depois de uma falha");
            });

            Step("PNG rápido e transparência", () =>
            {
                var translucent = ImageUtil.AddShadow(ImageUtil.Crop(baseImage, new PixelRect(0, 0, 121, 83)), 20);
                foreach (var (image, name) in new[] { (baseImage, "opaca"), (translucent, "com sombra") })
                {
                    var decoded = ImageUtil.Decode(new MemoryStream(ImageUtil.EncodePngFast(image)));
                    Expect(ImageUtil.ToBgra(decoded).AsSpan().SequenceEqual(ImageUtil.ToBgra(image)), $"EncodePngFast: os pixels mudaram (imagem {name})");
                    Expect(ReferenceEquals(ImageUtil.CachedPng(image), ImageUtil.CachedPng(image)), "CachedPng: compactou duas vezes");
                }

                // Every position matters: whole SIMD blocks and the leftover pixels at the end.
                var pixels = new byte[37 * 4];
                Array.Fill(pixels, (byte)255);
                Expect(ImageUtil.IsOpaque(pixels), "IsOpaque: imagem opaca");
                for (int i = 0; i < 37; i++)
                {
                    pixels[i * 4 + 3] = 254;
                    Expect(!ImageUtil.IsOpaque(pixels), $"IsOpaque: pixel {i}");
                    pixels[i * 4 + 3] = 255;
                }
                var dark = new byte[37 * 4];
                ImageUtil.MakeOpaque(dark);
                Expect(ImageUtil.IsOpaque(dark) && dark.Where((_, i) => i % 4 != 3).All(b => b == 0), "MakeOpaque");
            });

            Step("formato da versão Windows", () =>
            {
                // Exactly what ShotMark 1.1.0 for Windows writes into document.json.
                var list = AnnotationSerializer.Deserialize(LegacyJson);
                Expect(list.Count == 12, $"JSON antigo: {list.Count} anotações em vez de 12");
                Expect(list.Select(a => a.GetType()).Distinct().Count() == 12, "JSON antigo: tipos");
                Expect(list[0] is ArrowAnnotation { DoubleHead: true, Curve: 12.5, X2: 200, Dashed: true, Opacity: 0.8, ColorHex: "#FF1E88E5" }, "JSON antigo: seta");
                Expect(list.OfType<TextAnnotation>().First() is { Text: "Olá", FontFamilyName: "Segoe UI", Callout: true, TailX: 40 }, "JSON antigo: texto");
                Expect(list.OfType<FreehandAnnotation>().First().Points.Count == 2, "JSON antigo: pontos da caneta");
                Expect(list.OfType<StampAnnotation>().First().Kind == "star", "JSON antigo: carimbo");
                string json = AnnotationSerializer.Serialize(list);
                foreach (var key in new[] { "\"type\": \"arrow\"", "\"type\": \"pixelate\"", "\"colorHex\"", "\"fontFamilyName\"", "\"blockSize\"", "\"tailX\"", "\"doubleHead\"" })
                {
                    Expect(json.Contains(key), $"JSON: falta {key}");
                }
                ImageUtil.Flatten(baseImage, list).Save(Out("legacy-json.png"));
            });

            Step("geometria das anotações", () =>
            {
                var arrow = new ArrowAnnotation { X1 = 0, Y1 = 0, X2 = 100, Y2 = 0 };
                Expect(arrow.HitTest(new Point(50, 3)) && !arrow.HitTest(new Point(50, 30)), "Seta: HitTest");
                arrow.DragHandle(2, new Point(50, 20));
                Expect(Math.Abs(Math.Abs(arrow.Curve) - 20) < 1e-6, "Seta: curva pelo ponto do meio");
                Expect(arrow.GetBounds().Height >= 19.9, "Seta: limites com curva");
                var rect = new RectangleAnnotation { X1 = 100, Y1 = 80, X2 = 20, Y2 = 10 };
                Expect(rect.Area == new Rect(20, 10, 80, 70), "Retângulo: Area normalizada");
                Expect(rect.HitTest(new Point(20, 40)) && !rect.HitTest(new Point(60, 45)), "Retângulo: só a borda responde");
                rect.Normalize();
                Expect(rect.X1 == 20 && rect.Y2 == 80, "Retângulo: Normalize");
                var text = new TextAnnotation { X = 10, Y = 10, Text = "Texto de teste" };
                var box = text.GetBox();
                Expect(box.Width > 40 && box.Height > 15, $"Texto: medida {box.Width:0}×{box.Height:0}");
                text.TransformPoints(p => new Point(p.X + 100, p.Y));
                Expect(Math.Abs(text.X - 110) < 1e-6, "Texto: TransformPoints");
                var free = new FreehandAnnotation();
                Expect(free.GetBounds() == default, "Caneta vazia: limites");
                var spot = new SpotlightAnnotation { X1 = 0, Y1 = 0, X2 = 100, Y2 = 100 };
                Expect(spot.HitTest(new Point(2, 50)) && !spot.HitTest(new Point(50, 50)), "Holofote: HitTest");
            });

            // ---- settings, keys, services ------------------------------------------------
            Step("teclas e atalhos", () =>
            {
                foreach (Key key in Enum.GetValues(typeof(Key)))
                {
                    uint vk = KeyMap.ToVirtualKey(key);
                    if (vk != 0) Expect(KeyMap.ToVirtualKey(KeyMap.FromVirtualKey(vk)) == vk, $"KeyMap: {key}");
                }
                Expect(KeyMap.FromVirtualKey(0x58) == Key.X && KeyMap.ToVirtualKey(Key.Snapshot) == 0x2C, "KeyMap: X / Print Screen");
                Expect(KeyMap.ToVirtualKey(Key.F12) == 0x7B && KeyMap.ToVirtualKey(Key.NumPad5) == 0x65 && KeyMap.ToVirtualKey(Key.OemPlus) == 0xBB, "KeyMap: F12 / NumPad5 / +");
                Expect(new HotkeySetting(HotkeySetting.ModControl | HotkeySetting.ModShift, 0x58).ToString() == "Ctrl + Shift + X", "HotkeySetting: Ctrl + Shift + X");
                Expect(new HotkeySetting(HotkeySetting.ModAlt, 0x2C).ToString() == "Alt + Print Screen", "HotkeySetting: Print Screen");
                Expect(new HotkeySetting(HotkeySetting.ModWin, 0x35).ToString() == "Win + 5", "HotkeySetting: dígito");
                Expect(new HotkeySetting().ToString() == "Nenhum", "HotkeySetting: vazio");
                Expect(KeyMap.ToModifiers(KeyModifiers.Control | KeyModifiers.Alt) == (HotkeySetting.ModControl | HotkeySetting.ModAlt), "KeyMap: modificadores");
                Expect(KeyMap.FromModifiers(HotkeySetting.ModShift | HotkeySetting.ModWin) == (KeyModifiers.Shift | KeyModifiers.Meta), "KeyMap: modificadores (volta)");
            });

            Step("configurações e serviços", () =>
            {
                var s = new AppSettings();
                var clone = s.Clone();
                Expect(clone.RegionHotkey.Key == 0x58 && clone.JpegQuality == 92 && clone.ExportFormat == "png", "AppSettings: Clone");
                Expect(s.BuildFileName(new DateTime(2026, 3, 4, 5, 6, 7)) == "Captura 2026-03-04 05.06.07", "AppSettings: BuildFileName");
                Expect(ColorUtil.ToHex(ColorUtil.Parse("#FFE53935")) == "#FFE53935" && ColorUtil.Parse("bobagem") == Colors.Red, "ColorUtil");
                Expect(UpdateService.ParseVersion("v1.2.3-beta") == new Version(1, 2, 3) && UpdateService.ParseVersion("1.4") == new Version(1, 4, 0), "UpdateService.ParseVersion");
                Expect(UpdateService.CurrentVersion >= new Version(1, 0, 0), $"Versão do app: {UpdateService.Format(UpdateService.CurrentVersion)}");
                Expect(ReleaseNotes.Body.StartsWith("## "), "ReleaseNotes: CHANGELOG.md não está embutido");
                Expect(Fonts.Resolve("Fonte Que Não Existe 123").Name == Fonts.Default.Name, "Fonts: fonte ausente deveria virar a padrão");
                Expect(Fonts.InstalledFamilies.Count > 0, "Fonts: nenhuma fonte instalada encontrada");

                var history = new EditHistory();
                history.Push(new EditorSnapshot(baseImage, Array.Empty<Annotation>()));
                Expect(history.CanUndo && history.Undo(new EditorSnapshot(flat, doc.Annotations))!.RestoreAnnotations().Count == 0 && history.CanRedo, "EditHistory");

                var platform = new NullPlatform();
                Expect(platform.Monitors.Count > 0 && platform.VirtualScreen.Width > 0, "NullPlatform: monitores");
                Expect(!platform.CreateHotkeys().Register(HotkeySetting.ModControl, 0x58, () => { }), "NullPlatform: atalhos");
                Expect(PlatformFactory.Create() != null && PlatformServices.Current != null, "PlatformFactory");
            });

            Step("ícone", () =>
            {
                AppIcon.Bitmap(256).Save(Out("icon.png"));
                var small = ImageUtil.ToBgra(AppIcon.Bitmap(32));
                Expect(small[3] == 0, "Ícone: o canto deveria ser transparente");
                int c = (16 * 32 + 16) * 4;
                Expect(small[c] > 240 && small[c + 1] > 240 && small[c + 2] > 240, "Ícone: ponto branco no centro");
                int e = (16 * 32 + 4) * 4;
                Expect(small[e] > 200 && small[e + 2] < 100, "Ícone: círculo azul");
                using var ico = new MemoryStream();
                AppIcon.WriteIco(ico, 16, 32, 256);
                Expect(ico.Length > 500 && AppIcon.Window != null, "Ícone: .ico");
            });

            await StepAsync("núcleo e arquivos", () => SmokeTestCore.RunAsync(Out("nucleo"), Expect));
            Step("ocultação de dados", () => CheckRedaction(baseImage, Expect));
            Step("gestos do editor", () => CheckEditorGestures(baseImage, Expect, Out));
            await StepAsync("configurações mescladas, atualização e OCR em faixas", () => TestSettingsAndUpdates(Expect, Out("update")));
            await StepAsync("captura", () => CaptureSmoke.RunAsync(baseImage, Expect));
            await StepAsync("janela do editor", () => EditorSmoke.RunAsync(baseImage, outDir, Expect));
            Step("gravação: GIF", () => RecordingSmoke.Gif(outDir, Expect));
            Step("gravação: janelas e tamanho", () => RecordingSmoke.Placement(Expect));
            await StepAsync("gravação", () => Task.Run(() => RecordingSmoke.Recorder(outDir, Expect)));
            await StepAsync("captura com rolagem", () => Task.Run(() => ScrollSmoke.RunAsync(Fail)));

            // ---- optional sample from the Windows version ---------------------------------
            string? sample = samplePath ?? (File.Exists(Out("sample.smk")) ? Out("sample.smk") : null);
            if (sample != null)
            {
                Step("documento de exemplo", () =>
                {
                    var s = DocumentStore.Load(sample);
                    ImageUtil.Flatten(s.Image, s.Annotations).Save(Out("sample-flatten.png"));
                    Console.WriteLine($"exemplo: {s.Image.PixelSize.Width}×{s.Image.PixelSize.Height}, {s.Annotations.Count} anotações ({string.Join(", ", s.Annotations.Select(a => a.TypeName))})");
                });
            }

            // Optional: TIFF files made by other programs, each next to a PNG with the same picture (ref-*.tif + ref-*.png).
            foreach (var tif in Directory.GetFiles(outDir, "ref-*.tif"))
            {
                Step(Path.GetFileName(tif), () =>
                {
                    var image = ImageUtil.LoadFile(tif);
                    string png = Path.ChangeExtension(tif, ".png");
                    if (File.Exists(png))
                        Expect(ImageUtil.ToBgra(image).AsSpan().SequenceEqual(ImageUtil.ToBgra(ImageUtil.LoadFile(png))), $"{Path.GetFileName(tif)}: difere do PNG de referência");
                });
            }

            // ---- themed controls (pictures to look at) -------------------------------------
            await StepAsync("tema", async () =>
            {
                var window = new Window
                {
                    Title = "ShotMark – estilos",
                    Icon = AppIcon.Window,
                    Width = 980,
                    Height = 640,
                    FontSize = 13,
                    Content = BuildGallery(),
                };
                window.Show();
                await Settle();
                Snapshot(window, Out("styles.png"));

                // A real context menu (a popup window of its own), with a submenu, a checked and a disabled item.
                var menu = new ContextMenu();
                menu.Items.Add(new MenuItem { Header = "Copiar imagem", InputGesture = KeyGesture.Parse("Ctrl+Shift+C"), Icon = new Icon { Data = Icons.Copy, Size = 16 } });
                menu.Items.Add(new MenuItem { Header = "Usar a tecla Print Screen", ToggleType = MenuItemToggleType.CheckBox, IsChecked = true });
                menu.Items.Add(new Separator());
                var sub = new MenuItem { Header = "Captura com atraso" };
                sub.Items.Add(new MenuItem { Header = "3 segundos" });
                sub.Items.Add(new MenuItem { Header = "5 segundos" });
                menu.Items.Add(sub);
                menu.Items.Add(new MenuItem { Header = "Redimensionar…", IsEnabled = false });
                var host = (Control)window.Content!;
                host.ContextMenu = menu;
                menu.Open(host);
                await Settle();
                if (menu.GetVisualRoot() is TopLevel popup && !ReferenceEquals(popup, window))
                {
                    Expect(popup.ClientSize.Width >= 200 && popup.ClientSize.Height > 100, $"ContextMenu: tamanho {popup.ClientSize}");
                    SnapshotVisual(popup, Out("contextmenu.png"));
                }
                else
                {
                    Fail("ContextMenu: não abriu em uma janela própria");
                }
                menu.Close();
                window.Close();

                var notes = new Window { Width = 560, Height = 520, Padding = new Thickness(18), Content = MarkdownView.Create(MarkdownSample + "\n" + ReleaseNotes.Body) };
                notes.Show();
                await Settle();
                Snapshot(notes, Out("markdown.png"));
                notes.Close();
            });

            await StepAsync("caixa de mensagem", async () =>
            {
                var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
                var task = MessageBox.ShowAsync(null, "Deseja salvar as alterações antes de fechar?\n\nEste é um teste da caixa de mensagem.",
                    "ShotMark", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                await Settle();
                var box = desktop?.Windows.LastOrDefault(w => w.IsVisible);
                Expect(box != null, "MessageBox: a janela não abriu");
                if (box != null)
                {
                    Snapshot(box, Out("messagebox.png"));
                    box.Close();
                }
                var result = await task;
                Expect(result == MessageBoxResult.Cancel, $"MessageBox: fechar deveria dar Cancel, deu {result}");

                var error = MessageBox.ShowAsync(null, "Não foi possível abrir o arquivo.", "ShotMark", MessageBoxButtons.Ok, MessageBoxIcon.Error);
                await Settle();
                var errorBox = desktop?.Windows.LastOrDefault(w => w.IsVisible);
                if (errorBox != null)
                {
                    Snapshot(errorBox, Out("messagebox-error.png"));
                    var ok = errorBox.GetLogicalDescendantsOfType<Button>().FirstOrDefault();
                    ok?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                }
                Expect(await error == MessageBoxResult.Ok, "MessageBox: OK");
            });

            if (failures.Count == 0)
            {
                Console.WriteLine("SMOKE OK");
                return 0;
            }
            Console.WriteLine("SMOKE FAIL");
            foreach (var f in failures) Console.WriteLine(" - " + f);
            return 1;
        }

        private static IEnumerable<T> GetLogicalDescendantsOfType<T>(this Avalonia.LogicalTree.ILogical root) where T : class
        {
            foreach (var child in root.LogicalChildren)
            {
                if (child is T match) yield return match;
                foreach (var nested in child.GetLogicalDescendantsOfType<T>()) yield return nested;
            }
        }

        private static async Task Settle()
        {
            await Task.Delay(250);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }

        private static void SnapshotVisual(TopLevel root, string path)
        {
            double scale = root.RenderScaling > 0 ? root.RenderScaling : 1.0;
            var size = new PixelSize(Math.Max(1, (int)Math.Ceiling(root.ClientSize.Width * scale)), Math.Max(1, (int)Math.Ceiling(root.ClientSize.Height * scale)));
            using var rtb = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
            rtb.Render(root);
            rtb.Save(path);
        }

        private static void Snapshot(Window window, string path)
        {
            double scale = window.RenderScaling > 0 ? window.RenderScaling : 1.0;
            var size = new PixelSize(Math.Max(1, (int)Math.Ceiling(window.ClientSize.Width * scale)), Math.Max(1, (int)Math.Ceiling(window.ClientSize.Height * scale)));
            using var rtb = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
            rtb.Render(window);
            rtb.Save(path);
        }

        // ---- annotations -----------------------------------------------------------------

        /// <summary>
        /// The picture must be the same whatever the covered pixels are, with every effect that could show them.
        /// </summary>
        private static void CheckRedaction(Bitmap image, Action<bool, string> expect)
        {
            int w = image.PixelSize.Width, h = image.PixelSize.Height;
            var area = new Rect(400.4, 310.6, 120.3, 60.2);
            var px = Geo.ToPixelRect(area);
            var other = ImageUtil.ToBgra(image);
            var random = new Random(7);
            for (int y = px.Y; y < px.Bottom; y++)
            {
                for (int x = px.X; x < px.Right; x++)
                {
                    for (int c = 0; c < 3; c++) other[(y * w + x) * 4 + c] = (byte)random.Next(256);
                }
            }
            var changed = ImageUtil.FromBgra(other, w, h);

            T Over<T>(T a, double grow = 0) where T : TwoPointAnnotation
            {
                var r = area.Inflate(grow);
                a.X1 = r.Right; a.Y1 = r.Bottom; a.X2 = r.X; a.Y2 = r.Y; // drawn backwards on purpose
                return a;
            }
            bool Same(params Annotation[] layers) =>
                ImageUtil.ToBgra(ImageUtil.Flatten(image, AnnotationSerializer.Clone(layers.ToList()))).AsSpan()
                    .SequenceEqual(ImageUtil.ToBgra(ImageUtil.Flatten(changed, AnnotationSerializer.Clone(layers.ToList()))));

            Bitmap Alone(Bitmap source)
            {
                var clear = new byte[w * h * 4];
                var inside = ImageUtil.ToBgra(source, px);
                for (int y = 0; y < px.Height; y++) Array.Copy(inside, y * px.Width * 4, clear, ((px.Y + y) * w + px.X) * 4, px.Width * 4);
                return ImageUtil.FromBgra(clear, w, h);
            }

            var covers = new Func<Annotation>[]
            {
                () => Over(new RedactAnnotation { Opacity = 0.2, ColorHex = "#40FF0000" }),
                () => Over(new PixelateAnnotation { Opacity = 0.2, Seed = 5 }),
                () => Over(new PixelateAnnotation { BlockSize = 30 }), // file of an older version: no seed
                () => Over(new RectangleAnnotation { Filled = true, Thickness = 2 }),
            };
            expect(!Same(), "Ocultação: o teste não detecta diferença nenhuma");
            expect(!Same(Over(new BlurAnnotation())), "Desfoque: deveria depender da imagem");
            foreach (var cover in covers)
            {
                string name = cover().TypeName;
                var lens = Over(new MagnifyAnnotation(), 30);
                var blur = Over(new BlurAnnotation { Strength = 4 }, 9);
                expect(Same(cover()), $"{name}: o resultado depende dos dados escondidos");
                expect(Same(cover(), lens), $"{name}: a lupa por cima mostra os dados");
                expect(Same(lens, cover()), $"{name}: a lupa por baixo mostra os dados");
                expect(Same(cover(), blur), $"{name}: o desfoque por cima mostra os dados");
                expect(Same(blur, cover()), $"{name}: o desfoque por baixo mostra os dados");
                expect(Same(cover(), blur, lens), $"{name}: a lupa sobre o desfoque mostra os dados");
                // Next to it, a second mosaic must not take its colours from what the first one hides.
                var beside = new PixelateAnnotation { X1 = px.Right, Y1 = px.Y, X2 = px.Right + 80, Y2 = px.Bottom, Seed = 9 };
                expect(Same(cover(), beside) && Same(beside, cover()), $"{name}: o mosaico vizinho usa os dados");
                foreach (double zoom in new[] { 1.5, 2, 3.7 })
                {
                    var odd = new MagnifyAnnotation { X1 = 380, Y1 = 290, X2 = 451, Y2 = 354, Zoom = zoom };
                    expect(Same(cover(), odd) && Same(odd, cover()), $"{name}: a borda aparece na lupa de {zoom}×");
                }
                // Transparent around the area (a shadow, rounded corners): the hidden pixels must not show through there.
                var clear = new MagnifyAnnotation { X1 = 380, Y1 = 290, X2 = 451, Y2 = 354, Zoom = 1.5 };
                expect(ImageUtil.ToBgra(ImageUtil.Flatten(Alone(image), new[] { cover(), clear })).AsSpan()
                        .SequenceEqual(ImageUtil.ToBgra(ImageUtil.Flatten(Alone(changed), new[] { cover(), clear }))),
                    $"{name}: os dados aparecem na lupa sobre uma imagem transparente");
                if (!cover().AlwaysOpaque) continue;
                foreach (double scale in new[] { 0.13, 0.5, 0.9, 1.3, 2, 8 })
                {
                    byte[] Scaled(Bitmap source)
                    {
                        source = ImageUtil.Crop(source, new PixelRect(330, 270, 250, 150)); // small: 8× is a lot of pixels
                        var size = new PixelSize((int)(source.PixelSize.Width * scale), (int)(source.PixelSize.Height * scale));
                        double sx = (double)size.Width / source.PixelSize.Width, sy = (double)size.Height / source.PixelSize.Height;
                        var canvas = new EditorCanvas();
                        var doc = new CaptureDocument(source) { Annotations = { cover() } };
                        doc.Annotations[0].Offset(-330, -270);
                        canvas.SetDocument(doc);
                        canvas.TransformImage(i => ImageUtil.Resize(i, size.Width, size.Height), p => new Point(p.X * sx, p.Y * sy), scale);
                        return ImageUtil.ToBgra(ImageUtil.Flatten(doc.Image, doc.Annotations));
                    }
                    expect(Scaled(image).AsSpan().SequenceEqual(Scaled(changed)), $"{name}: redimensionar para {scale:P0} descobre a borda");
                }
            }

            // Every partly covered pixel is painted, and with one flat colour.
            var bar = ImageUtil.ToBgra(ImageUtil.Flatten(image, new[] { Over(new RedactAnnotation()) }));
            bool black = true;
            for (int y = px.Y; y < px.Bottom; y++)
            {
                for (int x = px.X; x < px.Right; x++) black &= BitConverter.ToUInt32(bar, (y * w + x) * 4) == 0xFF000000;
            }
            expect(black, "Tarja: a área não ficou toda preta");

            // The mosaic is stable, still looks like one, and depends on the seed.
            var mosaic = Over(new PixelateAnnotation { Seed = 1234 });
            byte[] Drawn(Annotation a) => ImageUtil.ToBgra(ImageUtil.Flatten(image, new[] { a }), px);
            var first = Drawn(mosaic);
            expect(first.AsSpan().SequenceEqual(Drawn(AnnotationSerializer.Clone(new List<Annotation> { mosaic })[0])), "Pixelização: muda a cada vez");
            uint Pixel(int x, int y) => BitConverter.ToUInt32(first, (y * px.Width + x) * 4);
            expect(Pixel(0, 0) == Pixel(11, 11) && Pixel(12, 0) == Pixel(23, 11), "Pixelização: os blocos não são uniformes");
            var tones = new HashSet<uint>();
            for (int y = 0; y < px.Height; y += 12) for (int x = 0; x < px.Width; x += 12) tones.Add(Pixel(x, y));
            expect(tones.Count > 30, $"Pixelização: só {tones.Count} tons");
            mosaic.Seed++;
            expect(!first.AsSpan().SequenceEqual(Drawn(mosaic)), "Pixelização: a semente não muda o desenho");
            var whole = new PixelateAnnotation { X2 = w, Y2 = h, Seed = 3 };
            expect(ImageUtil.ToBgra(ImageUtil.Flatten(image, new[] { whole })).AsSpan().SequenceEqual(ImageUtil.ToBgra(ImageUtil.Flatten(changed, new[] { whole }))),
                "Pixelização da imagem inteira: usa os dados");

            // Two spotlights light both areas and dim the rest once.
            byte At(Bitmap b, int x, int y) => ImageUtil.ToBgra(b, new PixelRect(x, y, 1, 1))[0];
            var one = new SpotlightAnnotation { X1 = 20, Y1 = 20, X2 = 120, Y2 = 120 };
            var two = new SpotlightAnnotation { X1 = 200, Y1 = 20, X2 = 300, Y2 = 120 };
            var lit = ImageUtil.Flatten(image, new[] { one, two });
            var single = ImageUtil.Flatten(image, new[] { one });
            expect(At(lit, 70, 70) == At(image, 70, 70) && At(lit, 250, 70) == At(image, 250, 70), "Holofotes: um escurece a área do outro");
            expect(At(lit, 160, 200) == At(single, 160, 200) && At(lit, 160, 200) < At(image, 160, 200), "Holofotes: o fundo escureceu duas vezes");

            // Resizing the image keeps the middle of the text where it belongs.
            foreach (double factor in new[] { 0.5, 2.0 })
            {
                foreach (bool callout in new[] { false, true })
                {
                    var text = new TextAnnotation { X = 100, Y = 60, Text = "Um rótulo comprido", FontSize = 40, Callout = callout };
                    var center = text.GetBox().Center;
                    text.TransformPoints(p => new Point(p.X * factor, p.Y * factor));
                    text.ScaleSizes(factor);
                    expect(Geo.Diff(text.GetBox().Center, center * factor).Length < 0.01, $"{text.TypeName}: saiu do lugar ao redimensionar para {factor:P0}");
                }
            }

            var ellipse = new EllipseAnnotation { X1 = 0, Y1 = 0, X2 = 200, Y2 = 100 };
            expect(ellipse.HitTest(new Point(0, 50)) && ellipse.HitTest(new Point(100, 98)), "Elipse: o contorno não responde");
            expect(!ellipse.HitTest(new Point(100, 50)) && !ellipse.HitTest(new Point(2, 2)), "Elipse vazada: o interior ou o canto responde");
            ellipse.Filled = true;
            expect(ellipse.HitTest(new Point(100, 50)) && !ellipse.HitTest(new Point(2, 2)), "Elipse preenchida: clique");
            expect(new EllipseAnnotation { X1 = 0, Y1 = 0, X2 = 200, Y2 = 10 }.HitTest(new Point(100, 5)), "Elipse fina: clique");

            var step = new StepAnnotation();
            step.ApplyThickness(10);
            var blurred = new BlurAnnotation();
            blurred.ApplyThickness(20);
            expect(step.Radius == 27 && blurred.Strength == 50 && blurred.Thickness == 20, "ApplyThickness");
        }

        /// <summary>Drives the canvas the way the mouse and the window do.</summary>
        private static void CheckEditorGestures(Bitmap image, Action<bool, string> expect, Func<string, string> output)
        {
            var doc = new CaptureDocument(image);
            var history = new EditHistory();
            var canvas = new EditorCanvas();
            canvas.BeforeChange += (_, _) => history.Push(new EditorSnapshot(doc.Image, doc.Annotations));
            canvas.ChangeCancelled += (_, _) => history.CancelPush();
            canvas.ToolRequested += (_, t) => canvas.Tool = t;
            int locked = 0;
            canvas.LockedLayersSkipped += (_, _) => locked++;
            canvas.SetDocument(doc);

            void Gesture(double x1, double y1, double x2, double y2)
            {
                canvas.Press(new Point(x1, y1));
                canvas.Drag(new Point((x1 + x2) / 2, (y1 + y2) / 2));
                canvas.Drag(new Point(x2, y2));
                canvas.Release();
            }
            void Undo()
            {
                var s = history.Undo(new EditorSnapshot(doc.Image, doc.Annotations))!;
                doc.Image = s.Image;
                doc.Annotations = s.RestoreAnnotations();
                canvas.SetDocument(doc);
            }
            int Steps()
            {
                int n = 0;
                while (history.CanUndo) { Undo(); n++; }
                return n;
            }

            // Drawn backwards, then resized by the top-left handle.
            canvas.CurrentOpacity = 0.3;
            canvas.Tool = EditorTool.Pixelate;
            Gesture(500, 400, 200, 150);
            var box = (PixelateAnnotation)doc.Annotations[0];
            expect(box.Opacity == 1 && box.Seed != 0 && box.X1 == 200 && box.Y2 == 400, "Editor: pixelização recém-desenhada");
            box.X1 = 500; box.Y1 = 400; box.X2 = 200; box.Y2 = 150; // as older versions saved it
            canvas.Tool = EditorTool.Select;
            canvas.Select(box);
            Gesture(200, 150, 180, 130);
            expect(box.Area == new Rect(180, 130, 320, 270), $"Editor: a alça deformou a caixa ({box.Area})");

            // A click with a tremor is a click; Esc puts back a move and the redo steps.
            Undo();
            box = (PixelateAnnotation)doc.Annotations[0];
            Gesture(300, 300, 301, 301);
            expect(box.Area == new Rect(200, 150, 300, 250) && history.CanRedo, "Editor: um clique moveu a camada");
            canvas.Press(new Point(300, 300));
            canvas.Drag(new Point(360, 350));
            expect(box.Area == new Rect(260, 200, 300, 250), "Editor: a camada não acompanha o mouse");
            expect(canvas.CancelGesture() && box.Area == new Rect(200, 150, 300, 250) && history.CanRedo, "Editor: Esc não desfez o movimento");
            canvas.Release();
            canvas.Tool = EditorTool.Rectangle;
            canvas.Press(new Point(10, 10));
            canvas.Drag(new Point(90, 90));
            expect(canvas.CancelGesture(), "Editor: Esc não cancela o desenho");
            canvas.Release();
            expect(doc.Annotations.Count == 1, "Editor: o desenho cancelado foi criado");

            // Esc after dragging the end of a curved arrow gives the same curve back.
            var arrow = new ArrowAnnotation { X1 = 550, Y1 = 60, X2 = 700, Y2 = 60, Curve = 40 };
            doc.Annotations.Add(arrow);
            canvas.Tool = EditorTool.Select;
            canvas.Select(arrow);
            canvas.Press(new Point(700, 60));
            canvas.Drag(new Point(620, 200));
            canvas.Drag(new Point(560, 220));
            expect(canvas.CancelGesture() && arrow.X2 == 700 && arrow.Y2 == 60 && arrow.Curve == 40, $"Editor: Esc deformou a seta curva ({arrow.Curve})");
            canvas.Release();

            // A shortcut in the middle of a drag closes that drag; Esc then has nothing left to take back.
            canvas.Press(new Point(560, 80));
            canvas.Drag(new Point(570, 90));
            canvas.Tool = EditorTool.Rectangle;
            expect(!canvas.CancelGesture() && history.CanUndo && arrow.X1 == 560, "Editor: trocar de ferramenta no meio de um movimento");
            canvas.Release();
            Undo();
            expect(((ArrowAnnotation)doc.Annotations[1]).X1 == 550, "Editor: desfazer o movimento interrompido");
            doc.Annotations.RemoveAt(1);

            // A whole-image effect stays selected; the next layer drawn is the one the toolbar changes.
            var whole = new BlurAnnotation { X2 = 760, Y2 = 520, Locked = true };
            canvas.AddLayer(whole, atBottom: true);
            expect(ReferenceEquals(canvas.StyleTargets(true).Single(), whole), "Editor: intensidade do efeito recém-criado");
            Gesture(600, 400, 650, 450);
            expect(ReferenceEquals(canvas.StyleTargets(true).Single(), doc.Annotations[^1]), "Editor: a barra ainda age no efeito da imagem inteira");
            Undo();
            Undo();
            box = (PixelateAnnotation)doc.Annotations[0];
            expect(doc.Annotations.Count == 1 && locked == 0, "Editor: desfazer o efeito da imagem inteira");

            // A click on one of several selected layers leaves just that one selected.
            Gesture(20, 20, 120, 90);
            expect(ReferenceEquals(canvas.LastCreated, doc.Annotations[1]) && canvas.StyleTargets(true).Count == 1 && canvas.StyleTargets(false).Count == 0, "Editor: camada recém-criada");
            canvas.Tool = EditorTool.Select;
            expect(canvas.LastCreated == null, "Editor: a camada recém-criada deveria ser esquecida ao trocar de ferramenta");
            canvas.SelectAll();
            Gesture(300, 300, 300, 300);
            expect(canvas.SelectedItems.Count == 1 && ReferenceEquals(canvas.Selected, doc.Annotations[0]), "Editor: clique em seleção múltipla");

            // Locked layers stay.
            canvas.SelectAll();
            doc.Annotations[0].Locked = true;
            canvas.DeleteSelected();
            expect(doc.Annotations.Count == 1 && locked == 0, "Editor: excluir com uma camada travada na seleção");
            canvas.Select(doc.Annotations[0]);
            bool redo = history.CanRedo;
            canvas.DeleteSelected();
            canvas.NudgeSelected(1, 0);
            expect(doc.Annotations.Count == 1 && locked == 2 && canvas.StyleTargets(true).Count == 0 && history.CanRedo == redo, "Editor: camada travada foi alterada");

            // A held arrow key is one step.
            Steps();
            doc.Annotations = new List<Annotation> { new RectangleAnnotation { X1 = 50, Y1 = 50, X2 = 90, Y2 = 90 } };
            history.Clear();
            canvas.SetDocument(doc);
            canvas.Select(doc.Annotations[0]);
            for (int i = 0; i < 150; i++) canvas.NudgeSelected(0, 1);
            Undo();
            expect(!history.CanUndo && ((RectangleAnnotation)doc.Annotations[0]).Y1 == 50, "Editor: seta do teclado segurada");
            canvas.Select(doc.Annotations[0]);
            canvas.NudgeSelected(0, 1);
            expect(history.CanUndo, "Editor: mover depois de desfazer precisa de um passo próprio");

            // Step numbers follow undo, also after a restart.
            history.Clear();
            doc.Annotations.Clear();
            canvas.Tool = EditorTool.Step;
            void Badge() => canvas.Press(new Point(40 + doc.Annotations.Count * 50, 60));
            for (int i = 0; i < 4; i++) Badge();
            canvas.RestartNumbering();
            Badge();
            Undo();
            Badge();
            Badge();
            Undo();
            Badge();
            Badge();
            string numbers = string.Join(",", doc.Annotations.OfType<StepAnnotation>().Select(s => s.Number));
            expect(numbers == "1,2,3,4,1,2,3", $"Editor: numeração dos passos ({numbers})");

            // Pasting into a smaller capture, twice.
            var far = new List<Annotation> { new RectangleAnnotation { X1 = 1200, Y1 = 700, X2 = 1400, Y2 = 800 } };
            doc.Annotations.Clear();
            expect(canvas.PasteLayers(AnnotationSerializer.Serialize(far)) && canvas.PasteLayers(AnnotationSerializer.Serialize(far)), "Editor: colar camadas");
            var pasted = doc.Annotations.Select(a => a.GetBounds()).ToList();
            expect(pasted.All(b => new Rect(0, 0, 760, 520).Contains(b)) && pasted[0] != pasted[1], $"Editor: camadas coladas fora da imagem ou sobrepostas ({string.Join(" / ", pasted)})");

            // Crop: a slip does nothing; handles adjust; Esc cancels; applying returns to Select.
            canvas.Tool = EditorTool.Crop;
            Gesture(300, 300, 306, 306);
            expect(canvas.PendingCrop == null && ReferenceEquals(doc.Image, image), "Recorte: um arrasto de 6 px não deveria valer");
            Gesture(100, 100, 300, 250);
            expect(canvas.PendingCrop == new PixelRect(100, 100, 200, 150) && ReferenceEquals(doc.Image, image), "Recorte: deveria esperar a confirmação");
            Gesture(300, 250, 320, 260);
            Gesture(100, 180, 90, 300);
            expect(canvas.PendingCrop == new PixelRect(90, 100, 230, 160), $"Recorte: alças ({canvas.PendingCrop})");
            Gesture(200, 200, 210, 190);
            expect(canvas.PendingCrop == new PixelRect(100, 90, 230, 160), $"Recorte: mover ({canvas.PendingCrop})");
            Gesture(600, 400, 601, 400);
            expect(canvas.PendingCrop == new PixelRect(100, 90, 230, 160), "Recorte: um clique fora perdeu a área");
            SnapshotCanvas(canvas, output("crop.png"));
            expect(canvas.CancelGesture() && canvas.PendingCrop == null && !canvas.CancelGesture(), "Recorte: Esc");
            Gesture(100, 90, 330, 250);
            canvas.ApplyPendingCrop();
            expect(doc.Image.PixelSize == new PixelSize(230, 160) && canvas.Tool == EditorTool.Select, "Recorte: aplicar");

            // The history keeps the last steps of a large image, not a hundred copies of it, and shares equal layers.
            var limited = new EditHistory(maxBytes: 10L * W0 * H0 * 4);
            for (int i = 0; i < 40; i++) limited.Push(new EditorSnapshot(ImageUtil.FromBgra(new byte[W0 * H0 * 4], W0, H0), Array.Empty<Annotation>()));
            int kept = 0;
            for (; limited.CanUndo; kept++) limited.Undo(new EditorSnapshot(image, Array.Empty<Annotation>()));
            expect(kept == 11, $"EditHistory: {kept} imagens guardadas em vez de 11");
            var pen = new FreehandAnnotation();
            for (int i = 0; i < 500; i++) pen.AddPoint(new Point(i / 3.0, i / 7.0));
            var layers = new List<Annotation> { pen, new LineAnnotation() };
            var shared = new EditHistory(maxBytes: 1);
            for (int i = 0; i < 90; i++)
            {
                shared.Push(new EditorSnapshot(image, layers));
                layers[1].Offset(1, 0);
            }
            expect(shared.Bytes < 60000, $"EditHistory: {shared.Bytes} bytes para 90 passos");
            for (kept = 0; shared.CanUndo; kept++) shared.Undo(new EditorSnapshot(image, layers));
            expect(kept == 3, "EditHistory: limite mínimo de passos");
        }

        private const int W0 = 64, H0 = 48;

        private static void SnapshotCanvas(EditorCanvas canvas, string path)
        {
            var size = new Size(canvas.Width, canvas.Height);
            canvas.Measure(size);
            canvas.Arrange(new Rect(size));
            using var rtb = new RenderTargetBitmap(PixelSize.FromSize(size, 1), new Vector(96, 96));
            rtb.Render(canvas);
            rtb.Save(path);
        }

        // ---- test data -------------------------------------------------------------------

        /// <summary>A gradient with a grid, colour bars and fine detail, so every effect has something to show.</summary>
        private static byte[] MakeTestPixels(int w, int h)
        {
            var p = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int o = (y * w + x) * 4;
                    byte r = (byte)(40 + 180 * x / w), g = (byte)(70 + 150 * y / h), b = (byte)(200 - 120 * x / w);
                    if (x % 40 == 0 || y % 40 == 0) { r = (byte)(r + 40); g = (byte)(g + 40); b = (byte)(b + 40); }
                    // Fine black and white detail (what pixelate and blur must destroy).
                    if (x >= 380 && x < 740 && y >= 300 && y < 500)
                    {
                        bool on = ((x / 4) + (y / 4)) % 2 == 0;
                        if ((x / 20 + y / 20) % 3 == 0) on = !on;
                        r = g = b = on ? (byte)245 : (byte)25;
                    }
                    // Colour bars.
                    if (y >= 440 && y < 500 && x >= 20 && x < 340)
                    {
                        int bar = (x - 20) / 40;
                        r = (byte)((bar & 1) != 0 ? 230 : 30); g = (byte)((bar & 2) != 0 ? 230 : 30); b = (byte)((bar & 4) != 0 ? 230 : 30);
                    }
                    p[o] = b; p[o + 1] = g; p[o + 2] = r; p[o + 3] = 255;
                }
            }
            return p;
        }

        private static List<Annotation> MakeAnnotations()
        {
            var list = new List<Annotation>
            {
                // Row 1: lines and arrows.
                new ArrowAnnotation { X1 = 30, Y1 = 90, X2 = 150, Y2 = 30 },
                new ArrowAnnotation { X1 = 170, Y1 = 90, X2 = 300, Y2 = 40, DoubleHead = true, Curve = 26, ColorHex = "#FF1E88E5", Thickness = 5 },
                new ArrowAnnotation { X1 = 320, Y1 = 90, X2 = 420, Y2 = 30, Dashed = true, ColorHex = "#FF43A047", Thickness = 3 },
                new LineAnnotation { X1 = 440, Y1 = 30, X2 = 540, Y2 = 90, Thickness = 6, ColorHex = "#FFFDD835" },
                new LineAnnotation { X1 = 440, Y1 = 90, X2 = 540, Y2 = 30, Thickness = 3, Dashed = true, ColorHex = "#FFFFFFFF" },

                // Row 2: shapes.
                new RectangleAnnotation { X1 = 30, Y1 = 120, X2 = 150, Y2 = 200 },
                new RectangleAnnotation { X1 = 170, Y1 = 120, X2 = 290, Y2 = 200, Dashed = true, ColorHex = "#FF1E88E5", Thickness = 3 },
                new RectangleAnnotation { X1 = 310, Y1 = 120, X2 = 400, Y2 = 200, Filled = true, ColorHex = "#FF8E24AA", Opacity = 0.6 },
                new EllipseAnnotation { X1 = 420, Y1 = 120, X2 = 540, Y2 = 200, ColorHex = "#FFFB8C00", Thickness = 5 },
                new EllipseAnnotation { X1 = 560, Y1 = 120, X2 = 640, Y2 = 200, Filled = true, ColorHex = "#FF00ACC1", Dashed = true },

                // Row 3: text.
                new TextAnnotation { X = 30, Y = 220, Text = "Texto com halo", FontSize = 26 },
                new TextAnnotation { X = 30, Y = 262, Text = "Claro, itálico", FontSize = 20, ColorHex = "#FFFFFFFF", Italic = true, Bold = false },
                new TextAnnotation { X = 250, Y = 225, Text = "Balão com ponta", FontSize = 18, Callout = true, TailX = 330, TailY = 320, ColorHex = "#FFFDD835" },
                new TextAnnotation { X = 250, Y = 345, Text = "Duas\nlinhas", FontSize = 16, Callout = true, TailX = 200, TailY = 400, ColorHex = "#FF1E88E5" },
                new TextAnnotation { X = 440, Y = 225, Text = "Sem ponta", FontSize = 18, Callout = true, ColorHex = "#FF2B2E34" },

                // Steps.
                new StepAnnotation { X = 590, Y = 60, Number = 1 },
                new StepAnnotation { X = 640, Y = 60, Number = 2, ColorHex = "#FFFDD835" },
                new StepAnnotation { X = 700, Y = 60, Number = 12, Radius = 26, ColorHex = "#FF1E88E5" },

                // Effects over the detailed area.
                new PixelateAnnotation { X1 = 390, Y1 = 310, X2 = 490, Y2 = 390, BlockSize = 12 },
                new RedactAnnotation { X1 = 390, Y1 = 400, X2 = 490, Y2 = 418 },
                new BlurAnnotation { X1 = 510, Y1 = 310, X2 = 610, Y2 = 390, Strength = 10 },
                new MagnifyAnnotation { X1 = 620, Y1 = 300, X2 = 740, Y2 = 420, Zoom = 2.5, ColorHex = "#FFFFFFFF", Thickness = 3 },
                new SpotlightAnnotation { X1 = 15, Y1 = 15, X2 = 745, Y2 = 505, Dim = 0.35 },
            };

            // Pens.
            var pen = new FreehandAnnotation { Thickness = 4, ColorHex = "#FFE53935" };
            for (int i = 0; i <= 60; i++) pen.AddPoint(new Point(30 + i * 3, 330 + Math.Sin(i / 5.0) * 18));
            list.Add(pen);
            var marker = new FreehandAnnotation { Thickness = 5, Highlighter = true, ColorHex = "#FFFDD835" };
            for (int i = 0; i <= 10; i++) marker.AddPoint(new Point(30 + i * 19, 385 + (i % 2)));
            list.Add(marker);
            var dot = new FreehandAnnotation { Thickness = 10, ColorHex = "#FFFFFFFF" };
            dot.AddPoint(new Point(215, 420));
            list.Add(dot);

            // Stamps.
            for (int i = 0; i < StampAnnotation.Kinds.Length; i++)
            {
                list.Add(new StampAnnotation { X = 420 + i * 56, Y = 455, Kind = StampAnnotation.Kinds[i], Size = 44 });
            }
            list.Add(new StampAnnotation { X = 705, Y = 240, Kind = "question", Size = 70 });
            return list;
        }

        private static Control BuildGallery()
        {
            T Themed<T>(T control, string key) where T : StyledElement
            {
                control.Theme = Res.Theme(key) ?? throw new InvalidOperationException($"Tema {key} não encontrado em App.axaml");
                return control;
            }
            StackPanel Row(params Control[] items)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
                row.Children.AddRange(items);
                return row;
            }
            Icon Ico(Geometry g) => new Icon { Data = g };

            var column = new StackPanel { Margin = new Thickness(16) };
            column.Children.Add(Themed(new TextBlock { Text = "Estilos" }, "PageTitle"));

            var disabled = new Button { Content = "Desativado", IsEnabled = false };
            column.Children.Add(Row(
                new Button { Content = "Botão" },
                Themed(new Button { Content = "Plano" }, "FlatButton"),
                Themed(new Button { Content = Ico(Icons.Save) }, "IconButton"),
                Themed(new Button { Content = Ico(Icons.Trash) }, "SmallIconButton"),
                Themed(new Button { Content = "Destaque" }, "AccentButton"),
                disabled,
                Themed(new Border { Height = 24 }, "Divider"),
                Themed(new TextBlock { Text = "Rótulo" }, "Label"),
                Themed(new TextBlock { Text = "SEÇÃO" }, "SectionTitle")));

            // The same controls with the pointer over them (and one pressed), to check the state styles.
            T Hover<T>(T control, string state = ":pointerover") where T : StyledElement
            {
                ((IPseudoClasses)control.Classes).Set(state, true);
                return control;
            }
            column.Children.Add(Row(
                Hover(new Button { Content = "Botão" }),
                Hover(Themed(new Button { Content = "Plano" }, "FlatButton")),
                Hover(new Button { Content = "Fundo local", Background = Brushes.Transparent }),
                Hover(Themed(new Button { Content = Ico(Icons.Save) }, "IconButton")),
                Hover(Themed(new Button { Content = "Destaque" }, "AccentButton")),
                Hover(new Button { Content = "Apertado" }, ":pressed"),
                Hover(Themed(new RadioButton { Content = Ico(Icons.Arrow), GroupName = "h1" }, "ToolButton")),
                Hover(Themed(new ToggleButton { Content = Ico(Icons.Eye) }, "LayerToggle")),
                Hover(Themed(new RadioButton { Content = "JPG", GroupName = "h2" }, "Segment")),
                Hover(Themed(new RadioButton { Content = "Captura", GroupName = "h3", Width = 110 }, "NavButton")),
                Hover(new TextBox { Text = "Sob o ponteiro", Width = 120, Margin = new Thickness(8, 0, 0, 0) }),
                Hover(new TextBox { Text = "Com foco", Width = 90, Margin = new Thickness(8, 0, 0, 0) }, ":focus-within")));

            column.Children.Add(Row(
                Themed(new RadioButton { Content = Ico(Icons.Select), IsChecked = true }, "ToolButton"),
                Themed(new RadioButton { Content = Ico(Icons.Arrow) }, "ToolButton"),
                Themed(new RadioButton { Content = Ico(Icons.Text) }, "ToolButton"),
                Themed(new RadioButton { Content = Ico(Icons.Pixelate) }, "ToolButton"),
                Themed(new ToggleButton { Content = Ico(Icons.Eye) }, "LayerToggle"),
                Themed(new ToggleButton { Content = Ico(Icons.Lock), IsChecked = true }, "LayerToggle"),
                Themed(new RadioButton { Content = "PNG", IsChecked = true, GroupName = "fmt" }, "Segment"),
                Themed(new RadioButton { Content = "JPG", GroupName = "fmt" }, "Segment"),
                Themed(new RadioButton { Content = "PDF", GroupName = "fmt" }, "Segment")));

            column.Children.Add(Row(
                Themed(new CheckBox { Content = "Chave ligada", IsChecked = true }, "Switch"),
                Themed(new CheckBox { Content = "Chave desligada", Margin = new Thickness(20, 0, 0, 0) }, "Switch"),
                new CheckBox { Content = "Marcado", IsChecked = true, Margin = new Thickness(20, 0, 0, 0) },
                new CheckBox { Content = "Desmarcado", Margin = new Thickness(14, 0, 0, 0) },
                new Slider { Width = 160, Minimum = 0, Maximum = 100, Value = 35, Margin = new Thickness(20, 0, 0, 0) },
                new TextBox { Text = "Caixa de texto", Width = 150, Margin = new Thickness(20, 0, 0, 0) },
                new TextBox { Watermark = "Pesquisar…", Width = 120, Margin = new Thickness(8, 0, 0, 0) }));

            var layers = new ListBox { Width = 220, Height = 120, Background = Brushes.Transparent, BorderThickness = new Thickness(0), ItemContainerTheme = Res.Theme("LayerItem") };
            foreach (var name in new[] { "Seta", "Retângulo", "Texto: exemplo", "Passo 1", "Pixelização", "Desfoque", "Holofote" }) layers.Items.Add(name);
            layers.SelectedIndex = 1;

            var cards = new ListBox { Height = 120, Width = 330, Background = Brushes.Transparent, BorderThickness = new Thickness(0), ItemContainerTheme = Res.Theme("CardItem") };
            cards.ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new StackPanel { Orientation = Orientation.Horizontal });
            for (int i = 0; i < 6; i++)
            {
                var card = new StackPanel();
                card.Children.Add(new Border { Width = 96, Height = 60, Background = Res.Brush("CanvasBg"), CornerRadius = new CornerRadius(4) });
                card.Children.Add(new TextBlock { Text = $"0{i + 1}/03 10:2{i}", FontSize = 11, Margin = new Thickness(0, 4, 0, 0) });
                cards.Items.Add(card);
            }
            cards.SelectedIndex = 0;

            var nav = new StackPanel { Width = 170 };
            nav.Children.Add(Themed(new RadioButton { Content = "Geral", IsChecked = true }, "NavButton"));
            nav.Children.Add(Themed(new RadioButton { Content = "Captura" }, "NavButton"));
            nav.Children.Add(Themed(new RadioButton { Content = "Atalhos" }, "NavButton"));

            var scroll = new ScrollViewer { Width = 170, Height = 120, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Res.Brush("PanelBg") };
            scroll.Content = new TextBlock { Text = string.Join("\n", Enumerable.Range(1, 30).Select(i => $"Linha {i} de um texto comprido para rolar")), Margin = new Thickness(8) };

            column.Children.Add(Row(layers, cards, nav, scroll));

            var cardText = new StackPanel();
            cardText.Children.Add(Themed(new TextBlock { Text = "Abrir o editor após capturar" }, "SettingTitle"));
            cardText.Children.Add(Themed(new TextBlock { Text = "Mostra a captura no editor para anotar, salvar ou copiar." }, "SettingDesc"));
            var cardGrid = new DockPanel();
            var cardSwitch = Themed(new CheckBox { IsChecked = true, VerticalAlignment = VerticalAlignment.Center }, "Switch");
            DockPanel.SetDock(cardSwitch, Dock.Right);
            cardGrid.Children.Add(cardSwitch);
            cardGrid.Children.Add(cardText);
            column.Children.Add(Themed(new Border { Child = cardGrid, Width = 560, HorizontalAlignment = HorizontalAlignment.Left }, "SettingCard"));

            // A context menu's content, shown inline (popups are separate windows and are not in the picture).
            var menu = new StackPanel { Width = 300 };
            menu.Children.Add(new MenuItem { Header = "Copiar imagem", InputGesture = KeyGesture.Parse("Ctrl+Shift+C"), Icon = new Icon { Data = Icons.Copy, Size = 16 } });
            menu.Children.Add(new MenuItem { Header = "Copiar como arquivo" });
            menu.Children.Add(new Separator());
            menu.Children.Add(new MenuItem { Header = "Redimensionar…", IsEnabled = false });
            var menuBox = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#26282D")), BorderBrush = new SolidColorBrush(Color.Parse("#3A3D44")),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(4), Child = menu,
            };

            var stock = new StackPanel { Margin = new Thickness(20, 0, 0, 0), Spacing = 8 };
            var combo = new ComboBox { Width = 160 };
            combo.Items.Add("PNG"); combo.Items.Add("JPEG");
            combo.SelectedIndex = 0;
            stock.Children.Add(combo);
            stock.Children.Add(new ProgressBar { Width = 160, Value = 60 });
            var tip = new ToolTip { Content = "Dica de ferramenta (Ctrl+T)" };
            stock.Children.Add(tip);

            column.Children.Add(Row(menuBox, stock));
            return column;
        }

        private const string MarkdownSample =
            "## Exemplo\n\nParágrafo com **negrito**, `código` e um [link](https://github.com/geantrevisan/shotmark).\n\n### Lista\n\n- Primeiro item\n- Segundo item com texto bem comprido para quebrar a linha e mostrar que o recuo do marcador continua alinhado\n\n1. Um\n2. Dois\n";

        /// <summary>document.json content as written by the Windows (WPF) version: one annotation of each type.</summary>
        private const string LegacyJson = @"[
  { ""type"": ""arrow"", ""typeName"": ""Seta dupla"", ""doubleHead"": true, ""curve"": 12.5, ""x1"": 20, ""y1"": 30, ""x2"": 200, ""y2"": 90, ""colorHex"": ""#FF1E88E5"", ""thickness"": 4, ""visible"": true, ""locked"": false, ""name"": null, ""opacity"": 0.8, ""dashed"": true },
  { ""type"": ""line"", ""x1"": 220, ""y1"": 30, ""x2"": 320, ""y2"": 90, ""colorHex"": ""#FFE53935"", ""thickness"": 4, ""visible"": true, ""locked"": false, ""name"": ""Minha linha"", ""opacity"": 1, ""dashed"": false },
  { ""type"": ""rect"", ""filled"": false, ""x1"": 20, ""y1"": 110, ""x2"": 140, ""y2"": 180, ""colorHex"": ""#FFE53935"", ""thickness"": 4, ""visible"": true, ""locked"": true, ""name"": null, ""opacity"": 1, ""dashed"": false },
  { ""type"": ""ellipse"", ""filled"": true, ""x1"": 160, ""y1"": 110, ""x2"": 260, ""y2"": 180, ""colorHex"": ""#FF43A047"", ""thickness"": 4, ""visible"": true, ""locked"": false, ""name"": null, ""opacity"": 1, ""dashed"": false },
  { ""type"": ""pixelate"", ""blockSize"": 12, ""x1"": 400, ""y1"": 320, ""x2"": 500, ""y2"": 380, ""colorHex"": ""#FFE53935"", ""thickness"": 4, ""visible"": true, ""locked"": false, ""name"": null, ""opacity"": 1, ""dashed"": false },
  { ""type"": ""freehand"", ""points"": [ { ""x"": 30, ""y"": 300 }, { ""x"": 120, ""y"": 340 } ], ""highlighter"": false, ""colorHex"": ""#FFE53935"", ""thickness"": 4, ""visible"": true, ""locked"": false, ""name"": null, ""opacity"": 1, ""dashed"": false },
  { ""type"": ""text"", ""typeName"": ""Balão"", ""defaultName"": ""Balão: Olá"", ""x"": 60, ""y"": 200, ""text"": ""Olá"", ""fontSize"": 24, ""callout"": true, ""fontFamilyName"": ""Segoe UI"", ""bold"": true, ""italic"": false, ""tailX"": 40, ""tailY"": 280, ""colorHex"": ""#FFFDD835"", ""thickness"": 4, ""visible"": true, ""locked"": false, ""name"": null, ""opacity"": 1, ""dashed"": false },
  { ""type"": ""step"", ""x"": 300, ""y"": 140, ""number"": 3, ""radius"": 18, ""colorHex"": ""#FFE53935"", ""thickness"": 4, ""visible"": true, ""locked"": false, ""name"": null, ""opacity"": 1, ""dashed"": false },
  { ""type"": ""blur"", ""strength"": 10, ""x1"": 520, ""y1"": 320, ""x2"": 620, ""y2"": 380, ""colorHex"": ""#FFE53935"", ""thickness"": 4, ""visible"": true, ""locked"": false, ""name"": null, ""opacity"": 1, ""dashed"": false },
  { ""type"": ""spotlight"", ""dim"": 0.6, ""x1"": 10, ""y1"": 10, ""x2"": 700, ""y2"": 480, ""colorHex"": ""#FFE53935"", ""thickness"": 4, ""visible"": true, ""locked"": false, ""name"": null, ""opacity"": 1, ""dashed"": false },
  { ""type"": ""magnify"", ""zoom"": 2, ""x1"": 600, ""y1"": 200, ""x2"": 700, ""y2"": 300, ""colorHex"": ""#FFE53935"", ""thickness"": 4, ""visible"": true, ""locked"": false, ""name"": null, ""opacity"": 1, ""dashed"": false },
  { ""type"": ""stamp"", ""x"": 360, ""y"": 240, ""size"": 44, ""kind"": ""star"", ""colorHex"": ""#FFE53935"", ""thickness"": 4, ""visible"": true, ""locked"": false, ""name"": null, ""opacity"": 1, ""dashed"": false }
]";

        private static async Task TestSettingsAndUpdates(Action<bool, string> expect, string dir)
        {
            // Configurações was open while the rest of the app saved other things.
            var opened = new AppSettings { JpegQuality = 80 };
            var edited = opened.Clone();
            edited.JpegQuality = 70;
            edited.WindowHotkey = new HotkeySetting(HotkeySetting.ModAlt, 0x57);
            var current = opened.Clone();
            current.LastSeenVersion = "1.2.3";
            current.LastRegion = new[] { 1, 2, 3, 4 };
            current.UsePrintScreenKey = false;
            var merged = current.WithChanges(opened, edited);
            expect(merged.JpegQuality == 70 && merged.WindowHotkey.Key == 0x57, "WithChanges: o que mudou na janela se perdeu");
            expect(merged.LastSeenVersion == "1.2.3" && merged.LastRegion?[3] == 4 && !merged.UsePrintScreenKey, "WithChanges: o que foi salvo enquanto isso se perdeu");
            var fresh = new AppSettings();
            expect(!fresh.RegionHotkey.IsEmpty && fresh.WindowHotkey.IsEmpty && fresh.FullScreenHotkey.IsEmpty
                   && fresh.RepeatHotkey.IsEmpty && fresh.DelayedHotkey.IsEmpty, "Atalhos padrão: só o da região");

            // OCR tiles: every pixel belongs to exactly one tile, which also sees it.
            foreach (var size in new[] { new PixelSize(800, 600), new PixelSize(1200, 25000), new PixelSize(11520, 2160), new PixelSize(10001, 10001), new PixelSize(300, 32000) })
            {
                foreach (int limit in new[] { 2600, 10000 })
                {
                    var tiles = OcrTiles.Split(size, limit);
                    expect(tiles.All(t => t.Area.Width <= limit && t.Area.Height <= limit && new PixelRect(size).Contains(t.Area) && t.Area.Contains(t.Own)), $"OcrTiles {size}: faixa fora do limite");
                    expect(tiles.Sum(t => (long)t.Own.Width * t.Own.Height) == (long)size.Width * size.Height
                           && !tiles.Any(t => tiles.Any(o => o != t && o.Own.Intersects(t.Own))), $"OcrTiles {size}: partes repetidas ou faltando");
                }
            }
            expect(OcrTiles.Split(new PixelSize(1200, 25000), 10000).Count == 7, "OcrTiles: número de faixas");

            // Checksum list and clean-up of old downloads.
            string hash = new string('a', 64);
            expect(UpdateService.FindChecksum($"\uFEFF{hash}  um.zip\r\n{hash.Replace('a', 'b')} *dois.zip\r\n", "DOIS.zip")?[0] == 'b', "FindChecksum: arquivo da lista");
            expect(UpdateService.FindChecksum($"{hash}  outro-um.zip\n", "um.zip") == null, "FindChecksum: nome parecido não serve");

            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            foreach (var name in new[] { "1.2.0", "1.2.1", "1.3.0", "outra" }) Directory.CreateDirectory(Path.Combine(dir, "baixados", name));
            UpdateService.CleanUp(Path.Combine(dir, "baixados"), new Version(1, 2, 1));
            expect(string.Join(",", Directory.GetDirectories(Path.Combine(dir, "baixados")).Select(Path.GetFileName).OrderBy(n => n)) == "1.3.0,outra", "CleanUp: pastas erradas");

            // File swap: all or nothing.
            string source = Path.Combine(dir, "novo"), target = Path.Combine(dir, "app"), exe = UpdateInstaller.PackageExe;
            Directory.CreateDirectory(Path.Combine(source, "sub"));
            Directory.CreateDirectory(target);
            void Write(string folder, string name, string text) => File.WriteAllText(Path.Combine(folder, name), text);
            string Read(string name) => File.Exists(Path.Combine(target, name)) ? File.ReadAllText(Path.Combine(target, name)) : "(não existe)";
            Write(source, exe, "2"); Write(source, "leia.txt", "2"); Write(source, Path.Combine("sub", "dado"), "2");
            Write(target, "meu-" + exe, "1"); Write(target, "do-usuario.txt", "1");
            UpdateInstaller.Swap(source, target, "meu-" + exe);
            expect(Read("meu-" + exe) == "2" && Read("leia.txt") == "2" && Read(Path.Combine("sub", "dado")) == "2" && Read("do-usuario.txt") == "1", "Swap: arquivos trocados");
            expect(Directory.GetFiles(target, "*", SearchOption.AllDirectories).Length == 4, "Swap: sobraram arquivos temporários");
            Write(source, exe, "3"); Write(source, "leia.txt", "3"); Write(source, "extra.txt", "3");
            File.Delete(Path.Combine(target, "sub", "dado"));
            Directory.CreateDirectory(Path.Combine(target, "sub", "dado", "x")); // a folder in the way: this file cannot be put in place
            bool failed = false;
            try { UpdateInstaller.Swap(source, target, "meu-" + exe); }
            catch (Exception) { failed = true; }
            expect(failed && Read("meu-" + exe) == "2" && Read("leia.txt") == "2" && Read("extra.txt") == "(não existe)", "Swap: a falha não devolveu a versão anterior");
            expect(Directory.GetFiles(target, "*", SearchOption.AllDirectories).Length == 3, "Swap: a falha deixou arquivos temporários");

            // Downloads, from a small web server on this computer.
            var payload = new byte[300_000];
            new Random(1).NextBytes(payload);
            string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant();
            using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            server.Start();
            string root = $"http://127.0.0.1:{((System.Net.IPEndPoint)server.LocalEndpoint).Port}/";
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    var client = await server.AcceptTcpClientAsync();
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            var stream = client.GetStream();
                            string path = (await new StreamReader(stream).ReadLineAsync() ?? "").Split(' ')[1].Trim('/');
                            byte[] body = path == "sums" ? System.Text.Encoding.ASCII.GetBytes($"{sha}  bom.bin\n{sha}  parado.bin\n{hash}  ruim.bin\n") : payload;
                            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
                            await stream.WriteAsync(path == "parado.bin" ? body.AsMemory(0, 1000) : body);
                            await Task.Delay(path == "parado.bin" ? 5000 : 100);
                        }
                    });
                }
            });
            async Task<string> Download(string name, bool sums = true)
            {
                var info = new UpdateInfo(new Version(0, 0, 1), "v0.0.1", "", "") { AssetName = name, AssetUrl = root + name, AssetSize = payload.Length, ChecksumsUrl = sums ? root + "sums" : null };
                try { return "ok " + await UpdateService.DownloadAsync(info, null, default); }
                catch (Exception ex) { return ex.GetType().Name; }
            }
            var normal = UpdateService.StallTimeout;
            UpdateService.StallTimeout = TimeSpan.FromSeconds(1);
            try
            {
                string good = await Download("bom.bin");
                expect(good.StartsWith("ok ") && File.ReadAllBytes(good[3..]).AsSpan().SequenceEqual(payload), "Download: " + good);
                expect(await Download("ruim.bin") == nameof(InvalidDataException), "Download: hash errado aceito");
                expect(await Download("ausente.bin") == nameof(InvalidDataException), "Download: arquivo fora da lista aceito");
                expect(await Download("bom.bin", sums: false) == nameof(InvalidDataException), "Download: release sem checksums aceita");
                expect(await Download("parado.bin") == nameof(TimeoutException), "Download: conexão parada não foi percebida");
                if (good.StartsWith("ok "))
                {
                    expect(Directory.GetFiles(Path.GetDirectoryName(good[3..])!).Length == 1, "Download: sobraram arquivos parciais");
                    Directory.Delete(Path.GetDirectoryName(good[3..])!, recursive: true);
                }
            }
            finally
            {
                UpdateService.StallTimeout = normal;
            }
        }
    }
}
